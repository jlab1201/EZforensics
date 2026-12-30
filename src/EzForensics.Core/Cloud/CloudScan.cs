using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

/// <summary>A scan job as it was when a profile.json was about to be read.</summary>
public sealed record CloudScanJob(string ToolId, string CloudDir, long Sequence, JobState State, string? Reason);

/// <summary>A scan: jobs that read a cloud account. Each has the profile's Cloud folder as its output folder.</summary>
public static partial class CloudScan
{
    public const string AccessToolId = "cloud-scan-access", ResourcesToolId = "cloud-scan-resources",
        ActivityToolId = "cloud-scan-activity", ChecksToolId = "cloud-scan-checks";

    public static bool IsScan(string toolId) => toolId is AccessToolId or ResourcesToolId or ActivityToolId or ChecksToolId;

    private const string PartsDetail = "cloud.scan", ChecksWord = "security checks";

    /// <summary>A scan that will run Prowler, or runs it now. It is known from the scan's first job on.</summary>
    public static bool UsesProwler(IEnumerable<Job> jobs) => jobs.Any(j => IsAlive(j)
        && (j.Spec.ToolId == ChecksToolId || j.Spec.ToolId is AccessToolId or ResourcesToolId && j.Details.GetValueOrDefault(PartsDetail, "").Contains(ChecksWord)));

    /// <summary>Any scan: all its jobs run the AWS CLI.</summary>
    public static bool UsesAwsCli(IEnumerable<Job> jobs) => jobs.Any(j => IsScan(j.Spec.ToolId) && IsAlive(j));

    // not IsFinished: a job can queue the next one after it has finished
    private static bool IsAlive(Job j) => !j.Recorded.IsCompleted;

    /// <summary>Take it before reading profile.json: a job that ends in between has already written what it did.</summary>
    public static IReadOnlyList<CloudScanJob> Snapshot(IEnumerable<Job> jobs) => jobs.Where(j => IsScan(j.Spec.ToolId))
        .Select(j => new CloudScanJob(j.Spec.ToolId, j.Spec.OutputDir, j.QueueSequence, j.State, j.StatusReason)).ToList();

    /// <summary>
    /// The profile with its parts as they are now: profile.json can say Waiting or Running after the job is gone. For show only, never
    /// written back.
    /// </summary>
    public static CloudProfileInfo Live(CloudProfileInfo info, IReadOnlyList<CloudScanJob> jobs)
    {
        var dir = Path.Combine(info.Dir, CloudPaths.Category);
        var mine = jobs.Where(j => string.Equals(j.CloudDir, dir, StringComparison.OrdinalIgnoreCase)).ToList();
        CloudPart? Now(CloudPart? part, string toolId)
        {
            if (part is not { State: CloudPartState.Waiting or CloudPartState.Running }) return part;
            var own = mine.Where(j => j.ToolId == toolId).MaxBy(j => j.Sequence);
            // before its job is queued, a part waits as long as any other job of the scan is alive
            if (own == null)
                return mine.Any(j => IsAlive(j.State)) ? part : new CloudPart(CloudPartState.Stopped, mine.Count == 0 ? "the app was closed" : mine.MaxBy(j => j.Sequence)!.Reason);
            // a running job may not have written that it runs yet
            if (own.State == JobState.Running) return new CloudPart(CloudPartState.Running);
            if (own.State == JobState.Queued) return part;
            return new CloudPart(own.State is JobState.Failed or JobState.TimedOut ? CloudPartState.Failed : CloudPartState.Stopped, own.Reason);
        }
        static bool IsAlive(JobState s) => s is JobState.Queued or JobState.Running;
        return info with
        {
            ResourcesPart = Now(info.ResourcesPart, ResourcesToolId),
            ActivityPart = Now(info.ActivityPart, ActivityToolId),
            ChecksPart = Now(info.ChecksPart, ChecksToolId),
        };
    }
}
