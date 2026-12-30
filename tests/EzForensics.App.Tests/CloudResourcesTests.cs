using System.IO;
using System.Text.Json.Nodes;
using EzForensics.App.Services;
using EzForensics.App.ViewModels;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.Core.Analysis;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;
using EzForensics.Core.Results;
using FluentAssertions;

namespace EzForensics.App.Tests;

[Collection("WpfApp")]
public sealed class CloudResourcesViewModelTests : IDisposable
{
    private const string Account = "123456789012";
    private const string Secret = "hunter2-not-real";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezf-cloudres-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppServices? _previous = AppServices.Current;
    private readonly AppServices _s;
    private readonly string _case;

    public CloudResourcesViewModelTests()
    {
        Directory.CreateDirectory(_dir);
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

    internal static CloudResource Res(string type, string service, string name, string? parent = null, string region = "us-east-1", JsonObject? json = null) => new()
    {
        Provider = "AWS", Account = Account, Region = region, Service = service, Type = type, NativeId = "id-" + name, Name = name,
        ParentId = parent == null ? null : "arn:" + parent, Arn = "arn:" + name, Json = json ?? new JsonObject(),
    };

    internal static CloudProfile Make(IReadOnlyList<CloudResource> resources, IReadOnlyList<CloudRelation>? relations = null,
        Dictionary<string, CloudActivity>? activity = null, IReadOnlyList<CloudCheckRow>? checks = null, bool logs = true, bool prowler = true, string? dir = null) =>
        new(new CloudProfileInfo
        {
            Dir = dir ?? Path.Combine(Path.GetTempPath(), "none", "P"), Provider = "AWS", SourceKind = "import", SourcePath = "x", Accounts = new[] { Account },
            StartedUtc = default, FinishedUtc = default, ResourcesIncluded = true, ActivityIncluded = logs, ChecksIncluded = prowler,
            Resources = resources.Count, Relations = relations?.Count ?? 0, Events = 0, Checks = checks?.Count ?? 0,
            Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(),
        },
        new CloudSnapshot(resources, relations ?? Array.Empty<CloudRelation>()),
        resources.Select((r, i) => (r.Id, i)).ToDictionary(x => x.Id, x => (long)x.i),
        activity ?? new(), checks ?? Array.Empty<CloudCheckRow>());

    private static CloudProfile Sample(bool logs = true, bool prowler = true)
    {
        var list = new[]
        {
            Res("VPC", "Network", "prod-vpc"),
            Res("Subnet", "Network", "private-a", "prod-vpc"),
            Res("EC2 instance", "Compute", "web-1", "private-a"),
            Res("EC2 instance", "Compute", "lonely"),
            Res("IAM user", "IAM", "ann", region: "Global"),
            Res("IAM role", "IAM", "deploy", region: "Global"),
        };
        var time = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        CloudEvent Event(int i) => new("e" + i, time.AddMinutes(-i), "Call" + i, "ec2", "ann", "", "", Account, "us-east-1", "", "{}", new[] { "arn:web-1" }, "", i == 0 ? "AKIAIOSFODNN7EXAMPLE" : "");
        CloudCheck Check(string severity, string title) => new("c", severity, title, "", "", Account, "us-east-1", "arn:web-1", "web-1", "", "", "found " + title);
        return Make(list, new[] { new CloudRelation("arn:ann", "arn:deploy", "Can use", "Can be used by") },
            logs ? new() { ["arn:web-1"] = new CloudActivity(450, Enumerable.Range(0, 200).Select(Event).ToList()) } : null,
            prowler ? new[] { new CloudCheckRow(0, Check("Low", "minor")), new CloudCheckRow(1, Check("Critical", "major")) } : null, logs, prowler);
    }

    private static (CloudResourcesViewModel Resources, CloudDetailsViewModel Details, CloudSelection Selection) Open(CloudProfile p, ResultsViewModel? analyze = null)
    {
        var index = CloudProfileIndex.Build(p, default);
        var selection = new CloudSelection();
        return (new CloudResourcesViewModel(index, selection), new CloudDetailsViewModel(selection, index, analyze), selection);
    }

    private static CloudScopeItem Scope(CloudResourcesViewModel vm, params string[] labels)
    {
        var items = vm.Scope;
        CloudScopeItem hit = null!;
        foreach (var l in labels) { hit = items.Single(i => i.Label == l); items = hit.Children; }
        return hit;
    }

    private static string[] Names(CloudResourcesViewModel vm) => vm.Rows.Select(r => r.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static CloudResource Get(CloudResourcesViewModel vm, string name) => vm.Rows.Single(r => r.Name == name).Resource;

    [Fact]
    public async Task Scope_shows_counts_and_lists_everything_inside_at_any_depth()
    {
        var (vm, _, _) = Open(Sample());
        var root = vm.Scope.Single();
        root.Label.Should().Be("AWS · " + Account);
        root.Count.Should().Be("6");
        root.IsSelected.Should().BeTrue();
        vm.Rows.Should().HaveCount(6);

        var vpc = Scope(vm, root.Label, "Network", "VPC · prod-vpc");
        vpc.Count.Should().Be("3");
        vpc.IsSelected = true;
        await vm.Filtering;
        root.IsSelected.Should().BeFalse("one scope at a time");

        Names(vm).Should().Equal("private-a", "prod-vpc", "web-1");
        vm.CountText.Should().Be("3 resources");
        vm.Rows.Single(r => r.Name == "web-1").LocatedIn.Should().Be("prod-vpc › private-a");
    }

    [Fact]
    public async Task Search_covers_name_type_ids_and_located_in_within_the_scope()
    {
        var (vm, _, _) = Open(Sample());
        foreach (var (query, expected) in new[]
        {
            ("WEB-", new[] { "web-1" }), ("iam role", new[] { "deploy" }), ("id-ann", new[] { "ann" }), ("arn:lonely", new[] { "lonely" }),
            ("private-a", new[] { "private-a", "web-1" }),
        })
        {
            vm.SearchText = query;
            await vm.Filtering;
            Names(vm).Should().Equal(expected, query);
        }
        vm.SearchText = "ec2";
        Scope(vm, vm.Scope[0].Label, "Network").IsSelected = true;
        await vm.Filtering;
        Names(vm).Should().Equal("web-1");

        vm.SearchText = "nothing like this";
        await vm.Filtering;
        vm.Rows.Should().BeEmpty();
        vm.NoMatch.Should().BeTrue();
    }

    [Fact]
    public void Failed_checks_are_counted_or_said_to_be_not_included()
    {
        var (vm, details, selection) = Open(Sample());
        var web = vm.Rows.Single(r => r.Name == "web-1");
        web.FailedChecks.Should().Be("2");
        web.Severity.Should().Be("Critical");
        vm.Rows.Single(r => r.Name == "ann").FailedChecks.Should().BeEmpty();
        selection.Resource = web.Resource;
        details.Checks.Select(c => c.Title).Should().Equal("major", "minor");

        var (without, noChecks, s2) = Open(Sample(prowler: false, logs: false));
        without.Rows.Should().OnlyContain(r => r.FailedChecks == "Not included" && r.Severity == null);
        s2.Resource = Get(without, "web-1");
        noChecks.ChecksText.Should().Be("Not included");
        noChecks.ActivityText.Should().Be("Not included");
        noChecks.Activity.Should().BeEmpty();
    }

    [Fact]
    public void Activity_is_newest_first_in_utc_and_says_when_it_is_cut()
    {
        var (vm, details, selection) = Open(Sample());
        selection.Resource = Get(vm, "web-1");
        details.Activity.Should().HaveCount(200);
        details.Activity[0].Name.Should().Be("Call0");
        details.Activity[0].Time.Should().Be("2026-03-04 05:06:07 UTC");
        details.ActivityText.Should().Be("200 of 450");
        details.Activity[0].AccessKey.Should().Be("Access key: AKIAIOSFODNN7EXAMPLE");
        details.Activity[1].AccessKey.Should().BeEmpty();
        selection.Resource = Get(vm, "ann");
        details.ActivityText.Should().Be("No log events for this resource.");
    }

    [Fact]
    public async Task Related_works_both_ways_and_a_jump_never_leaves_the_resource_hidden()
    {
        var (vm, details, selection) = Open(Sample());
        selection.Resource = Get(vm, "deploy");
        var back = details.Related.Single();
        (back.Kind, back.Name, back.Type).Should().Be(("Can be used by", "ann", "IAM user"));

        selection.Resource = Get(vm, "ann");
        var there = details.Related.Single();
        (there.Kind, there.Name).Should().Be(("Can use", "deploy"));

        Scope(vm, vm.Scope[0].Label, "IAM", "IAM users").IsSelected = true;
        vm.SearchText = "ann";
        await vm.Filtering;
        details.JumpCommand.Execute(there);
        await vm.Filtering;

        selection.Resource!.Name.Should().Be("deploy");
        vm.SearchText.Should().BeEmpty();
        vm.Rows.Should().HaveCount(6);
        vm.SelectedRow!.Name.Should().Be("deploy");
        vm.Scope[0].IsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task A_jump_inside_the_scope_and_search_keeps_both()
    {
        var (vm, details, selection) = Open(Sample());
        var iam = Scope(vm, vm.Scope[0].Label, "IAM");
        iam.IsSelected = true;
        vm.SearchText = "iam";
        await vm.Filtering;
        selection.Resource = Get(vm, "ann");
        details.JumpCommand.Execute(details.Related.Single());
        await vm.Filtering;
        vm.SearchText.Should().Be("iam");
        iam.IsSelected.Should().BeTrue();
        vm.SelectedRow!.Name.Should().Be("deploy");
    }

    [Fact]
    public async Task A_newer_search_wins_and_a_filtered_out_selection_is_kept()
    {
        var (vm, _, selection) = Open(Sample());
        selection.Resource = Get(vm, "ann");
        vm.SearchText = "web";
        var older = vm.Filtering;
        vm.SearchText = "deploy";
        await Task.WhenAll(older, vm.Filtering);
        Names(vm).Should().Equal("deploy");
        selection.Resource!.Name.Should().Be("ann");
        vm.SelectedRow!.Name.Should().Be("ann");
        vm.SelectedRow = null;
        selection.Resource!.Name.Should().Be("ann", "the grid drops its selection when the list is replaced");
    }

    [Fact]
    public void Very_long_values_are_cut_for_show_but_copied_whole()
    {
        var long1 = new string('a', 5_000_000);
        var r = Res("Secret", "Data", new string('n', 100_000), json: new JsonObject { ["Note"] = long1 }) with { Facts = new[] { new CloudFact("Note", long1) } };
        var (vm, details, selection) = Open(Make(new[] { r }));
        vm.Rows[0].Name.Length.Should().BeLessThan(600);
        selection.Resource = r;
        details.Overview.Should().OnlyContain(f => f.Value.Length < 2100);
        details.Json.Length.Should().BeLessThan(210_000);
        details.JsonNote.Should().NotBeEmpty();
        details.CopyText.Length.Should().BeGreaterThan(5_000_000);
    }

    [Fact]
    public async Task Fifty_thousand_resources_load_and_filter()
    {
        var list = new List<CloudResource> { Res("VPC", "Network", "big-vpc") };
        for (var i = 0; i < 100; i++) list.Add(Res("Subnet", "Network", "subnet-" + i, "big-vpc"));
        for (var i = 0; i < 49_899; i++) list.Add(Res("EC2 instance", "Compute", "vm-" + i, "subnet-" + i % 100));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (vm, _, _) = Open(Make(list));
        vm.Rows.Should().HaveCount(50_000);
        Scope(vm, vm.Scope[0].Label, "Network", "VPC · big-vpc").IsSelected = true;
        vm.SearchText = "vm-499";
        await vm.Filtering;
        vm.Rows.Should().HaveCount(11);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(60));
    }

    private async Task<(CloudProfileViewModel Open, string Source)> Import()
    {
        var src = Path.Combine(_dir, "src");
        Directory.CreateDirectory(src);
        static JsonObject Function(string name) => new() { ["FunctionName"] = name, ["FunctionArn"] = $"arn:aws:lambda:us-east-1:{Account}:function:{name}" };
        var first = Function("first");
        first["Environment"] = new JsonObject { ["Variables"] = new JsonObject { ["DB_PASSWORD"] = Secret } };
        File.WriteAllText(Path.Combine(src, "functions.json"), new JsonObject { ["Functions"] = new JsonArray(first, Function("second")) }.ToJsonString());
        _s.Queue.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(src, null, default), "Prod", _case), _case);
        await _s.Queue.WhenAllAsync();
        var open = new CloudProfileViewModel(CloudProfileStore.List(_case).Single());
        await open.Loading;
        return (open, src);
    }

