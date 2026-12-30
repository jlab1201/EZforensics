using System.Text.Json.Nodes;
using EzForensics.Core.Assistant;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud;
using EzForensics.Core.Processes;
using EzForensics.Core.Spectre;
using FluentAssertions;

namespace EzForensics.Core.Tests;

/// <summary>A cloud profile in a case next to a computer: it is not a host, and its raw folder is never read for Spectre or listed as a result.</summary>
public sealed class CloudCaseTests : IDisposable
{
    // "Cloud\raw" above the case folder must not hide the whole case
    private readonly string _root = Directory.CreateTempSubdirectory("ezcloudcase").FullName;
    private readonly string _case;
    public CloudCaseTests() => _case = Path.Combine(_root, "Cloud", "raw", "Case");
    public void Dispose() => Directory.Delete(_root, true);

    private string Put(string rel, string text = "a,b\r\n1,S3CRET\r\n")
    {
        var p = Path.Combine(_case, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    private void AddProfile()
    {
        Put(@"Prod\Cloud\Resources.csv", "Name\r\nWeb1\r\n");
        Put(@"Prod\Cloud\raw\report.csv");
        Put(@"Prod\Cloud\raw\sub\iam.json", """{"a":"S3CRET"}""");
    }

    [Fact]
    public void A_profile_is_not_a_host_and_changes_nothing_for_the_hosts()
    {
        CaseInventoryTests.BuildCase(_case);
        var before = CaseIndex.Load(_case);
        AddProfile();
        var after = CaseIndex.Load(_case);

        after.Hosts.Should().Equal(before.Hosts).And.Equal("WS01");
        after.CloudProfiles.Should().Equal("Prod");
        before.CloudProfiles.Should().BeEmpty();
        after.LayoutVersion.Should().Be(before.LayoutVersion);
        after.HasLegacyOutputs.Should().BeFalse();
        CaseHostInfo.Load(_case)!.SingleSystem.Should().Be("WS01");
        ProcessCorrelator.HasProcessSource(Path.Combine(_case, "Prod")).Should().BeFalse();
        var d = after.Describe(Path.Combine(_case, @"Prod\Cloud\Resources.csv"));
        (d.Host, d.Category, d.IsCaseWide).Should().Be((null, "Cloud", false));
    }

    [Fact]
    public void A_computer_that_shares_a_profiles_name_or_is_called_Cloud_is_still_a_host()
    {
        AddProfile();
        Put(@"Prod\EventLogs\EventLogs.csv");
        var csv = Put(@"Cloud\EventLogs\EventLogs.csv");
        var i = CaseIndex.Load(_case);
        i.Hosts.Should().Equal("Cloud", "Prod");
        i.HasLegacyOutputs.Should().BeFalse();
        i.Describe(csv).Host.Should().Be("Cloud");
    }

    [Fact]
    public void Spectre_hand_off_has_the_tables_but_not_raw()
    {
        AddProfile();
        SpectreCaseHandoff.BuildWithFiles(_case).Files.Select(f => f.Path).Should().Equal("Prod/Cloud/Resources.csv");
    }

    [Fact]
    public void Case_inventory_leaves_raw_out()
    {
        AddProfile();
        CaseInventory.Build(_case).Should().Contain("Resources.csv").And.Contain("1 CSV file(s)").And.NotContain("report.csv");
    }

    [Theory]
    [InlineData(@"Prod\Cloud\raw\report.csv")]
    [InlineData("Prod/Cloud/./raw//report.csv")]
    [InlineData(@"prod\cloud\RAW\report.csv")]
    [InlineData("report.csv")]
    public void Case_tools_refuse_a_raw_file(string file)
    {
        AddProfile();
        AssistantCaseTools.ResolveFile(_case, file).Full.Should().BeNull();
        AssistantCaseTools.CountCsvFiles(_case).Should().Be(1);
    }

    [Fact]
    public void A_file_name_in_raw_does_not_make_a_result_ambiguous()
    {
        AddProfile();
        Put(@"Prod\Cloud\raw\Resources.csv");
        AssistantCaseTools.ResolveFile(_case, "Resources.csv").Full.Should().Be(Path.Combine(_case, @"Prod\Cloud\Resources.csv"));
        FindingsEvidence.ResolveSourceFile("/x/report.csv", _case).Should().BeNull();
    }

    [Theory]
    [InlineData("/mnt/c/Case/Prod/Cloud", "raw/iam.json")]
    [InlineData("/mnt/c/Case/Prod", "Cloud/raw/iam.json")]
    [InlineData("/mnt/c/Case/Prod/Cloud/", "./raw/iam.json")]
    [InlineData("/mnt/c/Case/Prod/Cloud/x", "../raw/iam.json")]
    public async Task An_engine_call_that_splits_the_raw_path_is_refused(string folder, string file)
    {
        int calls = 0;
        var tool = McpAssistantTools.Create((_, _, _, _) => { calls++; return Task.FromResult(new McpToolResult(false, "ok")); },
            new[] { new McpToolInfo("spectre_open_ezf_case", "", new JsonObject(), true) }).Single();
        var input = new JsonObject { ["ezf_case_path"] = folder, ["files"] = new JsonArray(new JsonObject { ["path"] = file, ["sha256"] = "x" }) };
        (await tool.RunAsync(new ToolCall("1", tool.Spec.Name, input), default)).IsError.Should().BeTrue();
        calls.Should().Be(0);
    }

    [Fact]
    public async Task An_engine_tool_call_that_names_raw_is_refused()
    {
        int calls = 0;
        var tool = McpAssistantTools.Create((_, _, _, _) => { calls++; return Task.FromResult(new McpToolResult(false, "ok")); },
            new[] { new McpToolInfo("spectre_open_ezf_case", "", new JsonObject(), false) }).Single();
        var raw = new JsonObject { ["files"] = new JsonArray(new JsonObject { ["path"] = "/mnt/d/Case/Prod/Cloud/x/../raw/iam.json" }) };
        (await tool.RunAsync(new ToolCall("1", "spectre_open_ezf_case", raw), default)).IsError.Should().BeTrue();
        calls.Should().Be(0);
        var ok = new JsonObject { ["files"] = new JsonArray(new JsonObject { ["path"] = "Prod/Cloud/Resources.csv" }) };
        (await tool.RunAsync(new ToolCall("2", "spectre_open_ezf_case", ok), default)).IsError.Should().BeFalse();
    }

    [Fact]
    public void The_Cloud_folder_keeps_its_name_so_raw_stays_recognised()
    {
        AddProfile();
        var ops = new CaseFileOperations(_case, (_, _) => { });
        var cloud = Path.Combine(_case, "Prod", "Cloud");
        ops.Invoking(o => o.Rename(cloud, "Other")).Should().Throw<CaseFileOperationException>();
        ops.Invoking(o => o.Duplicate(cloud)).Should().Throw<CaseFileOperationException>();
        ops.Rename(Path.Combine(_case, "Prod"), "Prod old");
        CaseIndex.Load(_case).CloudProfiles.Should().Equal("Prod old");
        ops.Invoking(o => o.Delete(new[] { Path.Combine(_case, "Prod old", "Cloud") })).Should().NotThrow();
    }

    [Theory]
    [InlineData(@"Prod\Cloud\raw::$INDEX_ALLOCATION\report.csv")]
    [InlineData(@"Prod\Cloud\Resources.csv:x.csv")]
    public void Case_tools_refuse_a_stream_name(string file)
    {
        AddProfile();
        AssistantCaseTools.ResolveFile(_case, file).Full.Should().BeNull();
    }

    [Fact]
    public void The_tables_of_a_profile_keep_their_names()
    {
        AddProfile();
        Directory.CreateDirectory(Path.Combine(_case, "Other"));
        var ops = new CaseFileOperations(_case, (_, _) => { });
        foreach (var name in new[] { "Resources.csv", "Relations.csv", "Activity.csv", "SecurityChecks.csv" })
        {
            var file = Put(@"Prod\Cloud\" + name, "a\r\n1\r\n");
            ops.Invoking(o => o.Rename(file, "x.csv")).Should().Throw<CaseFileOperationException>();
            ops.Invoking(o => o.Move(file, Path.Combine(_case, "Other"))).Should().Throw<CaseFileOperationException>();
            ops.Invoking(o => o.Duplicate(file)).Should().NotThrow();
        }
        ops.Invoking(o => o.Rename(Put(@"PC1\Cloud\Resources.csv"), "mine.csv")).Should().NotThrow("not a profile");
    }

    [Fact]
    public void A_cloud_finding_is_not_put_on_the_only_computer()
    {
        CaseInventoryTests.BuildCase(_case);
        AddProfile();
        var info = CaseHostInfo.Load(_case)!;
        static SpectreTimelineFinding F(string id, string? path) =>
            SpectreTimelineFinding.From(new JsonObject { ["id"] = id, ["title"] = id, ["severity"] = "High", ["tactic"] = "Execution", ["case_path"] = path });
        var cloud = F("c", "Prod/Cloud/SecurityChecks.csv");
        var all = new[] { cloud, F("h", @"WS01\EventLogs\x.csv"), F("n", null) };
        var r = StoryHosts.Resolve(all, info);
        all.Select(r.ComputerOf).Should().Equal("Prod", "WS01", "WS01");
        new[] { "Prod/Cloud/SecurityChecks.csv", @"WS01\EventLogs\x.csv", "Timeline/x.csv" }.Select(info.SourceOf).Should().Equal("Prod", "WS01", "WS01");
        r.NamedComputerCount.Should().Be(1, "a profile is not a computer");
        StoryGraphics.Hosts(all, Array.Empty<SpectreMoment>(), r).Select(h => (h.Host, h.Findings)).Should().Equal(("WS01", 2));
        StoryGraphics.Matrix(all, Array.Empty<SpectreMoment>(), r).Hosts.Select(h => h.Host).Should().Equal("WS01");
    }
}
