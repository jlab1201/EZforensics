namespace EzForensics.Core.Cloud;

public enum CloudGraphKind { Account, Service, Group, Resource, More }

/// <summary>A node of one graph view. A resource that is in two views has a node in each.</summary>
public sealed class CloudGraphNode
{
    internal readonly List<CloudGraphNode> Kids = new();

    /// <summary>Unique in its view.</summary>
    public required string Key { get; init; }
    public required string Name { get; init; }
    public required string Service { get; init; }
    public required CloudGraphKind Kind { get; init; }
    public CloudResource? Resource { get; init; }
    public CloudGraphNode? Parent { get; init; }
    /// <summary>The view a click opens; null for everything outside the Account view.</summary>
    public string? OpensView { get; init; }
    /// <summary>What the node holds: resources for a service of the Account view, else its children.</summary>
    public int Count { get; internal set; }
    public IReadOnlyList<CloudGraphNode> Children => Kids;
    /// <summary>The "Show more" node of a long list.</summary>
    internal CloudGraphNode? More { get; set; }
}

/// <summary>
/// Every graph view of a snapshot, built once: Account, then one per service. Nesting is real containment (<see cref="CloudResource.ParentId"/>), as in
/// <see cref="CloudHierarchy"/>, so it works for any provider.
/// </summary>
public sealed class CloudGraph
{
    private readonly Dictionary<string, List<CloudGraphNode>> _roots = new();
    private readonly Dictionary<(string View, string Id), CloudGraphNode> _byResource = new();

    private CloudGraph() { }

    /// <summary><see cref="CloudServices.Other"/> is only a view when something is in it.</summary>
    public IReadOnlyList<string> Views { get; private set; } = Array.Empty<string>();

    /// <summary>One per account that has something in this view.</summary>
    public IReadOnlyList<CloudGraphNode> Roots(string view) => _roots.TryGetValue(view, out var r) ? r : Array.Empty<CloudGraphNode>();

    public CloudGraphNode? Find(string view, string resourceId) => _byResource.GetValueOrDefault((view, resourceId));

    public static CloudGraph Build(CloudSnapshot s, CancellationToken ct = default)
    {
        var g = new CloudGraph();
        var children = CloudHierarchy.ChildrenByParent(s);
        var scopes = CloudHierarchy.Build(s);
        g.Views = CloudServices.Ordered.Where(v => v != CloudServices.Other || s.Resources.Any(r => r.Service == v)).Prepend(CloudServices.Account).ToList();
        foreach (var v in g.Views) g._roots[v] = new();

        foreach (var scope in scopes)
        {
            ct.ThrowIfCancellationRequested();
            var mine = s.Resources.Where(r => scope.ResourceIds.Contains(r.Id)).ToList();
            var number = mine[0].Account;
            var root = g.Add(CloudServices.Account, null, scope.Key, number, CloudServices.Account, CloudGraphKind.Account, mine.FirstOrDefault(r => r.Service == CloudServices.Account));
            g._roots[CloudServices.Account].Add(root);
            foreach (var service in scope.Children)
                g.Add(CloudServices.Account, root, service.Key, service.Label, service.Service, CloudGraphKind.Service, null, service.Service).Count = service.Count;
            foreach (var service in scope.Children)
            {
                var view = g.Add(service.Service, null, service.Key, scopes.Count == 1 ? service.Label : $"{service.Label} · {number}", service.Service, CloudGraphKind.Service, null);
                g._roots[service.Service].Add(view);
                if (service.Service == CloudServices.Network) g.Network(view, mine, children, ct);
                else g.Groups(service.Service, view, mine.Where(r => r.Service == service.Service), null, ct);
            }
            foreach (var r in mine.Where(r => r.Service == CloudServices.Account && r != root.Resource)) g.Add(CloudServices.Account, root, r.Id, r.Name, r.Service, CloudGraphKind.Resource, r);
        }
        return g;
    }

    private CloudGraphNode Add(string view, CloudGraphNode? parent, string key, string name, string service, CloudGraphKind kind, CloudResource? resource, string? opens = null)
    {
        var node = new CloudGraphNode { Key = key, Name = name, Service = service, Kind = kind, Resource = resource, Parent = parent, OpensView = opens };
        if (parent != null) { parent.Kids.Add(node); parent.Count = parent.Kids.Count; }
        if (resource != null) _byResource[(view, resource.Id)] = node;
        return node;
    }

