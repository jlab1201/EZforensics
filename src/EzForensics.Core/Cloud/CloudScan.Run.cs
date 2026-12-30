using System.Security.Cryptography;
using EzForensics.Core.Archives;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

public static partial class CloudScan
{
    /// <summary>
    /// Makes the profile's folder and queues the first job, which checks the access and queues the rest. The scan owns
    /// <paramref name="access"/> from here on and drops it when its last job has ended.
    /// </summary>
    /// <param name="awsExe">The AWS CLI to run; null finds the installed one.</param>
    /// <param name="throttleWait">How long to wait before a call that was one too many is made again; each further wait is longer.</param>
    /// <param name="prowlerExe">The Prowler to run; null finds the installed one.</param>
    /// <param name="tempRoot">Where the temporary folders of scans are; null for the one in the user's TEMP.</param>
    public static Job Start(JobQueue queue, AwsAccess access, ScanParts parts, string name, string caseDir, string? awsExe = null, TimeSpan? throttleWait = null,
        string? prowlerExe = null, string? tempRoot = null)
    {
        try
        {
            caseDir = Path.GetFullPath(caseDir);
            var profile = Path.Combine(caseDir, CloudPaths.UniqueProfileName(caseDir, name));
            Directory.CreateDirectory(profile);
            var run = new Run(queue, access, parts, caseDir, profile)
            {
                AwsExe = awsExe, ProwlerExe = prowlerExe, TempRoot = tempRoot ?? ScanTemp.DefaultRoot, ThrottleWait = throttleWait ?? TimeSpan.FromSeconds(5),
            };
            return run.Enqueue(AccessToolId, "access", (job, ct) => CheckAccessAsync(run, job, ct), run.EndResources);
        }
        catch { access.Dispose(); throw; }
    }

    /// <summary>What the jobs of one scan share: the access, the profile being filled in, and its raw files.</summary>
    private sealed class Run
    {
        private readonly JobQueue _queue;
        private readonly string _profile;
        private readonly object _lock = new();
        private readonly EntryPathSanitizer _paths;
        private readonly Dictionary<string, string> _sourceNames = new(StringComparer.OrdinalIgnoreCase);
        private int _jobs;
        private bool _nextQueued, _unsaved;
        private readonly CancellationTokenSource _otherAccount = new();

        public Run(JobQueue queue, AwsAccess access, ScanParts parts, string caseDir, string profile)
        {
            (_queue, Access, Parts, CaseDir, _profile) = (queue, access, parts, caseDir, profile);
            Dir = Path.Combine(profile, CloudPaths.Category);
            Raw = Path.Combine(Dir, CloudPaths.RawFolder);
            _paths = new EntryPathSanitizer(Raw);
            Info = new CloudProfileInfo
            {
                Provider = AwsConfigParser.Provider, SourceKind = "scan", SourcePath = "", Accounts = Array.Empty<string>(), StartedUtc = DateTimeOffset.UtcNow, FinishedUtc = DateTimeOffset.UtcNow,
                ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
                Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(),
                ResourcesPart = new(CloudPartState.Waiting),
                ActivityPart = new(parts.Activity ? CloudPartState.Waiting : CloudPartState.NotIncluded), ChecksPart = new(parts.Checks ? CloudPartState.Waiting : CloudPartState.NotIncluded),
            };
        }

        public AwsAccess Access { get; }
        public ScanParts Parts { get; }
        public string CaseDir { get; }
        public string Dir { get; }
        public string Raw { get; }
        public string? AwsExe { get; set; }
        public string? ProwlerExe { get; init; }
        public required string TempRoot { get; init; }
        public TimeSpan ThrottleWait { get; init; }
        /// <summary>The resources that were found, to link events to them.</summary>
        public CloudSnapshot Snapshot { get; set; } = CloudSnapshot.Empty;
        /// <summary>Known once the access check has asked who the access belongs to.</summary>
        public string Account { get; private set; } = "";
        /// <summary>The enabled regions; empty when AWS did not say.</summary>
        public IReadOnlyList<string> Regions { get; set; } = Array.Empty<string>();
        /// <summary>Why AWS does not accept the access, or it could not be checked: no job of this scan may be queued then.</summary>
        public string? AccessOver { get; set; }
        /// <summary>Set when the access turned out to belong to another account by now: nothing more may be read into this profile.</summary>
        public string? OtherAccount { get; private set; }
        /// <summary>Cancelled with <see cref="OtherAccount"/>, to end what runs beside it.</summary>
        public CancellationToken OtherAccountFound => _otherAccount.Token;
        public CloudProfileInfo Info { get; private set; }

