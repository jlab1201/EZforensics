using System.Diagnostics;
using EzForensics.Core.Cloud;
using EzForensics.Core.Processes;
using FluentAssertions;
using Xunit.Abstractions;

namespace EzForensics.Core.Tests;

public sealed class CloudGraphTests
{
    private readonly ITestOutputHelper _out;
    public CloudGraphTests(ITestOutputHelper output) => _out = output;

    private static readonly CloudSnapshot Demo = CloudTestData.DemoSnapshot();

    private static CloudResource Res(string service, string type, string id, string? parent = null, string account = "1") => new()
    {
        Provider = "X", Account = account, Region = "r1", Service = service, Type = type, NativeId = id, Arn = id, Name = id, ParentId = parent,
    };

    /// <summary>6 networks with 40 subnets each, 5,000 users, and enough else to make every view busy.</summary>
    private static CloudSnapshot Large()
    {
        var list = new List<CloudResource> { Res("Account", "Account", "acct") };
        for (var v = 0; v < 6; v++)
        {
            list.Add(Res("Network", "VPC", $"vpc{v}"));
            for (var g = 0; g < 30; g++) list.Add(Res("Network", "Security group", $"sg{v}-{g}", $"vpc{v}"));
            for (var s = 0; s < 40; s++)
            {
                list.Add(Res("Network", "Subnet", $"sub{v}-{s}", $"vpc{v}"));
                for (var i = 0; i < 5; i++) list.Add(Res("Compute", "EC2 instance", $"i{v}-{s}-{i}", $"sub{v}-{s}"));
            }
        }
        for (var i = 0; i < 5000; i++) list.Add(Res("IAM", "IAM user", $"user{i:0000}"));
        for (var i = 0; i < 300; i++) list.Add(Res("IAM", "IAM role", $"role{i:000}"));
        return new CloudSnapshot(list, Array.Empty<CloudRelation>());
    }

    // ------------------------------------------------------------ what sits where

    private static CloudGraphNode Child(CloudGraphNode n, string name) => n.Children.Single(c => c.Name == name);

    [Fact]
    public void One_view_per_service()
    {
        var g = CloudGraph.Build(Demo);
        g.Views.Take(6).Should().Equal("Account", "IAM", "Network", "Compute", "Data", "Logging");
        var account = g.Roots("Account").Should().ContainSingle().Which;
        account.Name.Should().Be("123456789012");
        account.Resource!.Type.Should().Be("AWS account");
        var scope = CloudHierarchy.Build(Demo).Single();
        account.Children.Select(c => (c.OpensView, c.Count)).Should().Equal(scope.Children.Select(c => ((string?)c.Label, c.Count)), "the counts are the Scope tree's");
        g.Roots("IAM").Single().Children.Select(c => c.Name).Should().Equal("IAM groups", "IAM policies", "IAM roles", "IAM users");
    }

    [Fact]
    public void Network_parts_sit_under_their_vpc_and_instances_under_their_subnet()
    {
        var vpc = Child(CloudGraph.Build(Demo).Roots("Network").Single(), "Prod");
        vpc.Resource!.Type.Should().Be("VPC");
        Child(vpc, "Security groups").Children.Should().HaveCount(8);
        var subnets = Child(vpc, "Subnets");
        subnets.Children.Should().HaveCount(4);
        subnets.Children.SelectMany(s => s.Children).Select(c => c.Resource!.Type).Distinct().Should().Contain("EC2 instance").And.NotContain("Security group");
        Child(Child(vpc, "Lambda functions"), Child(vpc, "Lambda functions").Children[0].Name).Service.Should().Be("Compute", "it keeps its own colour");
    }

    [Fact]
    public void Every_resource_is_in_its_own_view()
    {
        foreach (var s in new[] { Demo, Large() })
        {
            var g = CloudGraph.Build(s);
            foreach (var r in s.Resources) g.Find(r.Service, r.Id)!.Resource.Should().BeSameAs(r);
        }
    }

    [Fact]
    public void Damaged_parents_do_not_stop_the_graph()
    {
        var g = CloudGraph.Build(new CloudSnapshot(new[]
        {
            Res("Network", "Subnet", "a", "b"), Res("Network", "Subnet", "b", "a"), Res("Network", "Subnet", "self", "self"), Res("Network", "Subnet", "lost", "gone"),
        }, Array.Empty<CloudRelation>()));
        g.Find("Network", "lost").Should().NotBeNull();
        g.Find("Network", "a").Should().BeNull();
    }