    [Fact]
    public async Task Hidden_values_show_on_a_click_and_hide_again_on_another_resource()
    {
        var (open, _) = await Import();
        var (vm, details) = (open.Resources!, open.Details!);
        var first = Get(vm, "first");
        open.Selection.Resource = first;

        details.CanReveal.Should().BeTrue();
        var row = details.Overview.Single(f => f.IsHidden);
        row.Label.Should().Be("Environment.Variables.DB_PASSWORD");
        row.Value.Should().Be(CloudSecrets.Marker);
        details.Json.Should().Contain(CloudSecrets.Marker).And.NotContain(Secret);
        details.CopyText.Should().NotContain(Secret);

        details.RevealCommand.Execute(null);
        await details.Revealing;
        details.IsRevealed.Should().BeTrue();
        details.Overview.Single(f => f.Label == row.Label).Value.Should().Be(Secret);
        details.Json.Should().Contain(Secret);
        details.CopyText.Should().Contain(Secret);
        first.Json.ToJsonString().Should().NotContain(Secret);

        open.Selection.Resource = Get(vm, "second");
        details.IsRevealed.Should().BeFalse();
        details.CanReveal.Should().BeFalse();
        open.Selection.Resource = first;
        details.IsRevealed.Should().BeFalse();
        (details.Json + details.CopyText + string.Join("", details.Overview.Select(f => f.Value))).Should().NotContain(Secret);
    }