        public AwsCli Cli(JobPostProcessContext job) => new(AwsExe!, Access, job.Log, job.Debug);

        /// <summary>Queues a job of this scan. Call it inside the work of an earlier one, so that the access is still there.</summary>
        /// <param name="ended">Runs when the job has ended, also when it never started.</param>
        public Job Enqueue(string toolId, string what, Func<JobPostProcessContext, CancellationToken, Task> work, Action<Job> ended)
        {
            Interlocked.Increment(ref _jobs);
            try
            {
                return _queue.Enqueue(new JobSpec(toolId, "", Array.Empty<string>(), Dir, $"Cloud scan, {what}: {Path.GetFileName(_profile)}", CloudPaths.Category,
                    Timeout: Timeout.InfiniteTimeSpan, NoRetry: true,
                    ManifestDetails: new Dictionary<string, string> { ["cloud.provider"] = AwsConfigParser.Provider, ["cloud.accounts"] = string.Join(", ", Info.Accounts),
                        [PartsDetail] = "resources" + (Parts.Activity ? ", activity" : "") + (Parts.Checks ? ", " + ChecksWord : "") },
                    InProcess: async (job, ct) =>
                    {
                        try { await Task.Run(() => work(job, ct), ct).ConfigureAwait(false); }
                        // the original is dropped: the queue logs and shows the message
                        catch (Exception ex) when (ex is not OperationCanceledException) { throw new InvalidOperationException(Access.Scrub(ex.Message)); }
                        finally { SaveUnsaved(job.Log); }
                    },
                    Finally: job => { try { ended(job); SaveUnsaved(line => job.Log("# " + line)); } finally { Release(); } }), CaseDir);
            }
            catch { Release(); throw; }
        }

        /// <summary>For the next <see cref="Update"/>: there is no profile.json yet.</summary>
        public void SetIdentity(string account, string arn)
        {
            Account = account;
            Info = Info with { Accounts = new[] { account }, ScanIdentity = arn };
        }

        private void Release() { if (Interlocked.Decrement(ref _jobs) == 0) Access.Dispose(); }

        /// <summary>
        /// Changes profile.json. The jobs of a scan run side by side: each changes only its own part. When another program holds the file too
        /// long, the change stays here and goes in with the next one, or when the job ends: it is no reason for a part to fail.
        /// </summary>
        public void Update(Func<CloudProfileInfo, CloudProfileInfo> change)
        {
            lock (_lock)
            {
                Info = change(Info) with { FinishedUtc = DateTimeOffset.UtcNow };
                _unsaved = true;
                try { Save(); }
                catch (Exception ex) when (HeldFile.IsHeld(ex, Dir)) { }
            }
        }

        private void Save()
        {
            CloudProfileWriter.Info(Dir, Info);
            _unsaved = false;
        }