    /// <summary>A network that holds others stands on its own with its parts grouped by type; the rest is grouped by type.</summary>
    private void Network(CloudGraphNode root, List<CloudResource> all, ILookup<string, CloudResource> children, CancellationToken ct)
    {
        const string view = CloudServices.Network;
        var ids = all.Select(r => r.Id).ToHashSet();
        var top = all.Where(r => r.Service == view && (r.ParentId == null || !ids.Contains(r.ParentId))).ToList();
        var holders = top.Where(r => children[r.Id].Any()).Select(r => r.Type).ToHashSet();
        foreach (var r in top.Where(r => holders.Contains(r.Type)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            Groups(view, Add(view, root, r.Id, r.Name, r.Service, CloudGraphKind.Resource, r), children[r.Id], children, ct);
        Groups(view, root, top.Where(r => !holders.Contains(r.Type)), null, ct);
    }

    /// <summary>One group per type; types that hold others come first. <paramref name="children"/>: what is inside each resource hangs directly under it.</summary>
    private void Groups(string view, CloudGraphNode parent, IEnumerable<CloudResource> resources, ILookup<string, CloudResource>? children, CancellationToken ct)
    {
        foreach (var type in resources.GroupBy(r => r.Type).OrderByDescending(t => children != null && t.Any(r => children[r.Id].Any())).ThenBy(t => t.Key, StringComparer.OrdinalIgnoreCase))
        {
            var group = Add(view, parent, parent.Key + "|" + type.Key, CloudHierarchy.Plural(type.Key), type.First().Service, CloudGraphKind.Group, null);
            var todo = new Queue<(CloudGraphNode Parent, IEnumerable<CloudResource> Items)>();
            todo.Enqueue((group, type));
            while (todo.TryDequeue(out var next))
                foreach (var r in next.Items.OrderBy(r => r.Type, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    var node = Add(view, next.Parent, r.Id, r.Name, r.Service, CloudGraphKind.Resource, r);
                    if (children != null && children[r.Id].Any()) todo.Enqueue((node, children[r.Id]));
                }
        }
    }
}

/// <summary>What is open in one view, and which children of a long list are shown. What is shown never changes its order, so nothing moves when more is added.</summary>
public sealed class CloudGraphExpansion
{
    public const int Page = 200;
    private readonly Dictionary<CloudGraphNode, List<CloudGraphNode>> _open = new();

    /// <summary>Roots start open, everything else closed.</summary>
    public CloudGraphExpansion(CloudGraph graph)
    {
        foreach (var root in graph.Views.SelectMany(graph.Roots)) Open(root);
    }

    public bool IsOpen(CloudGraphNode n) => _open.ContainsKey(n);

    /// <summary>The drawn children, "Show more" last while there are others.</summary>
    public IReadOnlyList<CloudGraphNode> Shown(CloudGraphNode n)
    {
        if (!_open.TryGetValue(n, out var shown)) return Array.Empty<CloudGraphNode>();
        if (shown.Count == n.Children.Count) return shown;
        n.More ??= new CloudGraphNode { Key = n.Key + "|more", Name = "Show more", Service = n.Service, Kind = CloudGraphKind.More, Parent = n };
        return shown.Append(n.More).ToList();
    }

    public void Open(CloudGraphNode n)
    {
        if (n.Children.Count > 0 && !IsOpen(n)) _open[n] = n.Children.Take(Page).ToList();
    }

    public void Close(CloudGraphNode n) => _open.Remove(n);

    public void ShowMore(CloudGraphNode n)
    {
        if (!_open.TryGetValue(n, out var shown)) return;
        var have = shown.ToHashSet();
        shown.AddRange(n.Children.Where(c => !have.Contains(c)).Take(Page));
    }

    /// <summary>Opens the parents; a node past the shown ones is added after them, not everything before it.</summary>
    public void Reveal(CloudGraphNode n)
    {
        for (var p = n.Parent; p != null; n = p, p = p.Parent)
        {
            Open(p);
            if (!_open[p].Contains(n)) _open[p].Add(n);
        }
    }
}
