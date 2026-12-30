using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

public static partial class CloudScan
{
    private const string ResultsFolder = "prowler", ResultsName = "prowler.ocsf.json";

    /// <summary>Runs Prowler and writes its failed checks. Prowler writes its results after the last check: stopped or crashed, there are none.</summary>
    private static async Task RunChecksAsync(Run run, JobPostProcessContext job, CancellationToken ct)
    {
        try
        {
            if (run.AccessOver is { } before)
            {
                run.Update(i => i with { ChecksPart = new(CloudPartState.Stopped, before) });
                throw new InvalidOperationException(before);
            }
            run.Update(i => i with { ChecksPart = new(CloudPartState.Running) });

            var exe = run.ProwlerExe ?? Prowler.Find();
            if (exe == null || !File.Exists(exe)) throw new InvalidOperationException("Prowler is not installed. Install it on the Tools page.");
            var cli = run.Cli(job);
            if (await run.OverAsync(cli, ct).ConfigureAwait(false) is { } over)
            {
                run.AccessOver = over;
                run.Update(i => i with { ChecksPart = new(CloudPartState.Stopped, over) });
                throw new InvalidOperationException(over);
            }
            var file = run.Place(ResultsFolder, ResultsName);
            var folder = Path.GetDirectoryName(file)!;

            string last = "", critical = "";
            int errors = 0;
            ProcessResult result;
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, run.OtherAccountFound))
            using (var temp = ScanTemp.Create(run.TempRoot, job.Log))
            {
                result = await Prowler.RunAsync(exe, run.Access, folder, temp.Dir, line =>
                {
                    job.Log(line);
                    last = line;
                    if (line.Contains("CRITICAL", StringComparison.Ordinal)) critical = line;
                    if (IsLoggedError(line)) Interlocked.Increment(ref errors);   // its two outputs are read side by side
                }, stop.Token).ConfigureAwait(false);
            }

            // Prowler carries on when AWS stops accepting the access, and what it could not read is simply not in its results
            CloudPart? ended = null;
            if (!result.Cancelled)
            {
                try
                {
                    if (await run.OverAsync(cli, ct).ConfigureAwait(false) is { } reason) ended = new(CloudPartState.Stopped, run.AccessOver = reason);
                }
                catch (InvalidOperationException) when (run.OtherAccount != null) { }
                // Stop here comes after Prowler: what it found is still written
                catch (OperationCanceledException) { ended = new(CloudPartState.Stopped, JobOutcomeClassifier.CancelledReason); }
            }
            // nobody can say from when on it was the other account's
            if (run.OtherAccount is { } other)
            {
                HeldFile.Use(folder, () => File.Delete(file));
                throw new InvalidOperationException(other);
            }

