using System.Text;
using System.Text.Json;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.Core.Tests;

/// <summary>A scan against a fake AWS CLI that answers from files. Nothing here contacts AWS.</summary>
public sealed class CloudScanTests : IDisposable
{
    private const string Account = "123456789012", Home = "us-east-1", Ireland = "eu-west-1";
    // made up for these tests; the shape is what the app checks
    private const string KeyId = "ASIAMARKERMARKER0001", Secret = "MarkerSecret/abc+DEF0123456789abcdefghij", Token = "MarkerToken//0123456789abcdefghijklmnopqrstuvwxyz==";
    private const string Denied = "\nAn error occurred (AccessDenied) when calling the X operation: User: arn:aws:iam::123456789012:user/scan is not authorized to perform: x with an explicit deny in a service control policy";

    private readonly TempDir _tmp = new();
    private readonly string _case, _bin;
    private readonly JobQueue _queue = NewQueue();

    /// <summary>The app's queue adds jobs on the one UI thread; the test context would add two at once, which breaks the list.</summary>
    private static JobQueue NewQueue()
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { return new JobQueue(new FakeLocator(null), 2, TimeSpan.FromMinutes(2)); }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
    }

    public CloudScanTests()
    {
        _case = Path.Combine(_tmp.Path, "Case");
        _bin = Path.Combine(_tmp.Path, "aws");
        Directory.CreateDirectory(Path.Combine(_bin, "answers"));
        foreach (var f in Directory.GetFiles(FakeToolPaths.Dir)) File.Copy(f, Path.Combine(_bin, Path.GetFileName(f)));
        Answer(Home, "sts-get-caller-identity.json", Json(new { UserId = "AIDA", Account, Arn = $"arn:aws:iam::{Account}:user/scan" }));
        SetRegions(Home);
    }

    public void Dispose() => _tmp.Dispose();

    private static string Json(object o) => JsonSerializer.Serialize(o);
    private void SetRegions(params string[] names) => Answer(Home, "ec2-describe-regions.json", Json(new { Regions = names.Select(n => new { RegionName = n, OptInStatus = "opt-in-not-required" }) }));

    private void Answer(string region, string name, string text)
    {
        var file = Path.Combine(_bin, "answers", region, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private IReadOnlyList<string[]> Calls() => Directory.GetFiles(Path.Combine(_bin, "calls")).Where(f => Path.GetFileName(f) != "expired").Select(File.ReadAllLines).ToList();
    // Stop can end a call before it wrote its line
    private IReadOnlyList<string[]> Calls(string command) => Calls().Where(c => c.Length > 1 && c[1] == command).ToList();

    private static AwsAccess Keys() => AwsAccess.FromKeys(KeyId, Secret, Token);
    private Job Start(AwsAccess? access = null, ScanParts? parts = null) =>
        CloudScan.Start(_queue, access ?? Keys(), parts ?? new ScanParts(false, false), "Prod", _case, Fake, TimeSpan.FromMilliseconds(10), Fake, TempRoot);
    /// <summary>Both fake tools. A scan in a test must never find the Prowler of this computer: that one would contact AWS.</summary>
    private string Fake => Path.Combine(_bin, "EzForensics.FakeTool.exe");
    private string TempRoot => Path.Combine(_tmp.Path, "scan-temp");
    private static readonly ScanParts Everything = new(true, true), WithActivity = new(true, false);

    private readonly DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private DateTimeOffset DaysAgo(int days) => _now.AddDays(-days);

    private object Event(string id, int daysAgo, string region = Home, string? bucket = null) => new
    {
        EventId = id,
        EventTime = DaysAgo(daysAgo).ToString("yyyy-MM-ddTHH:mm:sszzz"),
        CloudTrailEvent = Json(new
        {
            eventVersion = "1.09", eventID = id, eventTime = DaysAgo(daysAgo).ToString("yyyy-MM-ddTHH:mm:ssZ"), eventName = "GetObject", eventSource = "s3.amazonaws.com",
            awsRegion = region, recipientAccountId = Account, userIdentity = new { type = "IAMUser", userName = "USER", accountId = Account },
            requestParameters = new { bucketName = bucket },
        }),
    };

    /// <summary>One answer of lookup-events: the first of a region, or the one a token asks for.</summary>
    private void Page(string region, string? token, string? next, params object[] events) =>
        Answer(region, PageFile(token) + ".json", next == null ? Json(new { Events = events }) : Json(new { Events = events, NextToken = next }));
    private static string PageFile(string? token) => token == null ? "cloudtrail-lookup-events" : @"cloudtrail-lookup-events\" + Uri.EscapeDataString(token);

    private Job Activity => _queue.Jobs.Single(j => j.Spec.ToolId == CloudScan.ActivityToolId);
    private IReadOnlyList<string> Rows() => File.ReadAllLines(Path.Combine(_case, "Prod", "Cloud", CloudPaths.Activity)).Skip(1).ToList();

    private async Task<CloudProfileInfo> ActivityScanAsync(AwsAccess? access = null)
    {
        Start(access, WithActivity);
        await _queue.WhenAllAsync();
        return CloudProfileStore.List(_case).Single();
    }

    private bool Called(string command, string argument) => Directory.Exists(Path.Combine(_bin, "calls")) && Directory.GetFiles(Path.Combine(_bin, "calls"))
        .Any(f => { try { return File.ReadAllLines(f) is var c && c.Length > 1 && c[1] == command && c.Contains(argument); } catch (IOException) { return false; } });

    [Fact]
    public async Task Pages_are_followed_until_the_end()
    {
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"logs"}]}""");
        Page(Home, null, "t1", Event("a", 1, bucket: "logs"));
        // a token is AWS's text: it must not become an option
        Page(Home, "t1", "-t2==", Event("b", 2));
        Page(Home, "-t2==", null, Event("c", 3));
        var access = Keys();
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var info = await ActivityScanAsync(access);

        (info.ActivityPart, info.ActivityIncluded, info.Events).Should().Be((new CloudPart(CloudPartState.Done), true, 3));
        Rows().Should().HaveCount(3);
        info.NotRead.Should().BeEmpty();
        var calls = Calls("lookup-events");
        calls.Should().HaveCount(3).And.OnlyContain(c => c.SkipWhile(a => a != "--max-items").Take(2).Last() == "1000");
        calls.SelectMany(c => c.Where(a => a.StartsWith("--starting-token"))).Should().BeEquivalentTo("--starting-token=t1", "--starting-token=-t2==");
        // every page asks for the same period
        string Value(string[] call, string option) => call[Array.IndexOf(call, option) + 1];
        var period = calls.Select(c => (Value(c, "--start-time"), Value(c, "--end-time"))).Distinct().Should().ContainSingle().Subject;
        (period.Item1.EndsWith('Z'), period.Item2.EndsWith('Z')).Should().Be((true, true));
        var (from, to) = (DateTimeOffset.Parse(period.Item1), DateTimeOffset.Parse(period.Item2));
        to.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTimeOffset.UtcNow);
        from.Should().BeCloseTo(to.AddDays(-90), TimeSpan.FromMinutes(1));
        (info.ActivityFrom, info.ActivityTo).Should().Be((from, to));
        info.Files.Count(f => f.Path.Contains("lookup-events")).Should().Be(3);
        var profile = await CloudProfileStore.LoadAsync(info.Dir, CancellationToken.None);
        profile.Activity.Should().ContainSingle().Which.Value.Newest.Should().ContainSingle(e => e.EventId == "a");
        (Activity.State, Activity.StatusReason).Should().Match<(JobState, string?)>(x => x.Item1 == JobState.Succeeded && x.Item2!.StartsWith("3 events"));
        File.ReadAllText(Activity.LogPath!).Should().Contain($"{Home}: read back to {DaysAgo(2):yyyy-MM-dd HH:mm} UTC");
        IsDropped(access).Should().BeTrue();
    }

    [Fact]
    public async Task An_event_on_two_pages_appears_once()
    {
        Page(Home, null, "t1", Event("a", 1), Event("b", 2));
        Page(Home, "t1", null, Event("b", 2), Event("c", 3));
        (await ActivityScanAsync()).Events.Should().Be(3);
        Rows().Should().HaveCount(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]   // the CLI printing nothing at all
    public async Task A_quiet_account_has_no_events_and_a_stated_period(bool answered)
    {
        if (answered) Page(Home, null, null);
        var info = await ActivityScanAsync();
        (info.ActivityPart!.State, info.ActivityIncluded, info.Events).Should().Be((CloudPartState.Done, true, 0));
        (info.ActivityTo - info.ActivityFrom).Should().BeCloseTo(TimeSpan.FromDays(90), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Stop_keeps_the_events_and_states_the_period()
    {
        SetRegions(Home, Ireland);
        Page(Home, null, "t1", Event("a", 1), Event("b", 5));
        Answer(Home, PageFile("t1") + ".hang", "");
        Page(Ireland, null, null, Event("c", 40, Ireland));
        var access = Keys();
        Start(access, WithActivity);
        await Until(() => Called("lookup-events", "--starting-token=t1") && Activity.StatusReason?.Contains("1 of 2") == true);
        Activity.StatusReason.Should().Contain("read back to").And.Contain("UTC");
        Activity.Cancel();
        await _queue.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var info = CloudProfileStore.List(_case).Single();
        (info.ActivityPart!.State, info.ActivityIncluded, info.Events).Should().Be((CloudPartState.Stopped, true, 3));
        Rows().Should().HaveCount(3);
        // every region has reached the date of the one that is furthest behind
        info.ActivityFrom.Should().Be(DaysAgo(5));
        info.ActivityTo.Should().BeAfter(DaysAgo(1));
        info.ActivityGaps.Should().Equal(new CloudActivityGap(Home, DaysAgo(5)));
        Activity.State.Should().Be(JobState.Cancelled);
        IsDropped(access).Should().BeTrue();
    }

    [Fact]
    public async Task A_denied_region_is_listed_not_empty()
    {
        SetRegions(Home, Ireland);
        Page(Home, null, null, Event("a", 1));
        Answer(Ireland, "cloudtrail-lookup-events.err", Denied);
        var info = await ActivityScanAsync();

        (info.ActivityPart!.State, info.ActivityIncluded, info.Events).Should().Be((CloudPartState.Done, true, 1));
        var not = info.NotRead.Should().ContainSingle().Subject;
        (not.What, not.Region, not.Denied).Should().Be(("cloudtrail lookup-events", Ireland, true));
        info.ActivityGaps.Should().Equal(new CloudActivityGap(Ireland, null));
        // nothing was read there, so it has no part in the period: it is named beside it
        (info.ActivityTo - info.ActivityFrom).Should().BeCloseTo(TimeSpan.FromDays(90), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task With_every_region_denied_the_activity_is_Failed_not_empty()
    {
        SetRegions(Home, Ireland);
        Answer(Home, "cloudtrail-lookup-events.err", Denied);
        Answer(Ireland, "cloudtrail-lookup-events.err", Denied);
        var info = await ActivityScanAsync();

        info.ActivityPart!.State.Should().Be(CloudPartState.Failed);
        info.ActivityPart.Reason.Should().Contain("explicit deny");
        (info.ActivityIncluded, info.ActivityFrom, info.ActivityTo).Should().Be((false, null, null));
        File.Exists(Path.Combine(_case, "Prod", "Cloud", CloudPaths.Activity)).Should().BeFalse();
        info.NotRead.Should().HaveCount(2);
        Activity.State.Should().Be(JobState.Failed);
    }

    [Fact]
    public async Task A_throttled_page_is_asked_again()
    {
        Page(Home, null, "t1", Event("a", 1));
        Page(Home, "t1", null, Event("b", 2));
        Answer(Home, PageFile("t1") + ".throttle", "2");
        var info = await ActivityScanAsync();

        (info.ActivityPart!.State, info.Events).Should().Be((CloudPartState.Done, 2));
        info.NotRead.Should().BeEmpty();
        Calls("lookup-events").Should().HaveCount(4);
    }

    [Fact]
    public async Task A_region_that_stays_throttled_is_not_read_from_that_date_on()
    {
        SetRegions(Home, Ireland);
        Page(Ireland, null, null, Event("c", 3, Ireland));
        Page(Home, null, "t1", Event("a", 1), Event("b", 5));
        Answer(Home, PageFile("t1") + ".throttle", "100");
        var info = await ActivityScanAsync();

        (info.ActivityPart!.State, info.Events).Should().Be((CloudPartState.Done, 3));
        info.NotRead.Should().ContainSingle().Which.Should().Be(new CloudNotRead($"cloudtrail lookup-events before {DaysAgo(5):yyyy-MM-dd HH:mm} UTC", Home, "Rate exceeded", false, CloudPartKind.Activity));
        Calls("lookup-events").Count(c => c.Contains("--starting-token=t1")).Should().Be(4);
        // the other region was read for 90 days, but the period is what every region has reached
        info.ActivityFrom.Should().Be(DaysAgo(5));
        info.ActivityGaps.Should().Equal(new CloudActivityGap(Home, DaysAgo(5)));
    }

    [Fact]
    public async Task An_answer_without_a_list_of_events_is_not_no_events()
    {
        Answer(Home, "cloudtrail-lookup-events.json", "{}");
        var info = await ActivityScanAsync();
        info.ActivityPart!.State.Should().Be(CloudPartState.Failed);
        info.NotRead.Should().ContainSingle(n => n.Reason.Contains("no list of events"));
    }

    [Fact]
    public async Task A_token_that_repeats_ends_the_region()
    {
        Page(Home, null, "t1", Event("a", 1));
        Page(Home, "t1", "t1", Event("b", 2));
        var info = await ActivityScanAsync();

        (info.Events, info.ActivityPart!.State).Should().Be((2, CloudPartState.Failed));
        info.NotRead.Should().ContainSingle(n => n.Reason.Contains("same page"));
        info.ActivityFrom.Should().Be(DaysAgo(2));
        Calls("lookup-events").Should().HaveCount(2);
    }

    [Fact]
    public async Task Pages_without_events_do_not_go_on_for_ever()
    {
        Page(Home, null, "0");
        for (int i = 0; i < 20; i++) Page(Home, $"{i}", $"{i + 1}");
        var info = await ActivityScanAsync();

        info.NotRead.Should().ContainSingle(n => n.Reason.Contains("without events"));
        Calls("lookup-events").Should().HaveCount(10);
    }

    [Fact]
    public async Task An_expired_token_keeps_the_events_and_says_why()
    {
        Page(Home, null, "t1", Event("a", 1));
        Answer(Home, PageFile("t1") + ".expire", "");
        var access = Keys();
        var info = await ActivityScanAsync(access);

        info.ActivityPart!.State.Should().Be(CloudPartState.Stopped);
        info.ActivityPart.Reason.Should().Contain("The access ended during the scan");
        (info.ActivityIncluded, info.Events, info.ActivityFrom).Should().Be((true, 1, DaysAgo(1)));
        info.NotRead.Should().BeEmpty();
        (Activity.State, Activity.StatusReason).Should().Be((JobState.Failed, info.ActivityPart.Reason));
        IsDropped(access).Should().BeTrue();
    }

    [Fact]
    public async Task A_scan_whose_resources_failed_still_gets_its_activity()
    {
        Page(Home, null, null, Event("a", 1));
        var hold = new TaskCompletionSource();
        _queue.MaxParallel = 1;
        _queue.Enqueue(new JobSpec("x", "", Array.Empty<string>(), _case, "x", "x", InProcess: (_, _) => hold.Task), _case);
        Start(parts: WithActivity);
        // the resources cannot be written where a folder has the table's name
        Directory.CreateDirectory(Path.Combine(_case, "Prod", "Cloud", CloudPaths.Resources));
        hold.SetResult();
        await _queue.WhenAllAsync();

        var info = CloudProfileStore.List(_case).Single();
        (info.ResourcesPart!.State, info.ActivityPart!.State, info.Events).Should().Be((CloudPartState.Failed, CloudPartState.Done, 1));
    }

    [Theory]
    [InlineData(1, CloudPartState.Done)]
    [InlineData(100, CloudPartState.Failed)]
    public async Task Unknown_regions_are_asked_for_again(int refusals, CloudPartState state)
    {
        Answer(Home, "ec2-describe-regions.throttle", refusals.ToString());
        Page(Home, null, null, Event("a", 1));
        var info = await ActivityScanAsync();

        info.ActivityPart!.State.Should().Be(state);
        if (state == CloudPartState.Failed) info.ActivityPart.Reason.Should().Contain("regions").And.Contain("Rate exceeded").And.NotContain("global services");
        else info.Events.Should().Be(1);
        Calls("describe-regions").Should().HaveCount(2);
    }

    [Fact]
    public async Task Activity_removed_while_waiting_is_Stopped_and_the_access_is_dropped()
    {
        var hold = new TaskCompletionSource();
        _queue.MaxParallel = 1;
        var access = Keys();
        Answer(Home, "iam-list-users.hang", "");
        Start(access, WithActivity);
        await Until(() => _queue.Jobs.Any(j => j.Spec.ToolId == CloudScan.ResourcesToolId) && Called("list-users", "iam"));
        // waits behind the resources, so the activity will wait behind this
        _queue.Enqueue(new JobSpec("x", "", Array.Empty<string>(), _case, "x", "x", InProcess: (_, _) => hold.Task), _case);
        // the hanging call ends with its job's time limit only: end it here
        foreach (var f in Directory.GetFiles(Path.Combine(_bin, "calls")))
            if (File.ReadAllLines(f) is [_, "list-users", ..]) System.Diagnostics.Process.GetProcessById(int.Parse(Path.GetFileName(f).Split('-')[0])).Kill();
        await Until(() => _queue.Jobs.Any(j => j.Spec.ToolId == CloudScan.ActivityToolId));
        Activity.Cancel();
        await Until(() => IsDropped(access));
        hold.SetResult();
        await _queue.WhenAllAsync();
        CloudProfileStore.List(_case).Single().ActivityPart!.State.Should().Be(CloudPartState.Stopped);
    }

    private async Task<CloudProfileInfo> ScanAsync(AwsAccess? access = null)
    {
        Start(access);
        await _queue.WhenAllAsync();

        return CloudProfileStore.List(_case).Single();
    }

    private Job Resources => _queue.Jobs.Single(j => j.Spec.ToolId == CloudScan.ResourcesToolId);
    private string Raw => Path.Combine(_case, "Prod", "Cloud", "raw");
    private static bool IsDropped(AwsAccess access) { try { access.Apply(new Dictionary<string, string?>()); return false; } catch (ObjectDisposedException) { return true; } }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; !condition(); i++)
        {
            if (i == 600) throw new TimeoutException();
            await Task.Delay(50);
        }
    }

    [Theory]
    [InlineData("An error occurred (InvalidClientTokenId) when calling the GetCallerIdentity operation: The security token included in the request is invalid.", "*does not know this access*token included in the request is invalid*")]
    [InlineData("An error occurred (SignatureDoesNotMatch) when calling the GetCallerIdentity operation: The request signature does not match.", "*clock*")]
    [InlineData("An error occurred (ExpiredToken) when calling the GetCallerIdentity operation: Expired.", "*has expired*new keys*")]
    [InlineData("Unable to locate credentials.", "*Unable to locate credentials.*")]
    public async Task A_refused_access_runs_nothing_else(string error, string reason)
    {
        Answer(Home, "sts-get-caller-identity.err", error);
        var access = Keys();
        var info = await ScanAsync(access);

        info.Failure.Should().Match(reason);
        info.ResourcesPart!.State.Should().Be(CloudPartState.Failed);
        info.ResourcesIncluded.Should().BeFalse();
        Calls().Should().ContainSingle();
        var job = _queue.Jobs.Should().ContainSingle().Subject;
        (job.State, job.StatusReason).Should().Be((JobState.Failed, info.Failure));
        IsDropped(access).Should().BeTrue();
    }

    [Theory]
    [InlineData("Error when retrieving token from sso: Token has expired and refresh failed")]
    [InlineData("Error loading SSO Token: Token for work does not exist")]
    [InlineData("The SSO session associated with this profile has expired or is otherwise invalid. To refresh this SSO session run aws sso login with the corresponding profile.")]
    [InlineData("An error occurred (UnauthorizedException) when calling the GetRoleCredentials operation: Session token not found or invalid")]
    public async Task An_expired_sign_in_shows_the_aws_sso_login_command(string error)
    {
        Answer(Home, "sts-get-caller-identity.err", error);
        (await ScanAsync(AwsAccess.FromProfile("my audit"))).Failure.Should().EndWith("aws sso login --profile \"my audit\"");
    }

    [Theory]
    [InlineData("aws-us-gov", "*AWS GovCloud*")]
    [InlineData("aws-cn", "*AWS China*")]
    public async Task GovCloud_access_is_refused_with_the_reason(string partition, string reason)
    {
        Answer(Home, "sts-get-caller-identity.json", Json(new { Account, Arn = $"arn:{partition}:iam::{Account}:user/scan" }));
        (await ScanAsync()).Failure.Should().Match(reason);
        Calls().Should().ContainSingle();
    }

    private const string Key = "11111111-2222-3333-4444-555555555555", KeyArn = $"arn:aws:kms:{Home}:{Account}:key/{Key}", TrailArn = $"arn:aws:cloudtrail:{Ireland}:{Account}:trail/main";
    private static string Function(string region) => $"arn:aws:lambda:{region}:{Account}:function:same";
    private static string SecretArn(string region) => $"arn:aws:secretsmanager:{region}:{Account}:secret:prod/db-AbCdEf";

    private void AnswerWithTwoRegions()
    {
        SetRegions(Home, Ireland);
        var data = new DirectoryInfo(FakeToolPaths.Dir).Parent!.Parent!.Parent!.Parent!.FullName + @"\TestData\cloud\aws\";
        void Copy(string from, string name) => Answer(Home, name, File.ReadAllText(data + from));
        Copy(@"synthetic\config\accesskeys.json", @"iam-list-access-keys\USER.json");
        Copy(@"synthetic\config\acls.json", "ec2-describe-network-acls.json");
        Copy(@"synthetic\config\cloudfront.json", "cloudfront-list-distributions.json");
        Copy(@"synthetic\config\igw.json", "ec2-describe-internet-gateways.json");
        Copy(@"synthetic\config\keys.json", "kms-list-keys.json");
        Copy(@"synthetic\config\nat.json", "ec2-describe-nat-gateways.json");
        Copy(@"synthetic\config\routes.json", "ec2-describe-route-tables.json");
        Copy(@"synthetic\config\tgw.json", "ec2-describe-transit-gateways.json");
        Copy(@"synthetic\config\zones.json", "route53-list-hosted-zones.json");
        Copy(@"cloudmapper-demo\us-east-1\ec2-describe-vpcs.json", "ec2-describe-vpcs.json");
        Answer(Home, "iam-list-users.json", Json(new { Users = new[] { new { UserName = "USER", Arn = $"arn:aws:iam::{Account}:user/USER" } } }));
        Answer(Home, $@"kms-describe-key\{Uri.EscapeDataString(KeyArn)}.json", Json(new { KeyMetadata = new { KeyId = Key, Arn = KeyArn, Description = "Backups" } }));
        // one bucket whose name ends like a file name
        Answer(Home, "s3api-list-buckets.json", Json(new { Buckets = new[] { new { Name = "logs" }, new { Name = "data.json" } } }));
        Answer(Home, @"s3api-get-bucket-location\logs.json", """{"LocationConstraint":"EU"}""");
        Answer(Home, @"s3api-get-bucket-location\data.json.json", """{"LocationConstraint":null}""");
        Answer(Ireland, @"s3api-get-public-access-block\logs.json", """{"PublicAccessBlockConfiguration":{"BlockPublicAcls":true}}""");
        foreach (var region in new[] { Home, Ireland })
        {
            Answer(region, "lambda-list-functions.json", Json(new { Functions = new[] { new { FunctionName = "same", FunctionArn = Function(region) } } }));
            Answer(region, $@"lambda-get-policy\{Uri.EscapeDataString(Function(region))}.json", Json(new { Policy = "{}", RevisionId = "policy of " + region }));
            Answer(region, "secretsmanager-list-secrets.json", Json(new { SecretList = new[] { new { Name = "prod/db", ARN = SecretArn(region) } } }));
            Answer(region, $@"secretsmanager-get-resource-policy\{Uri.EscapeDataString(SecretArn(region))}.json", Json(new { ARN = SecretArn(region), Name = "prod/db", ResourcePolicy = "of " + region }));
            Answer(region, "cloudtrail-describe-trails.json", Json(new { trailList = new[] { new { Name = "main", TrailARN = TrailArn, IsMultiRegionTrail = true, HomeRegion = Ireland, S3BucketName = "logs" } } }));
        }
        Answer(Ireland, $@"cloudtrail-get-trail-status\{Uri.EscapeDataString(TrailArn)}.json", """{"IsLogging":false}""");
    }

    [Fact]
    public async Task Two_regions_give_one_profile_that_matches_importing_the_same_files()
    {
        AnswerWithTwoRegions();
        var info = await ScanAsync();
        info.NotRead.Should().BeEmpty();
        info.Skipped.Should().BeEmpty();
        (info.Failure, info.ResourcesPart, info.ResourcesIncluded, info.ScanIdentity).Should().Be((null, new CloudPart(CloudPartState.Done), true, $"arn:aws:iam::{Account}:user/scan"));
        info.Accounts.Should().Equal(Account);

        // every raw file is listed with its hash, and nothing else is there
        info.Files.Select(f => (Path.Combine(Raw, f.StoredAs ?? f.Path), f.Sha256)).Should().BeEquivalentTo(
            Directory.GetFiles(Raw, "*", SearchOption.AllDirectories).Select(f => (f, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant())));

        // an import of raw gives the same tables
        var preview = await CloudImport.InspectAsync(Raw, null, CancellationToken.None);
        preview.Skipped.Should().BeEmpty();
        _queue.Enqueue(CloudImport.CreateJob(preview, "Imported", _case), _case);
        await _queue.WhenAllAsync();
        File.ReadAllText(Path.Combine(_case, "Imported", "Cloud", CloudPaths.Relations)).Should().Be(File.ReadAllText(Path.Combine(_case, "Prod", "Cloud", CloudPaths.Relations)));
        var profile = await CloudProfileStore.LoadAsync(info.Dir, CancellationToken.None);
        var imported = await CloudProfileStore.LoadAsync(Path.Combine(_case, "Imported"), CancellationToken.None);
        // except that an import doesn't know why an answer is missing
        static string Row(CloudResource r) => string.Join('\n', r with { Facts = Array.Empty<CloudFact>(), RawFiles = Array.Empty<string>() }, r.ParentId, r.Json, string.Join('|', r.RawFiles),
            string.Join('|', r.Facts.Where(f => f.Value != "None")));
        imported.Snapshot.Resources.Select(Row).Should().Equal(profile.Snapshot.Resources.Select(Row));
        imported.Snapshot.Resources.SelectMany(r => r.Facts).Should().NotContain(f => f.Value == "None");
        CloudResource One(string type, string name, string region) => profile.Snapshot.Resources.Single(r => (r.Type, r.Name, r.Region) == (type, name, region));
        profile.Snapshot.Resources.Count.Should().Be(info.Resources);
        var user = One("IAM user", "USER", "Global");
        var key = One("IAM access key", "AKIAEXAMPLEEXAMPLE01", "Global");
        profile.Snapshot.Relations.Should().Contain(r => r.FromId == user.Id && r.ToId == key.Id);
        user.Json.ToJsonString().Should().NotContain("AKIAEXAMPLEEXAMPLE01");
        One("S3 bucket", "logs", Ireland).Json.ToJsonString().Should().Contain("BlockPublicAcls");
        One("S3 bucket", "data.json", Home).RawFiles.Should().HaveCount(2);
        One("Lambda function", "same", Home).Json.ToJsonString().Should().Contain("policy of us-east-1").And.NotContain("policy of eu-west-1");
        One("Lambda function", "same", Ireland).Json.ToJsonString().Should().Contain("policy of eu-west-1");
        One("Secret", "prod/db", Ireland).Json.ToJsonString().Should().Contain("of eu-west-1").And.NotContain("of us-east-1");
        One("KMS key", Key, Home).Json.ToJsonString().Should().Contain("Backups");
        One("CloudTrail trail", "main", Ireland).Json.ToJsonString().Should().Contain("IsLogging");

        Calls("get-trail-status").Should().ContainSingle();
        Calls("get-bucket-policy").Single(c => c.Contains("--bucket=logs")).Should().ContainInConsecutiveOrder("--region", Ireland);
        Calls().Should().OnlyContain(c => c.Contains("--no-cli-pager") && c.SkipWhile(a => a != "--output").Take(2).Last() == "json" && c.Contains("--region"));
        CloudProfileStore.ReadUnredactedAsync(info, One("Lambda function", "same", Ireland), CancellationToken.None).Result.Should().NotBeNull();
    }

    [Fact]
    public async Task One_denied_call_is_listed_and_the_rest_is_read()
    {
        AnswerWithTwoRegions();
        Answer(Ireland, "ec2-describe-instances.err", Denied);
        Answer(Home, "redshift-describe-clusters.err", "\nAn error occurred (OptInRequired) when calling the DescribeClusters operation: Not signed up.");
        Answer(Home, "elb-describe-load-balancers.err", "\nCould not connect to the endpoint URL: \"https://x\"");
        foreach (var bucket in new[] { "logs", "data.json" }) Answer(bucket == "logs" ? Ireland : Home, $@"s3api-get-bucket-acl\{bucket}.err", Denied);
        var info = await ScanAsync();

        info.ResourcesPart.Should().Be(new CloudPart(CloudPartState.Done));
        info.NotRead!.Select(n => (n.What, n.Region, n.Denied)).Should().BeEquivalentTo(new[]
        {
            ("ec2 describe-instances", Ireland, true), ("redshift describe-clusters", Home, false), ("elb describe-load-balancers", Home, false),
            ("s3api get-bucket-acl: logs", Ireland, true), ("s3api get-bucket-acl: data.json", "Global", true),
        });
        info.NotRead!.Single(n => n.Region == Ireland && n.What.StartsWith("ec2")).Reason.Should().Contain("explicit deny");
        info.NotRead!.Select(n => n.Reason).Should().Contain("Not signed up.");
        info.Resources.Should().BeGreaterThan(10);
        Resources.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    public async Task An_answer_whose_name_is_too_long_for_Windows_still_reaches_its_resource()
    {
        var arn = $"arn:aws:secretsmanager:{Home}:{Account}:secret:{new string('n', 300)}-AbCdEf";
        Answer(Home, "secretsmanager-list-secrets.json", Json(new { SecretList = new[] { new { Name = new string('n', 300), ARN = arn } } }));
        // the fake cannot have a file of that name either
        Answer(Home, "secretsmanager-get-resource-policy.json", Json(new { ARN = arn, Name = "n", ResourcePolicy = "long one" }));
        var info = await ScanAsync();

        info.Skipped.Should().BeEmpty();
        info.Files.Should().ContainSingle(f => f.StoredAs != null && f.Path.Contains("nnnn"));
        var secret = (await CloudProfileStore.LoadAsync(info.Dir, CancellationToken.None)).Snapshot.Resources.Single(r => r.Type == "Secret");
        secret.Json.ToJsonString().Should().Contain("long one");
        (await CloudProfileStore.ReadUnredactedAsync(info, secret, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Without_the_list_of_regions_only_global_services_are_read()
    {
        AnswerWithTwoRegions();
        Answer(Home, "ec2-describe-regions.err", "\nAn error occurred (UnauthorizedOperation) when calling the DescribeRegions operation: You are not authorized to perform this operation. Encoded authorization failure message: abcdef");
        var info = await ScanAsync();

        var not = info.NotRead.Should().ContainSingle().Subject;
        (not.What, not.Denied).Should().Be(("ec2 describe-regions", true));
        not.Reason.Should().Contain("No region was read").And.NotContain("abcdef");
        info.ResourcesPart!.State.Should().Be(CloudPartState.Done);
        Calls("list-buckets").Should().ContainSingle();
        Calls("describe-vpcs").Should().BeEmpty();
    }

    [Fact]
    public async Task An_expired_token_stops_the_scan_once_and_keeps_what_was_read()
    {
        AnswerWithTwoRegions();
        // the last of the lists: Ireland comes long before it
        Answer(Home, "cloudtrail-describe-trails.expire", "");
        var access = Keys();
        var info = await ScanAsync(access);

        info.ResourcesPart!.State.Should().Be(CloudPartState.Failed);
        info.ResourcesPart.Reason.Should().Contain("The access ended during the scan").And.Contain("expired");
        info.NotRead.Should().BeEmpty();
        (info.Failure, info.ResourcesIncluded).Should().Be((null, true));
        (await CloudProfileStore.LoadAsync(info.Dir, CancellationToken.None)).Snapshot.Resources.Should().Contain(r => r.Type == "Lambda function" && r.Region == Ireland);
        Calls("get-bucket-location").Should().BeEmpty();
        (Resources.State, Resources.StatusReason).Should().Be((JobState.Failed, info.ResourcesPart.Reason));
        IsDropped(access).Should().BeTrue();
    }

    [Fact]
    public async Task A_region_that_refuses_a_working_access_does_not_stop_the_scan()
    {
        AnswerWithTwoRegions();
        foreach (var call in AwsCollection.Resources.Where(c => c.Scope == AwsScope.Region))
            Answer(Ireland, $"{call.Service}-{call.Command}.err", "\nAn error occurred (AuthFailure) when calling the X operation: AWS was not able to validate the provided access credentials");
        var info = await ScanAsync();

        info.ResourcesPart!.State.Should().Be(CloudPartState.Done);
        info.NotRead.Should().ContainSingle(n => n.What == "This region" && n.Region == Ireland && !n.Denied);
        Calls("list-functions").Should().Contain(c => c.Contains(Home));
    }

    [Fact]
    public async Task Each_resource_says_what_was_not_allowed_and_what_it_has_none_of()
    {
        var buckets = Enumerable.Range(1, 7).Select(i => "b" + i).ToList();
        Answer(Home, "s3api-list-buckets.json", Json(new { Buckets = buckets.Select(b => new { Name = b }) }));
        foreach (var b in buckets)
        {
            Answer(Home, $@"s3api-get-bucket-location\{b}.json", """{"LocationConstraint":"EU"}""");
            Answer(Ireland, $@"s3api-get-bucket-acl\{b}.json", """{"Grants":[]}""");
            Answer(Ireland, $@"s3api-get-public-access-block\{b}.json", """{"PublicAccessBlockConfiguration":{}}""");
            Answer(Ireland, $@"s3api-get-bucket-policy\{b}.err", Denied);
        }
        Answer(Ireland, @"s3api-get-bucket-policy\b6.err", "\nAn error occurred (NoSuchBucketPolicy) when calling the GetBucketPolicy operation: The bucket policy does not exist");
        Answer(Ireland, @"s3api-get-bucket-acl\b7.err", "\nCould not connect to the endpoint URL: \"https://x\"");
        File.Delete(Path.Combine(_bin, "answers", Ireland, "s3api-get-bucket-acl", "b7.json"));
        var info = await ScanAsync();

        var found = (await CloudProfileStore.LoadAsync(info.Dir, CancellationToken.None)).Snapshot.Resources.Where(r => r.Type == "S3 bucket").ToDictionary(r => r.Name, r => r.Facts);
        found["b5"].Should().Equal(new CloudFact("Not allowed to read", "bucket policy"));
        found["b6"].Should().Equal(new CloudFact("Bucket policy", "None"));
        found["b7"].Should().Equal(new CloudFact("Not allowed to read", "bucket policy"), new CloudFact("Could not read", "access control list"));
        info.NotRead.Should().Contain(n => n.What == "s3api get-bucket-policy: b1, b2, b3 and 3 more");
        // an import of the same files does not know which of the two it is
        (await CloudImport.InspectAsync(Raw, null, CancellationToken.None)).Snapshot.Resources.Where(r => r.Type == "S3 bucket").Should().HaveCount(7).And.OnlyContain(r => r.Facts.Count == 0);
    }

    [Fact]
    public async Task A_bucket_without_a_policy_is_not_an_error()
    {
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"plain"}]}""");
        Answer(Home, @"s3api-get-bucket-policy\plain.err", "\nAn error occurred (NoSuchBucketPolicy) when calling the GetBucketPolicy operation: The bucket policy does not exist");
        Answer(Home, @"s3api-get-public-access-block\plain.err", "\nAn error occurred (NoSuchPublicAccessBlockConfiguration) when calling the GetPublicAccessBlock operation: None");
        var info = await ScanAsync();
        info.NotRead.Should().BeEmpty();
        info.ResourcesPart!.State.Should().Be(CloudPartState.Done);
        info.Files.Should().NotContain(f => f.Path.Contains("policy"));
    }

    [Fact]
    public async Task Stop_ends_the_running_calls()
    {
        AnswerWithTwoRegions();
        Answer(Ireland, "ec2-describe-volumes.hang", "");
        var access = Keys();
        Start(access, Everything);
        await Until(() => Directory.Exists(Path.Combine(_bin, "calls")) && Directory.GetFiles(Path.Combine(_bin, "calls")).Any(f => { try { return File.ReadAllLines(f) is [_, "describe-volumes", ..] c && c.Contains(Ireland); } catch (IOException) { return false; } }));
        Resources.Cancel();
        await _queue.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var started = Directory.GetFiles(Path.Combine(_bin, "calls")).Select(f => int.Parse(Path.GetFileName(f).Split('-')[0])).ToHashSet();
        System.Diagnostics.Process.GetProcessesByName("EzForensics.FakeTool").Where(p => started.Contains(p.Id)).Should().BeEmpty();
        var info = CloudProfileStore.List(_case).Single();
        (info.ResourcesPart!.State, info.ResourcesIncluded).Should().Be((CloudPartState.Stopped, true));
        info.Resources.Should().BeGreaterThan(1);
        Resources.State.Should().Be(JobState.Cancelled);
        Directory.GetFiles(Raw, "*.part", SearchOption.AllDirectories).Should().BeEmpty();
        IsDropped(access).Should().BeTrue();
        // Stop is for the whole scan
        (info.ActivityPart!.State, info.ChecksPart!.State).Should().Be((CloudPartState.Stopped, CloudPartState.Stopped));
        _queue.Jobs.Should().HaveCount(2);
        Calls("lookup-events").Should().BeEmpty();
    }

    [Fact]
    public async Task A_scan_stopped_before_it_starts_leaves_nothing_and_drops_the_access()
    {
        var hold = new TaskCompletionSource();
        _queue.MaxParallel = 1;
        _queue.Enqueue(new JobSpec("x", "", Array.Empty<string>(), _case, "x", "x", InProcess: (_, _) => hold.Task), _case);
        var access = Keys();
        Start(access).Cancel();
        await Until(() => IsDropped(access));
        Directory.Exists(Path.Combine(_case, "Prod")).Should().BeFalse();
        hold.SetResult();
        await _queue.WhenAllAsync();
    }

    [Fact]
    public async Task Resources_removed_while_waiting_are_Stopped_and_the_access_is_dropped()
    {
        var hold = new TaskCompletionSource();
        _queue.MaxParallel = 1;
        var access = Keys();
        // the access job frees its slot for this one, so the resources wait behind it
        Answer(Home, "ec2-describe-regions.hang", "");
        Start(access, Everything);
        _queue.Enqueue(new JobSpec("x", "", Array.Empty<string>(), _case, "x", "x", InProcess: (_, _) => hold.Task), _case);
        await Until(() => Directory.Exists(Path.Combine(_bin, "calls")) && Directory.GetFiles(Path.Combine(_bin, "calls")).Length == 2);
        _queue.Jobs[0].Cancel();
        await Until(() => IsDropped(access));
        hold.SetResult();
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();
        (info.ResourcesPart!.State, info.ActivityPart!.State, info.ChecksPart!.State).Should().Be((CloudPartState.Stopped, CloudPartState.Stopped, CloudPartState.Stopped));
        _queue.Jobs.Should().NotContain(j => j.Spec.ToolId == CloudScan.ActivityToolId);
    }

    private Job Checks => _queue.Jobs.Single(j => j.Spec.ToolId == CloudScan.ChecksToolId);
    private string ChecksTable => Path.Combine(_case, "Prod", "Cloud", CloudPaths.Checks);
    private void Prowler(params string[] script) => File.WriteAllLines(Path.Combine(_bin, "prowler-script"), script);
    private void Results(params object[] findings) => File.WriteAllText(Path.Combine(_bin, "prowler-results.json"), Json(findings));
    private Dictionary<string, string> ProwlerEnvironment() => File.ReadAllLines(Path.Combine(_bin, "prowler-env"))
        .Select(l => l.Split('=', 2)).Where(p => p.Length == 2 && p[0].Length > 0).ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);

    private static object Finding(string check, string status, string resource) => new
    {
        status_code = status, status = "New", severity = "High", metadata = new { event_code = check }, finding_info = new { title = check + " title" },
        cloud = new { account = new { uid = Account }, region = Home }, resources = new[] { new { uid = resource, name = resource, region = Home, type = "AwsS3Bucket" } },
    };

    private async Task<CloudProfileInfo> ChecksScanAsync(AwsAccess? access = null)
    {
        Start(access, new ScanParts(false, true));
        await _queue.WhenAllAsync();
        return CloudProfileStore.List(_case).Single();
    }

    private static bool Runs(int pid) => System.Diagnostics.Process.GetProcesses().Any(p => p.Id == pid);

    [Theory]
    [InlineData(3)]   // Prowler's way of saying that some checks failed
    [InlineData(0)]
    public async Task Failed_checks_do_not_fail_the_job(int exit)
    {
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"logs"}]}""");
        Results(Finding("s3_public", "FAIL", "arn:aws:s3:::logs"), Finding("s3_encrypted", "PASS", "arn:aws:s3:::logs"));
        Prowler("print Executing 2 checks, please wait...", "print ", "temp code.py", "results", "exit " + exit);
        var access = Keys();
        var info = await ChecksScanAsync(access);

        (info.ChecksPart, info.ChecksIncluded, info.Checks).Should().Be((new CloudPart(CloudPartState.Done), true, 1));
        (Checks.State, Checks.StatusReason).Should().Be((JobState.Succeeded, "1 failed checks"));
        var profile = await CloudProfileStore.LoadAsync(info.Dir, CancellationToken.None);
        var check = profile.Checks.Should().ContainSingle().Subject.Check;
        (check.CheckId, profile.Snapshot.Resources.Single(r => r.Id == check.ResourceId).Name).Should().Be(("s3_public", "logs"));
        check.RawFile.Should().Be(@"prowler\prowler.ocsf.json");
        var raw = Path.Combine(Raw, "prowler", "prowler.ocsf.json");
        info.Files.Should().ContainSingle(f => f.Path == check.RawFile).Which.Sha256.Should().Be(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(raw))).ToLowerInvariant());
        Directory.GetFileSystemEntries(Path.GetDirectoryName(raw)!).Should().Equal(raw);
        File.ReadAllText(Checks.LogPath!).Should().Contain("Executing 2 checks");
        File.ReadAllLines(Path.Combine(_bin, "prowler-args")).Should().Equal("aws", "--severity", "critical", "high", "medium", "low", "informational",
            "--output-formats", "json-ocsf", "--output-directory", Path.GetDirectoryName(raw)!, "--output-filename", "prowler", "--no-banner", "--no-color");
        IsDropped(access).Should().BeTrue();
    }

    [Fact]
    public async Task Prowler_gets_the_access_and_a_temp_folder_that_is_deleted_afterwards()
    {
        Environment.SetEnvironmentVariable("PROWLER_CLOUD_API_KEY", "not-for-a-scan");
        try
        {
            Results(Finding("a", "PASS", "x"));
            Prowler("temp code.py", "results");
            (await ChecksScanAsync()).ChecksPart!.State.Should().Be(CloudPartState.Done);
        }
        finally { Environment.SetEnvironmentVariable("PROWLER_CLOUD_API_KEY", null); }

        var env = ProwlerEnvironment();
        env.Keys.Should().NotContain(k => k.StartsWith("PROWLER_", StringComparison.OrdinalIgnoreCase));
        (env["PYTHONUTF8"], env["PYTHONNOUSERSITE"], env["AWS_ACCESS_KEY_ID"]).Should().Be(("1", "1", KeyId));
        env["TEMP"].Should().Be(env["TMP"]).And.StartWith(TempRoot);
        Directory.GetFileSystemEntries(TempRoot).Should().BeEmpty();
    }

    [Fact]
    public async Task A_crash_shows_Failed_with_the_reason_not_zero_checks()
    {
        Results(Finding("a", "FAIL", "x"));
        Prowler("temp code.py", "results", "error CRITICAL: the service went away", "print goodbye", "exit 1");
        var info = await ChecksScanAsync();

        info.ChecksPart!.State.Should().Be(CloudPartState.Failed);
        info.ChecksPart.Reason.Should().Contain("exit code 1").And.Contain("the service went away");
        (info.ChecksIncluded, File.Exists(ChecksTable)).Should().Be((false, false));
        (Checks.State, Checks.StatusReason).Should().Be((JobState.Failed, info.ChecksPart.Reason));
        Directory.GetFileSystemEntries(TempRoot).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]   // Prowler writes no file when it has no result at all, neither passed nor failed
    [InlineData("[]")]
    public async Task No_result_at_all_is_Failed_not_zero_checks(string? file)
    {
        if (file != null) File.WriteAllText(Path.Combine(_bin, "prowler-results.json"), file);
        Prowler("print  There are no findings in Account 123456789012", file == null ? "print" : "results");
        var info = await ChecksScanAsync();

        info.ChecksPart!.State.Should().Be(CloudPartState.Failed);
        info.ChecksPart.Reason.Should().Contain("nothing was checked");
        (info.ChecksIncluded, File.Exists(ChecksTable)).Should().Be((false, false));
        Directory.Exists(Path.Combine(Raw, "prowler")).Should().Be(file != null);
    }

    [Fact]
    public async Task A_damaged_results_file_keeps_what_came_before_and_is_Failed()
    {
        File.WriteAllText(Path.Combine(_bin, "prowler-results.json"), "[" + Json(Finding("a", "FAIL", "x")) + ",{\"status_");
        Prowler("results", "exit 3");
        var info = await ChecksScanAsync();
        (info.ChecksPart!.State, info.ChecksIncluded, info.Checks).Should().Be((CloudPartState.Failed, true, 1));
        info.Skipped.Should().ContainSingle();
    }

    [Fact]
    public async Task Checks_Prowler_could_not_finish_are_counted_and_said()
    {
        // the way Prowler writes its log
        const string Line = "12/29/2026 10:00:00 AM [File: ec2_service.py:158] \t[Module: ec2_service]\t ";
        Results(Finding("a", "PASS", "x"));
        Prowler("error " + Line + "ERROR: eu-west-1 -- ClientError[150]: AccessDenied", "print Something went wrong in a, please use --log-level ERROR",
            "error " + Line + "CRITICAL: ClientError[9]: AccessDenied", "error " + Line + "WARNING: ERROR: is only quoted here", "results");
        Environment.SetEnvironmentVariable("LOG_LEVEL", "CRITICAL");
        CloudProfileInfo info;
        try { info = await ChecksScanAsync(); }
        finally { Environment.SetEnvironmentVariable("LOG_LEVEL", null); }

        // without this it writes none of those errors
        ProwlerEnvironment()["LOG_LEVEL"].Should().Be("ERROR");
        info.ChecksPart!.State.Should().Be(CloudPartState.Done);
        var note = info.NotRead.Should().ContainSingle().Subject;
        (note.What, note.Region, note.Denied, note.Part).Should().Be(("Security checks", CloudResource.GlobalRegion, false, CloudPartKind.Checks));
        (info.IsIncomplete(CloudPartKind.Checks), info.IsIncomplete(CloudPartKind.Resources)).Should().Be((true, false));
        note.Reason.Should().StartWith("Prowler logged 2 errors").And.Contain("may be incomplete");
    }

    [Fact]
    public async Task Checks_without_errors_have_no_note()
    {
        Results(Finding("a", "PASS", "x"));
        Prowler("print Executing 1 check", "results");
        (await ChecksScanAsync()).NotRead.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task Checks_are_listed_without_a_link_when_the_resources_failed()
    {
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"logs"}]}""");
        Results(Finding("a", "FAIL", "arn:aws:s3:::logs"));
        Prowler("results", "exit 3");
        Start(parts: new ScanParts(false, true));
        // a table that can't be moved into place fails the resources
        Directory.CreateDirectory(Path.Combine(_case, "Prod", "Cloud", CloudPaths.Resources));
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();
        info.ResourcesPart!.State.Should().Be(CloudPartState.Failed);
        (info.ChecksPart!.State, info.Checks).Should().Be((CloudPartState.Done, 1));
        File.ReadAllText(ChecksTable).Should().Contain("arn:aws:s3:::logs");
    }

    [Fact]
    public async Task Stop_leaves_no_results_and_says_Stopped()
    {
        Prowler("temp code.py", "child", "print started", "hang");
        var access = Keys();
        Start(access, new ScanParts(false, true));
        var pid = 0;
        await Until(() => { try { return int.TryParse(File.ReadAllText(Path.Combine(_bin, "prowler-child")), out pid); } catch (IOException) { return false; } });
        Runs(pid).Should().BeTrue();
        Checks.Cancel();
        await _queue.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(30));

        await Until(() => !Runs(pid));
        var info = CloudProfileStore.List(_case).Single();
        (info.ChecksPart!.State, info.ChecksIncluded).Should().Be((CloudPartState.Stopped, false));
        (File.Exists(ChecksTable), Checks.State).Should().Be((false, JobState.Cancelled));
        Directory.Exists(Path.Combine(Raw, "prowler")).Should().BeFalse();
        Directory.GetFileSystemEntries(TempRoot).Should().BeEmpty();
        IsDropped(access).Should().BeTrue();
    }

    [Fact]
    public async Task Prowler_that_is_not_installed_is_Failed_and_says_where_to_install_it()
    {
        CloudScan.Start(_queue, Keys(), new ScanParts(false, true), "Prod", _case, Fake, prowlerExe: Path.Combine(_bin, "gone", "prowler.exe"), tempRoot: TempRoot);
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();
        (info.ChecksPart!.State, info.ResourcesPart!.State).Should().Be((CloudPartState.Failed, CloudPartState.Done));
        info.ChecksPart.Reason.Should().Contain("Install it on the Tools page");
    }

    [Fact]
    public async Task An_access_that_ends_while_the_checks_run_is_not_Done()
    {
        Results(Finding("a", "FAIL", "x"));
        Prowler("results", "expire", "exit 3");
        var info = await ChecksScanAsync();
        (info.ChecksPart!.State, info.ChecksIncluded, info.Checks).Should().Be((CloudPartState.Stopped, true, 1));
        info.ChecksPart.Reason.Should().Contain("access ended");
    }

    [Fact]
    public async Task Stop_after_Prowler_ended_keeps_its_results()
    {
        Results(Finding("a", "FAIL", "x"));
        Prowler("results", "silence", "exit 3");
        Start(parts: new ScanParts(false, true));
        await Until(() => Directory.Exists(Path.Combine(_bin, "calls")) && Directory.GetFiles(Path.Combine(_bin, "calls")).Count(f => { try { return File.ReadAllLines(f) is [_, "get-caller-identity", ..]; } catch (IOException) { return false; } }) == 4);   // access, end of resources, start and end of checks
        Checks.Cancel();
        await _queue.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var info = CloudProfileStore.List(_case).Single();
        (info.ChecksPart!.State, info.ChecksIncluded, info.Checks).Should().Be((CloudPartState.Stopped, true, 1));
    }

    [Fact]
    public async Task Temporary_files_of_a_crashed_scan_are_deleted_by_the_next_one_but_not_those_in_use()
    {
        var outside = Path.Combine(_tmp.Path, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "x");
        var (left, used) = (Path.Combine(TempRoot, "left"), Path.Combine(TempRoot, "used"));
        Directory.CreateDirectory(left);
        Directory.CreateDirectory(used);
        File.WriteAllText(Path.Combine(left, "code.py"), "x");
        using (var link = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(left, "link")}\" \"{outside}\"") { CreateNoWindow = true })!)
            await link.WaitForExitAsync();
        Directory.Exists(Path.Combine(left, "link")).Should().BeTrue();
        using var running = new FileStream(used + ".lock", FileMode.Create, FileAccess.Write, FileShare.None);

        await ScanAsync();

        (Directory.Exists(left), Directory.Exists(used), File.Exists(Path.Combine(outside, "keep.txt"))).Should().Be((false, true, true));
    }

    [Theory]
    [InlineData(true)]    // refused at the access check
    [InlineData(false)]   // expired while the resources are read
    public async Task Parts_that_never_start_because_of_the_access_are_Stopped_with_the_reason(bool atTheCheck)
    {
        if (atTheCheck) Answer(Home, "sts-get-caller-identity.err", "An error occurred (InvalidClientTokenId) when calling the X operation: invalid.");
        else Answer(Home, "ec2-describe-volumes.expire", "");
        Prowler("results");
        Start(parts: Everything);
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();
        var reason = info.ResourcesPart!.Reason;
        info.ResourcesPart.State.Should().Be(CloudPartState.Failed);
        reason.Should().NotBeNullOrEmpty();
        (info.ActivityPart, info.ChecksPart).Should().Be((new CloudPart(CloudPartState.Stopped, reason), new CloudPart(CloudPartState.Stopped, reason)));
        (info.Failure != null).Should().Be(atTheCheck);
        File.Exists(Path.Combine(_bin, "prowler-args")).Should().BeFalse();
    }

    [Fact]
    public async Task Parts_asked_for_are_Waiting_from_the_first_profile_json_on()
    {
        Answer(Home, "iam-list-users.hang", "");
        Start(parts: Everything);
        await Until(() => Called("list-users", "iam"));
        var info = CloudProfileStore.List(_case).Single();
        (info.ActivityPart!.State, info.ChecksPart!.State).Should().Be((CloudPartState.Waiting, CloudPartState.Waiting));
        // the app was closed now and started again: there are no jobs
        var restarted = CloudScan.Live(info, Array.Empty<CloudScanJob>());
        var closed = new CloudPart(CloudPartState.Stopped, "the app was closed");
        (restarted.ResourcesPart, restarted.ActivityPart, restarted.ChecksPart).Should().Be((closed, closed, closed));
        _queue.CancelAll();
        await _queue.WhenAllAsync();
    }

    [Theory]
    [InlineData(JobState.Failed, CloudPartState.Failed)]
    [InlineData(JobState.TimedOut, CloudPartState.Failed)]
    [InlineData(JobState.Cancelled, CloudPartState.Stopped)]
    public void A_part_whose_job_has_ended_is_not_shown_as_running(JobState job, CloudPartState shown)
    {
        var info = new CloudProfileInfo
        {
            Dir = Path.Combine(_case, "Prod"), Provider = "AWS", SourceKind = "scan", SourcePath = "", Accounts = Array.Empty<string>(), StartedUtc = _now, FinishedUtc = _now,
            ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
            Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(), ActivityPart = new(CloudPartState.Running), ChecksPart = new(CloudPartState.Waiting),
        };
        var live = CloudScan.Live(info, new[] { new CloudScanJob(CloudScan.ActivityToolId, Path.Combine(_case, "Prod", "Cloud"), 1, job, "why") });
        live.ActivityPart.Should().Be(new CloudPart(shown, "why"));
        live.ChecksPart.Should().Be(new CloudPart(CloudPartState.Stopped, "why"));
    }

    [Fact]
    public async Task When_nothing_could_be_read_the_resources_are_Failed_and_the_scan_goes_on()
    {
        foreach (var call in AwsCollection.Resources.Where(c => c.Scope != AwsScope.PerResource)) Answer(Home, $"{call.Service}-{call.Command}.err", Denied);
        File.Delete(Path.Combine(_bin, "answers", Home, "iam-get-account-summary.err"));
        Answer(Home, "iam-get-account-summary.json", """{"SummaryMap":{"Users":3}}""");
        Page(Home, null, null, Event("a", 1));
        var info = await ActivityScanAsync();

        info.ResourcesPart!.State.Should().Be(CloudPartState.Failed);
        info.ResourcesPart.Reason.Should().StartWith("Nothing could be read.").And.Contain("explicit deny");
        info.ResourcesIncluded.Should().BeFalse();
        (Resources.State, Resources.StatusReason).Should().Be((JobState.Failed, info.ResourcesPart.Reason));
        (info.ActivityPart!.State, info.Events).Should().Be((CloudPartState.Done, 1));
    }

    [Fact]
    public async Task A_region_that_refuses_a_working_access_does_not_stop_the_activity_log()
    {
        SetRegions(Home, Ireland);
        Page(Home, null, null, Event("a", 1));
        Answer(Ireland, "cloudtrail-lookup-events.err", "\nAn error occurred (UnrecognizedClientException) when calling the LookupEvents operation: The security token included in the request is invalid.");
        var info = await ActivityScanAsync();

        (info.ActivityPart!.State, info.Events).Should().Be((CloudPartState.Done, 1));
        info.NotRead.Should().ContainSingle(n => n.Region == Ireland && !n.Denied);
        info.ActivityGaps.Should().Equal(new CloudActivityGap(Ireland, null));
    }

    private const string OtherAccount = "*another AWS account*";
    private void Switch() => Answer(Home, "sts-get-caller-identity.json", Json(new { Account = "999999999999", Arn = "arn:aws:iam::999999999999:user/scan" }));
    /// <summary>Runs when a job of the scan is queued, before it starts.</summary>
    private void WhenQueued(string toolId, Action<Job> act) =>
        _queue.Jobs.CollectionChanged += (_, e) => { foreach (Job j in e.NewItems!) if (j.Spec.ToolId == toolId) act(j); };

    [Fact]
    public async Task Access_of_another_account_when_the_activity_starts_reads_nothing_more()
    {
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"logs"}]}""");
        Page(Home, null, null, Event("a", 1));
        WhenQueued(CloudScan.ActivityToolId, _ => Switch());
        var info = await ActivityScanAsync();

        info.ActivityPart!.State.Should().Be(CloudPartState.Failed);
        info.ActivityPart.Reason.Should().Match(OtherAccount);
        (info.ActivityIncluded, info.ResourcesPart!.State).Should().Be((false, CloudPartState.Done));
        Calls("lookup-events").Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]    // found when a region refuses the access
    [InlineData(false)]   // found at the end
    public async Task Access_of_another_account_during_the_activity_log_keeps_none_of_it(bool refused)
    {
        Page(Home, null, "t1", Event("a", 1));
        if (refused) Answer(Home, PageFile("t1") + ".err", "\nAn error occurred (UnrecognizedClientException) when calling the LookupEvents operation: invalid.");
        else Page(Home, "t1", null, Event("b", 2));
        WhenQueued(CloudScan.ActivityToolId, j => j.Output += (_, line) => { if (line.Contains("read back to")) Switch(); });
        var info = await ActivityScanAsync();

        info.ActivityPart!.State.Should().Be(CloudPartState.Failed);
        info.ActivityPart.Reason.Should().Match(OtherAccount);
        (info.ActivityIncluded, File.Exists(Path.Combine(_case, "Prod", "Cloud", CloudPaths.Activity))).Should().Be((false, false));
        info.Files.Should().NotContain(f => f.Path.Contains("lookup-events"));
        Directory.GetFiles(Raw, "0*.json", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Access_of_another_account_while_resources_are_read_stops_the_scan()
    {
        AnswerWithTwoRegions();
        Answer(Ireland, "ec2-describe-volumes.err", "\nAn error occurred (AuthFailure) when calling the X operation: AWS was not able to validate the provided access credentials");
        WhenQueued(CloudScan.ResourcesToolId, _ => Switch());
        Start(parts: Everything);
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();

        info.ResourcesPart!.State.Should().Be(CloudPartState.Failed);
        info.ResourcesPart.Reason.Should().Match(OtherAccount);
        info.ResourcesIncluded.Should().BeFalse();
        info.Files.Select(f => Path.GetFileName(f.Path)).Should().BeEquivalentTo("sts-get-caller-identity.json", "ec2-describe-regions.json");
        Directory.GetFiles(Raw, "*", SearchOption.AllDirectories).Should().HaveCount(2);
        (info.ActivityPart, info.ChecksPart).Should().Be((new CloudPart(CloudPartState.Stopped, info.ResourcesPart.Reason), new CloudPart(CloudPartState.Stopped, info.ResourcesPart.Reason)));
        _queue.Jobs.Should().HaveCount(2);
    }

    [Fact]
    public async Task Access_of_another_account_that_answers_every_resource_call_keeps_nothing()
    {
        AnswerWithTwoRegions();
        WhenQueued(CloudScan.ResourcesToolId, _ => Switch());
        Start();
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();

        info.ResourcesPart!.State.Should().Be(CloudPartState.Failed);
        info.ResourcesPart.Reason.Should().Match(OtherAccount);
        info.ResourcesIncluded.Should().BeFalse();
        Directory.GetFiles(Raw, "*", SearchOption.AllDirectories).Should().HaveCount(2);
    }

    [Fact]
    public async Task Access_of_another_account_when_the_checks_start_runs_no_Prowler()
    {
        Results(Finding("a", "FAIL", "x"));
        Prowler("results", "exit 3");
        WhenQueued(CloudScan.ChecksToolId, _ => Switch());
        var info = await ChecksScanAsync();

        info.ChecksPart!.State.Should().Be(CloudPartState.Failed);
        info.ChecksPart.Reason.Should().Match(OtherAccount);
        File.Exists(Path.Combine(_bin, "prowler-args")).Should().BeFalse();
    }

    [Fact]
    public async Task Access_of_another_account_when_the_checks_end_keeps_no_result_and_ends_the_activity()
    {
        Results(Finding("a", "FAIL", "x"));
        Prowler("results", "switch", "exit 3");
        Page(Home, null, "t1", Event("a", 1));
        Answer(Home, PageFile("t1") + ".hang", "");
        Start(parts: Everything);
        await _queue.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(60));
        var info = CloudProfileStore.List(_case).Single();

        foreach (var part in new[] { info.ChecksPart!, info.ActivityPart! })
        {
            part.State.Should().Be(CloudPartState.Failed);
            part.Reason.Should().Match(OtherAccount);
        }
        (info.ChecksIncluded, info.ActivityIncluded, File.Exists(ChecksTable)).Should().Be((false, false, false));
        Directory.GetFiles(Raw, "prowler*", SearchOption.AllDirectories).Should().BeEmpty();
        info.Files.Should().NotContain(f => f.Path.Contains("prowler") || f.Path.Contains("lookup-events"));
    }

    [Fact]
    public async Task A_scan_with_checks_uses_Prowler_from_its_start_to_the_end_of_its_checks()
    {
        Answer(Home, "sts-get-caller-identity.hang", "");
        var first = new[] { Start(parts: Everything) };
        (CloudScan.UsesProwler(first), CloudScan.UsesAwsCli(first)).Should().Be((true, true));
        _queue.CancelAll();
        await _queue.WhenAllAsync();
        (CloudScan.UsesProwler(_queue.Jobs), CloudScan.UsesAwsCli(_queue.Jobs)).Should().Be((false, false));

        File.Delete(Path.Combine(_bin, "answers", Home, "sts-get-caller-identity.hang"));
        Results(Finding("a", "PASS", "x"));
        Prowler("results");
        Answer(Home, "cloudtrail-lookup-events.hang", "");
        Start(parts: Everything);
        await Until(() => _queue.Jobs.Count > 1);
        var uses = new List<bool>();
        await Until(() => { uses.Add(CloudScan.UsesProwler(_queue.Jobs.ToList())); return _queue.Jobs.ToList().Any(j => j.Spec.ToolId == CloudScan.ChecksToolId && j.Recorded.IsCompleted); });
        uses.SkipLast(1).Should().OnlyContain(u => u);
        // the activity log still runs: it needs the AWS CLI only
        (CloudScan.UsesProwler(_queue.Jobs), CloudScan.UsesAwsCli(_queue.Jobs)).Should().Be((false, true));
        _queue.CancelAll();
        await _queue.WhenAllAsync();
    }

    [Fact]
    public async Task A_scan_without_checks_does_not_use_Prowler()
    {
        Answer(Home, "sts-get-caller-identity.hang", "");
        var job = Start(parts: WithActivity);
        (CloudScan.UsesProwler(new[] { job }), CloudScan.UsesAwsCli(new[] { job })).Should().Be((false, true));
        _queue.CancelAll();
        await _queue.WhenAllAsync();
    }

    [Fact]
    public async Task A_profile_json_held_too_long_fails_no_part_and_still_gets_everything()
    {
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"logs"}]}""");
        Page(Home, null, null, Event("a", 1));
        FileStream? held = null;
        WhenQueued(CloudScan.ResourcesToolId, j =>
        {
            held = new FileStream(Path.Combine(_case, "Prod", "Cloud", "profile.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
            // until after the last time the job itself writes it
            j.PropertyChanged += (_, _) => { if (j.IsFinished) held.Dispose(); };
        });
        Results(Finding("a", "FAIL", "x"));
        Prowler("results", "exit 3");
        Start(parts: Everything);
        await _queue.WhenAllAsync();

        held.Should().NotBeNull();
        var info = CloudProfileStore.List(_case).Single();
        var done = new CloudPart(CloudPartState.Done);
        (info.ResourcesPart, info.ActivityPart, info.ChecksPart).Should().Be((done, done, done));
        (info.ResourcesIncluded, info.Resources, info.Events, info.Checks).Should().Be((true, 2, 1, 1));
        _queue.Jobs.Should().OnlyContain(j => j.State == JobState.Succeeded);
    }

    [Fact]
    public async Task An_answer_that_cannot_be_stored_is_one_call_that_could_not_be_read()
    {
        SetRegions(Home, Ireland);
        Answer(Home, "s3api-list-buckets.json", """{"Buckets":[{"Name":"logs"}]}""");
        Answer(Home, "ec2-describe-volumes.json", """{"Volumes":[]}""");
        Page(Ireland, null, null, Event("a", 1, Ireland));
        Page(Home, null, null, Event("b", 1));
        // a folder where the answer's file goes
        WhenQueued(CloudScan.ResourcesToolId, _ => Directory.CreateDirectory(Path.Combine(Raw, Account, Home, "ec2-describe-volumes.json")));
        WhenQueued(CloudScan.ActivityToolId, _ => Directory.CreateDirectory(Path.Combine(Raw, Account, Home, "cloudtrail-lookup-events", "00001.json")));
        var info = await ActivityScanAsync();

        info.NotRead!.Select(n => (n.What, n.Region, n.Denied, n.Part)).Should().BeEquivalentTo(new[]
        {
            ("ec2 describe-volumes", Home, false, CloudPartKind.Resources), ("cloudtrail lookup-events", Home, false, CloudPartKind.Activity),
        });
        info.NotRead.Should().OnlyContain(n => n.Reason.StartsWith("The answer could not be stored."));
        (info.ResourcesPart!.State, info.ActivityPart!.State, info.Resources, info.Events).Should().Be((CloudPartState.Done, CloudPartState.Done, 2, 1));
    }

    [Fact]
    public void Only_a_full_disk_ends_the_part()
    {
        var full = new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
        HeldFile.IsDiskFull(full).Should().BeTrue();
        HeldFile.IsDiskFull(new OutputWriteException("The output could not be written.", full)).Should().BeTrue();
        HeldFile.IsDiskFull(new IOException("In use.", unchecked((int)0x80070020))).Should().BeFalse();
        HeldFile.IsDiskFull(new OutputWriteException("The output could not be written.", new IOException("Gone."))).Should().BeFalse();
    }

    [Fact]
    public async Task No_key_anywhere()
    {
        AnswerWithTwoRegions();
        _queue.LogLevel = ToolLogLevel.Debug;
        var print = "%AWS_ACCESS_KEY_ID% %AWS_SECRET_ACCESS_KEY% %AWS_SESSION_TOKEN%";
        Answer(Ireland, "ec2-describe-volumes.err", $"debug {print}\n\nAn error occurred (AccessDenied) when calling the X operation: You sent {print}");
        Page(Home, null, null, Event("a", 1));
        Answer(Ireland, "cloudtrail-lookup-events.err", $"debug {print}\n\nAn error occurred (AccessDenied) when calling the X operation: You sent {print}");
        Answer(Home, "ec2-describe-volumes.err", "Traceback: " + print);
        Answer(Home, "rds-describe-db-instances.err", $"An error occurred ({print}) when calling the X operation: {print}");
        var seen = new StringBuilder();
        _queue.Jobs.CollectionChanged += (_, e) => { foreach (Job j in e.NewItems!) j.Output += (_, line) => { lock (seen) seen.AppendLine(line); }; };
        Prowler("print " + print, "error CRITICAL: " + print, "results", "exit 1");
        Results(Finding("a", "FAIL", "x"));
        Start(parts: Everything);
        await _queue.WhenAllAsync();
        var info = CloudProfileStore.List(_case).Single();
        info.ChecksPart!.Reason.Should().Contain("[hidden]");
        info.NotRead.Should().HaveCount(4).And.OnlyContain(n => n.Reason.Contains("[hidden]"));
        info.Events.Should().Be(1);

        // the same for the reason of a refused access
        Answer(Home, "sts-get-caller-identity.err", $"An error occurred (InvalidClientTokenId) when calling the X operation: {print}");
        Start();
        await _queue.WhenAllAsync();
        CloudProfileStore.List(_case).Should().Contain(p => p.Failure != null && p.Failure.Contains("[hidden]"));

        foreach (var j in _queue.Jobs) seen.AppendLine(j.StatusReason).AppendLine(j.CommandLine).AppendLine(string.Join('\n', j.Details)).AppendLine(j.Spec.ToString());
        var places = Directory.GetFiles(_case, "*", SearchOption.AllDirectories).Concat(Directory.GetFiles(Path.Combine(_bin, "calls"))).ToDictionary(f => f, File.ReadAllText);
        places.Keys.Should().Contain(f => f.EndsWith(".log")).And.Contain(f => f.Contains("EzForensics_manifest_")).And.Contain(f => f.EndsWith("profile.json"));
        places["live output, reasons and details"] = seen.ToString();
        seen.ToString().Should().Contain("# Debug: ").And.Contain("[hidden]");
        foreach (var marker in new[] { KeyId, Secret, Token })
            foreach (var form in new[] { marker, Convert.ToBase64String(Encoding.UTF8.GetBytes(marker)), Uri.EscapeDataString(marker), JsonSerializer.Serialize(marker).Trim('"') })
                places.Where(p => p.Value.Contains(form, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).Should().BeEmpty();
    }

    [Fact]
    public async Task Exceptions_and_answers_hold_no_key_and_only_the_tables_commands_run()
    {
        using var access = Keys();
        var file = Path.Combine(_tmp.Path, "x.json");
        var cli = new AwsCli(Path.Combine(_tmp.Path, "missing.exe"), access, _ => { });
        var failed = await cli.Invoking(c => c.CallAsync(AwsCollection.Identity, null, Array.Empty<string>(), file, CancellationToken.None)).Should().ThrowAsync<Exception>();
        failed.Which.ToString().Should().NotContain(KeyId).And.NotContain(Secret).And.NotContain(Token);

        cli = new AwsCli(Path.Combine(_bin, "EzForensics.FakeTool.exe"), access, _ => { });
        await cli.Invoking(c => c.CallAsync(new AwsCall("iam", "delete-user", "iam:DeleteUser", AwsScope.Global, Array.Empty<string>()), null, Array.Empty<string>(), file, CancellationToken.None)).Should().ThrowAsync<ArgumentException>();
        Directory.Exists(Path.Combine(_bin, "calls")).Should().BeFalse();
    }
}