    [Fact]
    public void A_text_with_a_hidden_part_is_listed_as_hidden()
    {
        var r = Res("ECS task", "Compute", "job", json: new JsonObject { ["Command"] = $"run --password {CloudSecrets.Marker} --fast" });
        var (_, details, selection) = Open(Make(new[] { r }));
        selection.Resource = r;
        details.CanReveal.Should().BeTrue();
        details.Overview.Single(f => f.IsHidden).Should().Be(new CloudFactRow("Command", $"run --password {CloudSecrets.Marker} --fast", true));
    }

    [Fact]
    public void Without_links_it_says_that_only_the_files_were_searched()
    {
        var (vm, details, selection) = Open(Sample());
        selection.Resource = Get(vm, "lonely");
        details.RelatedText.Should().Be("No related resources found in the imported files.");
    }

    [Fact]
    public async Task A_missing_raw_file_is_said_and_nothing_is_revealed()
    {
        var (open, _) = await Import();
        Directory.Delete(Path.Combine(open.Info.Dir, CloudPaths.Category, CloudPaths.RawFolder), true);
        open.Selection.Resource = Get(open.Resources!, "first");
        var details = open.Details!;
        details.RevealCommand.Execute(null);
        await details.Revealing;
        details.IsRevealed.Should().BeFalse();
        details.RevealError.Should().Be("The original file is missing or has changed.");
    }

