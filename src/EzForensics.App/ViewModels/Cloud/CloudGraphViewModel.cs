using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Controls;
using EzForensics.Core.Cloud;
using EzForensics.Core.Processes;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>A drawn node, or a stub: the far end of a related link that is in another view.</summary>
public sealed partial class CloudGraphItem : ObservableObject
{
    /// <summary>Null for a stub.</summary>
    public CloudGraphNode? Node { get; init; }
    /// <summary>What a click selects.</summary>
    public CloudResource? Resource { get; init; }
    public required string Name { get; init; }
    public required string Service { get; init; }
    public required string Glyph { get; init; }
    public required string ToolTipText { get; init; }
    public required string AutomationId { get; init; }
    public bool IsStub => Node == null;
    public string CountText { get; init; } = "";
    /// <summary>The count is a button that opens the node here; a service of the Account view opens its own view instead.</summary>
    public bool CanOpen => Node is { Children.Count: > 0 };
    public IRelayCommand? ToggleCommand { get; init; }
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSelected;
    /// <summary>A failed check on it, or inside it while it is closed.</summary>
    [ObservableProperty] private bool _hasFailedCheck;
}

/// <summary>The Graph tab: one view per service. The selection is shared with the other tabs.</summary>
public sealed partial class CloudGraphViewModel : ObservableObject
{
    private readonly CloudSelection _selection;
    private readonly Action _showRelated;
    private bool _clicking, _revealPending, _isShown;

    public CloudGraphViewModel(CloudProfileIndex index, CloudSelection selection, Action showRelated)
    {
        Index = index;
        _selection = selection;
        _showRelated = showRelated;
        Views = index.Graph.Views.Select(v => new CloudGraphView(this, v)).ToList();
        _view = Views[0];
        _view.IsCurrent = true;
        _revealPending = selection.Resource != null;
        selection.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CloudSelection.Resource)) OnSelected(); };
    }

    internal CloudProfileIndex Index { get; }
    internal CloudResource? Selected => _selection.Resource;
    internal CloudGraphNode? SelectedGroup => _selection.Group;

    /// <summary>Selects a resource and brings it into sight, also when it is already the selected one.</summary>
    public void ShowResource(CloudResource resource)
    {
        _selection.Group = null;
        if (Selected != resource) _selection.Resource = resource;
        else
        {
            _revealPending = true;
            if (IsShown) Reveal();
        }
    }

    /// <summary>A name picked from a group's list in the details panel.</summary>
    public void ShowNode(CloudGraphNode node)
    {
        if (node.Resource != null)
        {
            ShowResource(node.Resource);
            return;
        }
        _selection.Group = node;
        var top = node;
        while (top.Parent != null) top = top.Parent;
        // another view may have been chosen since the list was made
        View = Views.First(v => Index.Graph.Roots(v.Name).Contains(top));
        View.Open(node);
        View.Reveal(node);
    }
    /// <summary>Draws again: the failed checks changed. Open nodes and cameras stay.</summary>
    public void Redraw()
    {
        foreach (var v in Views) v.Refresh();
    }

    public IReadOnlyList<CloudGraphView> Views { get; }
    [ObservableProperty] private CloudGraphView _view;

    /// <summary>A resource picked in another tab is looked up when this one is opened.</summary>
    public bool IsShown
    {
        get => _isShown;
        set
        {
            _isShown = value;
            if (value && _revealPending) Reveal();
        }
    }

    partial void OnViewChanged(CloudGraphView? oldValue, CloudGraphView newValue)
    {
        if (oldValue != null) oldValue.IsCurrent = false;
        newValue.IsCurrent = true;
    }

    [RelayCommand]
    private void Show(CloudGraphView view) => View = view;

    private void OnSelected()
    {
        if (_clicking) return;
        _revealPending = true;
        if (IsShown) Reveal();
    }

    /// <summary>Stays in the current view when the resource is in it, else opens the view of its service.</summary>
    private void Reveal()
    {
        _revealPending = false;
        var graph = Index.Graph;
        if (Selected is { } r && (graph.Find(View.Name, r.Id) ?? graph.Find(r.Service, r.Id)) is { } node)
        {
            if (graph.Find(View.Name, r.Id) == null) View = Views.Single(v => v.Name == r.Service);
            View.Reveal(node);
        }
        else View.Refresh();
    }

    internal void Click(CloudGraphItem item)
    {
        if (item.IsStub)
        {
            if (item.Resource == null) _showRelated();
            else _selection.Resource = item.Resource;
            return;
        }
        var node = item.Node!;
        if (node.OpensView != null)
        {
            View = Views.Single(v => v.Name == node.OpensView);
            _selection.Group = Index.Graph.Roots(node.OpensView).FirstOrDefault(r => r.Key == node.Key);
            View.Refresh();
            return;
        }
        if (node.Resource != null)
        {
            _selection.Group = null;
            _clicking = true;
            try { _selection.Resource = node.Resource; }
            finally { _clicking = false; }
            _revealPending = false;
        }
        else if (node.Kind != CloudGraphKind.More) _selection.Group = node;
        View.Open(node);
    }
}

