using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using EzForensics.App.Controls;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.App.Views.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Settings;
using FluentAssertions;
using Xunit.Abstractions;

namespace EzForensics.App.Tests;

/// <summary>Renders the graph views in light and dark, without binding errors, and checks what is really drawn: label sizes, camera and region names.</summary>
[Collection("WpfApp")]
public sealed class CloudGraphSmokeTests
{
    private readonly ITestOutputHelper _out;
    public CloudGraphSmokeTests(ITestOutputHelper output) => _out = output;

    private static IEnumerable<DependencyObject> Tree(DependencyObject root)
    {
        yield return root;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var d in Tree(VisualTreeHelper.GetChild(root, i))) yield return d;
    }

    private static List<ContentPresenter> Nodes(DependencyObject root) => Tree(root).OfType<ContentPresenter>().Where(p => p.Content is CloudGraphItem && p.Width == GraphCanvas.NodeWidth).ToList();

    private static void Arrange(FrameworkElement e, double width = 1000, double height = 700)
    {
        e.Measure(new Size(width, height));
        e.Arrange(new Rect(0, 0, width, height));
        e.UpdateLayout();
    }

    private void OnSta(Action<CloudViewModel, CloudProfileViewModel> test)
    {
        var dir = Path.Combine(Path.GetTempPath(), "ezf-cloudgraph-" + Guid.NewGuid().ToString("N")[..8]);
        Exception? failure = null;
        var listener = new CloudViewSmokeTests.Collector();
        var t = UiThread.Create(() =>
        {
            var previous = AppServices.Current;
            try
            {
                if (Application.Current == null) CloudViewSmokeTests.NewAppWithoutStartup();
                SynchronizationContext.SetSynchronizationContext(null);
                var s = new AppServices(new JsonSettingsStore(Path.Combine(dir, "settings.json")), new AppSettings { CaseRoot = dir, MaxParallel = 1 });
                AppServices.Current = s;
                var caseDir = Path.Combine(dir, "case");
                Directory.CreateDirectory(caseDir);
                var preview = CloudImport.InspectAsync(CloudViewModelTests.TestData("cloudmapper-demo"), "123456789012", default).GetAwaiter().GetResult();
                s.Queue.Enqueue(CloudImport.CreateJob(preview, "Prod account", caseDir), caseDir);
                s.Queue.WhenAllAsync().GetAwaiter().GetResult();
                var page = new CloudViewModel(() => caseDir);
                page.RefreshAsync().GetAwaiter().GetResult();
                page.OpenCommand.Execute(page.Rows.Single());
                page.Opened!.Loading.GetAwaiter().GetResult();
                PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                test(page, page.Opened);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                AppServices.Current = previous;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (failure != null) throw new Exception("Graph render failed: " + failure, failure);
        listener.Lines.Should().BeEmpty("binding errors: " + string.Join("\n", listener.Lines));
    }

    private static void OpenAll(CloudGraphView view)
    {
        for (var more = true; more;)
        {
            more = false;
            foreach (var item in view.Layout(false).Positions.Keys.Cast<CloudGraphItem>().Where(i => i is { CanOpen: true, IsExpanded: false }).ToList())
            {
                item.ToggleCommand!.Execute(null);
                more = true;
            }
        }
    }

    [Fact]
    public void Graph_tab_renders() => OnSta((page, open) =>
    {
        var graph = open.Graph!;
        CloudGraphView View(string name) => graph.Views.Single(v => v.Name == name);
        foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
        {
            ThemeManager.Apply(theme);
            var suffix = theme.ToString().ToLowerInvariant();
            void Shot(string name) => CloudViewSmokeTests.Render(new CloudView { DataContext = page }, 1352, 800, $"graph-{name}-{suffix}");
            open.Selection.Resource = null;
            open.SelectedTab = 1;
            foreach (var v in graph.Views)
            {
                graph.View = v;
                v.Camera = null;
                Shot(v.Name.ToLowerInvariant());
            }
            foreach (var name in new[] { "Network", "IAM", "Data" })
            {
                graph.View = View(name);
                OpenAll(graph.View);
                graph.View.Camera = null;
                Shot(name.ToLowerInvariant() + "-open");
            }
            graph.View = View("Network");
            var fitted = graph.View.Camera!.Value;
            open.Selection.Resource = open.Resources!.Rows.Single(r => r.Name == "Web1").Resource;
            graph.View.Camera = null;
            Shot("selected");
            graph.View.Camera = new GraphCamera(1, fitted.X, fitted.Y);
            open.Selection.Resource = open.Resources.Rows.First(r => r.Type == "Load balancer").Resource;
            Shot("selected-lb");
            graph.View = View("Compute");
            open.Selection.Resource = open.Resources.Rows.First(r => r.Type == "Lambda function").Resource;
            Shot("selected-elsewhere");
            graph.View = View("IAM");
            open.Selection.Resource = open.Resources.Rows.First(r => r.Type == "IAM policy").Resource;
            Shot("selected-iam");
            graph.View.Camera = new GraphCamera(0.3, 700, 150);
            Shot("far-iam");
            graph.View = View("Network");
            graph.View.Camera = new GraphCamera(0.2, 700, 150);
            Shot("far-network");

            var some = Enumerable.Range(0, 4).SelectMany(v => Enumerable.Range(0, 12).Select(i => CloudResourcesViewModelTests.Res("Subnet", "Network", $"subnet with a rather long name {v}-{i}", "vpc-" + v))
                .Prepend(CloudResourcesViewModelTests.Res("VPC", "Network", "vpc-" + v))).ToList();
            var small = new CloudGraphViewModel(CloudProfileIndex.Build(CloudResourcesViewModelTests.Make(some), default), new CloudSelection(), () => { });
            small.View = small.Views.Single(v => v.Name == "Network");
            OpenAll(small.View);
            CloudViewSmokeTests.Render(new CloudGraphPane { DataContext = small }, 1000, 700, "graph-vpcs-" + suffix);
            small.View = small.Views.Single(v => v.Name == "Compute");
            CloudViewSmokeTests.Render(new CloudGraphPane { DataContext = small }, 1000, 300, "graph-nothing-" + suffix);
            foreach (var v in graph.Views) foreach (var i in v.Layout(false).Positions.Keys.Cast<CloudGraphItem>().Where(i => i.IsExpanded && i.Node!.Parent != null).ToList()) i.ToggleCommand!.Execute(null);
        }
    });

    [Fact]
    public void Expanding_never_moves_the_camera_and_labels_fit_the_layout() => OnSta((_, open) =>
    {
        var graph = open.Graph!;
        graph.IsShown = true;
        var pane = new CloudGraphPane { DataContext = graph };
        Arrange(pane);
        var canvas = CloudViewSmokeTests.Find<CloudGraphCanvas>(pane)!;
        var wide = 0;
        foreach (var view in graph.Views)
        {
            graph.View = view;
            Arrange(pane);
            for (var step = 0; ; step++)
            {
                var next = view.Layout(false).Positions.Keys.Cast<CloudGraphItem>().FirstOrDefault(i => i is { CanOpen: true, IsExpanded: false });
                if (next == null) break;
                Point Of(CloudGraphItem i) { var p = Nodes(canvas).Single(n => n.Content == i); return new Point(Canvas.GetLeft(p), Canvas.GetTop(p)); }
                var (camera, at) = (view.Camera, Of(next));
                view.SelectItem(next);
                Arrange(pane);
                next.IsExpanded.Should().BeTrue();
                view.Camera.Should().Be(camera, "the camera stays");
                Of(next).Should().Be(at, "the clicked node stays under the mouse");
            }
            foreach (var node in Nodes(canvas))
            {
                var label = Tree(node).OfType<DockPanel>().First();
                var box = label.TransformToAncestor(node).TransformBounds(new Rect(label.RenderSize));
                box.Left.Should().BeGreaterThanOrEqualTo(GraphCanvas.DiamondCenterX + CloudGraphLayout.LabelLeft);
                box.Right.Should().BeLessThanOrEqualTo(GraphCanvas.DiamondCenterX + CloudGraphLayout.LabelRight);
                box.Top.Should().BeGreaterThanOrEqualTo(GraphCanvas.DiamondCenterY - CloudGraphLayout.LabelHalfHeight);
                box.Bottom.Should().BeLessThanOrEqualTo(GraphCanvas.DiamondCenterY + CloudGraphLayout.LabelHalfHeight);
                if (box.Right > GraphCanvas.DiamondCenterX + CloudGraphLayout.LabelRight - 4) wide++;
                foreach (var shape in Tree(node).OfType<System.Windows.Shapes.Ellipse>().Cast<FrameworkElement>().Concat(Tree(node).OfType<System.Windows.Shapes.Path>()).Where(e => e.IsVisible || e.RenderSize.Width > 0))
                {
                    var b = shape.TransformToAncestor(node).TransformBounds(new Rect(shape.RenderSize));
                    b.Left.Should().BeGreaterThanOrEqualTo(GraphCanvas.DiamondCenterX - CloudGraphLayout.DiamondLeft);
                    b.Bottom.Should().BeLessThanOrEqualTo(GraphCanvas.DiamondCenterY + CloudGraphLayout.DiamondBottom);
                }
            }
        }
        wide.Should().BePositive("a long name uses the whole width, so the limit was really tested");
    });

    [Fact]
    public void Each_view_keeps_its_camera_and_a_picked_resource_is_in_sight() => OnSta((_, open) =>
    {
        var graph = open.Graph!;
        // picked in the table before the graph was ever on screen
        open.Selection.Resource = open.Resources!.Rows.Single(r => r.Name == "Web1").Resource;
        open.SelectedTab = 1;
        graph.View.Name.Should().Be("Compute");
        var pane = new CloudGraphPane { DataContext = graph };
        Arrange(pane);
        var canvas = CloudViewSmokeTests.Find<CloudGraphCanvas>(pane)!;

        void InSight()
        {
            Arrange(pane);
            var node = Nodes(canvas).Single(n => ((CloudGraphItem)n.Content).IsSelected);
            var box = node.TransformToAncestor(canvas).TransformBounds(new Rect(0, 0, node.Width, node.Height));
            new Rect(0, 0, canvas.ActualWidth, canvas.ActualHeight).Contains(box).Should().BeTrue();
        }
        InSight();

        canvas.Zoom = 1.3;
        var camera = graph.View.Camera;
        graph.View = graph.Views.Single(v => v.Name == "Network");
        Arrange(pane);
        graph.View.Camera.Should().NotBe(camera);
        graph.View = graph.Views.Single(v => v.Name == "Compute");
        Arrange(pane);
        graph.View.Camera.Should().Be(camera);
        canvas.Zoom.Should().Be(1.3);

        // a page that is built again looks where the last one did
        pane = new CloudGraphPane { DataContext = graph };
        Arrange(pane);
        graph.View.Camera.Should().Be(camera);
        canvas.GraphSource.Should().BeNull("a page that was left no longer answers");
        canvas = CloudViewSmokeTests.Find<CloudGraphCanvas>(pane)!;

        open.Selection.Resource = open.Resources.Rows.First(r => r.Type == "Security group").Resource;
        graph.View.Name.Should().Be("Network");
        InSight();
        canvas.Zoom.Should().BeGreaterThanOrEqualTo(0.8, "its name can be read");
    });

    [Fact]
    public void Far_out_only_the_region_names_show() => OnSta((_, open) =>
    {
        var graph = open.Graph!;
        graph.View = graph.Views.Single(v => v.Name == "IAM");
        OpenAll(graph.View);
        var pane = new CloudGraphPane { DataContext = graph };
        Arrange(pane);
        var canvas = CloudViewSmokeTests.Find<CloudGraphCanvas>(pane)!;
        bool Shown(DependencyObject? d)
        {
            for (; d != null && d != canvas; d = VisualTreeHelper.GetParent(d)) if (d is UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }
        List<string> Texts() => Tree(canvas).OfType<TextBlock>().Where(t => Shown(t) && t.Text.Length > 1).Select(t => t.Text).ToList();
        canvas.Zoom = 1;
        Arrange(pane);
        Texts().Should().Contain("bad_role").And.HaveCountGreaterThan(10);
        canvas.Zoom = 0.3;
        Arrange(pane);
        Texts().Should().BeEquivalentTo("IAM groups", "IAM policies", "IAM roles", "IAM users");
        canvas.Zoom = GraphCanvas.MinZoom;
        Arrange(pane);
        Texts().Should().NotBeEmpty();
        canvas.Zoom = 1;
        Arrange(pane);
        Texts().Should().Contain("bad_role");
    });

    [Fact]
    public void A_group_of_5000_opens_without_a_stall() => OnSta((_, open) =>
    {
        var many = Enumerable.Range(0, 50_000).Select(i => CloudResourcesViewModelTests.Res(i < 5000 ? "IAM user" : "S3 bucket", i < 5000 ? "IAM" : "Data", "item-" + i)).ToList();
        var watch = Stopwatch.StartNew();
        var index = CloudProfileIndex.Build(CloudResourcesViewModelTests.Make(many), default);
        _out.WriteLine($"index and graph of 50,000: {watch.ElapsedMilliseconds} ms, off the UI thread");
        var graph = new CloudGraphViewModel(index, open.Selection, () => { }) { IsShown = true };
        graph.View = graph.Views.Single(v => v.Name == "IAM");
        var pane = new CloudGraphPane { DataContext = graph };
        Arrange(pane);
        CloudGraphItem Get(Func<CloudGraphItem, bool> which) => graph.View.Layout(false).Positions.Keys.Cast<CloudGraphItem>().First(which);
        long Time(string what, Action act)
        {
            watch.Restart();
            act();
            Arrange(pane);
            _out.WriteLine($"{what}: {watch.ElapsedMilliseconds} ms, {Nodes(pane).Count} nodes");
            return watch.ElapsedMilliseconds;
        }
        var slowest = Time("open 5,000 users", () => graph.View.SelectItem(Get(i => i.Name == "IAM users")));
        Nodes(pane).Should().HaveCount(203, "the service, the group, 200 users and Show more");
        for (var i = 0; i < 4; i++) slowest = Math.Max(slowest, Time("Show more", () => graph.View.SelectItem(Get(x => x.Name == "Show more"))));
        Nodes(pane).Should().HaveCount(1003);
        slowest = Math.Max(slowest, Time("pick user 4,900", () => open.Selection.Resource = many[4900]));
        slowest = Math.Max(slowest, Time("select in the graph", () => graph.View.SelectItem(Get(i => i.Name == "item-10"))));
        slowest.Should().BeLessThan(5000);
    });

    [Fact]
    public void Far_out_the_selected_node_and_the_far_ends_of_its_links_keep_their_names() => OnSta((_, open) =>
    {
        var graph = open.Graph!;
        open.SelectedTab = 1;
        open.Selection.Resource = open.Resources!.Rows.Single(r => r.Name == "Web1").Resource;
        var pane = new CloudGraphPane { DataContext = graph };
        Arrange(pane);
        var canvas = CloudViewSmokeTests.Find<CloudGraphCanvas>(pane)!;
        var view = graph.View;
        var linked = view.Layout(false).Positions.Keys.Cast<CloudGraphItem>().Where(i => i.IsStub).Select(i => i.Name).ToList();
        linked.Should().NotBeEmpty("Web1 has related resources in other views");

        bool Shown(DependencyObject? d)
        {
            for (; d != null && d != canvas; d = VisualTreeHelper.GetParent(d)) if (d is UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }
        List<FrameworkElement> Marked(string id) => Tree(canvas).OfType<FrameworkElement>().Where(e => AutomationProperties.GetAutomationId(e).StartsWith(id) && Shown(e)).ToList();
        List<string> Kept() => Marked("Cloud.Graph.KeptName.").Cast<TextBlock>().Select(t => t.Text).ToList();

        foreach (var zoom in new[] { 0.4, GraphCanvas.MinZoom })
        {
            canvas.Zoom = zoom;
            Arrange(pane);
            Kept().Should().Contain("Web1").And.Contain(linked);
            Marked("Cloud.Graph.SelectedMark").Should().ContainSingle();
            var boxes = Marked("Cloud.Graph.KeptName.").Select(t => t.TransformToAncestor(canvas).TransformBounds(new Rect(t.RenderSize))).ToList();
            boxes.Should().OnlyContain(b => b.Height >= 12, "they keep their size on screen");
            for (var i = 0; i < boxes.Count; i++)
                for (var j = i + 1; j < boxes.Count; j++) boxes[i].IntersectsWith(boxes[j]).Should().BeFalse();
        }

        canvas.Zoom = 1;
        Arrange(pane);
        Kept().Should().BeEmpty("close up the nodes have their names");
        Marked("Cloud.Graph.SelectedMark").Should().BeEmpty();
    });
}