    [Fact]
    public async Task A_reveal_that_ends_after_another_resource_is_selected_is_dropped()
    {
        var (open, _) = await Import();
        var (vm, details) = (open.Resources!, open.Details!);
        open.Selection.Resource = Get(vm, "first");
        details.RevealCommand.Execute(null);
        open.Selection.Resource = Get(vm, "second");
        await details.Revealing;
        details.IsRevealed.Should().BeFalse();
        details.Json.Should().NotContain(Secret);
    }

    [Fact]
    public async Task The_flag_is_the_row_flag_of_Resources_csv()
    {
        var (open, _) = await Import();
        var vm = open.Resources!;
        var details = open.Details!;
        var csv = Path.Combine(open.Info.Dir, CloudPaths.Category, CloudPaths.Resources);
        var row = open.Profile!.ResourceRows[Get(vm, "second").Id];

        open.Selection.Resource = Get(vm, "second");
        details.FlagId.Should().BeNull();
        details.CycleFlagCommand.Execute(null);
        var flag = details.FlagId;
        flag.Should().NotBeNull();
        using (var store = RowFlagStore.Open(csv)) store.GetFlagId(row).Should().Be(flag);

        open.Selection.Resource = Get(vm, "first");
        details.FlagId.Should().BeNull();
        open.Selection.Resource = Get(vm, "second");
        details.FlagId.Should().Be(flag);
        details.SetFlag(null);
        using (var store = RowFlagStore.Open(csv)) store.Count.Should().Be(0);
    }

