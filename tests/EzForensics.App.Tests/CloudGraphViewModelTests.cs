using EzForensics.App.Controls;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Processes;
using FluentAssertions;

namespace EzForensics.App.Tests;

public sealed class CloudGraphViewModelTests
{
    private static CloudResource Res(string type, string service, string name, string? parent = null) => CloudResourcesViewModelTests.Res(type, service, name, parent);
    private static CloudRelation Link(string from, string to) => new("arn:" + from, "arn:" + to, "Uses", "Used by");

    private int _relatedShown;

    private (CloudGraphViewModel Graph, CloudSelection Selection, CloudProfileIndex Index) Open(IReadOnlyList<CloudResource> resources, params CloudRelation[] relations)
    {
        var check = new CloudCheckRow(0, new CloudCheck("c", "High", "t", "", "", "123456789012", "us-east-1", "arn:web", "web", "", ""));
        var index = CloudProfileIndex.Build(CloudResourcesViewModelTests.Make(resources, relations, checks: new[] { check }), default);
        var selection = new CloudSelection();
        return (new CloudGraphViewModel(index, selection, () => _relatedShown++) { IsShown = true }, selection, index);
    }

    private static readonly CloudResource[] Sample =
    {
        Res("Account", "Account", "acct"), Res("VPC", "Network", "prod"), Res("Subnet", "Network", "private", "prod"), Res("Security group", "Network", "web-sg", "prod"),
        Res("EC2 instance", "Compute", "web", "private"), Res("IAM role", "IAM", "deploy"), Res("IAM user", "IAM", "ann"),
    };

    private static List<CloudGraphItem> Items(GraphScene s) => s.Positions.Keys.Cast<CloudGraphItem>().ToList();
    private static CloudGraphItem Item(CloudGraphView v, string name) => Items(v.Layout(false)).Single(i => i.Name == name);
    private static TreeLayoutPoint At(CloudGraphView v, object item) => v.Layout(false).Positions[item];

    [Fact]
    public void Clicking_a_service_in_the_account_opens_its_view()
    {
        var (graph, selection, _) = Open(Sample);
        graph.View.Name.Should().Be("Account");
        Items(graph.View.Layout(true)).Select(i => i.Name).Should().Equal("123456789012", "IAM", "Network", "Compute");
        graph.Click(Item(graph.View, "Network"));
        graph.View.Name.Should().Be("Network");
        graph.Views.Where(v => v.IsCurrent).Should().Equal(graph.View);
        selection.Resource.Should().BeNull("a service is not a resource");
    }

    [Fact]
    public void Clicking_selects_and_opens_in_place()
    {
        var (graph, selection, _) = Open(Sample);
        graph.View = graph.Views.Single(v => v.Name == "Network");
        var vpc = Item(graph.View, "prod");
        vpc.IsExpanded.Should().BeFalse();
        var laidOut = 0;
        graph.View.LayoutInvalidated += () => laidOut++;
        graph.View.CenterRequested += _ => Assert.Fail("a click must not move the view");
        graph.View.SelectItem(vpc);
        laidOut.Should().Be(1);
        selection.Resource!.Name.Should().Be("prod");
        Item(graph.View, "prod").Should().BeSameAs(vpc, "the canvas keeps what it is given again");
        (vpc.IsSelected, vpc.IsExpanded).Should().Be((true, true));
        vpc.ToggleCommand!.Execute(null);
        graph.View.Layout(false);
        vpc.IsExpanded.Should().BeFalse();
    }

    [Fact]
    public void A_clicked_node_stays_where_it_is()
    {
        var many = Enumerable.Range(0, 5).Select(i => Res("IAM " + (char)('a' + i), "IAM", "x" + i)).ToArray();
        var (graph, _, _) = Open(many);
        var view = graph.View = graph.Views.Single(v => v.Name == "IAM");
        var third = Item(view, "IAM cs");
        var root = Item(view, "IAM");
        foreach (var item in new[] { third, Item(view, "IAM ds"), root, root, third, Item(view, "IAM ds") })
        {
            var before = At(view, item);
            item.ToggleCommand!.Execute(null);
            At(view, item).Should().Be(before);
        }
    }

    [Fact]
    public void Opening_inside_a_region_moves_nothing_above_it()
    {
        var (graph, _, _) = Open(Sample);
        var view = graph.View = graph.Views.Single(v => v.Name == "Network");
        graph.Click(Item(view, "prod"));
        var before = view.Layout(false).Positions;
        var subnets = Item(view, "Subnets");
        graph.Click(subnets);
        var after = view.Layout(false).Positions;
        foreach (var (item, at) in before.Where(p => p.Value.Y <= before[subnets].Y)) after[item].Should().Be(at);
    }

