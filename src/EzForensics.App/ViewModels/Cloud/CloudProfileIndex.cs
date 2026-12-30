using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using EzForensics.Core.Cloud;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>One line of the resources table. Text from the files is cut for show; search looks at all of it.</summary>
public sealed class CloudResourceRow : ObservableObject
{
    private string _failedChecks = "";
    private string? _severity;
    public required CloudResource Resource { get; init; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Service { get; init; }
    public required string LocatedIn { get; init; }
    public required string Created { get; init; }
    /// <summary>Empty when there are none; else the number, or why there is none to show ("Not included", "Still running"...).</summary>
    public string FailedChecks { get => _failedChecks; set => SetProperty(ref _failedChecks, value); }
    /// <summary>The worst failed check; null when there is none.</summary>
    public string? Severity { get => _severity; set => SetProperty(ref _severity, value); }
    public required string Search { get; init; }
}

/// <summary>A node of the Scope tree.</summary>
public sealed partial class CloudScopeItem : ObservableObject
{
    public required ScopeNode Node { get; init; }
    public required string Label { get; init; }
    public required string Count { get; init; }
    public required IReadOnlyList<CloudScopeItem> Children { get; init; }
    /// <summary>Account and service rows carry the service marker.</summary>
    public required bool HasMarker { get; init; }
    public string Service => Node.Service;
    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private bool _isSelected;
}

/// <summary>What the resources table and the details panel look up, built once off the UI thread.</summary>
public sealed class CloudProfileIndex
{
    /// <summary>Replaced, with <see cref="Checks"/> and <see cref="Failed"/>, when a part of the profile arrives.</summary>
    public required CloudProfile Profile { get; set; }
    public required IReadOnlyList<CloudResourceRow> Rows { get; init; }
    public required IReadOnlyDictionary<string, CloudResourceRow> ById { get; init; }
    public required IReadOnlyList<CloudScopeItem> Scope { get; init; }
    /// <summary>By resource, the worst first.</summary>
    public ILookup<string, CloudCheck> Checks { get; private set; } = Array.Empty<CloudCheck>().ToLookup(c => c.ResourceId);
    /// <summary>Both ends of every relation, worded from the resource's side.</summary>
    public required ILookup<string, (string Kind, string OtherId)> Related { get; init; }
    public required CloudGraph Graph { get; init; }
    /// <summary>Graph nodes with a failed check on them or on something inside.</summary>
    public IReadOnlySet<CloudGraphNode> Failed { get; private set; } = new HashSet<CloudGraphNode>();

    public static CloudProfileIndex Build(CloudProfile profile, CancellationToken ct)
    {
        var s = profile.Snapshot;
        var locatedIn = CloudHierarchy.LocatedIn(s);
        var rows = new List<CloudResourceRow>(s.Resources.Count);
        foreach (var r in s.Resources)
        {
            ct.ThrowIfCancellationRequested();
            var place = locatedIn[r.Id];
            rows.Add(new CloudResourceRow
            {
                Resource = r, Name = Clip(r.Name), Type = Clip(r.Type), Service = r.Service, LocatedIn = Clip(place), Created = Time(r.Created),
                Search = string.Join('\n', r.Name, r.Type, r.NativeId, r.Arn, r.Id, place),
            });
        }
        var graph = CloudGraph.Build(s, ct);
        var index = new CloudProfileIndex
        {
            Profile = profile,
            Rows = rows,
            ById = rows.ToDictionary(r => r.Resource.Id),
            Scope = CloudHierarchy.Build(s).Select(n => Item(n, 0, ct)).ToList(),
            Related = s.Relations.SelectMany(x => new[] { (Id: x.FromId, x.Kind, Other: x.ToId), (Id: x.ToId, Kind: x.Reverse, Other: x.FromId) })
                .ToLookup(x => x.Id, x => (x.Kind, x.Other)),
            Graph = graph,
        };
        index.Update(profile);
        return index;
    }

    /// <summary>Takes the profile's checks and log as they are now; the rows stay the same objects.</summary>
    public void Update(CloudProfile profile)
    {
        Profile = profile;
        Checks = profile.Checks.Select(c => c.Check).OrderBy(c => Rank(c.Severity)).ToLookup(c => c.ResourceId);
        var part = profile.Info.ChecksState.State;
        // without all the checks, "none" can't be said
        var none = part == CloudPartState.Done ? "" : CloudViewModel.Word(part);
        foreach (var row in Rows)
        {
            var mine = Checks[row.Resource.Id];
            var count = mine.Count();
            row.FailedChecks = count == 0 ? none : count.ToString("N0", CultureInfo.CurrentCulture);
            row.Severity = mine.FirstOrDefault()?.Severity;
        }
        Failed = FailedNodes(Graph, Checks);
    }

    private static HashSet<CloudGraphNode> FailedNodes(CloudGraph graph, ILookup<string, CloudCheck> checks)
    {
        var failed = new HashSet<CloudGraphNode>();
        foreach (var view in graph.Views)
            foreach (var resource in checks)
                for (var n = graph.Find(view, resource.Key); n != null && failed.Add(n); n = n.Parent) { }
        // a service of the Account view stands for its whole view
        foreach (var service in graph.Roots(CloudServices.Account).SelectMany(a => a.Children).Where(c => c.OpensView != null))
            if (graph.Roots(service.OpensView!).Any(r => r.Key == service.Key && failed.Contains(r))) failed.Add(service);
        return failed;
    }

    private static CloudScopeItem Item(ScopeNode n, int depth, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return new CloudScopeItem
        {
            Node = n, Label = Clip(n.Label), Count = n.Count.ToString("N0", CultureInfo.CurrentCulture), HasMarker = depth < 2,
            // accounts, services and the networks themselves start open
            IsExpanded = depth < 2 || (depth == 2 && n.ResourceId != null),
            Children = n.Children.Select(c => Item(c, depth + 1, ct)).ToList(),
        };
    }

    private static int Rank(string severity)
    {
        for (var i = 0; i < OcsfChecks.Severities.Count; i++)
            if (OcsfChecks.Severities[i] == severity) return i;
        return OcsfChecks.Severities.Count;
    }

    /// <summary>SecurityChecks.csv as a finding's rows name it: from the case folder.</summary>
    internal static string ChecksPath(CloudProfileInfo info) =>
        Core.Analysis.AnalysisRow.Norm(Path.Combine(info.Name, CloudPaths.Category, CloudPaths.Checks));

    internal static string Time(DateTimeOffset? t) => t?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "";

    /// <summary>One very long value from a file must not stall the layout.</summary>
    internal static string Clip(string s, int max = 500) => s.Length <= max ? s : s[..max] + "…";
}