        private void SaveUnsaved(Action<string> log)
        {
            lock (_lock)
            {
                if (!_unsaved) return;
                try { Save(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("profile.json could not be written. " + ex.Message); }
            }
        }

        /// <summary>
        /// Runs one command and keeps its answer in <c>raw</c>. <paramref name="name"/> is the file's path below the account; it can be stored
        /// under a shorter one, and <see cref="CloudProfileInfo.Files"/> has both.
        /// </summary>
        public async Task<(AwsAnswer Answer, string File)> ReadAsync(AwsCli cli, AwsCall call, string? region, IReadOnlyList<string> extra, string name, CancellationToken ct)
        {
            string? file = null;
            try { file = Place(name); }
            catch (Exception ex) when (IsOneFile(ex)) { return (NotStored(ex), ""); }
            if (file == null) return (new AwsAnswer(AwsOutcome.Failed, null, "The path of its file would be too long for Windows."), "");
            return (await StoreAsync(cli, call, region, extra, file, true, ct).ConfigureAwait(false), file);
        }

        /// <summary>Runs one command. An answer that can't be stored is one that could not be read; only a full disk ends the part.</summary>
        /// <param name="keep">The answer is a file of <c>raw</c>.</param>
        public async Task<AwsAnswer> StoreAsync(AwsCli cli, AwsCall call, string? region, IReadOnlyList<string> extra, string file, bool keep, CancellationToken ct)
        {
            try
            {
                var answer = await cli.CallAsync(call, region, extra, file, ct).ConfigureAwait(false);
                if (answer.Outcome == AwsOutcome.Ok && keep) await AddFileAsync(file).ConfigureAwait(false);
                return answer;
            }
            catch (Exception ex) when (IsOneFile(ex)) { return NotStored(ex); }
        }

        private static bool IsOneFile(Exception ex) => ex is IOException or UnauthorizedAccessException && !HeldFile.IsDiskFull(ex);
        private AwsAnswer NotStored(Exception ex) => new(AwsOutcome.Failed, null, Access.Scrub("The answer could not be stored. " + ex.Message));

        /// <summary>Why the access is over; null while it works, or when AWS does not say.</summary>
        /// <exception cref="InvalidOperationException">It belongs to another account by now (<see cref="OtherAccount"/>).</exception>
        public async Task<string?> OverAsync(AwsCli cli, CancellationToken ct)
        {
            var temp = Path.Combine(Dir, "identity-" + Guid.NewGuid().ToString("N")[..8] + ".json");
            try
            {
                var answer = await StoreAsync(cli, AwsCollection.Identity, null, Array.Empty<string>(), temp, false, ct).ConfigureAwait(false);
                if (answer.Outcome == AwsOutcome.Expired) return Ended(answer);
                if (answer.Outcome != AwsOutcome.Ok) return null;
                string? account;
                try { account = AwsJson.Text((await CloudFiles.ReadObjectAsync(temp, ct).ConfigureAwait(false)).Root, "Account"); }
                catch (InvalidDataException) { return null; }
                if (!AwsArn.IsAccount(account) || account == Account) return null;
            }
            finally { HeldFile.Use(Dir, () => File.Delete(temp)); }
            AccessOver = OtherAccount = "The access now belongs to another AWS account than when the scan started. Run a new scan for that account.";
            _otherAccount.Cancel();
            throw new InvalidOperationException(OtherAccount);
        }

        public string Ended(AwsAnswer answer) => "The access ended during the scan. " + AwsCli.Explain(answer, Access);

        /// <summary>A raw file's name as profile.json and the tables have it.</summary>
        public string SourceName(string file)
        {
            lock (_lock) return _sourceNames[Path.GetRelativePath(Raw, file)];
        }

        /// <summary>The full path for a file that a tool names itself.</summary>
        public string Place(string folder, string file)
        {
            var name = Path.Combine(folder, file);
            return PlaceRaw(name) is { } full && full == Path.Combine(Raw, name) ? full : throw new IOException("The path of the case folder is too long.");
        }

        /// <summary>The full path for a new raw file of the account; null when there is none that Windows can open.</summary>
        public string? Place(string name) => PlaceRaw(Path.Combine(Account, name));

        private string? PlaceRaw(string name)
        {
            lock (_lock)
            {
                if (_paths.Sanitize(name, isDirectory: false).RelativePath is not { } stored) return null;
                _sourceNames[stored] = name;
                var file = Path.Combine(Raw, stored);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                return file;
            }
        }

        private readonly List<CloudRawFile> _files = new();
        /// <summary>Every raw file so far.</summary>
        public IReadOnlyList<CloudRawFile> Files { get { lock (_lock) return _files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(); } }

        public async Task AddFileAsync(string file)
        {
            string hash;
            await using (var s = HeldFile.Use(Path.GetDirectoryName(file)!, () => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true)))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(s).ConfigureAwait(false)).ToLowerInvariant();
            var stored = Path.GetRelativePath(Raw, file);
            lock (_lock) _files.Add(new CloudRawFile(_sourceNames[stored], hash, _sourceNames[stored] == stored ? null : stored));
        }