    [Fact]
    public void A_resource_picked_elsewhere_is_shown_with_its_parents_open()
    {
        var (graph, selection, _) = Open(Sample);
        graph.IsShown = false;
        selection.Resource = Sample[4];
        graph.View.Name.Should().Be("Account", "nothing happens until the tab is opened");
        graph.IsShown = true;
        graph.View.Name.Should().Be("Compute");
        ((CloudGraphItem)graph.View.PendingCenter!).Name.Should().Be("web");
        Item(graph.View, "web").IsSelected.Should().BeTrue();

        graph.View = graph.Views.Single(v => v.Name == "Network");
        selection.Resource = Sample[3];
        selection.Resource = Sample[4];
        graph.View.Name.Should().Be("Network", "it is in this view too");
        Item(graph.View, "web").IsSelected.Should().BeTrue();
        Items(graph.View.Layout(false)).Select(i => i.Name).Should().Contain(new[] { "prod", "Subnets", "private", "web-sg" });

        // each view keeps what is open in it
        graph.View = graph.Views.Single(v => v.Name == "IAM");
        graph.View = graph.Views.Single(v => v.Name == "Network");
        Items(graph.View.Layout(true)).Select(i => i.Name).Should().Contain("web-sg");
    }

    [Fact]
    public void Related_links_are_for_the_selected_node_and_lead_to_other_views()
    {
        var (graph, selection, _) = Open(Sample, Link("web", "web-sg"), Link("web", "deploy"), Link("web", "deploy"), Link("web", "private"));
        var view = graph.View = graph.Views.Single(v => v.Name == "Network");
        view.Layout(true);
        view.Links.Should().BeEmpty();
        selection.Resource = Sample[3];
        selection.Resource = Sample[4];
        var scene = view.Layout(false);
        var stub = Items(scene).Single(i => i.IsStub);
        stub.Name.Should().Be("deploy");
        stub.ToolTipText.Should().EndWith("Open in IAM");
        view.Links.Select(l => l.To).Should().BeEquivalentTo(new[] { At(view, Item(view, "web-sg")), scene.Positions[stub] }, "the subnet it sits in already has a line to it");
        view.Links.Should().OnlyContain(l => l.From == At(view, Item(view, "web")));

        view.SelectItem(stub);
        graph.View.Name.Should().Be("IAM");
        selection.Resource!.Name.Should().Be("deploy");
        Item(graph.View, "deploy").IsSelected.Should().BeTrue();
    }

    [Fact]
    public void Many_related_resources_elsewhere_are_cut_short_and_stay_clear_of_the_graph()
    {
        var users = Enumerable.Range(0, 300).Select(i => Res("Lambda function", "Compute", $"fn{i:000}")).ToArray();
        var (graph, selection, _) = Open(Sample.Concat(users).ToArray(), users.Select(u => Link(u.Name, "deploy")).ToArray());
        graph.View = graph.Views.Single(v => v.Name == "IAM");
        selection.Resource = Sample[5];
        var scene = graph.View.Layout(false);
        var stubs = Items(scene).Where(i => i.IsStub).ToList();
        stubs.Select(s => s.Name).Should().HaveCount(8).And.EndWith("293 more");
        var region = scene.Regions.Should().ContainSingle().Which.Tiles[0];
        stubs.Should().OnlyContain(s => scene.Positions[s].X - 23 > region.Right);
        graph.View.SelectItem(stubs[^1]);
        _relatedShown.Should().Be(1);
    }

    [Fact]
    public void Failed_checks_mark_the_node_or_the_closed_node_around_it()
    {
        var (graph, _, _) = Open(Sample);
        Items(graph.View.Layout(true)).Where(i => i.HasFailedCheck).Select(i => i.Name).Should().Equal("Network", "Compute");
        var view = graph.View = graph.Views.Single(v => v.Name == "Compute");
        var group = Item(view, "EC2 instances");
        group.HasFailedCheck.Should().BeTrue();
        graph.Click(group);
        view.Layout(false);
        group.HasFailedCheck.Should().BeFalse();
        Item(view, "web").HasFailedCheck.Should().BeTrue();
    }

    [Fact]
    public void Empty_views_say_so()
    {
        var (graph, _, _) = Open(Sample[..3]);
        graph.Views.Select(v => (v.Name, v.IsEmpty)).Should().Equal(("Account", false), ("IAM", true), ("Network", false), ("Compute", true), ("Data", true), ("Logging", true));
        graph.Views[1].EmptyText.Should().Be("No IAM resources in this profile");
        graph.Views[3].EmptyText.Should().Be("No compute resources in this profile");
        graph.Views[3].Layout(true).Positions.Should().BeEmpty();
    }

