using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using EzForensics.Core.Archives;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

public static partial class CloudImport
{
    public const string ToolId = "cloud-import";

    /// <summary>
    /// <see cref="InspectAsync"/> for a folder or an archive. An archive is unpacked into the case first (deleted by <see cref="Discard"/>, or
    /// when the import job ends). <paramref name="password"/> is asked for a locked archive; null from it cancels.
    /// </summary>
    public static async Task<CloudImportPreview> InspectSourceAsync(string source, string caseDir, Func<ArchivePasswordRequest, Task<string?>> password,
        IProgress<ArchiveProgress>? progress, CancellationToken ct, ArchiveIngestOptions? options = null)
    {
        source = Path.GetFullPath(source);
        if (Directory.Exists(source)) return await InspectAsync(source, null, ct).ConfigureAwait(false);

        // below Cloud\raw, so that the unpacked files count as raw while they are there
        var temp = Path.Combine(Path.GetFullPath(caseDir), OutputPlan.StagingFolderName, CloudPaths.Category, CloudPaths.RawFolder, Guid.NewGuid().ToString("N")[..6]);
        OpenStaging(caseDir, temp);
        try
        {
            var r = await ArchiveIngest.PrepareAsync(source, temp, password, progress, ct, options).ConfigureAwait(false);
            if (r.ExtractedRoots.Count == 0) throw new ArchiveIngestException(string.Join(" ", r.Warnings));
            // the app's own note about the extraction is not a file from the archive
            foreach (var note in Directory.GetFiles(temp, ExtractionRecord.FileName, SearchOption.AllDirectories)) File.Delete(note);
            // an archive with archives in it: their folders sit next to each other
            var folder = r.ExtractedRoots.Count == 1 ? r.ExtractedRoots[0] : Path.Combine(temp, OutputPlan.StagingFolderName, ArchiveIngest.ExtractedFolder);
            var notes = r.Warnings.Select(w => new SkippedFile(Path.GetFileName(source), w)).ToList();
            return await InspectUnpackedAsync(new CloudImportPreview(folder, CloudSnapshot.Empty, Array.Empty<CloudFile>(), notes, false) { Source = source, TempFolder = temp, ArchiveNotes = notes }, null, ct).ConfigureAwait(false);
        }
        catch { CloseStaging(temp); throw; }
    }

    /// <summary>The same preview with the account ID the user gave (<see cref="CloudImportPreview.AccountNeeded"/>).</summary>
    public static Task<CloudImportPreview> WithAccountAsync(CloudImportPreview preview, string accountId, CancellationToken ct) => InspectUnpackedAsync(preview, accountId, ct);

    private static async Task<CloudImportPreview> InspectUnpackedAsync(CloudImportPreview p, string? accountId, CancellationToken ct)
    {
        var n = await InspectAsync(p.Folder, accountId, ct).ConfigureAwait(false);
        return n with
        {
            Source = p.Source, TempFolder = p.TempFolder, ArchiveNotes = p.ArchiveNotes,
            Skipped = p.ArchiveNotes.Concat(n.Skipped).ToList(),
        };
    }

    /// <summary>Deletes what was unpacked for a preview that is not going to be imported. The user's own files are never touched.</summary>
    public static void Discard(CloudImportPreview preview) { if (preview.TempFolder != null) CloseStaging(preview.TempFolder); }

    /// <summary>The staging folders in use. Also the lock for making and removing them: other imports and previews share their parent folders.</summary>
    private static readonly HashSet<string> Staging = new(StringComparer.OrdinalIgnoreCase);

    internal static void OpenStaging(string caseDir, string folder)
    {
        lock (Staging)
        {
            ClearLeftovers(caseDir);
            var root = Path.Combine(Path.GetFullPath(caseDir), OutputPlan.StagingFolderName);
            OutputPublisher.PrepareStaging(Path.Combine(root, Path.GetRelativePath(root, folder).Split(Path.DirectorySeparatorChar)[0]));
            Directory.CreateDirectory(folder);
            Staging.Add(folder);
        }
    }

    /// <summary>Deletes the folder, and the folders above it up to <c>.ezstaging</c> that are now empty. Nothing next to them: it belongs to other jobs.</summary>
    internal static void CloseStaging(string folder)
    {
        lock (Staging)
        {
            Staging.Remove(folder);
            DeleteFolder(folder);
            RemoveEmptyParents(folder);
        }
    }

