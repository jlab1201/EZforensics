using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.Core.Processes;

namespace EzForensics.App.Controls;

/// <summary>
/// A <see cref="GraphCanvas"/> of <see cref="CloudGraphView"/>s: adds the dashed related links, a camera per view, and far out the names of the regions,
/// of the selected node and of the far ends of its links.
/// </summary>
public sealed class CloudGraphCanvas : GraphCanvas
{
    /// <summary>Inherited by the nodes: true when zoomed so far out that only the region names are shown.</summary>
    public static readonly DependencyProperty IsFarProperty = DependencyProperty.RegisterAttached("IsFar", typeof(bool), typeof(CloudGraphCanvas),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetIsFar(DependencyObject d) => (bool)d.GetValue(IsFarProperty);
    public static void SetIsFar(DependencyObject d, bool value) => d.SetValue(IsFarProperty, value);

    /// <summary>The names are 10 px high from here on, as in the process tree after a jump.</summary>
    private const double ReadableZoom = 0.8;
    private const double LinkThickness = 1.6, MinLinkPx = 1.2, LinkCorner = 12;
    /// <summary>Links run halfway between two rows and beside a column, where no diamond is.</summary>
    private const double LinkRow = 55, LinkColumn = 41;
    /// <summary>The ring of the selected node, in screen px.</summary>
    private const double MarkSize = 26;
    private const int MaxNudges = 12;

    private readonly System.Windows.Shapes.Path _links = new() { IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 4, 3 } };
    private readonly Canvas _names = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly List<(Border Label, Point Center, double Area)> _regionNames = new();
    /// <summary>The selected node first. The mark is its ring, null for the others.</summary>
    private readonly List<(Border Label, FrameworkElement? Mark, Point Center)> _keptNames = new();
    private readonly ScaleTransform _nameScale = new(1, 1);
    private double _namesZoom;
    private bool _switching;

    public CloudGraphCanvas()
    {
        _links.SetResourceReference(Shape.StrokeProperty, "Brush.ProcessTree.Trail");
        AddUnderNodes(_links);
        AddOverNodes(_names);
        // after the base's own handler, which fits a view that has not been shown before
        SizeChanged += (_, _) => CenterPending();
    }

    private CloudGraphView? View => GraphSource as CloudGraphView;