    [Fact]
    public void Names_are_one_line_of_plain_text()
    {
        var (graph, _, _) = Open(new[] { Res("IAM user", "IAM", "a\r\nb\u2028c" + new string('x', 5000)) });
        var view = graph.View = graph.Views.Single(v => v.Name == "IAM");
        graph.Click(Item(view, "IAM users"));
        var name = Items(view.Layout(false)).Single(i => i.Resource != null).Name;
        name.Should().StartWith("a  b cx").And.HaveLength(501);
    }

    [Fact]
    public void Clicking_a_group_shows_what_is_inside_it_and_a_name_jumps_to_it()
    {
        var (graph, selection, index) = Open(Sample);
        var details = new CloudDetailsViewModel(selection, index, null) { GraphShown = true, OpenNode = graph.ShowNode };
        selection.Resource = index.Rows.Single(r => r.Name == "ann").Resource;
        graph.View = graph.Views.Single(v => v.Name == "Network");
        var group = Item(graph.View, "prod");
        group.ToggleCommand!.Execute(null);

        graph.View.SelectItem(Item(graph.View, "Subnets"));

        details.IsGroup.Should().BeTrue();
        details.HasResource.Should().BeFalse();
        (details.GroupName, details.GroupType, details.GroupHeading, details.GroupNote).Should().Be(("Subnets", "Network", "1 in Subnets", ""));
        details.GroupRows.Select(r => (r.Name, r.Note)).Should().Equal(("private", "Subnet"));
        Item(graph.View, "Subnets").IsSelected.Should().BeTrue();
        Items(graph.View.Layout(false)).Where(i => i.IsSelected).Should().HaveCount(1);
        graph.View.Links.Should().BeEmpty();

        details.GraphShown = false;
        details.IsGroup.Should().BeFalse("the other tabs show the resource");
        details.Name.Should().Be("ann");
        details.GraphShown = true;

        details.JumpNodeCommand.Execute(details.GroupRows.Single());
        details.IsGroup.Should().BeFalse();
        selection.Resource!.Name.Should().Be("private");
        Item(graph.View, "private").IsSelected.Should().BeTrue();
    }

    [Fact]
    public void The_account_view_and_nested_groups_list_their_groups_and_the_same_resource_can_be_picked_again()
    {
        var (graph, selection, index) = Open(Sample.Where(r => r.Name != "acct").ToArray());
        var details = new CloudDetailsViewModel(selection, index, null) { GraphShown = true, OpenNode = graph.ShowNode };
        graph.Click(Item(graph.View, "Network"));
        details.GroupType.Should().Be("Service");
        details.GroupRows.Select(r => (r.Name, r.Note)).Should().Equal(("prod", "VPC"));

        graph.Click(Item(graph.View, "prod"));
        details.Name.Should().Be("prod");
        graph.View.SelectItem(Item(graph.View, "Network"));
        details.IsGroup.Should().BeTrue();
        graph.Click(Item(graph.View, "prod"));
        details.IsGroup.Should().BeFalse("clicking the selected resource again ends the group");

        // the list of a service view is still there after another view was chosen
        graph.View.SelectItem(Item(graph.View, "Network"));
        graph.View = graph.Views.Single(v => v.Name == "Account");
        graph.Click(Item(graph.View, "IAM"));
        graph.View = graph.Views.Single(v => v.Name == "Compute");
        details.JumpNodeCommand.Execute(details.GroupRows.First());
        graph.View.Name.Should().Be("IAM");
        details.GroupType.Should().Be("IAM");
        Item(graph.View, "IAM roles").IsSelected.Should().BeTrue();
    }

    [Fact]
    public void A_group_of_5000_lists_the_first_200_and_says_so()
    {
        var (graph, selection, index) = Open(Enumerable.Range(0, 5000).Select(i => Res("IAM user", "IAM", "u" + i.ToString("0000"))).ToArray());
        var details = new CloudDetailsViewModel(selection, index, null) { GraphShown = true, OpenNode = graph.ShowNode };
        graph.View = graph.Views.Single(v => v.Name == "IAM");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        graph.View.SelectItem(Item(graph.View, "IAM users"));
        details.GroupHeading.Should().Be("5,000 in IAM users");
        details.GroupRows.Should().HaveCount(200);
        details.GroupNote.Should().Be("200 of 5,000");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }
}
