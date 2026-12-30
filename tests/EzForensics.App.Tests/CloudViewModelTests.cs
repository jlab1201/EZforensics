using System.IO;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.App.Tests;

[Collection("WpfApp")]
public sealed class CloudViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezf-cloud-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppServices? _previous = AppServices.Current;
    private readonly AppServices _s;
    private readonly string _case;

    public CloudViewModelTests()
    {
        Directory.CreateDirectory(_dir);
        _case = Path.Combine(_dir, "case");
        Directory.CreateDirectory(_case);
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);   // the job list then changes on the job's own thread
        var settings = new Core.Settings.AppSettings { CaseRoot = Path.Combine(_dir, "cases"), MaxParallel = 1 };
        _s = new AppServices(new Core.Settings.JsonSettingsStore(Path.Combine(_dir, "settings.json")), settings);
        SynchronizationContext.SetSynchronizationContext(context);
        AppServices.Current = _s;
    }

    public void Dispose()
    {
        AppServices.Current = _previous!;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string TestData(params string[] parts)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !Directory.Exists(Path.Combine(d.FullName, "tests", "TestData", "cloud"))) d = d.Parent;
        return Path.Combine(new[] { d!.FullName, "tests", "TestData", "cloud", "aws" }.Concat(parts).ToArray());
    }

    private string Source(string name, params (string File, string Json)[] files)
    {
        var src = Path.Combine(_dir, name);
        Directory.CreateDirectory(src);
        foreach (var (file, json) in files) File.WriteAllText(Path.Combine(src, file), json);
        return src;
    }

    private const string Vpcs = """{"Users":[{"UserName":"ann","UserId":"AIDAEXAMPLE","Arn":"arn:aws:iam::123456789012:user/ann"}]}""";
    private const string VpcsNoOwner = """{"Vpcs":[{"VpcId":"vpc-1","CidrBlock":"10.0.0.0/16"}]}""";

    private CloudImportViewModel Import(string? caseDir) => new(caseDir, () => null, (_, _) => Task.FromResult<string?>(null));

    private async Task<Job> Finish(Job job)
    {
        await _s.Queue.WhenAllAsync();
        return job;
    }

    [Fact]
    public async Task Steps_show_what_was_found_and_import_needs_it()
    {
        var vm = Import(_case);
        vm.Step.Should().Be(1);
        vm.StepText.Should().Be("Step 1 of 2");
        vm.NeedsCase.Should().BeFalse();
        vm.NextCommand.Execute(null);
        vm.Step.Should().Be(2);
        vm.ImportCommand.CanExecute(null).Should().BeFalse();

        await vm.InspectAsync(Source("src", ("vpcs.json", Vpcs), ("notes.json", "{\"a\":1}")));

        vm.AccountText.Should().Be("123456789012");
        vm.ResourcesText.Should().NotStartWith("None");
        vm.LogsText.Should().Be("none");
        vm.ChecksText.Should().Be("none");
        vm.Skipped.Should().ContainSingle(s => s.Path == "notes.json" && s.Reason.Length > 0);
        vm.ShowAccountBox.Should().BeFalse();
        vm.ImportCommand.CanExecute(null).Should().BeTrue();
        vm.BackCommand.Execute(null);
        vm.Step.Should().Be(1);
    }

    [Fact]
    public async Task Unknown_account_needs_exactly_twelve_digits()
    {
        var vm = Import(_case);
        await vm.InspectAsync(Source("src", ("vpcs.json", VpcsNoOwner)));
        vm.ShowAccountBox.Should().BeTrue();
        vm.ImportCommand.CanExecute(null).Should().BeFalse();

        foreach (var bad in new[] { "12345678901", "1234567890123", "12345678901a", "123456789012\n" })
        {
            vm.AccountId = bad;
            await vm.Inspection;
            vm.ImportCommand.CanExecute(null).Should().BeFalse(bad);
        }
        vm.AccountId = "210987654321";
        await vm.Inspection;

        vm.AccountText.Should().Be("210987654321");
        vm.ShowAccountBox.Should().BeTrue();
        vm.ImportCommand.CanExecute(null).Should().BeTrue();
        vm.AccountId = "2109";
        vm.ImportCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task With_no_case_open_the_import_creates_one_and_opens_it()
    {
        var opened = new List<string>();
        _s.CaseOpenRequested += opened.Add;
        var vm = Import(null);
        vm.NeedsCase.Should().BeTrue();
        vm.CaseName = "intrusion";
        vm.CaseFolder.Should().StartWith(_s.Settings.CaseRoot).And.EndWith("_intrusion");
        vm.CaseFolder = "";
        vm.NextCommand.CanExecute(null).Should().BeFalse();
        var folder = Path.Combine(_dir, "mine");
        vm.CaseFolder = folder;
        vm.NextCommand.Execute(null);
        await vm.InspectAsync(Source("src", ("vpcs.json", Vpcs)));
        Directory.Exists(folder).Should().BeFalse("nothing is created before Import");
        var closed = false;
        vm.CloseRequested += () => closed = true;

        vm.ImportCommand.Execute(null);
        await _s.Queue.WhenAllAsync();

        closed.Should().BeTrue();
        opened.Should().Equal(folder);
        _s.LastCaseDir.Should().Be(folder);
        File.Exists(Path.Combine(folder, "case.json")).Should().BeTrue();
        CloudProfileStore.List(folder).Should().ContainSingle(p => p.Name == "Imported files");
    }

    [Fact]
    public async Task Cancelled_inspection_shows_nothing_and_no_error()
    {
        var src = Source("src", Enumerable.Range(0, 1500).Select(i => ($"v{i}.json", Vpcs)).ToArray());
        var vm = Import(_case);
        var run = vm.InspectAsync(src);
        vm.IsInspecting.Should().BeTrue();
        vm.CancelInspectCommand.Execute(null);
        await run;

        vm.IsInspecting.Should().BeFalse();
        vm.Error.Should().BeNull();
        vm.Found.Should().BeFalse();
        vm.ImportCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Unreadable_source_shows_why()
    {
        var zip = Path.Combine(_dir, "broken.zip");
        File.WriteAllText(zip, "not a zip");
        var vm = Import(_case);
        await vm.InspectAsync(zip);
        vm.Error.Should().NotBeNullOrWhiteSpace();
        vm.ImportCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task List_shows_progress_then_the_profile_and_numbers_a_repeated_name()
    {
        var src = Source("src", ("vpcs.json", Vpcs));
        var list = new CloudViewModel(() => _case);
        await list.RefreshAsync();
        list.IsEmpty.Should().BeTrue();

        using var gate = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var spec = CloudImport.CreateJob(await CloudImport.InspectAsync(src, null, default), "Prod", _case);
        _s.Queue.Jobs.CollectionChanged += (_, e) =>
        {
            if (e.NewItems?[0] is Job j) j.Output += (_, _) => { if (!started.IsSet) { started.Set(); gate.Wait(TimeSpan.FromSeconds(30)); } };
        };
        _s.Queue.Enqueue(spec, _case);
        var waiting = _s.Queue.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(src, null, default), "Prod", _case), _case);
        started.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

        await list.RefreshAsync();
        list.IsEmpty.Should().BeFalse();
        var running = list.Rows.Single(r => r.Name == "Prod");
        running.IsRunning.Should().BeTrue();
        running.Account.Should().Be("AWS · 123456789012");
        list.Rows.Single(r => r.Name == "Prod 2").Status.Should().Be("Waiting");
        list.OpenCommand.Execute(running);
        list.Opened.Should().BeNull("a running import has nothing to open");

        gate.Set();
        await Finish(waiting);
        await list.RefreshAsync();

        list.Rows.Select(r => r.Name).Should().BeEquivalentTo("Prod", "Prod 2");
        var row = list.Rows.First(r => r.Name == "Prod");
        row.IsReady.Should().BeTrue();
        row.Source.Should().Be("Import");
        row.Account.Should().Be("AWS · 123456789012");
        row.Date.Should().MatchRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$");
        row.Resources.Should().NotBe("Not included");
        row.FailedChecks.Should().Be("Not included");
    }

    [Fact]
    public async Task Failed_and_stopped_imports_stay_in_the_list_with_the_reason()
    {
        var list = new CloudViewModel(() => _case);
        var gone = Source("gone", ("vpcs.json", Vpcs));
        var preview = await CloudImport.InspectAsync(gone, null, default);
        Directory.Delete(gone, true);
        await Finish(_s.Queue.Enqueue(CloudImport.CreateJob(preview, "Broken", _case), _case));

        var stop = await CloudImport.InspectAsync(Source("src", ("vpcs.json", Vpcs)), null, default);
        _s.Queue.Jobs.CollectionChanged += (_, e) => { if (e.NewItems?[0] is Job j) j.Output += (_, _) => j.Cancel(); };
        await Finish(_s.Queue.Enqueue(CloudImport.CreateJob(stop, "Halted", _case), _case));
        await list.RefreshAsync();

        var failed = list.Rows.Single(r => r.Name == "Broken");
        failed.Status.Should().StartWith("Failed: ").And.Contain("can't be found");
        list.Rows.Single(r => r.Name == "Halted").Status.Should().StartWith("Stopped");
        list.OpenCommand.Execute(failed);
        list.Opened.Should().BeNull();
        list.Banner!.Message.Should().Contain("can't be found");
    }

    [Fact]
    public async Task An_import_cut_off_by_a_closed_app_is_listed_as_stopped()
    {
        Directory.CreateDirectory(Path.Combine(_case, "Cut off", "Cloud", "raw"));
        var unpacked = Directory.CreateDirectory(Path.Combine(_case, ".ezstaging", "Cloud", "raw", "abc123")).FullName;
        File.WriteAllText(Path.Combine(unpacked, "secret.json"), "{}");
        var list = new CloudViewModel(() => _case);
        await list.RefreshAsync();
        var row = list.Rows.Single();
        (row.Name, row.State, row.Status).Should().Be(("Cut off", CloudRowState.Stopped, "Stopped: The import did not finish."));
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse("what was unpacked for it can hold passwords");
    }

    [Fact]
    public async Task A_profile_without_one_of_its_tables_names_the_file()
    {
        await Finish(_s.Queue.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(Source("src", ("vpcs.json", Vpcs)), null, default), "Prod", _case), _case));
        File.Delete(Path.Combine(_case, "Prod", "Cloud", "Relations.csv"));
        var open = new CloudProfileViewModel(CloudProfileStore.List(_case).Single());
        await open.Loading;
        open.Error.Should().Contain("Relations.csv is missing");
        open.Resources.Should().BeNull();
    }

    [Fact]
    public async Task Opening_a_profile_loads_it_and_logs_only_offers_the_activity_file()
    {
        var src = Source("logs", ("events.json", File.ReadAllText(TestData("synthetic", "logs", "events.json"))));
        await Finish(_s.Queue.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(src, null, default), "Trail", _case), _case));
        var caseDir = _case;
        var list = new CloudViewModel(() => caseDir);
        await list.RefreshAsync();
        list.Rows.Single().Resources.Should().Be("Not included");

        list.OpenCommand.Execute(list.Rows.Single());
        var open = list.Opened!;
        await open.Loading;

        open.Name.Should().Be("Trail");
        open.IsLoading.Should().BeFalse();
        open.Error.Should().BeNull();
        open.Profile.Should().NotBeNull();
        open.ActivityOnly.Should().BeTrue();
        open.ResourcesText.Should().Be("Not included");
        open.Checks!.EmptyText.Should().Be("No Prowler results in this profile.");
        (string Case, string Csv) asked = default;
        _s.OpenCsvRequested += (c, f) => asked = (c, f);
        open.OpenActivityCommand.Execute(null);
        asked.Should().Be((_case, Path.Combine(_case, "Trail", "Cloud", "Activity.csv")));

        list.BackCommand.Execute(null);
        list.Opened.Should().BeNull();

        list.OpenCommand.Execute(list.Rows.Single());
        await list.Opened!.Loading;
        Directory.Move(Path.Combine(_case, "Trail"), Path.Combine(_case, "Renamed"));
        await list.RefreshAsync();
        list.Opened.Should().BeNull("that folder is gone");
        list.Rows.Single().Name.Should().Be("Renamed");

        list.OpenCommand.Execute(list.Rows.Single());
        caseDir = Path.Combine(_dir, "other");
        await list.RefreshAsync();
        list.Opened.Should().BeNull("the list follows the open case");
        list.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task A_profile_that_cannot_be_read_says_so()
    {
        var info = new CloudProfileInfo
        {
            Dir = Path.Combine(_case, "Missing"), Provider = "AWS", SourceKind = "import", SourcePath = _dir, Accounts = Array.Empty<string>(),
            StartedUtc = default, FinishedUtc = default, ResourcesIncluded = true, ActivityIncluded = false, ChecksIncluded = false,
            Resources = 0, Relations = 0, Events = 0, Checks = 0, Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(),
        };
        var open = new CloudProfileViewModel(info);
        await open.Loading;
        open.Error.Should().NotBeNullOrWhiteSpace();
        open.Profile.Should().BeNull();
        open.IsLoading.Should().BeFalse();
    }
}