/// <summary>One service of the graph. It keeps its own open nodes and camera while the profile is open.</summary>
public sealed partial class CloudGraphView : ObservableObject, IGraphSource
{
    /// <summary>More stubs than this are one "N more".</summary>
    private const int MaxStubs = 8;
    /// <summary>From the right edge of what is drawn to the stubs' diamonds.</summary>
    private const double StubGap = 64;

    private readonly CloudGraphViewModel _owner;
    private readonly CloudGraph _graph;
    private readonly CloudGraphExpansion _expansion;
    private readonly Dictionary<CloudGraphNode, CloudGraphItem> _items = new();
    private readonly Dictionary<string, CloudGraphItem> _stubs = new();
    private Dictionary<CloudGraphNode, TreeLayoutPoint> _placed = new();
    /// <summary>The node that was clicked: opening it can put a gap above it, and it has to stay under the mouse.</summary>
    private CloudGraphNode? _keep;
    private double _shift;

    internal CloudGraphView(CloudGraphViewModel owner, string name)
    {
        _owner = owner;
        _graph = owner.Index.Graph;
        _expansion = new CloudGraphExpansion(_graph);
        Name = name;
    }

    public string Name { get; }
    /// <summary>For the colour.</summary>
    public string Service => Name;
    [ObservableProperty] private bool _isCurrent;
    public bool IsEmpty => _graph.Roots(Name).Count == 0;
    public string EmptyText => Name switch
    {
        CloudServices.Account => "No resources in this profile",
        CloudServices.Iam => "No IAM resources in this profile",
        _ => $"No {Name.ToLowerInvariant()} resources in this profile",
    };

    /// <summary>Where the canvas looked last; null until this view has been on screen.</summary>
    public GraphCamera? Camera { get; set; }
    /// <summary>An item to bring into sight, kept until the canvas has a size.</summary>
    public object? PendingCenter { get; set; }
    /// <summary>The selected node and the far ends of its links, from the last layout: they keep their names far out. The selected one is first.</summary>
    public IReadOnlyList<(CloudGraphItem Item, TreeLayoutPoint At)> Marked { get; private set; } = Array.Empty<(CloudGraphItem, TreeLayoutPoint)>();
    /// <summary>The related links of the selected node, from the last layout.</summary>
    public IReadOnlyList<(TreeLayoutPoint From, TreeLayoutPoint To)> Links { get; private set; } = Array.Empty<(TreeLayoutPoint, TreeLayoutPoint)>();
    public IReadOnlyList<(string Name, Rect Area)> RegionNames { get; private set; } = Array.Empty<(string, Rect)>();

    public event Action? LayoutInvalidated;
    public event Action<object>? CenterRequested;
    public event Action? FitRequested { add { } remove { } }
    /// <summary>Another canvas draws this view now: the page was left and built again.</summary>
    public event Action? TakenOver;
    public void TakeOver() => TakenOver?.Invoke();

    public void SelectItem(object item) => _owner.Click((CloudGraphItem)item);

    internal void Refresh() => LayoutInvalidated?.Invoke();

    internal void Open(CloudGraphNode node)
    {
        if (node.Kind == CloudGraphKind.More) _expansion.ShowMore(node.Parent!);
        else _expansion.Open(node);
        _keep = node.Kind == CloudGraphKind.More ? node.Parent : node;
        Refresh();
    }