        /// <summary>Deletes raw files again, by their name in the source: they can be another account's.</summary>
        public void Discard(Func<string, bool> which)
        {
            foreach (var f in Files.Where(f => which(f.Path)))
            {
                var file = Path.Combine(Raw, f.StoredAs ?? f.Path);
                HeldFile.Use(Path.GetDirectoryName(file)!, () => File.Delete(file));
                lock (_lock) _files.Remove(f);
            }
        }

        /// <summary>Reads what is in <c>raw</c> now, the way an import does and with its limits.</summary>
        public Task<CloudImportPreview> InspectAsync(CancellationToken ct) => CloudImport.InspectAsync(Raw, null, ct, sourceName: stored =>
        {
            lock (_lock) return _sourceNames.GetValueOrDefault(stored, stored);
        });

        /// <summary>Writes tables next to the profile and moves them in when all are complete.</summary>
        public async Task WriteTablesAsync(Func<string, Task> write)
        {
            var staging = Path.Combine(CaseDir, OutputPlan.StagingFolderName, "cloud-" + Guid.NewGuid().ToString("N")[..8]);
            CloudImport.OpenStaging(CaseDir, staging);
            try
            {
                await write(staging).ConfigureAwait(false);
                foreach (var csv in Directory.GetFiles(staging, "*.csv")) File.Move(csv, Path.Combine(Dir, Path.GetFileName(csv)));
            }
            finally { CloudImport.CloseStaging(staging); }
        }

        /// <summary>
        /// After the access or the resources job: one that was stopped, or never started, has not said so in profile.json. A scan that was
        /// stopped before AWS answered anything leaves no profile.
        /// </summary>
        public void EndResources(Job job)
        {
            if (job.State == JobState.Succeeded) return;
            if (!Directory.Exists(Raw))
            {
                foreach (var dir in new[] { Dir, _profile })
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                return;
            }
            if (Info.ResourcesPart is { State: CloudPartState.Waiting or CloudPartState.Running })
                Update(i => i with { ResourcesPart = new(job.State == JobState.Cancelled ? CloudPartState.Stopped : CloudPartState.Failed, job.StatusReason), Files = Files });
            if (job.State == JobState.Cancelled) StopNext(JobOutcomeClassifier.CancelledReason);
            else if (job.Spec.ToolId == ResourcesToolId) QueueNext();
        }

        /// <summary>
        /// What would follow the resources is marked Stopped and never queued: the user's Stop is for the whole scan, and without access
        /// nothing more can be read.
        /// </summary>
        public void StopNext(string reason)
        {
            lock (_lock)
            {
                if (_nextQueued) return;
                _nextQueued = true;
            }
            var stopped = new CloudPart(CloudPartState.Stopped, reason);
            Update(i => i with { ActivityPart = Parts.Activity ? stopped : i.ActivityPart, ChecksPart = Parts.Checks ? stopped : i.ChecksPart });
        }

        /// <summary>After the activity job: one that was removed before it started has not said so in profile.json.</summary>
        private void EndActivity(Job job)
        {
            if (job.State == JobState.Succeeded || Info.ActivityPart is not { State: CloudPartState.Waiting or CloudPartState.Running }) return;
            Update(i => i with { ActivityPart = new(job.State == JobState.Cancelled ? CloudPartState.Stopped : CloudPartState.Failed, job.StatusReason), Files = Files });
        }

        /// <summary>After the checks job, as <see cref="EndActivity"/>.</summary>
        private void EndChecks(Job job)
        {
            if (job.State == JobState.Succeeded || Info.ChecksPart is not { State: CloudPartState.Waiting or CloudPartState.Running }) return;
            Update(i => i with { ChecksPart = new(job.State == JobState.Cancelled ? CloudPartState.Stopped : CloudPartState.Failed, job.StatusReason), Files = Files });
        }

        /// <summary>Queues what follows the resources, once and whatever their result, unless the access is over.</summary>
        public void QueueNext()
        {
            if (AccessOver is { } reason) { StopNext(reason); return; }
            lock (_lock)
            {
                if (_nextQueued) return;
                _nextQueued = true;
            }
            if (Parts.Activity) Enqueue(ActivityToolId, "activity", (job, ct) => ReadActivityAsync(this, job, ct), EndActivity);
            if (Parts.Checks) Enqueue(ChecksToolId, ChecksWord, (job, ct) => RunChecksAsync(this, job, ct), EndChecks);
        }
    }
}