    [Fact]
    public void Each_account_is_its_own_root()
    {
        var g = CloudGraph.Build(new CloudSnapshot(new[] { Res("IAM", "IAM user", "a", account: "1"), Res("IAM", "IAM user", "b", account: "2"), Res("Data", "S3 bucket", "c", account: "2") },
            Array.Empty<CloudRelation>()));
        g.Roots("IAM").Select(r => r.Name).Should().Equal("IAM · 1", "IAM · 2");
        g.Roots("Data").Select(r => r.Name).Should().Equal("Data · 2");
        g.Roots("Compute").Should().BeEmpty();
        var open = Everything(g, "IAM");
        CheckLayout(CloudGraphLayout.Compute(g, "IAM", open));
    }

    // ------------------------------------------------------------ expanding

    [Fact]
    public void A_long_group_shows_200_and_show_more_adds_the_next_200()
    {
        var g = CloudGraph.Build(Large());
        var users = Child(g.Roots("IAM").Single(), "IAM users");
        var open = new CloudGraphExpansion(g);
        open.Open(users);
        open.Shown(users).Should().HaveCount(201);
        open.Shown(users)[^1].Kind.Should().Be(CloudGraphKind.More);
        open.Shown(users)[^1].Parent.Should().BeSameAs(users);
        open.ShowMore(users);
        open.Shown(users).Should().HaveCount(401);
        for (var i = 0; i < 30; i++) open.ShowMore(users);
        open.Shown(users).Should().Equal(users.Children, "all are shown, so there is nothing more");
    }

    [Fact]
    public void Reveal_opens_the_parents_and_never_moves_what_was_shown()
    {
        var g = CloudGraph.Build(Large());
        var open = new CloudGraphExpansion(g);
        var target = g.Find("IAM", "user4321")!;
        open.Reveal(target);
        var users = target.Parent!;
        open.Shown(users).Should().HaveCount(202).And.Contain(target);
        var before = CloudGraphLayout.Compute(g, "IAM", open);
        open.ShowMore(users);
        open.Shown(users).Should().HaveCount(402).And.OnlyHaveUniqueItems();
        var after = CloudGraphLayout.Compute(g, "IAM", open);
        foreach (var (node, at) in before.Positions.Where(p => p.Key.Kind != CloudGraphKind.More)) after.Positions[node].Should().Be(at);
        while (open.Shown(users)[^1].Kind == CloudGraphKind.More) open.ShowMore(users);
        open.Shown(users).Should().BeEquivalentTo(users.Children);
    }

    [Fact]
    public void Closing_a_node_keeps_what_was_open_inside_it()
    {
        var g = CloudGraph.Build(Demo);
        var root = g.Roots("Network").Single();
        var open = new CloudGraphExpansion(g);
        open.IsOpen(root).Should().BeTrue("a view starts with its first level");
        var vpc = Child(root, "Prod");
        open.IsOpen(vpc).Should().BeFalse("groups start collapsed");
        open.Open(vpc);
        open.Open(Child(vpc, "Subnets"));
        var count = CloudGraphLayout.Compute(g, "Network", open).Positions.Count;
        open.Close(vpc);
        CloudGraphLayout.Compute(g, "Network", open).Positions.Should().HaveCountLessThan(count);
        open.Open(vpc);
        CloudGraphLayout.Compute(g, "Network", open).Positions.Should().HaveCount(count);
    }

    // ------------------------------------------------------------ the layout

    [Fact]
    public void A_parent_is_on_its_first_childs_row_one_column_before_it()
    {
        var g = CloudGraph.Build(Demo);
        foreach (var view in g.Views)
        {
            var r = CloudGraphLayout.Compute(g, view, Everything(g, view));
            foreach (var kids in r.Edges.GroupBy(e => e.Parent))
            {
                var at = r.Positions[kids.Key];
                r.Positions[kids.First().Child].Should().Be(new TreeLayoutPoint(at.X + 164, at.Y));
                kids.Select(k => r.Positions[k.Child].X).Distinct().Should().Equal(at.X + 164);
                kids.Zip(kids.Skip(1), (a, b) => r.Positions[b.Child].Y - r.Positions[a.Child].Y).Where(d => d < 110).Should().BeEmpty();
            }
        }
    }