    private void Toggle(CloudGraphNode node)
    {
        if (_expansion.IsOpen(node)) _expansion.Close(node);
        else _expansion.Open(node);
        _keep = node;
        Refresh();
    }

    internal void Reveal(CloudGraphNode node)
    {
        _expansion.Reveal(node);
        Refresh();
        PendingCenter = ItemOf(node);
        CenterRequested?.Invoke(PendingCenter);
    }

    public GraphScene Layout(bool reset)
    {
        var result = CloudGraphLayout.Compute(_graph, Name, _expansion);
        if (_keep != null && _placed.TryGetValue(_keep, out var was) && result.Positions.TryGetValue(_keep, out var now)) _shift = was.Y - now.Y;
        _keep = null;
        _placed = result.Positions.ToDictionary(p => p.Key, p => p.Value with { Y = p.Value.Y + _shift });

        var positions = new Dictionary<object, TreeLayoutPoint>(_placed.Count + MaxStubs, ReferenceEqualityComparer.Instance);
        CloudGraphNode? selected = null;
        var group = _owner.SelectedGroup;
        foreach (var (node, at) in _placed)
        {
            var item = ItemOf(node);
            item.IsExpanded = _expansion.IsOpen(node);
            item.HasFailedCheck = _owner.Index.Failed.Contains(node) && (!item.IsExpanded || node.Resource != null && _owner.Index.Checks.Contains(node.Resource.Id));
            item.IsSelected = group != null ? node == group : node.Resource != null && node.Resource == _owner.Selected;
            if (item.IsSelected) selected = node;
            positions[item] = at;
        }
        var areas = result.Regions.Select(r => (r.Node, Area: new Rect(new Point(r.X, r.Y + _shift), new Point(r.Right, r.Bottom + _shift)))).ToList();
        var marked = new List<(CloudGraphItem, TreeLayoutPoint)>();
        if (selected != null) marked.Add((ItemOf(selected), _placed[selected]));
        Links = selected?.Resource == null || group != null ? Array.Empty<(TreeLayoutPoint, TreeLayoutPoint)>() : Relate(selected, positions, areas.ConvertAll(a => a.Area), marked);
        Marked = marked;
        RegionNames = areas.ConvertAll(a => (ItemOf(a.Node).Name, a.Area));
        return new GraphScene(positions, result.Edges.Select(e => ((object)ItemOf(e.Parent), (object)ItemOf(e.Child))).ToList(),
            areas.ConvertAll(a => new GraphRegion("Cloud.Graph.Region." + CloudProfileIndex.Clip(a.Node.Key), FillKey(a.Node.Service), new[] { a.Area })),
            CloudGraphLayout.ColumnStep, static _ => false);
    }

    /// <summary>Links to what is drawn here, and a stub for each related resource that only another view has. Its parents are not linked: a line already says so.</summary>
    private List<(TreeLayoutPoint, TreeLayoutPoint)> Relate(CloudGraphNode selected, Dictionary<object, TreeLayoutPoint> positions, List<Rect> areas,
        List<(CloudGraphItem, TreeLayoutPoint)> marked)
    {
        var from = _placed[selected];
        var links = new List<(TreeLayoutPoint, TreeLayoutPoint)>();
        var elsewhere = new List<CloudResource>();
        foreach (var id in _owner.Index.Related[selected.Resource!.Id].Select(x => x.OtherId).Distinct())
        {
            if (_graph.Find(Name, id) is { } node)
            {
                if (_placed.TryGetValue(node, out var to) && !IsInside(selected, node))
                {
                    links.Add((from, to));
                    marked.Add((ItemOf(node), to));
                }
            }
            else if (_owner.Index.ById.TryGetValue(id, out var row)) elsewhere.Add(row.Resource);
        }
        if (elsewhere.Count == 0) return links;

        var stubs = elsewhere.Take(elsewhere.Count > MaxStubs ? MaxStubs - 1 : MaxStubs).Select(StubOf).ToList();
        if (elsewhere.Count > stubs.Count) stubs.Add(MoreStub(elsewhere.Count - stubs.Count));
        // beside everything drawn on their rows; the node boxes and paddings are those of the layout
        double top = from.Y - CloudGraphLayout.PadTop, bottom = from.Y + (stubs.Count - 1) * CloudGraphLayout.RowStep + CloudGraphLayout.PadBottom;
        var x = _placed.Values.Where(p => p.Y + CloudGraphLayout.PadBottom > top && p.Y - CloudGraphLayout.PadTop < bottom).Max(p => p.X + CloudGraphLayout.PadTop);
        foreach (var a in areas.Where(a => a.Bottom > top && a.Top < bottom)) x = Math.Max(x, a.Right);
        for (var i = 0; i < stubs.Count; i++)
        {
            var at = new TreeLayoutPoint(x + StubGap, from.Y + i * CloudGraphLayout.RowStep);
            positions[stubs[i]] = at;
            links.Add((from, at));
            marked.Add((stubs[i], at));
        }
        return links;
    }

