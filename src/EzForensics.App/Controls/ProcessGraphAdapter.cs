using System.Windows;
using EzForensics.App.ViewModels;
using EzForensics.Core.Processes;

namespace EzForensics.App.Controls;

/// <summary>
/// Places a process tree for the <see cref="GraphCanvas"/>: <see cref="ProcessTreeLayout"/> over <see cref="IProcessGraphSource.LayoutRoots"/> /
/// <see cref="IProcessGraphSource.LayoutChildren"/> (processes and same-name stacks), the boot chain and the role regions. One per source: it holds the drawn rows.
/// </summary>
internal sealed class ProcessGraphAdapter : IGraphSource
{
    private readonly IProcessGraphSource _tree;
    /// <summary>
    /// Layout cells of the drawn items (one tree: a new source gets a new adapter). An expand / collapse keeps every cell unless an expanded subtree
    /// would overlap it, then pushes it (and everything below) down; a collapse leaves gaps (<see cref="ProcessTreeLayout.Update{T}"/>); a full re-layout runs when <see cref="IProcessGraphSource.LayoutGeneration"/> changes.
    /// </summary>
    private readonly Dictionary<object, TreeLayoutPoint> _slots = new();
    /// <summary>Base row of every item: its row in the last full layout, or where it was first placed; a collapse puts items pushed down by an expand back on it.</summary>
    private readonly Dictionary<object, double> _baseRows = new();
    private int? _generation;
    /// <summary>The boot chain of the last layout (<see cref="ProcessRegions.BootChain{T}"/>).</summary>
    public HashSet<object> Boot { get; } = new(ReferenceEqualityComparer.Instance);

    public event Action? LayoutInvalidated;
    public event Action<object>? CenterRequested;
    public event Action? FitRequested;

    public ProcessGraphAdapter(IProcessGraphSource tree)
    {
        _tree = tree;
        tree.LayoutInvalidated += OnLayoutInvalidated;
        tree.CenterRequested += OnCenterRequested;
        tree.FitRequested += OnFitRequested;
    }

    /// <summary>The tree outlives the canvas: stop listening to it.</summary>
    public void Detach()
    {
        _tree.LayoutInvalidated -= OnLayoutInvalidated;
        _tree.CenterRequested -= OnCenterRequested;
        _tree.FitRequested -= OnFitRequested;
    }

    private void OnLayoutInvalidated() => LayoutInvalidated?.Invoke();
    private void OnCenterRequested(ProcessNodeViewModel node) => CenterRequested?.Invoke(node);
    private void OnFitRequested() => FitRequested?.Invoke();

    public void SelectItem(object item) { if (item is ProcessNodeViewModel node) _tree.SelectNode(node); }

    public GraphScene Layout(bool reset)
    {
        // full: a new tree / template, or an explicit re-layout (Fit, Show whole tree, a new path, Show exited); else drawn items stay put unless pushed down
        bool full = reset || _generation != _tree.LayoutGeneration || _slots.Count == 0;
        _generation = _tree.LayoutGeneration;
        // the boot tree first, then every orphaned tree (root not boot chain) together in one block, a row step apart from it (one Orphaned region)
        static bool IsBootRoot(object r) => ProcessRegions.IsBootName(BootName(r));
        var roots = ProcessRegions.BootFirst(_tree.LayoutRoots(), IsBootRoot);
        object? firstOrphan = roots.Count > 0 && IsBootRoot(roots[0]) ? roots.FirstOrDefault(r => !IsBootRoot(r)) : null;
        bool GroupStart(object r) => ReferenceEquals(r, firstOrphan);
        const double orphanGap = ProcessGraphCanvas.LayoutNodeHeight + ProcessGraphCanvas.VerticalGap;
        var layout = full
            ? ProcessTreeLayout.Compute(roots, _tree.LayoutChildren, ProcessGraphCanvas.LayoutNodeWidth, ProcessGraphCanvas.LayoutNodeHeight, ProcessGraphCanvas.HorizontalGap, ProcessGraphCanvas.VerticalGap, ProcessGraphCanvas.RootGap, GroupStart, orphanGap)
            : ProcessTreeLayout.Update(roots, _tree.LayoutChildren, _slots, ProcessGraphCanvas.LayoutNodeWidth + ProcessGraphCanvas.HorizontalGap, ProcessGraphCanvas.LayoutNodeHeight + ProcessGraphCanvas.VerticalGap, ProcessGraphCanvas.RootGap, _baseRows, GroupStart, orphanGap);
        if (full) _baseRows.Clear();
        foreach (var (item, pos) in layout.Positions) if (full || !_baseRows.ContainsKey(item)) _baseRows[item] = pos.Y;
        _slots.Clear();
        foreach (var (item, pos) in layout.Positions) _slots[item] = pos;
        return new GraphScene(layout.Positions, layout.Edges, BuildRegions(layout.Positions, layout.Edges),
            ProcessGraphCanvas.LayoutNodeWidth + ProcessGraphCanvas.HorizontalGap, static p => p is ProcessNodeViewModel { IsGhost: true });
    }