    [Fact]
    public void No_overlap_in_any_expand_state_of_the_demo_account()
    {
        var g = CloudGraph.Build(Demo);
        foreach (var view in g.Views)
        {
            var can = All(g, view).Where(n => n.Children.Count > 0).ToList();
            can.Count.Should().BeLessThan(20, "every state is walked");
            var seen = new HashSet<string>();
            for (var bits = 0; bits < 1 << can.Count; bits++)
            {
                var open = new CloudGraphExpansion(g);
                for (var i = 0; i < can.Count; i++) if ((bits >> i & 1) == 1) open.Open(can[i]); else open.Close(can[i]);
                // a node inside a closed one makes no other picture
                if (Enumerable.Range(0, can.Count).Any(i => (bits >> i & 1) == 1 && can[i].Parent is { } p && !open.IsOpen(p))) continue;
                seen.Add(string.Join(',', bits));
                CheckLayout(CloudGraphLayout.Compute(g, view, open));
            }
            _out.WriteLine($"{view}: {can.Count} nodes that open, {seen.Count} states");
        }
    }

    [Fact]
    public void No_overlap_in_a_large_account()
    {
        var g = CloudGraph.Build(Large());
        foreach (var view in g.Views)
        {
            var root = g.Roots(view).FirstOrDefault();
            if (root == null) continue;
            CheckLayout(CloudGraphLayout.Compute(g, view, Everything(g, view)));
            foreach (var a in root.Children)
            {
                var open = new CloudGraphExpansion(g);
                open.Open(a);
                CheckLayout(CloudGraphLayout.Compute(g, view, open));
                foreach (var b in a.Children.Where(c => c.Children.Count > 0).Take(3).Concat(root.Children))
                {
                    open = new CloudGraphExpansion(g);
                    open.Open(a);
                    open.Open(b);
                    CheckLayout(CloudGraphLayout.Compute(g, view, open));
                }
            }
        }
    }