    private static void RemoveEmptyParents(string folder)
    {
        try
        {
            for (var dir = Path.GetDirectoryName(folder)!; !Directory.EnumerateFileSystemEntries(dir).Any(); dir = Path.GetDirectoryName(dir)!)
            {
                Directory.Delete(dir);
                if (Path.GetFileName(dir) == OutputPlan.StagingFolderName) return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // another job just put something in it, or removed it
    }

    /// <summary>
    /// Deletes archives that were unpacked into this case when the app was closed or crashed: they can hold passwords. Does nothing while an
    /// import or a preview is using the case.
    /// </summary>
    public static void ClearLeftovers(string caseDir)
    {
        var staging = Path.Combine(Path.GetFullPath(caseDir), OutputPlan.StagingFolderName);
        var old = Path.Combine(staging, CloudPaths.Category);
        lock (Staging)
        {
            if (!Directory.Exists(old) || Staging.Any(s => s.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                || new[] { staging, old }.Any(d => File.GetAttributes(d).HasFlag(FileAttributes.ReparsePoint))) return;
            try { DeleteFolder(old); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }   // open in another program: next time
            RemoveEmptyParents(old);
        }
    }

    private static void DeleteFolder(string dir)
    {
        if (!Directory.Exists(dir)) return;
        // a link goes, not what it leads to; Directory.Delete(dir, true) fails on one
        if (!File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
        {
            foreach (var d in Directory.GetDirectories(dir)) DeleteFolder(d);
            foreach (var f in Directory.GetFiles(dir))
            {
                File.SetAttributes(f, FileAttributes.Normal);
                File.Delete(f);
            }
        }
        Directory.Delete(dir);
    }

    /// <summary>
    /// The import as a job for <see cref="JobQueue"/>. The profile's folder is made now, so two waiting jobs never get the same name; it is
    /// removed again when the job fails or is cancelled. The job has no host: a profile is not a computer.
    /// </summary>
    public static JobSpec CreateJob(CloudImportPreview preview, string name, string caseDir)
    {
        caseDir = Path.GetFullPath(caseDir);
        var profile = Path.Combine(caseDir, CloudPaths.UniqueProfileName(caseDir, name));
        Directory.CreateDirectory(profile);
        return new JobSpec(ToolId, "", Array.Empty<string>(), Path.Combine(profile, CloudPaths.Category), "Cloud import: " + Path.GetFileName(profile), CloudPaths.Category,
            Timeout: Timeout.InfiniteTimeSpan, ManifestDetails: new Dictionary<string, string>
            {
                ["cloud.source"] = preview.Source, ["cloud.provider"] = AwsConfigParser.Provider, ["cloud.accounts"] = string.Join(", ", preview.Accounts),
            },
            InProcess: (ctx, ct) => Task.Run(() => RunAsync(preview, caseDir, profile, ctx, ct), ct),
            Finally: _ =>
            {
                Discard(preview);
                if (Directory.Exists(profile) && !Directory.EnumerateFileSystemEntries(profile).Any()) Directory.Delete(profile);
            });
    }

    private static async Task RunAsync(CloudImportPreview p, string caseDir, string profile, JobPostProcessContext job, CancellationToken ct)
    {
        void Stage(string line) { job.Log(line); ct.ThrowIfCancellationRequested(); }
        var started = DateTimeOffset.UtcNow;
        var dir = Path.Combine(profile, CloudPaths.Category);
        if (Directory.Exists(dir)) throw new IOException("The case already has a profile named " + Path.GetFileName(profile) + ".");
        if (!Directory.Exists(p.Folder)) throw new IOException(p.TempFolder != null ? "The unpacked archive is gone. Import the archive again." : p.Folder + " can't be found.");
        CaseLayout.EnsureMarker(caseDir);
        var staging = Path.Combine(caseDir, OutputPlan.StagingFolderName, "cloud-" + Guid.NewGuid().ToString("N")[..8]);
        bool finished = false;
        try
        {
            Directory.CreateDirectory(dir);
            OpenStaging(caseDir, staging);

            Stage($"Copying {p.Files.Count:N0} files into the case...");
            var raw = Path.Combine(dir, CloudPaths.RawFolder);
            var files = await CopyRawAsync(p, raw, ct).ConfigureAwait(false);
            string RawPath(CloudFile f) { var x = files[f.RelPath]; return Path.Combine(raw, x.StoredAs ?? x.Path); }

            var skipped = p.Skipped.ToList();
            var accounts = p.Accounts.ToList();
            void Account(string a) { if (a.Length > 0 && !accounts.Contains(a)) accounts.Add(a); }
            var names = p.Snapshot.Resources.ToDictionary(r => r.Id, r => r.Name);
            string Name(string id) => names.GetValueOrDefault(id, id);
            var linker = new AwsLinker(p.Snapshot);
            bool resources = p.Files.Any(f => f.Kind == CloudFileKind.Config);

            if (resources)
            {
                Stage($"Writing resources: {p.Snapshot.Resources.Count:N0}");
                CloudProfileWriter.Resources(staging, p.Snapshot);
            }

            IEnumerable<(string, string)> Raw(CloudFileKind kind) => p.Files.Where(f => f.Kind == kind).Select(f => (f.RelPath, RawPath(f)));

            long events = 0;
            if (p.LogFiles > 0)
            {
                Stage($"Reading activity from {p.LogFiles:N0} files...");
                events = await CloudProfileWriter.Activity(staging, Raw(CloudFileKind.Log), linker, Name, Account, skipped, job.Log, ct).ConfigureAwait(false);
            }

            int checks = 0;
            if (p.CheckFiles > 0)
            {
                Stage($"Reading security checks from {p.CheckFiles:N0} files...");
                checks = await CloudProfileWriter.Checks(staging, Raw(CloudFileKind.Checks), linker, Account, skipped, job.Log, ct).ConfigureAwait(false);
            }

            var info = new CloudProfileInfo
            {
                Provider = AwsConfigParser.Provider, SourceKind = "import", SourcePath = p.Source, Accounts = accounts, StartedUtc = started, FinishedUtc = DateTimeOffset.UtcNow,
                ResourcesIncluded = resources, ActivityIncluded = p.LogFiles > 0, ChecksIncluded = p.CheckFiles > 0,
                Resources = p.Snapshot.Resources.Count, Relations = p.Snapshot.Relations.Count, Events = events, Checks = checks,
                Skipped = skipped, Files = p.Files.Select(f => files[f.RelPath]).ToList(),
            };
            Stage("Finishing...");
            foreach (var csv in Directory.GetFiles(staging, "*.csv")) File.Move(csv, Path.Combine(dir, Path.GetFileName(csv)));
            // last: a folder without this file is not a finished profile
            CloudProfileWriter.Info(dir, info);
            finished = true;
            job.Summary = string.Join(", ", new[] { resources ? $"{info.Resources:N0} resources" : null, info.ActivityIncluded ? $"{events:N0} events" : null, info.ChecksIncluded ? $"{checks:N0} failed checks" : null }.Where(s => s != null))
                + (skipped.Count > 0 ? $". {skipped.Count:N0} files skipped" : "");
            job.Log(job.Summary);
        }
        finally
        {
            if (!finished) DeleteFolder(dir);
            CloseStaging(staging);
        }
    }

    /// <summary>Copies the used files to <c>raw</c> under the same relative path, or a shortened one when Windows could not open it.</summary>
    private static async Task<Dictionary<string, CloudRawFile>> CopyRawAsync(CloudImportPreview p, string raw, CancellationToken ct)
    {
        Directory.CreateDirectory(raw);
        var paths = new EntryPathSanitizer(raw);
        var files = new Dictionary<string, CloudRawFile>();
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            foreach (var f in p.Files)
            {
                var safe = paths.Sanitize(f.RelPath, isDirectory: false);
                if (safe.RelativePath is not { } stored) throw new IOException($"{f.RelPath} can't be copied into the case: {safe.Reason}.");
                var to = Path.Combine(raw, stored);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var from = new FileStream(Path.Combine(p.Folder, f.RelPath), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, useAsync: true))
                await using (var o = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, useAsync: true))
                    for (int n; (n = await from.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
                    {
                        hash.AppendData(buffer, 0, n);
                        await o.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    }
                files[f.RelPath] = new CloudRawFile(f.RelPath, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), stored == f.RelPath ? null : stored);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return files;
    }

    /// <summary>Parses a resource's own files again without hiding values. Null when that does not give the same resource.</summary>
    internal static async Task<JsonObject?> ReadUnredactedAsync(IReadOnlyList<(string RelPath, string Full)> files, CloudResource resource, CancellationToken ct)
    {
        var docs = new List<AwsDocument>();
        try
        {
            foreach (var (rel, full) in files) if (await CloudFiles.ReadObjectAsync(full, ct).ConfigureAwait(false) is { Root: { } o }) docs.Add(new AwsDocument(rel, o));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
        var expected = resource.Json.ToJsonString();
        return AwsConfigParser.Parse(docs, resource.Account, redact: false).Snapshot.Resources
            .Where(r => r.Type == resource.Type && r.NativeId == resource.NativeId && r.Region == resource.Region)
            .Select(r => r.Json).FirstOrDefault(j => CloudSecrets.Redact(j).ToJsonString() == expected);
    }
}