            var compliance = Path.Combine(folder, "compliance");
            if (Directory.Exists(compliance) && !Directory.EnumerateFileSystemEntries(compliance).Any()) Directory.Delete(compliance);
            bool written = File.Exists(file);
            if (written) await run.AddFileAsync(file).ConfigureAwait(false);
            else if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);

            var end = new CloudPart(CloudPartState.Done);
            // exit code 3 says that some checks failed
            bool finished = !result.Cancelled && result.ExitCode is 0 or 3;
            // Prowler writes no file when it has no result at all, passed or failed, as when every check failed to run
            bool any = finished && written && await HasResultAsync(file, CancellationToken.None).ConfigureAwait(false);
            if (result.Cancelled) end = new(CloudPartState.Stopped, JobOutcomeClassifier.CancelledReason);
            else if (!finished) end = new(CloudPartState.Failed, run.Access.Scrub($"Prowler ended with exit code {result.ExitCode}. {(critical.Length > 0 ? critical : last)}"));
            else if (!any) end = new(CloudPartState.Failed, "Prowler finished without a single result, so nothing was checked.");

            long failed = 0;
            var skipped = new List<SkippedFile>();
            if (any)
            {
                await run.WriteTablesAsync(async dir => failed = await CloudProfileWriter.Checks(dir, new[] { (run.SourceName(file), file) }, new AwsLinker(run.Snapshot),
                    _ => { }, skipped, job.Log, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
                if (skipped.Count > 0) end = new(CloudPartState.Failed, "The results of Prowler are damaged. " + skipped[0].Reason);
            }

            end = ended ?? end;

            var missed = new List<CloudNotRead>();
            if (finished && errors > 0)
                missed.Add(new("Security checks", CloudResource.GlobalRegion,
                    $"Prowler logged {errors:N0} {(errors == 1 ? "error" : "errors")} while checking, so results may be incomplete. The scan's log has them.", false, CloudPartKind.Checks));

            run.Update(i => i with
            {
                ChecksPart = end, ChecksIncluded = any, Checks = (int)failed, Files = run.Files, Skipped = i.Skipped.Concat(skipped).ToList(),
                NotRead = (i.NotRead ?? Array.Empty<CloudNotRead>()).Concat(missed).ToList(),
            });

            if (result.Cancelled || ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            if (end.State != CloudPartState.Done) throw new InvalidOperationException(end.Reason);
            job.Summary = $"{failed:N0} failed checks";
        }
        catch (Exception ex) when (run.Info.ChecksPart is { State: CloudPartState.Running })
        {
            var end = ct.IsCancellationRequested ? new CloudPart(CloudPartState.Stopped, JobOutcomeClassifier.CancelledReason)
                : new CloudPart(CloudPartState.Failed, run.Access.Scrub(ex.Message));
            run.Update(i => i with { ChecksPart = end, Files = run.Files });
            throw;
        }
    }

    /// <summary>A line of Prowler's log: "date [File: ..] \t[Module: ..]\t ERROR: ..".</summary>
    private static bool IsLoggedError(string line)
    {
        int module = line.IndexOf("[Module: ", StringComparison.Ordinal), level = module < 0 ? -1 : line.IndexOf("]\t ", module, StringComparison.Ordinal);
        if (level < 0) return false;
        var rest = line.AsSpan(level + 3);
        return rest.StartsWith("ERROR: ") || rest.StartsWith("CRITICAL: ");
    }

    private static async Task<bool> HasResultAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var s = CloudFiles.Open(file);
            await foreach (var _ in CloudFiles.ReadItemsAsync(s, Array.Empty<string>(), ct).ConfigureAwait(false)) return true;
            return false;
        }
        catch (InvalidDataException) { return true; }   // damaged: writing the table says so
    }

    /// <summary>
    /// The folder Prowler gets as TEMP: it writes what it reads there (Lambda code, user data) and a killed run leaves it. A file held open
    /// next to the folder says that a scan still uses it; a crashed app holds none.
    /// </summary>
    private sealed class ScanTemp : IDisposable
    {
        public static string DefaultRoot => Path.Combine(Path.GetTempPath(), "ezf-cloud-scan");

        private readonly FileStream _inUse;
        private readonly Action<string> _log;
        private ScanTemp(string dir, FileStream inUse, Action<string> log) => (Dir, _inUse, _log) = (dir, inUse, log);
        public string Dir { get; }

        public static ScanTemp Create(string root, Action<string> log)
        {
            var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var inUse = Lock(dir) ?? throw new IOException($"The temporary folder {dir} could not be locked.");
            Directory.CreateDirectory(dir);
            return new ScanTemp(dir, inUse, log);
        }

        public static void DeleteLeftovers(string root, Action<string> log)
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
            {
                using var unused = Lock(dir);
                if (unused != null) Delete(dir, log);
            }
        }

        /// <summary>Null when a scan holds it.</summary>
        private static FileStream? Lock(string dir)
        {
            try { return new FileStream(dir + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        private static void Delete(string dir, Action<string> log)
        {
            try { DeleteTree(new DirectoryInfo(dir)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"Temporary files could not be removed, the next scan tries again: {dir}. {ex.Message}");
            }
        }

        /// <summary>
        /// A link is removed, not what it leads to. Directory.Delete(recursive) is not used: on a folder link (junction) inside, it fails
        /// with "access denied".
        /// </summary>
        private static void DeleteTree(DirectoryInfo dir)
        {
            if (!dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var child in dir.GetDirectories()) DeleteTree(child);
                foreach (var file in dir.GetFiles()) file.Delete();
            }
            dir.Delete();
        }

        public void Dispose()
        {
            Delete(Dir, _log);
            _inUse.Dispose();
        }
    }
}