    protected override bool FitRegionsAndLines => true;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.Property != GraphSourceProperty) { base.OnPropertyChanged(e); return; }
        if (e.OldValue is CloudGraphView old)
        {
            old.CenterRequested -= OnCenterRequested;
            old.TakenOver -= Release;
        }
        (e.NewValue as CloudGraphView)?.TakeOver();
        // the new view is laid out under the old camera first: that is not where it looked
        _switching = true;
        try { base.OnPropertyChanged(e); }
        finally { _switching = false; }
        if (View is not { } view) return;
        view.CenterRequested += OnCenterRequested;
        view.TakenOver += Release;
        if (view.Camera is { } camera) Restore(camera);
        else Fit();
        CenterPending();
    }

    /// <summary>The view outlives its page: an old canvas would go on writing its camera into it.</summary>
    private void Release() => BindingOperations.ClearBinding(this, GraphSourceProperty);

    private void OnCenterRequested(object item) => CenterPending();

    private void CenterPending()
    {
        if (ActualWidth <= 0 || View is not { PendingCenter: { } item } view) return;
        view.PendingCenter = null;
        Zoom = Math.Max(Zoom, ReadableZoom);
        CenterOn(item);
    }

    protected override void OnLaidOut(GraphScene? scene)
    {
        base.OnLaidOut(scene);
        _links.Data = scene == null || View is not { Links.Count: > 0 } view ? null : BuildLinks(view.Links);

        _names.Children.Clear();
        _regionNames.Clear();
        _keptNames.Clear();
        _namesZoom = 0;
        if (scene == null || View == null) return;
        foreach (var (item, at) in View.Marked) AddKeptName(item, Project(at.X, at.Y));
        foreach (var (name, area) in View.RegionNames)
        {
            var text = new TextBlock { Text = name, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
            text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
            AutomationProperties.SetAutomationId(text, "Cloud.Graph.RegionName." + _regionNames.Count);
            var label = new Border { Child = text, CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 2, 7, 3), RenderTransform = _nameScale };
            label.SetResourceReference(Border.BackgroundProperty, "Brush.Surface");
            _names.Children.Add(label);
            _regionNames.Add((label, Project(area.X + area.Width / 2, area.Y + area.Height / 2), area.Width * area.Height));
        }
    }

    private void AddKeptName(CloudGraphItem item, Point center)
    {
        var text = new TextBlock { Text = item.Name, MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold };
        text.SetResourceReference(TextBlock.ForegroundProperty, item.IsSelected ? "Brush.AccentText" : "Brush.Text");
        AutomationProperties.SetAutomationId(text, "Cloud.Graph.KeptName." + _keptNames.Count);
        var label = new Border { Child = text, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(7, 0, 7, 2), RenderTransform = _nameScale };
        label.SetResourceReference(Border.BackgroundProperty, item.IsSelected ? "Brush.Accent" : "Brush.Surface");
        label.SetResourceReference(Border.BorderBrushProperty, item.IsSelected ? "Brush.Accent" : item.IsStub ? "Brush.ProcessTree.Trail" : "Brush.BorderStrong");
        Ellipse? mark = null;
        if (item.IsSelected)
        {
            mark = new Ellipse { Width = MarkSize, Height = MarkSize, StrokeThickness = 2.5, RenderTransform = _nameScale };
            mark.SetResourceReference(Shape.StrokeProperty, "Brush.Accent");
            AutomationProperties.SetAutomationId(mark, "Cloud.Graph.SelectedMark");
            _names.Children.Add(mark);
        }
        _names.Children.Add(label);
        _keptNames.Add((label, mark, center));
    }

    protected override void OnViewChanged(double zoom, double far)
    {
        _links.StrokeThickness = Math.Max(LinkThickness, MinLinkPx / zoom);
        // the base stops node clicks at the same point, so a node with a name is one that can be clicked
        var isFar = far > 0.5;
        if (GetIsFar(NodeLayer) != isFar) SetIsFar(NodeLayer, isFar);
        _names.Visibility = isFar ? Visibility.Visible : Visibility.Collapsed;
        if (isFar && _namesZoom != zoom) PlaceNames(zoom);
        if (!_switching && ActualWidth > 0 && View is { } view) view.Camera = Camera;
    }

    /// <summary>
    /// The names keep their size on screen. A kept name moves down past the ones before it (and goes when there is no room near its node);
    /// of two region names that would touch, the larger region keeps its name.
    /// </summary>
    private void PlaceNames(double zoom)
    {
        _namesZoom = zoom;
        _nameScale.ScaleX = _nameScale.ScaleY = 1 / zoom;
        var taken = new List<Rect>();
        foreach (var (label, mark, center) in _keptNames)
        {
            double x = center.X * zoom, y = center.Y * zoom;
            if (mark != null)
            {
                Canvas.SetLeft(mark, (x - MarkSize / 2) / zoom);
                Canvas.SetTop(mark, (y - MarkSize / 2) / zoom);
                taken.Add(new Rect(x - MarkSize / 2, y - MarkSize / 2, MarkSize, MarkSize));
            }
            label.Visibility = Visibility.Visible;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var box = new Rect(new Point(x + MarkSize / 2 + 1, y - label.DesiredSize.Height / 2), label.DesiredSize);
            var tries = 0;
            for (; tries < MaxNudges && taken.FirstOrDefault(box.IntersectsWith) is { Width: > 0 } hit; tries++) box.Y = hit.Bottom + 1;
            if (tries == MaxNudges) { label.Visibility = Visibility.Collapsed; continue; }
            taken.Add(box);
            Canvas.SetLeft(label, box.X / zoom);
            Canvas.SetTop(label, box.Y / zoom);
        }
        foreach (var (label, center, _) in _regionNames.OrderByDescending(n => n.Area))
        {
            label.Visibility = Visibility.Visible;
            label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = label.DesiredSize;
            var box = new Rect(center.X * zoom - size.Width / 2, center.Y * zoom - size.Height / 2, size.Width, size.Height);
            if (taken.Any(box.IntersectsWith)) { label.Visibility = Visibility.Collapsed; continue; }
            taken.Add(box);
            Canvas.SetLeft(label, box.X / zoom);
            Canvas.SetTop(label, box.Y / zoom);
        }
    }

    /// <summary>One path per link, in the two floor directions like every other line, with rounded corners.</summary>
    public static StreamGeometry BuildLinks(IEnumerable<(TreeLayoutPoint From, TreeLayoutPoint To)> links)
    {
        var geo = new StreamGeometry();
        using (var c = geo.Open())
            foreach (var (from, to) in links)
            {
                var corners = new List<Point>();
                foreach (var p in new Point[] { new(from.X, from.Y), new(from.X, from.Y + LinkRow), new(to.X - LinkColumn, from.Y + LinkRow), new(to.X - LinkColumn, to.Y + LinkRow), new(to.X, to.Y + LinkRow), new(to.X, to.Y) })
                    if (corners.Count == 0 || corners[^1] != p) corners.Add(p);
                c.BeginFigure(Project(corners[0].X, corners[0].Y), false, false);
                for (var i = 1; i < corners.Count - 1; i++)
                {
                    Vector back = corners[i - 1] - corners[i], on = corners[i + 1] - corners[i];
                    var r = Math.Min(LinkCorner, Math.Min(back.Length, on.Length) / 2);
                    back.Normalize();
                    on.Normalize();
                    var (a, b) = (corners[i] + back * r, corners[i] + on * r);
                    c.LineTo(Project(a.X, a.Y), true, true);
                    c.QuadraticBezierTo(Project(corners[i].X, corners[i].Y), Project(b.X, b.Y), true, true);
                }
                c.LineTo(Project(corners[^1].X, corners[^1].Y), true, true);
            }
        geo.Freeze();
        return geo;
    }
}