    /// <summary>A nameless ghost (an uncaptured parent nothing names) above a boot-chain name is treated as the top of the boot chain; any other is an orphan root.</summary>
    private static string? BootName(object item) => item switch
    {
        ProcessNodeViewModel { IsGhost: true } g when string.IsNullOrEmpty(g.Node.Name) =>
            g.AllChildren.Any(c => ProcessRegions.IsBootName(c.Node.Name)) ? "System" : null,
        ProcessNodeViewModel n => n.Node.Name,
        ProcessStackViewModel s => s.Name,
        _ => null,
    };

    /// <summary>
    /// With every layout (never on zoom / pan): the boot chain of the drawn tree and one region per boot-chain parent around the subtrees of its off-chain
    /// children (<see cref="ProcessRegions"/>), in the dominant role's colour.
    /// </summary>
    private List<GraphRegion> BuildRegions(IReadOnlyDictionary<object, TreeLayoutPoint> positions, IEnumerable<(object Parent, object Child)> edges)
    {
        var regions = new List<GraphRegion>();
        Boot.Clear();
        var kids = new Dictionary<object, List<object>>(ReferenceEqualityComparer.Instance);
        var hasParent = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var (parent, child) in edges)
        {
            if (!kids.TryGetValue(parent, out var l)) kids[parent] = l = new List<object>();
            l.Add(child);
            hasParent.Add(child);
        }
        IReadOnlyList<object> Kids(object i) => kids.TryGetValue(i, out var l) ? l : Array.Empty<object>();
        var roots = positions.Keys.Where(i => !hasParent.Contains(i)).ToList();
        foreach (var b in ProcessRegions.BootChain(roots, Kids, BootName)) Boot.Add(b);
        static int Weight(object i) => i switch { ProcessNodeViewModel { IsGhost: true } => 0, ProcessStackViewModel s => Math.Max(1, s.Count), _ => 1 };
        foreach (var region in ProcessRegions.Build(roots, Kids, Boot, Weight).OrderByDescending(r => r.Processes))
        {
            var parent = region.Parent as ProcessNodeViewModel;
            if (parent == null && !region.Orphaned) continue;
            var roles = new Dictionary<(string Text, string Key), int>();
            void Count(string text, string key, int n) { if (key.Length > 0) roles[(text, key)] = roles.GetValueOrDefault((text, key)) + n; }
            foreach (var item in region.Items)
            {
                if (item is ProcessNodeViewModel n) Count(n.RoleText, n.RoleKey, 1);
                else if (item is ProcessStackViewModel s) foreach (var m in s.Members) Count(m.RoleText, m.RoleKey, 1);
            }
            var tiles = RegionTiles(region.Groups.Select(g => g.Where(positions.ContainsKey).Select(i => positions[i])), ProcessGraphCanvas.LayoutNodeHeight + ProcessGraphCanvas.VerticalGap);
            var roleList = roles.Select(kv => new RegionRole(kv.Key.Text, kv.Key.Key, kv.Value)).ToList();
            var dominant = ProcessRegions.Dominant(roleList);
            string key = dominant.Count > 0 ? dominant[0].Key : "Other";

            string pid = region.Orphaned ? "Orphaned" : parent!.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            regions.Add(new GraphRegion("Results.ProcessTree.Region." + pid, "Brush.Role." + key, tiles));
        }
        return regions;
    }

    /// <summary>Region padding around its items' anchors (layout units), extra room for the name pill (it runs +x / −y in layout terms).</summary>
    private const double RegionPad = 80, RegionPillPad = 40;

    /// <summary>One layout rectangle per run of adjacent groups (rows at most a row step apart; a boot sibling in between splits them), padded.</summary>
    private static List<Rect> RegionTiles(IEnumerable<IEnumerable<TreeLayoutPoint>> groups, double rowStep)
    {
        var rects = groups.Select(g => g.ToList()).Where(g => g.Count > 0)
            .Select(g => new Rect(new Point(g.Min(p => p.X), g.Min(p => p.Y)), new Point(g.Max(p => p.X), g.Max(p => p.Y))))
            .OrderBy(r => r.Y).ToList();
        var runs = new List<Rect>();
        foreach (var r in rects)
        {
            if (runs.Count > 0 && r.Y - runs[^1].Bottom <= rowStep + 1) runs[^1] = Rect.Union(runs[^1], r);
            else runs.Add(r);
        }
        return runs.ConvertAll(r => new Rect(r.X - RegionPad, r.Y - RegionPad - RegionPillPad, r.Width + 2 * RegionPad + RegionPillPad, r.Height + 2 * RegionPad + RegionPillPad));
    }
}