    [Fact]
    public async Task A_flag_set_while_Analyze_has_the_file_open_goes_into_its_store()
    {
        var (open, _) = await Import();
        var csv = Path.Combine(open.Info.Dir, CloudPaths.Category, CloudPaths.Resources);
        var analyze = new ResultsViewModel();
        await analyze.OpenCsvAsync(csv);
        var index = CloudProfileIndex.Build(open.Profile!, default);
        var selection = new CloudSelection();
        var details = new CloudDetailsViewModel(selection, index, analyze);
        var target = index.Rows.Single(r => r.Name == "second");

        selection.Resource = target.Resource;
        details.CycleFlagCommand.Execute(null);

        var row = open.Profile!.ResourceRows[target.Resource.Id];
        analyze.IsFlagged(row).Should().BeTrue();
        analyze.FlaggedCount.Should().Be(1);
        details.FlagId.Should().Be(analyze.FlagIdOf(row));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clearing_a_flag_on_a_row_in_a_finding_asks_first_when_Analyze_has_another_file(bool yes)
    {
        var (open, _) = await Import();
        var csv = Path.Combine(open.Info.Dir, CloudPaths.Category, CloudPaths.Resources);
        var analyze = new ResultsViewModel();
        var asked = new List<string>();
        analyze.UnflagPrompt = m => { asked.Add(m); return yes; };
        var index = CloudProfileIndex.Build(open.Profile!, default);
        var selection = new CloudSelection();
        var details = new CloudDetailsViewModel(selection, index, analyze);
        var target = index.Rows.Single(r => r.Name == "second");
        var row = open.Profile!.ResourceRows[target.Resource.Id];
        selection.Resource = target.Resource;
        details.CycleFlagCommand.Execute(null);
        var flag = details.FlagId;
        var store = CaseAnalysisStore.Open(_case);
        store.Data.AddFinding("Kept", "High", null, "", new[] { new AnalysisRow("Prod/Cloud/Resources.csv", row) });
        store.Save();

        details.SetFlag(null);

        asked.Should().ContainSingle().Which.Should().Be("This row is in finding Kept. Remove it from the finding and unflag it?");
        using var flags = RowFlagStore.Open(csv);
        flags.GetFlagId(row).Should().Be(yes ? null : flag);
        details.FlagId.Should().Be(yes ? null : flag);
        CaseAnalysisStore.Open(_case).Data.Workspace.Findings.Should().HaveCount(yes ? 0 : 1);
    }
}
