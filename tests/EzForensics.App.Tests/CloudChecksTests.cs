using System.IO;
using EzForensics.App.Services;
using EzForensics.App.ViewModels;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.App.ViewModels.Findings;
using EzForensics.Core.Analysis;
using EzForensics.Core.Cloud;
using EzForensics.Core.Results;
using EzForensics.Core.Spectre;
using FluentAssertions;

namespace EzForensics.App.Tests;

[Collection("WpfApp")]
public sealed class CloudChecksViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezf-cloudchecks-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppServices? _previous = AppServices.Current;
    private readonly AppServices _s;
    private readonly string _case;

    public CloudChecksViewModelTests()
    {
        _case = Path.Combine(_dir, "case");
        Directory.CreateDirectory(_case);
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        _s = new AppServices(new Core.Settings.JsonSettingsStore(Path.Combine(_dir, "settings.json")), new Core.Settings.AppSettings { CaseRoot = _dir, MaxParallel = 1 });
        SynchronizationContext.SetSynchronizationContext(context);
        AppServices.Current = _s;
    }

    public void Dispose()
    {
        AppServices.Current = _previous!;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static CloudCheck Check(string severity, string title, string resource) =>
        new("id_" + title, severity, title, "means " + title, "fix " + title, "123456789012", "us-east-1", resource, "from-check", "AwsThing", "", "found " + title);

    private static CloudCheckRow[] Checks(params CloudCheck[] checks) => checks.Select((c, i) => new CloudCheckRow(i, c)).ToArray();

    private static CloudProfile Sample() => CloudResourcesViewModelTests.Make(
        new[] { CloudResourcesViewModelTests.Res("EC2 instance", "Compute", "web"), CloudResourcesViewModelTests.Res("IAM user", "IAM", "ann") },
        checks: Checks(Check("Low", "minor", "arn:web"), Check("Informational", "note", "arn:ann"), Check("Critical", "major", "arn:ann"), Check("High", "stray", "arn:gone")));

    private static CloudChecksViewModel Open(CloudProfile p, List<string>? went = null) => new(p, CloudProfileIndex.Build(p, default),
        r => went?.Add("graph " + r.Name), r => went?.Add("resource " + r.Name), null);

    [Fact]
    public void Failed_checks_are_listed_worst_first_and_counted()
    {
        var vm = Open(Sample());
        vm.Rows.Select(r => (r.Severity, r.Title, r.Row)).Should().Equal(("Critical", "major", 2L), ("High", "stray", 3L), ("Low", "minor", 0L), ("Informational", "note", 1L));
        vm.CountText.Should().Be("4 failed checks from Prowler");
        vm.EmptyText.Should().BeEmpty();
        vm.SelectedRow!.Title.Should().Be("major", "the first one is chosen, as in the mockup");
        (vm.SelectedRow.Resource, vm.SelectedRow.Type).Should().Be(("ann", "IAM user"));
        (vm.Reason, vm.Meaning, vm.Fix).Should().Be(("found major", "means major", "fix major"));
    }

    [Fact]
    public void The_resource_opens_in_the_graph_or_the_table_and_a_missing_one_says_why_not()
    {
        var went = new List<string>();
        var vm = Open(Sample(), went);
        vm.CanShow.Should().BeTrue();
        vm.NotShownReason.Should().BeEmpty();
        vm.ShowInGraphCommand.Execute(null);
        vm.ShowResourceCommand.Execute(null);
        went.Should().Equal("graph ann", "resource ann");

        vm.SelectedRow = vm.Rows.Single(r => r.Title == "stray");
        (vm.SelectedRow.Resource, vm.SelectedRow.Type).Should().Be(("from-check", "AwsThing"));
        vm.CanShow.Should().BeFalse();
        vm.ShowInGraphCommand.CanExecute(null).Should().BeFalse();
        vm.ShowResourceCommand.CanExecute(null).Should().BeFalse();
        vm.NotShownReason.Should().Be("This resource is not in the profile.");
    }

    [Fact]
    public void Without_results_it_says_so()
    {
        var none = Open(CloudResourcesViewModelTests.Make(new[] { CloudResourcesViewModelTests.Res("IAM user", "IAM", "ann") }, prowler: false));
        none.EmptyText.Should().Be("No Prowler results in this profile.");
        none.CountText.Should().BeEmpty();
        none.SelectedRow.Should().BeNull();
        none.HasSelection.Should().BeFalse();
        var p = CloudResourcesViewModelTests.Make(new[] { CloudResourcesViewModelTests.Res("IAM user", "IAM", "ann") });
        Open(p).EmptyText.Should().Be("No failed checks.");
        var missed = new[] { new CloudNotRead("Security checks", CloudResource.GlobalRegion, "2 errors.", false, CloudPartKind.Checks) };
        Open(p with { Info = p.Info with { NotRead = missed } }).EmptyText.Should().Be("No failed checks, but some checks could not finish.");
    }

    [Fact]
    public void Twenty_thousand_checks_load_at_once()
    {
        var p = CloudResourcesViewModelTests.Make(new[] { CloudResourcesViewModelTests.Res("IAM user", "IAM", "ann") },
            checks: Checks(Enumerable.Range(0, 20_000).Select(i => Check(OcsfChecks.Severities[i % 5], "c" + i, i % 2 == 0 ? "arn:ann" : "arn:gone")).ToArray()));
        var index = CloudProfileIndex.Build(p, default);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var vm = new CloudChecksViewModel(p, index, _ => { }, _ => { }, null);
        vm.Rows.Should().HaveCount(20_000);
        vm.SelectedRow = vm.Rows[^1];
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        vm.CountText.Should().Be("20,000 failed checks from Prowler");
    }

    private async Task<(CloudProfileViewModel Open, ResultsViewModel Analyze)> Import()
    {
        var source = Path.Combine(_dir, "src");
        var demo = CloudViewModelTests.TestData("cloudmapper-demo");
        foreach (var file in Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories)
                     .Append(CloudViewModelTests.TestData("synthetic", "prowler", "checks.ocsf.json")))
        {
            var to = Path.Combine(source, file.StartsWith(demo) ? Path.GetRelativePath(demo, file) : Path.GetFileName(file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        _s.Queue.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(source, "123456789012", default), "Prod", _case), _case);
        await _s.Queue.WhenAllAsync();
        var analyze = new ResultsViewModel();
        var open = new CloudProfileViewModel(CloudProfileStore.List(_case).Single(), analyze);
        await open.Loading;
        return (open, analyze);
    }

    [Fact]
    public async Task Show_resource_and_show_in_graph_go_to_the_tab_even_when_it_was_already_selected()
    {
        var (open, _) = await Import();
        var (checks, graph) = (open.Checks!, open.Graph!);
        checks.SelectedRow = checks.Rows.First(r => r.Title.StartsWith("Security group"));
        var target = checks.SelectedRow.Target!;

        open.SelectedTab = 2;
        open.ShowDetails.Should().BeFalse("the tab has its own panel");
        checks.ShowResourceCommand.Execute(null);
        open.SelectedTab.Should().Be(0);
        open.ShowDetails.Should().BeTrue();
        open.Resources!.SelectedRow!.Resource.Should().BeSameAs(target);

        open.Resources.SearchText = "nothing like this";
        await open.Resources.Filtering;
        checks.ShowResourceCommand.Execute(null);
        open.Resources.SearchText.Should().BeEmpty();

        checks.ShowInGraphCommand.Execute(null);
        open.SelectedTab.Should().Be(1);
        graph.View.Name.Should().Be("Network");
        graph.View = graph.Views.Single(v => v.Name == "Account");
        open.SelectedTab = 2;
        checks.ShowInGraphCommand.Execute(null);
        graph.View.Name.Should().Be("Network");
    }

    [Fact]
    public async Task A_cancelled_editor_saves_nothing()
    {
        var (open, _) = await Import();
        open.Checks!.Editor = _ => null;
        open.Checks.AddFindingCommand.Execute(null);
        CaseAnalysisStore.Open(_case).Data.Workspace.Findings.Should().BeEmpty();
        open.Checks.Status.Should().BeEmpty();
    }

    [Fact]
    public async Task Add_as_finding_fills_the_editor_and_Review_and_the_report_show_it_on_its_row()
    {
        var (open, _) = await Import();
        var checks = open.Checks!;
        var picked = checks.Rows.First(r => r.Title.StartsWith("Security group"));
        checks.SelectedRow = picked;
        KeyEventDraft? shown = null;
        checks.Editor = d => shown = d;

        checks.AddFindingCommand.Execute(null);

        checks.Error.Should().BeEmpty();
        checks.Status.Should().Be("Finding added.");
        shown!.Title.Should().Be("Failed check: Security group open to the internet");
        shown.Severity.Should().Be("High");
        shown.Notes.Should().Contain("Failed check from Prowler: ec2_securitygroup_open").And.Contain("How to fix: Fix ec2_securitygroup_open").And.Contain(picked.Resource);
        (shown.Title + shown.Notes).Should().NotContainEquivalentOf("attack").And.NotContainEquivalentOf("compromise");
        var file = shown.Rows!.Single();
        (file.CsvRelPath, file.RowCount).Should().Be(("Prod/Cloud/SecurityChecks.csv", checks.Rows.Count));
        file.Rows.Should().Equal(picked.Row);

        var finding = CaseAnalysisStore.Open(_case).Data.Workspace.Findings.Single();
        finding.Rows.Single().Key.Should().Be(new RowKey("Prod/Cloud/SecurityChecks.csv", picked.Row));
        finding.Rows.Single().Fingerprint.Should().NotBeNull();
        var csv = Path.Combine(_case, "Prod", "Cloud", "SecurityChecks.csv");
        using (var flags = RowFlagStore.Open(csv)) flags.GetFlagId(picked.Row).Should().Be(FlagCatalog.Suspicious);

        var review = new FindingsViewModel(() => _case, null, _ => Task.FromResult(false));
        await review.OpenCaseAsync(_case);
        await review.AddMyAnalysisCommand.ExecuteAsync(null);
        var row = review.Rows.Single(r => r.Title == shown.Title);

        var report = ReportHtmlRenderer.Render(review.Analysis!, "case", DateTimeOffset.UtcNow);
        report.Should().Contain("Failed check: Security group open to the internet");

        (await review.OpenEvidencePanelAsync(row, null, row.Title)).Should().BeTrue();
        var panel = review.EvidencePanel;
        panel.Files.Single().CasePath.Should().Be("Prod/Cloud/SecurityChecks.csv");
        panel.Rows!.Map.Should().Equal((int)picked.Row);
        var cells = panel.Rows.Cast<RowItem>().Single().Cells;
        cells[panel.Headers.ToList().IndexOf("Check")].Should().Be(picked.Title);
    }
}
