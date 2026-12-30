using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using EzForensics.Core.Processes;

namespace EzForensics.App.Controls;

/// <summary>
/// Graph on an isometric floor (bird's-eye view) of any <see cref="IGraphSource"/>: one templated presenter per item (small diamond on a pedestal + name pill),
/// curly-brace connectors from the parent's to the children's diamond centres (<see cref="BuildConnectors"/>), flat region tiles behind them, a viewport-wide isometric
/// grid that pans and zooms with the graph, mouse-wheel zoom (around the cursor), <see cref="Zoom"/> for a slider, drag to pan, <see cref="Fit"/>.
/// The source places the items (<see cref="IGraphSource.Layout"/>); only drawn items get a presenter. Each layout point (x = depth, y = row) is the item's diamond centre
/// and is projected by x' = (x − y)·cos θ, y' = (x + y)·sin θ (θ = <see cref="ElevationDegrees"/>, a low camera: grid lines run 20° from horizontal): a child
/// steps right-and-down from its parent, a sibling left-and-down. Presenters are not transformed (text stays crisp); only their diamond centre is placed on the
/// projected point.
/// </summary>
public class GraphCanvas : Border
{
    /// <summary>Presenter size of every item (node, stack): diamond column + name pill + the row under it.</summary>
    public const double NodeWidth = 210, NodeHeight = 72;
    /// <summary>Where the diamond centre (the layout anchor, where edges meet) sits inside a presenter.</summary>
    public const double DiamondCenterX = 24, DiamondCenterY = 27;
    public const double MinZoom = 0.1, MaxZoom = 3;
    /// <summary>Free space around a fitted graph (screen px).</summary>
    public const double Margin0 = 36;
    /// <summary>Camera elevation of the floor projection: the angle of the grid lines (both layout axes) from horizontal. 30° is true isometric; lower is flatter.</summary>
    public const double ElevationDegrees = 20;
    /// <summary>Projection factors (cos θ, sin θ) for <see cref="ElevationDegrees"/>.</summary>
    public static readonly double IsoX = Math.Cos(ElevationDegrees * Math.PI / 180), IsoY = Math.Sin(ElevationDegrees * Math.PI / 180);
    /// <summary>Floor grid: one cell is this many layout units (half a row step), at least <see cref="MinGridCellPx"/> high on screen (doubled when zoomed out).</summary>
    public const double GridCell = 93, MinGridCellPx = 18, GridLinePx = 0.7, GridOpacity = 0.4;

