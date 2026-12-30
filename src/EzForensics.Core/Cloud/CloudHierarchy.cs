namespace EzForensics.Core.Cloud;

/// <summary>A level of the Scope tree. <see cref="ResourceIds"/> is everything inside it, each resource once.</summary>
public sealed record ScopeNode(string Key, string Label, string Service, string? ResourceId, IReadOnlySet<string> ResourceIds, IReadOnlyList<ScopeNode> Children)
{
    public int Count => ResourceIds.Count;
}

/// <summary>
/// Where things sit: account, then service. What is inside a VPC is listed under it in Network, and again under Compute or Data (what it is).
/// Only a resource's <see cref="CloudResource.ParentId"/> decides the nesting, so this works for any provider.
/// </summary>
public static class CloudHierarchy
{
    public static string Plural(string type) =>
        type.EndsWith('y') && type.Length > 1 && !"aeiou".Contains(type[^2]) ? type[..^1] + "ies" : type.EndsWith('s') ? type : type + "s";

    /// <summary>One root per account.</summary>
    public static IReadOnlyList<ScopeNode> Build(CloudSnapshot s)
    {
        var children = ChildrenByParent(s);
        return s.Resources.GroupBy(r => (r.Provider, r.Account)).OrderBy(g => g.Key.Provider).ThenBy(g => g.Key.Account).Select(g =>
        {
            var key = g.Key.Provider + "|" + g.Key.Account;
            var services = CloudServices.Ordered.Select(svc => svc == CloudServices.Network ? Network(key, g.ToList(), children) : Service(key, svc, g))
                .Where(n => n.Count > 0).ToList();
            var account = g.FirstOrDefault(r => r.Service == CloudServices.Account);
            return new ScopeNode(key, $"{g.Key.Provider} · {g.Key.Account}", CloudServices.Account, account?.Id, g.Select(r => r.Id).ToHashSet(), services);
        }).ToList();
    }

    /// <summary>"Prod › Private 1a" for what is inside a network, otherwise the region ("Global", or "Unknown" when the files do not say).</summary>
    public static IReadOnlyDictionary<string, string> LocatedIn(CloudSnapshot s)
    {
        var byId = s.Resources.ToDictionary(r => r.Id);
        return s.Resources.ToDictionary(r => r.Id, r => Path(r, byId) is { Count: > 0 } p ? string.Join(" › ", p.Select(x => x.Name)) : r.Region);
    }

    /// <summary>The containers of a resource, outermost first. A parent loop in a damaged file ends the walk.</summary>
    public static List<CloudResource> Path(CloudResource r, IReadOnlyDictionary<string, CloudResource> byId)
    {
        var path = new List<CloudResource>();
        for (var p = r.ParentId; p != null && byId.TryGetValue(p, out var parent) && parent != r && !path.Contains(parent); p = parent.ParentId) path.Insert(0, parent);
        return path;
    }

    public static ILookup<string, CloudResource> ChildrenByParent(CloudSnapshot s)
    {
        var ids = s.Resources.Select(r => r.Id).ToHashSet();
        return s.Resources.Where(r => r.ParentId != null && ids.Contains(r.ParentId)).ToLookup(r => r.ParentId!);
    }

    private static ScopeNode Service(string key, string service, IEnumerable<CloudResource> all)
    {
        var mine = all.Where(r => r.Service == service).ToList();
        return Node(key + "|" + service, service, service, null, Types(key + "|" + service, service, mine, null), mine);
    }

    private static ScopeNode Network(string key, List<CloudResource> all, ILookup<string, CloudResource> children)
    {
        key += "|" + CloudServices.Network;
        var ids = all.Select(r => r.Id).ToHashSet();
        var top = all.Where(r => r.Service == CloudServices.Network && (r.ParentId == null || !ids.Contains(r.ParentId))).ToList();
        var containerTypes = top.Where(r => children[r.Id].Any()).Select(r => r.Type).ToHashSet();
        var containers = top.Where(r => containerTypes.Contains(r.Type)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .Select(r => Node(r.Id, $"{r.Type} · {r.Name}", CloudServices.Network, r.Id, Types(key + "|" + r.Id, CloudServices.Network, children[r.Id].ToList(), children), new[] { r })).ToList();
        var rest = Types(key, CloudServices.Network, top.Where(r => !containerTypes.Contains(r.Type)).ToList(), null);
        return Node(key, CloudServices.Network, CloudServices.Network, null, containers.Concat(rest).ToList(), Array.Empty<CloudResource>());
    }

    /// <summary>One node per type. Types that hold others (subnets) come first and list each of them.</summary>
    private static List<ScopeNode> Types(string key, string service, List<CloudResource> resources, ILookup<string, CloudResource>? children) =>
        resources.GroupBy(r => r.Type).Select(g =>
        {
            var k = key + "|" + g.Key;
            var holds = children != null && g.Any(r => children[r.Id].Any());
            var kids = !holds ? new List<ScopeNode>() : g.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Select(r => Node(r.Id, r.Name, service, r.Id, new List<ScopeNode>(), Inside(r, children!))).ToList();
            return Node(k, Plural(g.Key), service, null, kids, g);
        }).OrderByDescending(n => n.Children.Count > 0).ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase).ToList();

    private static IEnumerable<CloudResource> Inside(CloudResource r, ILookup<string, CloudResource> children)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<CloudResource>(new[] { r });
        while (stack.TryPop(out var x))
        {
            if (!seen.Add(x.Id)) continue;
            yield return x;
            foreach (var c in children[x.Id]) stack.Push(c);
        }
    }

    private static ScopeNode Node(string key, string label, string service, string? resourceId, IReadOnlyList<ScopeNode> kids, IEnumerable<CloudResource> own)
    {
        var ids = own.Select(r => r.Id).ToHashSet();
        foreach (var k in kids) ids.UnionWith(k.ResourceIds);
        return new ScopeNode(key, label, service, resourceId, ids, kids);
    }
}