    [Fact]
    public void Large_profiles_are_quick()
    {
        var list = Large().Resources.Concat(Enumerable.Range(0, 43_000).Select(i => Res("Data", "S3 bucket", "b" + i))).ToList();
        var watch = Stopwatch.StartNew();
        var g = CloudGraph.Build(new CloudSnapshot(list, Array.Empty<CloudRelation>()));
        var build = watch.Elapsed;
        var open = new CloudGraphExpansion(g);
        var users = Child(g.Roots("IAM").Single(), "IAM users");
        watch.Restart();
        open.Open(users);
        CloudGraphLayout.Compute(g, "IAM", open);
        var expand = watch.Elapsed;
        watch.Restart();
        open.Reveal(g.Find("IAM", "user4999")!);
        CloudGraphLayout.Compute(g, "IAM", open);
        _out.WriteLine($"{list.Count:N0} resources: build {build.TotalMilliseconds:0} ms, expand 5,000 {expand.TotalMilliseconds:0.0} ms, reveal {watch.Elapsed.TotalMilliseconds:0.0} ms");
        build.Should().BeLessThan(TimeSpan.FromSeconds(10));
        expand.Should().BeLessThan(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void A_cancelled_build_stops()
    {
        var act = () => CloudGraph.Build(Demo, new CancellationToken(true));
        act.Should().Throw<OperationCanceledException>();
    }

    private static IEnumerable<CloudGraphNode> All(CloudGraph g, string view)
    {
        var todo = new Stack<CloudGraphNode>(g.Roots(view));
        while (todo.TryPop(out var n)) { yield return n; foreach (var c in n.Children) todo.Push(c); }
    }

    private static CloudGraphExpansion Everything(CloudGraph g, string view)
    {
        var open = new CloudGraphExpansion(g);
        foreach (var n in All(g, view)) open.Open(n);
        return open;
    }

    // ------------------------------------------------------------ geometry, in layout units

    private readonly record struct P(double X, double Y);
    private static readonly double Cos = Math.Cos(Math.PI / 9), Sin = Math.Sin(Math.PI / 9);

    /// <summary>A box drawn upright on screen next to a node, seen on the floor.</summary>
    private static P[] Floor(TreeLayoutPoint at, double left, double top, double right, double bottom) =>
        new[] { (left, top), (right, top), (right, bottom), (left, bottom) }
            .Select(c => new P(at.X + (c.Item2 / Sin + c.Item1 / Cos) / 2, at.Y + (c.Item2 / Sin - c.Item1 / Cos) / 2)).ToArray();

    private static P[][] Shapes(TreeLayoutPoint at) => new[]
    {
        Floor(at, -CloudGraphLayout.DiamondLeft, -CloudGraphLayout.DiamondLeft, CloudGraphLayout.DiamondLeft, CloudGraphLayout.DiamondBottom),
        Floor(at, CloudGraphLayout.LabelLeft, -CloudGraphLayout.LabelHalfHeight, CloudGraphLayout.LabelRight, CloudGraphLayout.LabelHalfHeight),
    };

    private static P[] Box(double x0, double y0, double x1, double y1) => new[] { new P(x0, y0), new P(x1, y0), new P(x1, y1), new P(x0, y1) };

    /// <summary>Convex shapes overlap unless some edge separates them.</summary>
    private static bool Overlap(P[] a, P[] b)
    {
        foreach (var s in new[] { a, b })
            for (var i = 0; i < s.Length; i++)
            {
                var (p, q) = (s[i], s[(i + 1) % s.Length]);
                var (nx, ny) = (q.Y - p.Y, p.X - q.X);
                if (nx == 0 && ny == 0) continue;
                double Min(P[] c) => c.Min(v => v.X * nx + v.Y * ny);
                double Max(P[] c) => c.Max(v => v.X * nx + v.Y * ny);
                var slack = 1e-6 * Math.Sqrt(nx * nx + ny * ny);
                if (Max(a) <= Min(b) + slack || Max(b) <= Min(a) + slack) return false;
            }
        return true;
    }

    private static bool Inside(P[] shape, CloudGraphRegion r) => shape.All(p => p.X >= r.X && p.X <= r.Right && p.Y >= r.Y && p.Y <= r.Bottom);

    private static CloudGraphNode? Top(CloudGraphNode n)
    {
        while (n.Parent is { Parent: not null }) n = n.Parent;
        return n.Parent == null ? null : n;
    }

    private static void CheckLayout(CloudGraphResult r)
    {
        for (var i = 0; i < r.Regions.Count; i++)
            for (var j = i + 1; j < r.Regions.Count; j++)
            {
                var (a, b) = (r.Regions[i], r.Regions[j]);
                (b.Y - a.Bottom >= 50 || a.Y - b.Bottom >= 50).Should().BeTrue($"regions {a.Node.Name} and {b.Node.Name} are 50 apart");
            }

        // only nodes near each other can touch, so the large account does not compare every pair
        var nodes = r.Positions.OrderBy(p => p.Value.Y).Select(p => (Node: p.Key, At: p.Value, Shapes: Shapes(p.Value))).ToList();
        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = i + 1; j < nodes.Count && nodes[j].At.Y - nodes[i].At.Y < 400; j++)
                if (nodes[i].Shapes.Any(a => nodes[j].Shapes.Any(b => Overlap(a, b)))) Assert.Fail($"{nodes[i].Node.Name} runs into {nodes[j].Node.Name}");
            foreach (var region in r.Regions)
            {
                var rect = Box(region.X, region.Y, region.Right, region.Bottom);
                if (Top(nodes[i].Node) == region.Node) { if (!nodes[i].Shapes.All(s => Inside(s, region))) Assert.Fail($"{nodes[i].Node.Name} sticks out of {region.Node.Name}"); }
                else if (nodes[i].Shapes.Any(s => Overlap(s, rect))) Assert.Fail($"{nodes[i].Node.Name} runs into region {region.Node.Name}");
            }
        }

        foreach (var (parent, child) in r.Edges)
        {
            var (a, b) = (r.Positions[parent], r.Positions[child]);
            var lane = a.X + CloudGraphLayout.ColumnStep / 2;
            (b.X > lane && b.Y >= a.Y).Should().BeTrue("the line goes along one floor direction, then the other");
            var line = new[] { Box(a.X, a.Y, lane, a.Y), Box(lane, a.Y, lane, b.Y), Box(lane, b.Y, b.X, b.Y) };
            foreach (var region in r.Regions.Where(x => x.Node != Top(child)))
                if (line.Any(s => Overlap(s, Box(region.X, region.Y, region.Right, region.Bottom)))) Assert.Fail($"the line to {child.Name} crosses region {region.Node.Name}");
            foreach (var n in nodes.Where(n => n.Node != parent && n.Node != child && n.At.Y > a.Y - 400 && n.At.Y < b.Y + 400))
                if (n.Shapes.Any(s => line.Any(l => Overlap(s, l))) && !r.Edges.Any(e => e.Parent == parent && e.Child == n.Node)) Assert.Fail($"the line to {child.Name} runs through {n.Node.Name}");
        }
    }
}