    /// <summary>
    /// Inherited by the node presenters: true while the names are readable (on-screen name ≥ <see cref="NearNamePx"/>), so a node template shows its small extras
    /// only then. Set on the node layer by <see cref="UpdateSemanticZoom"/>.
    /// </summary>
    public static readonly DependencyProperty NamesVisibleProperty = DependencyProperty.RegisterAttached("NamesVisible", typeof(bool), typeof(GraphCanvas),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.Inherits));
    public static bool GetNamesVisible(DependencyObject d) => (bool)d.GetValue(NamesVisibleProperty);
    public static void SetNamesVisible(DependencyObject d, bool value) => d.SetValue(NamesVisibleProperty, value);

    public static readonly DependencyProperty ShowGridProperty = DependencyProperty.Register(nameof(ShowGrid), typeof(bool), typeof(GraphCanvas),
        new PropertyMetadata(true, (d, e) => ((GraphCanvas)d).ApplyShowGrid((bool)e.NewValue)));

    /// <summary>Draw the floor grid (View › Show grid); off removes the floor brush.</summary>
    public bool ShowGrid { get => (bool)GetValue(ShowGridProperty); set => SetValue(ShowGridProperty, value); }

    public static readonly DependencyProperty FitToScreenProperty = DependencyProperty.Register(nameof(FitToScreen), typeof(bool), typeof(GraphCanvas),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>View › Fit to screen: while set the graph is refitted after each re-layout and on resize; any user zoom / pan (wheel, drag, slider, buttons, region click) or a centring clears it.</summary>
    public bool FitToScreen { get => (bool)GetValue(FitToScreenProperty); set => SetValue(FitToScreenProperty, value); }

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(nameof(Zoom), typeof(double), typeof(GraphCanvas),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, e) => ((GraphCanvas)d).OnZoomChanged((double)e.NewValue),
            (_, v) => Math.Clamp((double)v, MinZoom, MaxZoom)));

    /// <summary>Current zoom (bind a slider to it); set from outside it zooms around the viewport centre.</summary>
    public double Zoom { get => (double)GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }
    private bool _settingZoom;

    public static readonly DependencyProperty GraphSourceProperty = DependencyProperty.Register(nameof(GraphSource), typeof(IGraphSource), typeof(GraphCanvas),
        new PropertyMetadata(null, (d, e) => ((GraphCanvas)d).OnGraphSourceChanged(e.OldValue as IGraphSource, e.NewValue as IGraphSource)));

    public static readonly DependencyProperty NodeTemplateProperty = DependencyProperty.Register(nameof(NodeTemplate), typeof(DataTemplate), typeof(GraphCanvas),
        new PropertyMetadata(null, (d, _) => ((GraphCanvas)d).Rebuild(clear: true)));

    public IGraphSource? GraphSource { get => (IGraphSource?)GetValue(GraphSourceProperty); set => SetValue(GraphSourceProperty, value); }
    public DataTemplate? NodeTemplate { get => (DataTemplate?)GetValue(NodeTemplateProperty); set => SetValue(NodeTemplateProperty, value); }

    private readonly Grid _host = new();
    private readonly Canvas _canvas = new();
    /// <summary>Viewport-wide isometric floor: Brush.Border lines through a tiled mask (theme follows the Fill resource; the mask is theme-free).</summary>
    private readonly Rectangle _floor = new() { IsHitTestVisible = false, Opacity = GridOpacity };
    private readonly DrawingBrush _floorMask;
    private readonly Pen _floorPen = new(Brushes.Black, GridLinePx);
    private readonly System.Windows.Shapes.Path _edges = new() { StrokeThickness = 1, IsHitTestVisible = false };
    /// <summary>Connectors out of a <see cref="GraphScene.IsGhost"/> parent: dashed.</summary>
    private readonly System.Windows.Shapes.Path _ghostEdges = new() { StrokeThickness = 1, IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 4, 3 } };
    private readonly ScaleTransform _scale = new(1, 1);
    private readonly TranslateTransform _translate = new(Margin0, Margin0);
    private readonly Dictionary<object, ContentPresenter> _presenters = new();
    /// <summary>
    /// Presenters of the items (same coordinates as the canvas): solid and drawn at their true (shrinking) size at every zoom, only not
    /// hit-testable far out (region clicks win there), see <see cref="UpdateSemanticZoom"/>.
    /// </summary>
    protected Canvas NodeLayer { get; } = new();
    /// <summary>Region fills in canvas coordinates, behind the connectors and nodes.</summary>
    private readonly Canvas _regionLayer = new();
    private readonly List<RegionVisual> _regions = new();
    /// <summary>A region: its ground-plane <see cref="Shape"/> (canvas coordinates), the shape's canvas bounding box and its top (back) corner.</summary>
    private sealed record RegionVisual(Geometry Shape, Rect Bounds, Point Apex, System.Windows.Shapes.Path Fill);
    /// <summary>The floor projection as a matrix: (x, y) → ((x − y)·cos θ, (x + y)·sin θ), so a layout rectangle becomes the parallelogram under its nodes.</summary>
    public static readonly Matrix ProjectionMatrix = new(IsoX, IsoY, -IsoX, IsoY, 0, 0);
    /// <summary>Corner radius of a region tile (layout units).</summary>
    public const double RegionCorner = 40;

    /// <summary>Ground-plane outline of a region: its layout rectangles, rounded, projected by <see cref="ProjectionMatrix"/> and unioned. <paramref name="apex"/> is the top screen corner of the topmost piece.</summary>
    public static Geometry RegionShape(IEnumerable<Rect> tiles, out Point apex)
    {
        apex = new Point(0, double.PositiveInfinity);
        Geometry? shape = null;
        var transform = new MatrixTransform(ProjectionMatrix);
        transform.Freeze();
        foreach (var tile in tiles)
        {
            var top = Project(tile.X, tile.Y);
            if (top.Y < apex.Y) apex = top;
            var piece = new RectangleGeometry(tile, RegionCorner, RegionCorner, transform);
            shape = shape == null ? piece : Geometry.Combine(shape, piece, GeometryCombineMode.Union, null);
        }
        shape ??= Geometry.Empty;
        shape.Freeze();
        return shape;
    }
    private RegionVisual? _downRegion;
    /// <summary>Projected content bounds in canvas coordinates (presenter boxes included); X / Y can be negative (rows step left).</summary>
    private Rect _content = Rect.Empty;
    private bool _fitPending = true;
    /// <summary>The scene on the canvas; null without a source or template.</summary>
    protected GraphScene? Scene { get; private set; }

    // drag state
    private Point _downPos;
    private Point _downTranslate;
    private bool _dragging, _panned;
    private object? _downItem;

    public GraphCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        SetResourceReference(BackgroundProperty, "Brush.Input");
        _edges.SetResourceReference(Shape.StrokeProperty, "Brush.BorderStrong");
        _ghostEdges.SetResourceReference(Shape.StrokeProperty, "Brush.TextDisabled");
        _floor.SetResourceReference(Shape.FillProperty, "Brush.Border");

        // one 2·cosθ × 2·sinθ tile (per layout cell) with its two diagonals: tiled, they draw lines along both projected layout axes
        double w = 2 * IsoX, h = 2 * IsoY;
        var lines = new GeometryGroup();
        lines.Children.Add(new LineGeometry(new Point(0, 0), new Point(w, h)));
        lines.Children.Add(new LineGeometry(new Point(w, 0), new Point(0, h)));
        _floorMask = new DrawingBrush(new GeometryDrawing(null, _floorPen, lines))
        {
            TileMode = TileMode.Tile,
            Stretch = Stretch.Fill,
            Viewbox = new Rect(0, 0, w, h),
            ViewboxUnits = BrushMappingMode.Absolute,
            ViewportUnits = BrushMappingMode.Absolute,
        };
        _floor.OpacityMask = _floorMask;

        var g = new TransformGroup();
        g.Children.Add(_scale);
        g.Children.Add(_translate);
        _canvas.RenderTransform = g;
        _canvas.Children.Add(_regionLayer);
        _canvas.Children.Add(_edges);
        _canvas.Children.Add(_ghostEdges);
        _canvas.Children.Add(NodeLayer);
        _host.Children.Add(_floor);
        _host.Children.Add(_canvas);
        Child = _host;
        UpdateFloor();
        SizeChanged += (_, _) => { if ((_fitPending || FitToScreen) && ActualWidth > 0) Fit(); UpdateSemanticZoom(); };
    }

    /// <summary>Adds a drawing between the connectors and the nodes (later calls on top).</summary>
    protected void AddUnderNodes(UIElement element) => _canvas.Children.Insert(_canvas.Children.IndexOf(NodeLayer), element);

    /// <summary>Adds a layer above the nodes.</summary>
    protected void AddOverNodes(UIElement element) => _canvas.Children.Add(element);

    private void OnZoomChanged(double z)
    {
        if (_settingZoom) return;
        double old = _scale.ScaleX;
        if (Math.Abs(old - z) < 1e-9) return;
        FitToScreen = false;
        double px = ActualWidth / 2, py = ActualHeight / 2;
        double cx = (px - _translate.X) / old, cy = (py - _translate.Y) / old;
        SetView(z, px - cx * z, py - cy * z);
    }

    /// <summary>Show grid off: the floor rectangle (and its tiled brush) leaves the visual tree's rendering.</summary>
    private void ApplyShowGrid(bool show) => _floor.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Floor-projection map of a layout point (the item's diamond centre) to canvas coordinates.</summary>
    public static Point Project(double x, double y) => new((x - y) * IsoX, (x + y) * IsoY);

    /// <summary>Zoom-in / zoom-out buttons next to the slider.</summary>
    public void ZoomBy(double factor) => Zoom = Zoom * factor;

    private void OnGraphSourceChanged(IGraphSource? old, IGraphSource? now)
    {
        if (old != null)
        {
            old.LayoutInvalidated -= OnLayoutInvalidated;
            old.CenterRequested -= CenterOn;
            old.FitRequested -= Fit;
        }
        if (now != null)
        {
            now.LayoutInvalidated += OnLayoutInvalidated;
            now.CenterRequested += CenterOn;
            now.FitRequested += Fit;
        }
        _fitPending = true;
        Rebuild(clear: true);
    }

    private void OnLayoutInvalidated()
    {
        bool wasEmpty = _presenters.Count == 0;
        Rebuild(clear: false);
        // an expand / collapse never moves the view (no fit, no pan): only a new tree, an explicit Fit or the Fit to screen option does
        if (wasEmpty || _fitPending || FitToScreen) Fit();
    }

    /// <summary>Lays the source out and syncs the node presenters (reused across layouts).</summary>
    protected void Rebuild(bool clear)
    {
        if (clear)
        {
            foreach (var p in _presenters.Values) (p.Parent as Panel)?.Children.Remove(p);
            _presenters.Clear();
        }
        var src = GraphSource;
        if (src == null || NodeTemplate == null)
        {
            Scene = null;
            ClearRegions();
            OnLaidOut(null);
            UpdateSemanticZoom();
            _content = Rect.Empty;
            return;
        }
        var scene = Scene = src.Layout(clear);

        foreach (var stale in _presenters.Keys.Where(k => !scene.Positions.ContainsKey(k)).ToList())
        {
            (_presenters[stale].Parent as Panel)?.Children.Remove(_presenters[stale]);
            _presenters.Remove(stale);
        }
        BuildRegions(scene.Regions);
        // canvas coordinates are the projected points themselves (the first root's anchor is 0,0), so nodes above an expansion do not move
        var content = Rect.Empty;
        foreach (var (node, pos) in scene.Positions)
        {
            if (!_presenters.TryGetValue(node, out var cp))
            {
                cp = new ContentPresenter { Content = node, ContentTemplate = TemplateFor(node), Width = NodeWidth, Height = NodeHeight };
                _presenters[node] = cp;
            }
            var (layer, transform) = LayerFor(node);
            if (!ReferenceEquals(cp.Parent, layer))
            {
                (cp.Parent as Panel)?.Children.Remove(cp);
                layer.Children.Add(cp);
            }
            cp.RenderTransform = transform;
            // the presenter stays upright and untransformed: its diamond centre lands on the projected anchor
            var at = Project(pos.X, pos.Y);
            var box = new Rect(at.X - DiamondCenterX, at.Y - DiamondCenterY, NodeWidth, NodeHeight);
            Canvas.SetLeft(cp, box.X);
            Canvas.SetTop(cp, box.Y);
            content.Union(box);
        }
        _content = content;
        OnLaidOut(scene);
        if (FitRegionsAndLines)
        {
            foreach (var r in _regions) _content.Union(r.Bounds);
            if (_edges.Data is { } lines) _content.Union(lines.Bounds);
        }
        UpdateSemanticZoom();
    }

    // ------------------------------------------------------------ what a derived canvas adds

    /// <summary><see cref="Fit"/> also leaves room for the regions and connectors, not only the items.</summary>
    protected virtual bool FitRegionsAndLines => false;

    /// <summary>Zoom and pan as they are now.</summary>
    protected GraphCamera Camera => new(_scale.ScaleX, _translate.X, _translate.Y);

    /// <summary>Goes back to an earlier view instead of the fit that follows a new source.</summary>
    protected void Restore(GraphCamera camera)
    {
        _fitPending = false;
        SetView(camera.Zoom, camera.X, camera.Y);
    }

    /// <summary>Template of an item's presenter.</summary>
    protected virtual DataTemplate? TemplateFor(object item) => NodeTemplate;

    /// <summary>Layer of an item's presenter and the presenter's own transform.</summary>
    protected virtual (Panel Layer, Transform Transform) LayerFor(object item) => (NodeLayer, Transform.Identity);

    /// <summary>After every layout (null: nothing to draw any more): draws the connectors.</summary>
    protected virtual void OnLaidOut(GraphScene? scene) => DrawConnectors(scene, scene?.Edges, _edges, _ghostEdges);

    /// <summary>After every zoom, pan, resize and layout (screen maths only). <paramref name="far"/> goes 0 → 1 as the names stop being readable.</summary>
    protected virtual void OnViewChanged(double zoom, double far) { }

    /// <summary>Puts the brace connectors of <paramref name="edges"/> into a solid and a dashed path.</summary>
    protected static void DrawConnectors(GraphScene? scene, IEnumerable<(object Parent, object Child)>? edges, System.Windows.Shapes.Path solid, System.Windows.Shapes.Path ghost)
    {
        if (scene == null || edges == null) { solid.Data = null; ghost.Data = null; return; }
        var (s, g) = BuildConnectors(scene.Positions, edges, scene.IsGhost, scene.ColumnStep);
        solid.Data = s;
        ghost.Data = g;
    }

    // ------------------------------------------------------------ semantic zoom (regions, Google-Maps style)

    /// <summary>Font size of a node name pill; the zoom at which it renders under ~8 px is where the names stop being readable.</summary>
    protected const double NameFontPx = 16.5;
    /// <summary>On-screen name size (px) at which "far" (<see cref="UpdateSemanticZoom"/>) is 1 / 0.</summary>
    protected const double FarNamePx = 6, NearNamePx = 10;
    /// <summary>Region fill opacity: the same plain tint of the role colour at every zoom.</summary>
    private const double RegionFillFar = 0.05;
    private const double MinEdgePx = 1;

    private void ClearRegions()
    {
        foreach (var r in _regions)
        {
            _regionLayer.Children.Remove(r.Fill);
        }
        _regions.Clear();
    }

    /// <summary>With every layout (never on zoom / pan): one flat fill per region.</summary>
    private void BuildRegions(IReadOnlyList<GraphRegion> regions)
    {
        ClearRegions();
        foreach (var region in regions)
        {
            var shape = RegionShape(region.Tiles, out var apex);
            var bounds = shape.Bounds;
            if (bounds.IsEmpty) continue;

            // the ground plane under the nodes: same projection as the grid and the anchors, so it lies flat like a plot of land on the floor
            var fill = new System.Windows.Shapes.Path { Data = shape, Cursor = Cursors.Hand };
            fill.SetResourceReference(Shape.FillProperty, region.FillKey);
            AutomationProperties.SetAutomationId(fill, region.AutomationId);
            var visual = new RegionVisual(shape, bounds, apex, fill);
            fill.Tag = visual;
            _regionLayer.Children.Add(fill);
            _regions.Add(visual);
        }
    }

    /// <summary>
    /// Zoom / pan (screen maths only: no layout, the view never moves). "far" goes 0 → 1 as the names drop below ~8 px. Nothing fades: every node and connector
    /// stays solid and visible at every zoom (nodes just shrink with the canvas, unreadable far out); nodes stop being hit-testable from halfway
    /// (region clicks win), region fills keep one plain tint at every zoom and become clickable.
    /// </summary>
    private void UpdateSemanticZoom()
    {
        double z = _scale.ScaleX;
        double far = 1 - Math.Clamp((NameFontPx * z - FarNamePx) / (NearNamePx - FarNamePx), 0, 1);
        // connectors stay visible at every zoom: a minimum on-screen stroke (the canvas is scaled by z)
        _edges.StrokeThickness = _ghostEdges.StrokeThickness = EdgeThickness(z);
        NodeLayer.IsHitTestVisible = far <= 0.5;
        // node extras only while the names are readable
        bool names = NameFontPx * z >= NearNamePx;
        if (GetNamesVisible(NodeLayer) != names) SetNamesVisible(NodeLayer, names);

        bool clickable = far >= 0.3;
        foreach (var r in _regions)
        {
            r.Fill.Opacity = RegionFillFar;
            r.Fill.Visibility = Visibility.Visible;
            r.Fill.IsHitTestVisible = clickable;
        }
        OnViewChanged(z, far);
    }

    /// <summary>Connector stroke (canvas units) at a zoom: at least <see cref="MinEdgePx"/> on screen.</summary>
    protected static double EdgeThickness(double zoom) => Math.Max(1, MinEdgePx / zoom);

    /// <summary>A click on a region (far / middle zoom): zooms so its bounds fill the viewport (at most 100 %).</summary>
    private void FitRegion(Rect r)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0 || r.IsEmpty) return;
        double h = Math.Max(1, ActualHeight - FitBottomInset);
        double z = Math.Clamp(Math.Min((ActualWidth - 2 * Margin0) / r.Width, (h - 2 * Margin0) / r.Height), MinZoom, 1);
        FitToScreen = false;
        SetView(z, ActualWidth / 2 - (r.X + r.Width / 2) * z, h / 2 - (r.Y + r.Height / 2) * z);
    }

    /// <summary>Length of the shared trunk out of a parent, as a share of a column step (layout units), before it fans out to the children.</summary>
    public const double TrunkShare = 0.5;

    /// <summary>Corner radius (layout units) of the rounded junctions of a connector brace; clamped to half the available distance.</summary>
    public const double ConnectorRadius = 15;

    /// <summary>
    /// Curly-brace connectors, one per parent: a short straight trunk out of the parent's diamond along the child axis, then one smooth cubic Bézier per child
    /// that leaves the trunk end and arrives at the child's diamond, both tangents along the child axis (a brace / bracket fan). Built in layout space and
    /// projected point by point (the floor projection is affine, so the projected control points draw the projected curve). Solid: the parent PID matched a
    /// captured process; dashed (second geometry): the parent is a ghost (not captured). A child left of (or in) its parent's column gets a straight line.
    /// </summary>
    public static (StreamGeometry Solid, StreamGeometry Ghost) BuildConnectors<T>(IReadOnlyDictionary<T, TreeLayoutPoint> positions,
        IEnumerable<(T Parent, T Child)> edges, Func<T, bool> isGhost, double columnStep) where T : notnull
    {
        var geo = new StreamGeometry();
        var ghostGeo = new StreamGeometry();
        var byParent = new Dictionary<T, List<T>>();
        var parents = new List<T>();
        foreach (var (parent, child) in edges)
        {
            if (!byParent.TryGetValue(parent, out var kids)) { byParent[parent] = kids = new List<T>(); parents.Add(parent); }
            kids.Add(child);
        }
        using (var ctx = geo.Open())
        using (var gctx = ghostGeo.Open())
        {
            foreach (var parent in parents)
            {
                var a = positions[parent];
                var c = isGhost(parent) ? gctx : ctx;
                double sx = a.X + columnStep * TrunkShare;
                var ups = new List<TreeLayoutPoint>();
                var downs = new List<TreeLayoutPoint>();
                foreach (var child in byParent[parent])
                {
                    var b = positions[child];
                    if (b.X <= sx + 1 || Math.Abs(b.Y - a.Y) < 1)
                    {
                        c.BeginFigure(Project(a.X, a.Y), false, false);
                        c.LineTo(Project(b.X, b.Y), true, false);
                    }
                    else if (b.Y < a.Y) ups.Add(b);
                    else downs.Add(b);
                }
                if (ups.Count == 0 && downs.Count == 0) continue;
                double R(TreeLayoutPoint b) => Math.Min(ConnectorRadius, Math.Min((b.X - sx) / 2, Math.Abs(b.Y - a.Y) / 2));
                const double K = 0.5523;
                double topEnd = ups.Count > 0 ? ups.Min(b => b.Y + R(b)) : a.Y;
                double botEnd = downs.Count > 0 ? downs.Max(b => b.Y - R(b)) : a.Y;
                if (ups.Count > 0 && downs.Count > 0)
                {
                    c.BeginFigure(Project(a.X, a.Y), false, false);
                    c.LineTo(Project(sx, a.Y), true, false);
                    c.BeginFigure(Project(sx, topEnd), false, false);
                    c.LineTo(Project(sx, botEnd), true, false);
                }
                else
                {
                    int s = downs.Count > 0 ? 1 : -1;
                    double r0 = Math.Min(ConnectorRadius, Math.Min((sx - a.X) / 2, Math.Abs((s > 0 ? botEnd : topEnd) - a.Y)));
                    c.BeginFigure(Project(a.X, a.Y), false, false);
                    c.LineTo(Project(sx - r0, a.Y), true, false);
                    c.BezierTo(Project(sx - r0 + K * r0, a.Y), Project(sx, a.Y + s * (r0 - K * r0)), Project(sx, a.Y + s * r0), true, false);
                    c.LineTo(Project(sx, s > 0 ? botEnd : topEnd), true, false);
                }
                foreach (var (list, sg) in new[] { (ups, -1), (downs, 1) })
                    foreach (var b in list)
                    {
                        double r = R(b);
                        c.BeginFigure(Project(sx, b.Y - sg * r), false, false);
                        c.BezierTo(Project(sx, b.Y - sg * (r - K * r)), Project(sx + r - K * r, b.Y), Project(sx + r, b.Y), true, false);
                        c.LineTo(Project(b.X, b.Y), true, false);
                    }
            }
        }        geo.Freeze();
        ghostGeo.Freeze();
        return (geo, ghostGeo);
    }

    /// <summary>
    /// Keeps the floor attached to the graph: the tile is one projected layout cell (doubled until it is at least <see cref="MinGridCellPx"/> high on
    /// screen), anchored at the canvas origin through the current scale / translation; the pen is rescaled so lines stay <see cref="GridLinePx"/> wide.
    /// </summary>
    private void UpdateFloor()
    {
        double z = _scale.ScaleX;
        double cell = GridCell;
        while (cell * 2 * IsoY * z < MinGridCellPx && cell < 1e6) cell *= 2;
        double tw = cell * 2 * IsoX * z, th = cell * 2 * IsoY * z;
        // tile corners (and centres) are where the diagonals cross: put a corner on the canvas origin, where layout (0,0) projects
        _floorMask.Viewport = new Rect(_translate.X, _translate.Y, tw, th);
        // the drawing is stretched from a (2·cosθ × 2·sinθ) viewbox to tw × th: undo that so the line stays GridLinePx on screen
        _floorPen.Thickness = GridLinePx * 2 * IsoY / th;
    }

    // ------------------------------------------------------------ zoom / pan

    /// <summary>Height kept free at the bottom by <see cref="Fit"/> (the pane's floating bottom bar sits there).</summary>
    public double FitBottomInset { get; set; }

    /// <summary>Width covered on the left / right by floating panes (Navigator, Details card): <see cref="Fit"/> fits the graph into what stays visible.</summary>
    public double FitLeftInset { get; set; }
    public double FitRightInset { get; set; }

    /// <summary>Largest zoom <see cref="Fit"/> grows a small tree to (names are readable from ~0.62: <see cref="NameFontPx"/> at 10 px).</summary>
    public const double MaxFitZoom = 1.5;

    /// <summary>
    /// Zooms (at most <see cref="MaxFitZoom"/>) so the whole expanded graph fits the visible area (the viewport minus the open Navigator / Details panes on the sides and
    /// <see cref="FitBottomInset"/> at the bottom), centred there with a margin (top-left aligned when it does not fit). The zoom is the largest that fits, so it is
    /// already at least ~0.62 (names visible) whenever the tree fits at that zoom.
    /// </summary>
    public void Fit()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) { _fitPending = true; return; }
        _fitPending = false;
        if (_content.IsEmpty || _content.Width <= 0 || _content.Height <= 0) { SetView(1, Margin0, Margin0); return; }
        double h = Math.Max(1, ActualHeight - FitBottomInset);
        double left = Math.Max(0, FitLeftInset), right = Math.Max(0, FitRightInset);
        if (ActualWidth - left - right < 2 * Margin0 + 160) left = right = 0;   // panes cover (nearly) everything: ignore them
        double w = ActualWidth - left - right;
        double z = Math.Min((w - 2 * Margin0) / _content.Width, (h - 2 * Margin0) / _content.Height);
        z = Math.Clamp(z, MinZoom, MaxFitZoom);
        double x = left + Math.Max(Margin0, (w - _content.Width * z) / 2) - _content.X * z;
        double y = Math.Max(Margin0, (h - _content.Height * z) / 2) - _content.Y * z;
        SetView(z, x, y);
    }

    /// <summary>Puts the node in the middle of the viewport (at no less than 60 % zoom so it is readable).</summary>
    public void CenterOn(object node)
    {
        // the node may have just been revealed: lay out first
        if (!_presenters.ContainsKey(node)) Rebuild(clear: false);
        if (!_presenters.TryGetValue(node, out var cp)) return;
        FitToScreen = false;   // a centring is a view change of its own
        double z = Math.Max(_scale.ScaleX, 0.6);
        double cx = Canvas.GetLeft(cp) + NodeWidth / 2, cy = Canvas.GetTop(cp) + DiamondCenterY;
        SetView(z, ActualWidth / 2 - cx * z, ActualHeight / 2 - cy * z);
    }

    private void SetView(double zoom, double x, double y)
    {
        _scale.ScaleX = _scale.ScaleY = zoom;
        _settingZoom = true;
        try { Zoom = zoom; }
        finally { _settingZoom = false; }
        _translate.X = x;
        _translate.Y = y;
        UpdateFloor();
        UpdateSemanticZoom();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var p = e.GetPosition(this);
        FitToScreen = false;
        double old = _scale.ScaleX;
        double z = Math.Clamp(old * (e.Delta > 0 ? 1.15 : 1 / 1.15), MinZoom, MaxZoom);
        // keep the content point under the cursor fixed
        double cx = (p.X - _translate.X) / old, cy = (p.Y - _translate.Y) / old;
        SetView(z, p.X - cx * z, p.Y - cy * z);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (e.Handled) return; // the chevron button handled it
        Focus();
        _downPos = e.GetPosition(this);
        _downTranslate = new Point(_translate.X, _translate.Y);
        _downItem = ItemFrom(e.OriginalSource as DependencyObject);
        _downRegion = _downItem == null ? RegionFrom(e.OriginalSource as DependencyObject) : null;
        _dragging = true;
        _panned = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        var p = e.GetPosition(this);
        var d = p - _downPos;
        if (!_panned && Math.Abs(d.X) + Math.Abs(d.Y) < 4) return;
        _panned = true;
        FitToScreen = false;
        Cursor = Cursors.SizeAll;
        _translate.X = _downTranslate.X + d.X;
        _translate.Y = _downTranslate.Y + d.Y;
        UpdateFloor();
        UpdateSemanticZoom();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();
        Cursor = null;
        if (!_panned && _downItem != null) GraphSource?.SelectItem(_downItem);
        else if (!_panned && _downRegion != null) FitRegion(_downRegion.Bounds);
        _downItem = null;
        _downRegion = null;
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragging = false;
        Cursor = null;
    }

    private object? ItemFrom(DependencyObject? d)
    {
        while (d != null && d != this)
        {
            if (d is ContentPresenter { Content: { } item } cp && _presenters.TryGetValue(item, out var mine) && mine == cp) return item;
            if (d is ButtonBase) return null;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    /// <summary>The region whose fill was clicked (only hit-testable at far / middle zoom).</summary>
    private RegionVisual? RegionFrom(DependencyObject? d)
    {
        while (d != null && d != this)
        {
            if (d is FrameworkElement { Tag: RegionVisual r } && _regions.Contains(r)) return r;
            if (d is ButtonBase) return null;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer : FrameworkElementAutomationPeer
    {
        public Peer(GraphCanvas owner) : base(owner) { }
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
        protected override string GetClassNameCore() => Owner.GetType().Name;
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => false;
    }
}
