using EzForensics.Core.Case;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

public static partial class CloudScan
{
    /// <summary>Who the access belongs to and which regions there are. When this fails, nothing else runs and the profile says why.</summary>
    private static async Task CheckAccessAsync(Run run, JobPostProcessContext job, CancellationToken ct)
    {
        CaseLayout.EnsureMarker(run.CaseDir);
        Directory.CreateDirectory(run.Dir);
        ScanTemp.DeleteLeftovers(run.TempRoot, job.Log);
        try
        {
            run.AwsExe ??= AwsCli.Find() ?? throw new InvalidOperationException("The AWS CLI is not installed. Install it on the Tools page.");
            var cli = run.Cli(job);
            await ReadIdentityAsync(run, cli, ct).ConfigureAwait(false);
            job.SetDetail("cloud.accounts", run.Account);
            var notRead = await ReadRegionsAsync(run, cli, FileName(AwsCollection.Regions), "No region was read, only global services. ", ct).ConfigureAwait(false);
            run.Update(i => i with { Files = run.Files, NotRead = notRead });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reason = run.Access.Scrub(ex.Message);
            run.AccessOver = reason;
            run.Update(i => i with { Failure = reason, ResourcesPart = new(CloudPartState.Failed, reason), Files = run.Files });
            run.StopNext(reason);
            throw;
        }
        job.Summary = run.Regions.Count > 0 ? $"Account {run.Account}, {run.Regions.Count:N0} regions" : $"Account {run.Account}, regions unknown";
        run.Enqueue(ResourcesToolId, "resources", (next, stop) => ReadResourcesAsync(run, next, stop), run.EndResources);
    }

    private static async Task ReadIdentityAsync(Run run, AwsCli cli, CancellationToken ct)
    {
        // the folder in raw is named after the account, which only the answer tells
        var temp = Path.Combine(run.Dir, "identity.json");
        try
        {
            var answer = await cli.CallAsync(AwsCollection.Identity, null, Array.Empty<string>(), temp, ct).ConfigureAwait(false);
            if (answer.Outcome != AwsOutcome.Ok) throw new InvalidOperationException(AwsCli.Explain(answer, run.Access));
            var (root, _) = await CloudFiles.ReadObjectAsync(temp, ct).ConfigureAwait(false);
            var (account, arn) = (AwsJson.Text(root, "Account"), AwsJson.Text(root, "Arn"));
            if (!AwsArn.IsAccount(account) || AwsArn.Parse(arn) == null) throw new InvalidOperationException("The AWS CLI did not say which account the access belongs to.");
            var partition = arn!.Split(':')[1];
            if (partition != "aws")
                throw new InvalidOperationException($"This access belongs to {partition switch { "aws-us-gov" => "AWS GovCloud", "aws-cn" => "AWS China", _ => "the AWS partition " + partition }}. A scan can only read standard AWS regions.");
            run.SetIdentity(account!, arn);
            var file = run.Place(Path.Combine(AwsCli.HomeRegion, FileName(AwsCollection.Identity) + ".json")) ?? throw new IOException("The path of the case folder is too long.");
            File.Move(temp, file);
            await run.AddFileAsync(file).ConfigureAwait(false);
        }
        finally { File.Delete(temp); }
    }

    /// <summary>Sets the enabled regions. Returns what could not be read: without this list no region is read, and none is guessed.</summary>
    /// <param name="noRegion">What no region means for the job that asks, ahead of the reason.</param>
    private static async Task<IReadOnlyList<CloudNotRead>> ReadRegionsAsync(Run run, AwsCli cli, string name, string noRegion, CancellationToken ct)
    {
        var call = AwsCollection.Regions;
        var (answer, file) = await run.ReadAsync(cli, call, null, Array.Empty<string>(), Path.Combine(AwsCli.HomeRegion, name + ".json"), ct).ConfigureAwait(false);
        if (answer.Outcome == AwsOutcome.Expired) throw new InvalidOperationException(AwsCli.Explain(answer, run.Access));
        CloudNotRead Not(string what, string reason) => new(what, CloudResource.GlobalRegion, reason, answer.Outcome == AwsOutcome.Denied);
        if (answer.Outcome != AwsOutcome.Ok) return new[] { Not(CommandName(call), noRegion + answer.Message) };

        var (root, _) = await CloudFiles.ReadObjectAsync(file, ct).ConfigureAwait(false);
        var names = AwsJson.Items(root, "Regions").Where(r => AwsJson.Text(r, "OptInStatus") != "not-opted-in").Select(r => AwsJson.Text(r, "RegionName")).OfType<string>().Distinct().ToList();
        // the name becomes a folder and part of an address
        run.Regions = names.Where(AwsConfigParser.IsRegion).Order(StringComparer.Ordinal).ToList();
        if (names.Count == 0) return new[] { Not(CommandName(call), noRegion + "AWS named no region.") };
        return names.Except(run.Regions).Select(n => Not("Region " + n, "Not a region name this version knows.")).ToList();
    }

    private static string CommandName(AwsCall call) => call.Service + " " + call.Command;

    /// <summary>As CloudMapper names its files; the parser knows some of them, such as s3-get-bucket-location.</summary>
    private static string FileName(AwsCall call) => (call.Service == "s3api" ? "s3" : call.Service) + "-" + call.Command;
}
