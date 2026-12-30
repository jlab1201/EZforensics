using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using EzForensics.App.ViewModels;
using EzForensics.Core.Processes;

namespace EzForensics.App.Controls;

/// <summary>
/// Process tree on the isometric floor of a <see cref="GraphCanvas"/> (Tanium style): one node per expanded process or same-name stack, connectors dashed from a ghost
/// parent (the parent was not captured). Adds the boot chain (kept readable far out) and the trail of a PID click; <see cref="ProcessGraphAdapter"/> places the items.
/// </summary>
public sealed class ProcessGraphCanvas : GraphCanvas
{
    /// <summary>
    /// Layout pitch (not the presenter size; everything 1.5x since Oct 27): a column step is <see cref="LayoutNodeWidth"/> + <see cref="HorizontalGap"/> = 198, a
    /// row step <see cref="LayoutNodeHeight"/> + <see cref="VerticalGap"/> = 186. An item's box around its anchor is about x −19.5..+177 (diamond, pill ≤ 156 px
    /// from +21), y −21..+40.5 (badge dot, the "N children" row). Two items with layout delta (dx, dy) clear each other when |(dx + dy)·sin20| ≥ 61.5 or
    /// |(dx − dy)·cos20| ≥ 196.5, i.e. |dx + dy| ≥ 179.8 or |dx − dy| ≥ 209.1. A sibling (0, 186) clears vertically (63.6 px), and a child (198, s) for any row
    /// offset s clears one way or the other (2·198 = 396 ≥ 179.8 + 209.1 = 388.9); items two or more columns apart always clear.
    /// </summary>
    public const double LayoutNodeWidth = 165, HorizontalGap = 33, LayoutNodeHeight = 150, VerticalGap = 36, RootGap = 18;

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(IProcessGraphSource), typeof(ProcessGraphCanvas),
        new PropertyMetadata(null, (d, e) => ((ProcessGraphCanvas)d).OnSourceChanged(e.OldValue as IProcessGraphSource, e.NewValue as IProcessGraphSource)));

    /// <summary>Template of a <see cref="ProcessStackViewModel"/> (same size as a node).</summary>
    public static readonly DependencyProperty StackTemplateProperty = DependencyProperty.Register(nameof(StackTemplate), typeof(DataTemplate), typeof(ProcessGraphCanvas),
        new PropertyMetadata(null, (d, _) => ((ProcessGraphCanvas)d).Rebuild(clear: true)));

    public IProcessGraphSource? Source { get => (IProcessGraphSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public DataTemplate? StackTemplate { get => (DataTemplate?)GetValue(StackTemplateProperty); set => SetValue(StackTemplateProperty, value); }

    private ProcessGraphAdapter? _adapter;
    /// <summary>The traced route of a PID click (<see cref="IProcessGraphSource.TrailNodes"/>): drawn over the normal connectors, thicker, in the trail accent.</summary>
    private readonly System.Windows.Shapes.Path _trail = new() { StrokeThickness = TrailThickness, IsHitTestVisible = false, StrokeLineJoin = PenLineJoin.Round };
    /// <summary>Presenters of the boot chain (<see cref="ProcessRegions.BootChain{T}"/>): always shown, kept at a readable screen size far out (<see cref="_bootScale"/>).</summary>
    private readonly Canvas _bootLayer = new();
    /// <summary>Shared inverse scale of the boot-chain presenters around their diamond centre.</summary>
    private readonly ScaleTransform _bootScale = new(1, 1, DiamondCenterX, DiamondCenterY);
    /// <summary>Connectors out of boot-chain parents (the base draws the others; none fade).</summary>
    private readonly System.Windows.Shapes.Path _bootEdges = new() { StrokeThickness = 1, IsHitTestVisible = false };
    private readonly System.Windows.Shapes.Path _bootGhostEdges = new() { StrokeThickness = 1, IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 4, 3 } };

    public ProcessGraphCanvas()
    {
        _trail.SetResourceReference(Shape.StrokeProperty, "Brush.ProcessTree.Trail");
        _bootEdges.SetResourceReference(Shape.StrokeProperty, "Brush.BorderStrong");
        _bootGhostEdges.SetResourceReference(Shape.StrokeProperty, "Brush.TextDisabled");
        AddUnderNodes(_bootEdges);
        AddUnderNodes(_bootGhostEdges);
        AddUnderNodes(_trail);
        AddOverNodes(_bootLayer);
    }

    private void OnSourceChanged(IProcessGraphSource? old, IProcessGraphSource? now)
    {
        if (old != null) old.TrailChanged -= RedrawTrail;
        if (now != null) now.TrailChanged += RedrawTrail;
        _adapter?.Detach();
        GraphSource = _adapter = now == null ? null : new ProcessGraphAdapter(now);
    }

    protected override DataTemplate? TemplateFor(object item) => item is ProcessStackViewModel ? StackTemplate : NodeTemplate;

    /// <summary>Boot chain: its own layer (above every other node) and the shared inverse scale; everything else keeps its true size.</summary>
    protected override (Panel Layer, Transform Transform) LayerFor(object item) => IsBoot(item) ? (_bootLayer, _bootScale) : base.LayerFor(item);

    private bool IsBoot(object item) => _adapter?.Boot.Contains(item) == true;

    protected override void OnLaidOut(GraphScene? scene)
    {
        _bootAnchors.Clear();
        if (scene != null) foreach (var b in _adapter!.Boot) if (scene.Positions.TryGetValue(b, out var bp)) _bootAnchors.Add(Project(bp.X, bp.Y));
        _bootSpacing = BootSpacing(_bootAnchors);
        base.OnLaidOut(scene == null ? null : scene with { Edges = scene.Edges.Where(e => !IsBoot(e.Parent)).ToList() });
        DrawConnectors(scene, scene?.Edges.Where(e => IsBoot(e.Parent)), _bootEdges, _bootGhostEdges);
        RedrawTrail();
    }

    // ------------------------------------------------------------ semantic zoom (boot chain)

    /// <summary>On-screen scale of the boot-chain presenters when fully zoomed out (they are inverse-scaled around their diamond to stay readable).</summary>
    private const double BootScreenScale = 0.7;
    private const double MinTrailPx = 2;
    /// <summary>Smallest on-screen name size the boot chain shrinks to when its pills would overlap.</summary>
    private const double MinBootNamePx = 9;
    /// <summary>A presenter's visible box (diamond, badge, pill, children row) relative to its anchor (presenter units).</summary>
    public const double PillTop = -21, PillWidth = 197, PillHeight = 62;
    /// <summary>Canvas anchors of the boot chain, and the largest presenter scale at which none of their pill boxes overlap (<see cref="BootSpacing"/>).</summary>
    private readonly List<Point> _bootAnchors = new();
    private double _bootSpacing = double.PositiveInfinity;

    /// <summary>
    /// The largest scale s at which no two pill boxes (<see cref="PillWidth"/> × <see cref="PillHeight"/>, scaled by s around their anchors) overlap: boxes
    /// overlap iff |dx| &lt; W·s and |dy| &lt; H·s, so s = min over pairs of max(|dx| / W, |dy| / H). A sweep over the anchors sorted by y.
    /// </summary>
    public static double BootSpacing(IEnumerable<Point> anchors)
    {
        var pts = anchors.OrderBy(p => p.Y).ToList();
        double best = double.PositiveInfinity;
        for (int i = 0; i < pts.Count; i++)
            for (int j = i + 1; j < pts.Count && (pts[j].Y - pts[i].Y) / PillHeight < best; j++)
                best = Math.Min(best, Math.Max(Math.Abs(pts[j].X - pts[i].X) / PillWidth, (pts[j].Y - pts[i].Y) / PillHeight));
        return best;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    /// <summary>The boot chain is inverse-scaled to stay readable (never overlapping); its connectors and the trail keep a minimum on-screen stroke.</summary>
    protected override void OnViewChanged(double zoom, double far)
    {
        _bootEdges.StrokeThickness = _bootGhostEdges.StrokeThickness = EdgeThickness(zoom);
        _trail.StrokeThickness = Math.Max(TrailThickness, MinTrailPx / zoom);
        // boot pills never overlap each other: the inverse scale is capped by the tightest pair (down to a still readable name), at least 1 (zoom 1 clears)
        double bootTarget = Lerp(1, BootScreenScale / zoom, far);
        _bootScale.ScaleX = _bootScale.ScaleY = Math.Max(1, Math.Min(bootTarget, Math.Max(_bootSpacing, MinBootNamePx / (NameFontPx * zoom))));
        // inverse-scaled, so the node extras (data chips) use its own on-screen size
        bool bootNames = NameFontPx * zoom * _bootScale.ScaleX >= NearNamePx;
        if (GetNamesVisible(_bootLayer) != bootNames) SetNamesVisible(_bootLayer, bootNames);
    }

    /// <summary>Stroke width of the trail connectors (the normal ones are 1).</summary>
    public const double TrailThickness = 1.6;

    /// <summary>Redraws the trail over the current layout (connectors only: nothing is laid out, the view does not move).</summary>
    private void RedrawTrail()
    {
        var nodes = Source?.TrailNodes;
        if (Scene is not { } scene || nodes == null || nodes.Count < 2) { _trail.Data = null; return; }
        var inTrail = new HashSet<object>(nodes, ReferenceEqualityComparer.Instance);
        // a trail edge is a drawn parent -> child edge whose two ends are consecutive trail nodes (real parent link)
        var edges = scene.Edges.Where(e => e.Parent is ProcessNodeViewModel p && e.Child is ProcessNodeViewModel c
            && inTrail.Contains(p) && inTrail.Contains(c) && ReferenceEquals(c.Parent, p)).ToList();
        _trail.Data = edges.Count == 0 ? null : BuildTrail(scene.Positions, edges);
    }

    /// <summary><see cref="GraphCanvas.BuildConnectors"/> at the process tree's column step.</summary>
    public static (StreamGeometry Solid, StreamGeometry Ghost) BuildConnectors<T>(IReadOnlyDictionary<T, TreeLayoutPoint> positions,
        IEnumerable<(T Parent, T Child)> edges, Func<T, bool> isGhost) where T : notnull => BuildConnectors(positions, edges, isGhost, LayoutNodeWidth + HorizontalGap);

    /// <summary>
    /// The trail: for each given parent -> child edge only that child's own path (the parent's stub, the spine up to the child's leg, the leg), same "{" shape
    /// as <see cref="BuildConnectors"/> (straight segments, rounded junctions only), so siblings off the trail are not touched. Empty when there are no edges.
    /// </summary>
    public static StreamGeometry BuildTrail<T>(IReadOnlyDictionary<T, TreeLayoutPoint> positions, IEnumerable<(T Parent, T Child)> edges) where T : notnull
    {
        var geo = new StreamGeometry();
        const double K = 0.5523;
        using (var c = geo.Open())
            foreach (var (parent, child) in edges)
            {
                if (!positions.TryGetValue(parent, out var a) || !positions.TryGetValue(child, out var b)) continue;
                double sx = a.X + (LayoutNodeWidth + HorizontalGap) * TrunkShare;
                if (b.X <= sx + 1 || Math.Abs(b.Y - a.Y) < 1)
                {
                    c.BeginFigure(Project(a.X, a.Y), false, false);
                    c.LineTo(Project(b.X, b.Y), true, false);
                    continue;
                }
                int s = b.Y > a.Y ? 1 : -1;
                double dy = Math.Abs(b.Y - a.Y);
                double r0 = Math.Min(ConnectorRadius, Math.Min((sx - a.X) / 2, dy / 2));
                double r = Math.Min(ConnectorRadius, Math.Min((b.X - sx) / 2, dy / 2));
                c.BeginFigure(Project(a.X, a.Y), false, false);
                c.LineTo(Project(sx - r0, a.Y), true, false);
                c.BezierTo(Project(sx - r0 + K * r0, a.Y), Project(sx, a.Y + s * (r0 - K * r0)), Project(sx, a.Y + s * r0), true, false);
                c.LineTo(Project(sx, b.Y - s * r), true, false);
                c.BezierTo(Project(sx, b.Y - s * (r - K * r)), Project(sx + r - K * r, b.Y), Project(sx + r, b.Y), true, false);
                c.LineTo(Project(b.X, b.Y), true, false);
            }
        geo.Freeze();
        return geo;
    }
}