    private static bool IsInside(CloudGraphNode n, CloudGraphNode outer)
    {
        for (var p = n.Parent; p != null; p = p.Parent) if (p == outer) return true;
        return false;
    }

    // ------------------------------------------------------------ items: one object per node, so the canvas keeps it

    private CloudGraphItem ItemOf(CloudGraphNode node)
    {
        if (_items.TryGetValue(node, out var item)) return item;
        return _items[node] = new CloudGraphItem
        {
            Node = node, Resource = node.Resource, Name = OneLine(node.Name), Service = node.Service, Glyph = Glyph(node),
            ToolTipText = node.Resource == null ? OneLine(node.Name) : $"{OneLine(node.Name)}\n{OneLine(node.Resource.Type)}",
            AutomationId = "Cloud.Graph.Node." + CloudProfileIndex.Clip(node.Key),
            CountText = node.Count == 0 ? "" : node.Count.ToString("N0", CultureInfo.CurrentCulture),
            ToggleCommand = new RelayCommand(() => Toggle(node)),
        };
    }

    private CloudGraphItem StubOf(CloudResource r)
    {
        if (_stubs.TryGetValue(r.Id, out var item)) return item;
        return _stubs[r.Id] = new CloudGraphItem
        {
            Resource = r, Name = OneLine(r.Name), Service = r.Service, Glyph = Glyph(r.Type, r.Service),
            ToolTipText = $"{OneLine(r.Name)}\n{OneLine(r.Type)}\nOpen in {r.Service}", AutomationId = "Cloud.Graph.Stub." + CloudProfileIndex.Clip(r.Id),
        };
    }

    private static CloudGraphItem MoreStub(int count) => new()
    {
        Name = $"{count:N0} more", Service = "", Glyph = "\uE712", ToolTipText = "Show all related resources", AutomationId = "Cloud.Graph.Stub.More",
    };

    /// <summary>Names come from files: one short line, whatever is in them.</summary>
    private static string OneLine(string s) =>
        string.Concat(CloudProfileIndex.Clip(s).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));

    private static string Glyph(CloudGraphNode n) => n.Kind == CloudGraphKind.More ? "\uE712" : Glyph(n.Kind == CloudGraphKind.Service ? "" : n.Resource?.Type ?? n.Name, n.Service);

    private static string Glyph(string type, string service)
    {
        bool Is(string word) => type.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (Is("security group")) return "\uE83D";
        if (Is("polic")) return "\uE8A5";
        if (Is("role")) return "\uE8D7";
        if (Is("group")) return "\uE716";
        if (Is("bucket")) return "\uE8B7";
        if (Is("secret")) return "\uE72E";
        return service switch
        {
            CloudServices.Account => "\uE753", CloudServices.Iam => "\uE77B", CloudServices.Network => "\uE968", CloudServices.Compute => "\uE950",
            CloudServices.Data => "\uE7F1", CloudServices.Logging => "\uE81C", _ => "\uE713",
        };
    }

    /// <summary>The same colours as CloudFill in CloudStyles.xaml.</summary>
    private static string FillKey(string service) => "Brush.Role." + service switch
    {
        CloudServices.Account => "System", CloudServices.Iam => "Admin", CloudServices.Network => "Desktop", CloudServices.Compute => "Shells",
        CloudServices.Data => "Services", CloudServices.Logging => "Security", _ => "Other",
    };
}
