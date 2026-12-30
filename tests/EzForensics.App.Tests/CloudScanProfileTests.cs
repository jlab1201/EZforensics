using System.IO;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.App.Tests;

/// <summary>A profile a scan fills in parts. The tables come from an import of the test data; profile.json is then what a scan would write.</summary>
[Collection("WpfApp")]
public sealed class CloudScanProfileTests : IDisposable
{
    private const string Me = "arn:aws:iam::123456789012:user/USER";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezf-cloudscan-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppServices? _previous = AppServices.Current;
    private readonly AppServices _s;
    private readonly string _case;

    public CloudScanProfileTests()
    {
        _case = Path.Combine(_dir, "case");
        Directory.CreateDirectory(_case);
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        _s = new AppServices(new Core.Settings.JsonSettingsStore(Path.Combine(_dir, "settings.json")), new Core.Settings.AppSettings { CaseRoot = _dir, MaxParallel = 4 });
        SynchronizationContext.SetSynchronizationContext(context);
        AppServices.Current = _s;
    }

    public void Dispose()
    {
        AppServices.Current = _previous!;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A scan profile with every part done, made from imported files.</summary>
    private async Task<CloudProfileInfo> Scanned()
    {
        var src = Path.Combine(_dir, "src");
        foreach (var from in new[] { new[] { "cloudmapper-demo" }, new[] { "synthetic", "logs" }, new[] { "synthetic", "prowler" } })
        {
            var folder = CloudViewModelTests.TestData(from);
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(src, from[^1], Path.GetRelativePath(folder, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to);
            }
        }
        var job = _s.Queue.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(src, null, default), "Prod", _case), _case);
        await _s.Queue.WhenAllAsync();
        job.State.Should().Be(JobState.Succeeded, job.StatusReason);
        _s.Queue.Jobs.Clear();
        var done = new CloudPart(CloudPartState.Done);
        return CloudProfileStore.List(_case).Single() with { SourceKind = "scan", ResourcesPart = done, ActivityPart = done, ChecksPart = done, ScanIdentity = Me };
    }

    private static void Write(CloudProfileInfo info) => CloudProfileWriter.Info(Path.Combine(info.Dir, CloudPaths.Category), info);

    /// <summary>A scan job that runs until the gate is set.</summary>
    private TaskCompletionSource Live(string toolId, CloudProfileInfo info)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _s.Queue.Enqueue(new JobSpec(toolId, "", Array.Empty<string>(), Path.Combine(info.Dir, CloudPaths.Category), "Cloud scan", CloudPaths.Category,
            InProcess: (_, ct) => gate.Task.WaitAsync(ct)), _case);
        return gate;
    }

    private async Task<(CloudViewModel List, CloudProfileRow Row)> List()
    {
        var list = new CloudViewModel(() => _case);
        await list.RefreshAsync();
        return (list, list.Rows.Single());
    }

    private async Task<CloudProfileViewModel> Open()
    {
        var (list, row) = await List();
        list.OpenCommand.Execute(row);
        await list.Opened!.Loading;
        list.Opened.Error.Should().BeNull();
        return list.Opened;
    }

    private static void SelectWithActivity(CloudProfileViewModel open, string name) =>
        open.Selection.Resource = open.Resources!.Rows.Single(r => r.Resource.Name == name || r.Resource.NativeId == name).Resource;

    [Fact]
    public async Task Resources_that_are_still_being_read_cannot_be_opened()
    {
        var info = await Scanned();
        Write(info with
        {
            ResourcesPart = new(CloudPartState.Running), ActivityPart = new(CloudPartState.Waiting), ChecksPart = new(CloudPartState.Waiting),
            ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false,
        });
        var gate = Live(CloudScan.ResourcesToolId, info);

        var (list, row) = await List();

        (row.Source, row.Resources, row.FailedChecks, row.IsBusy).Should().Be(("Scan", "Still running", "Waiting", true));
        list.OpenCommand.Execute(row);
        list.Opened.Should().BeNull();
        gate.SetResult();
        await _s.Queue.WhenAllAsync();
    }

    [Fact]
    public async Task A_scan_without_a_profile_json_yet_is_a_running_row_of_source_Scan()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "New", "Cloud")).Parent!.FullName;
        var gate = Live(CloudScan.AccessToolId, new CloudProfileInfo
        {
            Dir = dir, Provider = "AWS", SourceKind = "scan", SourcePath = "", Accounts = Array.Empty<string>(), StartedUtc = default, FinishedUtc = default,
            ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
            Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(),
        });

        var (_, row) = await List();

        (row.Name, row.Source).Should().Be(("New", "Scan"));
        row.State.Should().BeOneOf(CloudRowState.Running, CloudRowState.Waiting);
        gate.SetResult();
        await _s.Queue.WhenAllAsync();
    }

    [Fact]
    public async Task Checks_say_Still_running_until_they_are_done()
    {
        var info = await Scanned();
        Write(info with { ChecksPart = new(CloudPartState.Running), ChecksIncluded = false, Checks = 0 });
        var gate = Live(CloudScan.ChecksToolId, info);

        var (list, row) = await List();
        (row.State, row.FailedChecks, row.IsBusy).Should().Be((CloudRowState.Ready, "Still running", true));
        list.OpenCommand.Execute(row);
        var open = list.Opened!;
        await open.Loading;
        open.Checks!.EmptyText.Should().Be("Still running");
        open.Resources!.Rows.Should().OnlyContain(r => r.FailedChecks == "Still running");
        open.Selection.Resource = open.Resources.Rows[0].Resource;
        open.Details!.ChecksText.Should().Be("Still running");

        Write(info);
        gate.SetResult();
        await _s.Queue.WhenAllAsync();
        await list.RefreshAsync();
        await open.Updating;

        list.Opened.Should().BeSameAs(open);
        list.Rows.Single().IsBusy.Should().BeFalse();
        open.Checks.Rows.Should().HaveCount(info.Checks).And.NotBeEmpty();
        open.Checks.EmptyText.Should().BeEmpty();
        open.Resources.Rows.Should().Contain(r => r.Severity != null).And.NotContain(r => r.FailedChecks == "Still running");
    }

    [Fact]
    public async Task A_part_that_waits_for_the_access_check_shows_Waiting()
    {
        var info = await Scanned();
        Write(info with { ChecksPart = new(CloudPartState.Waiting), ChecksIncluded = false });
        var gate = Live(CloudScan.AccessToolId, info);

        (await List()).Row.FailedChecks.Should().Be("Waiting");

        gate.SetResult();
        await _s.Queue.WhenAllAsync();
    }

    [Fact]
    public async Task A_part_left_running_by_a_closed_app_shows_Stopped()
    {
        var info = await Scanned();
        Write(info with { ActivityPart = new(CloudPartState.Running), ActivityIncluded = false, ChecksPart = new(CloudPartState.Waiting), ChecksIncluded = false });
        var file = Path.Combine(info.Dir, "Cloud", "profile.json");
        var before = File.ReadAllBytes(file);

        var (_, row) = await List();
        var open = await Open();

        (row.FailedChecks, row.IsBusy).Should().Be(("Stopped", false));
        open.Checks!.EmptyText.Should().Be("Stopped: the app was closed");
        open.NotesHeader.Should().Be("Activity: Stopped · Security checks: Stopped");
        open.Notes.Should().Contain("Activity: Stopped: the app was closed");
        SelectWithActivity(open, "cloudmapper_demo");
        open.Details!.ActivityText.Should().Be("Stopped: the app was closed");
        File.ReadAllBytes(file).Should().Equal(before);
    }

    [Fact]
    public async Task A_stopped_part_with_data_shows_it_and_says_it_is_incomplete()
    {
        var info = await Scanned();
        Write(info with { ResourcesPart = new(CloudPartState.Stopped, "Cancelled"), ActivityPart = new(CloudPartState.Stopped, "Cancelled") });

        var (_, row) = await List();
        var open = await Open();

        row.Resources.Should().Be("Stopped");
        open.Resources!.Rows.Should().NotBeEmpty();
        open.NotesHeader.Should().Be("Resources incomplete · Activity incomplete");
        open.Notes.Should().Contain("Resources: Stopped: Cancelled. What was read is shown and is incomplete.");
        SelectWithActivity(open, "cloudmapper_demo");
        open.Details!.Activity.Should().NotBeEmpty();
        open.Details.ActivityPeriod.Should().Be("Incomplete. Stopped: Cancelled");
    }

    [Fact]
    public async Task A_failed_access_stays_in_the_list_with_its_reason_after_a_restart()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "Locked", "Cloud")).FullName;
        var part = new CloudPart(CloudPartState.Waiting);
        CloudProfileWriter.Info(dir, new CloudProfileInfo
        {
            Provider = "AWS", SourceKind = "scan", SourcePath = "", Accounts = Array.Empty<string>(), StartedUtc = DateTimeOffset.UtcNow, FinishedUtc = DateTimeOffset.UtcNow,
            ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
            Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(), ResourcesPart = part, Failure = "The security token is invalid.",
        });

        var (list, row) = await List();

        (row.Name, row.Source, row.State, row.Status, row.Resources, row.IsBusy)
            .Should().Be(("Locked", "Scan", CloudRowState.Failed, "Failed: The security token is invalid.", "", false));
        list.OpenCommand.Execute(row);
        list.Opened.Should().BeNull();
        list.Banner!.Message.Should().Contain("The security token is invalid.");
    }

    [Fact]
    public async Task What_could_not_be_read_is_listed()
    {
        var info = await Scanned();
        Write(info with
        {
            NotRead = new[]
            {
                new CloudNotRead("ec2 describe-instances", "us-east-1", "An explicit deny.", true),
                new CloudNotRead("s3api list-buckets", "Global", "Timed out.", false),
            },
        });

        var open = await Open();

        open.NotesHeader.Should().Be("Not allowed to read: 1 · Could not read: 1");
        open.Notes.Should().Equal("Not allowed to read: ec2 describe-instances (us-east-1). An explicit deny.", "Could not read: s3api list-buckets (Global). Timed out.");
    }

    [Fact]
    public async Task The_activity_section_states_the_period_covered()
    {
        var info = await Scanned();
        Write(info with { ActivityFrom = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), ActivityTo = new(2026, 12, 29, 12, 30, 0, TimeSpan.Zero) });

        var open = await Open();
        SelectWithActivity(open, "cloudmapper_demo");

        open.Details!.ActivityPeriod.Should().Be("Period covered: 2026-10-01 00:00 UTC to 2026-12-29 12:30 UTC");
        open.NotesHeader.Should().BeEmpty();
    }

    private static DateTimeOffset At(int hour) => new(2026, 12, 1, hour, 30, 0, TimeSpan.Zero);

    // the test event: GetBucketAcl by USER at 10:00
    [Theory]
    [InlineData(9, 10, Me, "EzForensics scan")]
    [InlineData(10, 11, Me, "")]   // before the scan
    [InlineData(8, 9, Me, "")]     // after it
    [InlineData(9, 10, "arn:aws:iam::123456789012:user/scan", "")]   // someone else, during the scan
    public async Task Own_scan_events_are_marked(int start, int end, string identity, string mark)
    {
        var info = await Scanned();
        Write(info with { StartedUtc = At(start), FinishedUtc = At(end), ScanIdentity = identity });

        var open = await Open();

        SelectWithActivity(open, "cloudmapper_demo");
        open.Details!.Activity.Single(e => e.Time == "2026-12-01 10:00:00 UTC").Scan.Should().Be(mark);
    }

    [Fact]
    public async Task A_change_is_never_marked_as_the_scans_own()
    {
        var info = await Scanned();
        // StopInstances by the scan's identity at 11:00
        Write(info with { StartedUtc = At(9), FinishedUtc = At(12) });

        var open = await Open();

        SelectWithActivity(open, "i-00000000000000001");
        open.Details!.Activity.Single(e => e.Time == "2026-12-01 11:00:00 UTC").Scan.Should().BeEmpty();
    }

    [Theory]
    [InlineData("us-east-1", null, "The activity log of us-east-1 was not read.")]
    [InlineData("us-east-1", 9, "No log events since 2026-12-01 09:30 UTC. The log of us-east-1 was not read before that.")]
    [InlineData("eu-west-1", null, "No log events for this resource.")]
    public async Task Without_events_a_resource_says_what_was_not_read_in_its_region(string region, int? from, string text)
    {
        var info = await Scanned();
        Write(info with { ActivityFrom = At(1), ActivityTo = At(20), ActivityGaps = new[] { new CloudActivityGap(region, from is { } hour ? At(hour) : null) } });

        var open = await Open();

        open.Selection.Resource = open.Resources!.Rows.First(r => r.Resource.Region == "us-east-1" && r.Resource.Type != "S3 bucket" && !open.Profile!.Activity.ContainsKey(r.Resource.Id)).Resource;
        open.Details!.ActivityText.Should().Be(text);
        open.Details.ActivityPeriod.Should().Be($"Period covered: 2026-12-01 01:30 UTC to 2026-12-01 20:30 UTC\nNot read: {region}{(from == null ? "" : " before 2026-12-01 09:30 UTC")}");
    }

    [Fact]
    public async Task What_is_not_in_one_region_can_have_events_in_any_that_was_not_read()
    {
        var info = await Scanned();
        Write(info with { ActivityGaps = new[] { new CloudActivityGap("us-west-2", At(9)), new CloudActivityGap("eu-west-1", null) } });

        var open = await Open();

        open.Selection.Resource = open.Resources!.Rows.First(r => r.Resource.Type == "IAM role" && !open.Profile!.Activity.ContainsKey(r.Resource.Id)).Resource;
        open.Details!.ActivityText.Should().Be("No log events in what was read. Not read: eu-west-1, us-west-2 before 2026-12-01 09:30 UTC.");
    }

    [Fact]
    public async Task A_number_that_is_not_all_says_so_in_the_list()
    {
        var info = await Scanned();
        Write(info with
        {
            Resources = 1234, Checks = 0,
            NotRead = new[] { new CloudNotRead("ec2 describe-instances", "us-east-1", "Denied.", true), new CloudNotRead("Security checks", "Global", "2 errors.", false, CloudPartKind.Checks) },
        });
        var (list, row) = await List();
        (row.Resources, row.FailedChecks).Should().Be(($"{1234:N0} · incomplete", "0 · incomplete"));

        list.OpenCommand.Execute(row);
        await list.Opened!.Loading;
        list.Opened.Selection.Resource = list.Opened.Resources!.Rows.First(r => r.Severity == null).Resource;
        list.Opened.Details!.ChecksText.Should().Be("No failed checks, but some checks could not finish.");

        // the activity log says nothing about the other two
        Write(info with { NotRead = new[] { new CloudNotRead("cloudtrail lookup-events", "us-east-1", "Denied.", true, CloudPartKind.Activity) } });
        row = (await List()).Row;
        (row.Resources, row.FailedChecks).Should().Be(($"{info.Resources:N0}", $"{info.Checks:N0}"));
    }

    [Fact]
    public async Task An_awaited_refresh_is_done_also_when_another_one_started_meanwhile()
    {
        var info = await Scanned();
        var list = new CloudViewModel(() => _case);
        var first = list.RefreshAsync();
        _ = list.RefreshAsync();
        await first;
        list.Rows.Should().ContainSingle();

        // changed when the running refresh has read it already
        Task<string>? newest = null;
        async Task<string> ShownAfter(Task refresh) { await refresh; return list.Rows.Single().Resources; }
        Write(info with { Resources = 76 });
        list.Rows.CollectionChanged += (_, _) =>
        {
            if (newest != null || list.Rows.Count == 0) return;
            Write(info with { Resources = 77 });
            newest = ShownAfter(list.RefreshAsync());
        };
        _ = list.RefreshAsync();
        for (var i = 0; i < 100 && newest == null; i++) await Task.Delay(50);
        (await newest!).Should().Be("77");
    }

    [Fact]
    public async Task Another_case_never_shows_the_rows_of_the_one_before()
    {
        await Scanned();
        var dir = _case;
        var list = new CloudViewModel(() => dir);
        await list.RefreshAsync();
        list.Rows.Should().ContainSingle();
        var counts = new List<int>();

        _ = list.RefreshAsync();   // still reads the first case
        dir = Path.Combine(_case, "..", "OtherCase");
        Directory.CreateDirectory(dir);
        var refresh = list.RefreshAsync();
        list.Rows.Should().BeEmpty();
        list.Rows.CollectionChanged += (_, _) => counts.Add(list.Rows.Count);
        await refresh;
        counts.Should().NotContain(n => n > 0);
    }

    [Fact]
    public async Task Progress_of_a_job_does_not_read_the_profiles_again_but_its_end_does()
    {
        // an Application of an earlier test belongs to a thread that has ended: what is sent to it never runs
        var current = typeof(System.Windows.Application).GetField("_appInstance", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var earlier = current.GetValue(null);
        current.SetValue(null, null);
        try { await ProgressAndEnd(); }
        finally { current.SetValue(null, earlier); }
    }

    private async Task ProgressAndEnd()
    {
        var info = await Scanned();
        Write(info with { ActivityPart = new(CloudPartState.Running), Resources = 1 });
        CloudViewModel? shown = null;
        var (say, end) = (new TaskCompletionSource(), new TaskCompletionSource());
        var job = _s.Queue.Enqueue(new JobSpec(CloudScan.ActivityToolId, "", Array.Empty<string>(), Path.Combine(info.Dir, CloudPaths.Category), "Cloud scan", CloudPaths.Category,
            InProcess: async (ctx, _) =>
            {
                await say.Task;
                ctx.Progress("us-east-1: read back to yesterday");
                await end.Task;
            },
            // as a scan does when it could not write before; the list has read by then that the job ended
            Finally: _ =>
            {
                SpinWait.SpinUntil(() => shown!.Rows is [{ Resources: "2" }], TimeSpan.FromSeconds(5));
                Write(info with { Resources = 3 });
            }), _case);
        while (job.State != JobState.Running) await Task.Delay(10);
        var (list, _) = await List();
        shown = list;
        Write(info with { ActivityPart = new(CloudPartState.Running), Resources = 2 });

        say.SetResult();
        while (job.StatusReason == null) await Task.Delay(10);
        await Task.Delay(300);
        list.Rows.Single().Resources.Should().Be("1");

        end.SetResult();
        for (var i = 0; i < 100 && list.Rows.ToList() is not [{ Resources: "3" }]; i++) await Task.Delay(50);
        list.Rows.Single().Resources.Should().Be("3");
    }

    [Fact]
    public async Task Selection_search_and_flags_survive_a_part_finishing()
    {
        var info = await Scanned();
        Write(info with { ActivityPart = new(CloudPartState.Running), ActivityIncluded = false, ChecksPart = new(CloudPartState.Waiting), ChecksIncluded = false, Checks = 0 });
        var gate = Live(CloudScan.ActivityToolId, info);
        var (list, row) = await List();
        list.OpenCommand.Execute(row);
        var open = list.Opened!;
        await open.Loading;
        var resources = open.Resources!;
        var scope = resources.Scope[0].Children.First();
        scope.IsSelected = true;
        await resources.Filtering;
        resources.SearchText = resources.Rows[0].Resource.Name;
        await resources.Filtering;
        var rows = resources.Rows.ToList();
        var selected = rows[0].Resource;
        open.Selection.Resource = selected;
        var flag = _s.Settings.Flags[0].Id;
        open.Details!.SetFlag(flag);
        var view = open.Graph!.Views[1];
        open.Graph.View = view;
        open.Details.Section = 2;
        open.Details.ActivityText.Should().Be("Still running");

        Write(info);
        gate.SetResult();
        await _s.Queue.WhenAllAsync();
        await list.RefreshAsync();
        await open.Updating;

        open.Resources.Should().BeSameAs(resources);
        resources.Rows.Should().Equal(rows);
        resources.SearchText.Should().Be(rows[0].Resource.Name);
        scope.IsSelected.Should().BeTrue();
        open.Selection.Resource.Should().BeSameAs(selected);
        open.Graph!.View.Should().BeSameAs(view);
        open.Details!.FlagId.Should().Be(flag);
        open.Details.Section.Should().Be(2);
        open.Details.ActivityText.Should().NotBe("Still running");
        open.Checks!.Rows.Should().NotBeEmpty();
        open.Profile!.Activity.Should().NotBeEmpty();
    }
}
