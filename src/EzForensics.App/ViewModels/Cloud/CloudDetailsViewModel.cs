using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Results;

namespace EzForensics.App.ViewModels.Cloud;

public sealed record CloudFactRow(string Label, string Value, bool IsHidden);
public sealed record CloudRelatedRow(string Id, string Kind, string Name, string Type, string Service);
public sealed record CloudEventRow(string Name, string Actor, string Time, string Error, string AccessKey = "", string Scan = "");
/// <summary>One thing inside a group; <paramref name="Note"/> is its type, or how much it holds.</summary>
public sealed record CloudGroupRow(CloudGraphNode Node, string Name, string Note, string Service);

/// <summary>The details of the selected resource, or on the Graph tab of the selected group. One instance per profile, whatever tab is shown.</summary>
public sealed partial class CloudDetailsViewModel : ObservableObject
{
    private const int JsonLimit = 200_000, LineLimit = 20_000, ValueLimit = 2_000, HiddenLimit = 100, GroupLimit = 200;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 128 };

    private readonly CloudSelection _selection;
    private readonly CloudProfileIndex _index;
    private readonly ResultsViewModel? _analyze;
    private readonly string _csv;
    /// <summary>The hidden values, only while they are shown. Never logged or stored.</summary>
    private JsonObject? _revealed;

    public CloudDetailsViewModel(CloudSelection selection, CloudProfileIndex index, ResultsViewModel? analyze)
    {
        _selection = selection;
        _index = index;
        _analyze = analyze;
        _csv = Path.Combine(index.Profile.Info.Dir, CloudPaths.Category, CloudPaths.Resources);
        selection.PropertyChanged += (_, _) => Show();
        Show();
    }

    /// <summary>0 overview, 1 related, 2 activity, 3 checks, 4 JSON.</summary>
    [ObservableProperty] private int _section;

    private CloudResource? Resource => _selection.Resource;
    public bool HasResource => !IsGroup && Resource != null;
    public bool IsEmpty => !IsGroup && Resource == null;

    // ------------------------------------------------------------ a group of the graph

    private bool _graphShown;
    /// <summary>Set by the page: a group is only shown beside the graph.</summary>
    public bool GraphShown
    {
        get => _graphShown;
        set
        {
            _graphShown = value;
            if (_selection.Group != null) OnPropertyChanged(string.Empty);
        }
    }

    private CloudGraphNode? Group => GraphShown ? _selection.Group : null;
    public bool IsGroup => Group != null;
    public string GroupName => Group is { } g ? CloudProfileIndex.Clip(g.Name) : "";
    public string GroupType => Group is not { } g ? "" : g.Kind == CloudGraphKind.Service ? "Service" : g.Service;
    public string GroupHeading => Group is { } g ? $"{g.Children.Count:N0} in {GroupName}" : "";
    public string GroupNote => Group is { } g && g.Children.Count > GroupLimit ? $"{GroupLimit:N0} of {g.Children.Count:N0}" : "";
    public IReadOnlyList<CloudGroupRow> GroupRows => Group?.Children.Take(GroupLimit).Select(c => new CloudGroupRow(c, CloudProfileIndex.Clip(c.Name),
        c.Resource is { } r ? CloudProfileIndex.Clip(r.Type) : c.Count.ToString("N0"), c.Service)).ToList() ?? (IReadOnlyList<CloudGroupRow>)Array.Empty<CloudGroupRow>();
    /// <summary>Shows a picked name in the graph.</summary>
    public Action<CloudGraphNode>? OpenNode { get; set; }

    [RelayCommand]
    private void JumpNode(CloudGroupRow row) => OpenNode?.Invoke(row.Node);
    public string Name => Resource is { } r ? CloudProfileIndex.Clip(r.Name) : "";
    public string Type => Resource is { } r ? CloudProfileIndex.Clip(r.Type) : "";

    public IReadOnlyList<CloudFactRow> Overview { get; private set; } = Array.Empty<CloudFactRow>();
    public IReadOnlyList<CloudRelatedRow> Related { get; private set; } = Array.Empty<CloudRelatedRow>();
    public string RelatedText => Related.Count == 0 ? "No related resources found in the imported files." : "";
    public IReadOnlyList<CloudEventRow> Activity { get; private set; } = Array.Empty<CloudEventRow>();
    public string ActivityText { get; private set; } = "";
    /// <summary>What the log covers, and whether it is all of it.</summary>
    public string ActivityPeriod { get; private set; } = "";
    public IReadOnlyList<CloudCheck> Checks { get; private set; } = Array.Empty<CloudCheck>();
    public string ChecksText => _index.Profile.Info.ChecksState is var part && part.State != CloudPartState.Done ? CloudViewModel.Describe(part)
        : Checks.Count > 0 ? "" : _index.Profile.Info.IsIncomplete(CloudPartKind.Checks) ? CloudChecksViewModel.NoneButIncomplete : "No failed checks.";
    public string ChecksBadge => Checks.Count == 0 ? "" : Checks.Count > 99 ? "99+" : Checks.Count.ToString();

    public bool CanReveal { get; private set; }
    public bool IsRevealed => _revealed != null;
    public string? RevealError { get; private set; }
    public Task Revealing { get; private set; } = Task.CompletedTask;
    public string Json { get; private set; } = "";
    /// <summary>Says that <see cref="Json"/> is cut.</summary>
    public string JsonNote { get; private set; } = "";
    /// <summary>The whole JSON, with hidden values only while they are shown.</summary>
    public string CopyText => Resource is { } r ? (_revealed ?? r.Json).ToJsonString(Indented) : "";

    private void Show()
    {
        _revealed = null;
        RevealError = null;
        var r = Resource;
        CanReveal = r != null && CloudSecrets.HasHidden(r.Json);
        Related = r == null ? Array.Empty<CloudRelatedRow>() : _index.Related[r.Id]
            .Where(x => _index.ById.ContainsKey(x.OtherId))
            .Select(x => (x.Kind, Row: _index.ById[x.OtherId]))
            .Select(x => new CloudRelatedRow(x.Row.Resource.Id, x.Kind, x.Row.Name, x.Row.Type, x.Row.Service)).ToList();
        ShowChecks(r);
        ShowActivity(r);
        ShowValues();
        ReadFlag();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>A part of the profile arrived. The selection, the section and shown hidden values stay.</summary>
    public void Reload()
    {
        ShowChecks(Resource);
        ShowActivity(Resource);
        OnPropertyChanged(string.Empty);
    }

    private void ShowChecks(CloudResource? r) => Checks = r == null ? Array.Empty<CloudCheck>() : _index.Checks[r.Id]
        .Select(c => c with { Title = CloudProfileIndex.Clip(c.Title), Reason = CloudProfileIndex.Clip(c.Reason, ValueLimit) }).ToList();

    private void ShowActivity(CloudResource? r)
    {
        var log = r == null ? null : _index.Profile.Activity.GetValueOrDefault(r.Id);
        Activity = log?.Newest.Select(e => new CloudEventRow(CloudProfileIndex.Clip(e.Name), CloudProfileIndex.Clip(e.Actor),
            e.Time == null ? "Unknown time" : CloudProfileIndex.Time(e.Time) + " UTC", CloudProfileIndex.Clip(e.Error), e.AccessKey.Length == 0 ? "" : "Access key: " + CloudProfileIndex.Clip(e.AccessKey),
            IsScan(e) ? "EzForensics scan" : "")).ToList()
            ?? (IReadOnlyList<CloudEventRow>)Array.Empty<CloudEventRow>();
        var info = _index.Profile.Info;
        ActivityText = !info.ActivityIncluded ? CloudViewModel.Describe(info.ActivityState)
            : log == null ? NoEvents(r, info)
            : log.Total > log.Newest.Count ? $"{log.Newest.Count:N0} of {log.Total:N0}" : "";
        ActivityPeriod = info.ActivityIncluded ? CloudProfileViewModel.Period(info) : "";
    }

    /// <summary>What can be said about a resource without events: nothing for a region and a time that were not read.</summary>
    private static string NoEvents(CloudResource? r, CloudProfileInfo info)
    {
        var one = r == null ? null : CloudTrailReader.LogRegion(r);
        var gaps = (info.ActivityGaps ?? Array.Empty<CloudActivityGap>()).Where(g => one == null || g.Region == one).ToList();
        if (gaps.Count == 0) return "No log events for this resource.";
        if (one == null) return "No log events in what was read. Not read: " + CloudProfileViewModel.Gaps(gaps) + ".";
        return gaps[0].From is { } from ? $"No log events since {CloudProfileViewModel.Utc(from)}. The log of {one} was not read before that."
            : $"The activity log of {one} was not read.";
    }

    /// <summary>A scan only reads: a change by the same identity at the same time is someone else's.</summary>
    private bool IsScan(CloudEvent e)
    {
        if (!CloudTrailReader.OnlyReads(e)) return false;
        var info = _index.Profile.Info;
        if (info.ScanIdentity is not { } identity || e.Time is not { } time) return false;
        var running = new[] { info.ResourcesState, info.ActivityState, info.ChecksState }.Any(p => p.State is CloudPartState.Waiting or CloudPartState.Running);
        // the log's times have whole seconds
        var from = info.StartedUtc.AddTicks(-(info.StartedUtc.Ticks % TimeSpan.TicksPerSecond));
        return time >= from && time <= (running ? DateTimeOffset.UtcNow : info.FinishedUtc) && CloudTrailReader.IsBy(e, identity);
    }

    /// <summary>The parts that change when hidden values are shown or hidden.</summary>
    private void ShowValues()
    {
        var r = Resource;
        var facts = new List<CloudFactRow>();
        if (r != null)
        {
            void Add(string label, string value) => facts.Add(new CloudFactRow(CloudProfileIndex.Clip(label), CloudProfileIndex.Clip(value, ValueLimit), false));
            Add("Type", r.Type);
            if (r.Created != null) Add("Created", CloudProfileIndex.Time(r.Created) + " UTC");
            Add("Region", r.Region);
            Add("Account", r.Account);
            Add("ID", r.NativeId);
            if (r.Arn != null) Add("ARN", r.Arn);
            foreach (var f in r.Facts) Add(f.Label, f.Value);
            AddHidden(facts, r.Json, _revealed, "");
        }
        Overview = facts;

        var json = r == null ? "" : CopyText;
        Json = Cut(json);
        JsonNote = Json.Length == json.Length ? "" : "Long text is cut here. Copy gives all of it.";
    }

    private static void AddHidden(List<CloudFactRow> rows, JsonNode? hidden, JsonNode? shown, string path)
    {
        if (rows.Count(f => f.IsHidden) >= HiddenLimit) return;
        if (hidden is JsonObject o)
            foreach (var (key, value) in o) AddHidden(rows, value, (shown as JsonObject)?[key], path.Length == 0 ? key : path + "." + key);
        else if (hidden is JsonArray a)
            for (var i = 0; i < a.Count; i++) AddHidden(rows, a[i], shown is JsonArray s && i < s.Count ? s[i] : null, $"{path}[{i}]");
        else if (hidden is JsonValue v && v.TryGetValue<string>(out var text) && text.Contains(CloudSecrets.Marker))
            rows.Add(new CloudFactRow(CloudProfileIndex.Clip(path), CloudProfileIndex.Clip(shown?.ToString() ?? text, ValueLimit), true));
    }

    private static string Cut(string json)
    {
        var text = new StringBuilder();
        var cut = false;
        foreach (var line in json.AsSpan().EnumerateLines())
        {
            if (text.Length >= JsonLimit) { cut = true; break; }
            var take = Math.Min(line.Length, Math.Min(LineLimit, JsonLimit - text.Length));
            text.Append(line[..take]);
            if (take < line.Length) { text.Append('…'); cut = true; }
            text.Append('\n');
        }
        return cut ? text.ToString() : json;
    }

    [RelayCommand]
    private void Reveal()
    {
        if (Resource is { } r && CanReveal) Revealing = RevealAsync(r);
    }

    private async Task RevealAsync(CloudResource r)
    {
        JsonObject? full = null;
        try { full = await CloudProfileStore.ReadUnredactedAsync(_index.Profile.Info, r, CancellationToken.None); }
        // the message of a parse error could quote the file, so only its kind is logged
        catch (Exception ex) { AppLog.Warn("Could not read the hidden values: " + ex.GetType().Name); }
        if (Resource != r) return;
        _revealed = full;
        RevealError = full == null ? "The original file is missing or has changed." : null;
        ShowValues();
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private void Hide()
    {
        _revealed = null;
        ShowValues();
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private void Jump(CloudRelatedRow row)
    {
        if (_index.ById.TryGetValue(row.Id, out var target)) _selection.Resource = target.Resource;
    }

    [RelayCommand]
    private void Copy()
    {
        try { System.Windows.Clipboard.SetDataObject(CopyText, true); }
        catch (System.Runtime.InteropServices.ExternalException ex) { AppLog.Warn("Could not copy to the clipboard: " + ex.Message); }
    }

    // ------------------------------------------------------------ the row flag of Resources.csv

    public string? FlagId { get; private set; }
    public string? FlagError { get; private set; }
    public Brush? FlagBrush => FlagId is { } id ? FlagBrushes.For(ResultsViewModel.FlagColorHex(id)) : null;
    public string FlagToolTip => FlagId is { } id ? "Flag: " + ResultsViewModel.FlagLabel(id) : "Flag";

    private long Row => Resource is { } r && _index.Profile.ResourceRows.TryGetValue(r.Id, out var row) ? row : -1;

    /// <summary>Reads the flag again: it can also be set in Analyze.</summary>
    public void RefreshFlag()
    {
        ReadFlag();
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private void CycleFlag() => SetFlag(FlagCatalog.Next(AppServices.Current.Settings.Flags, FlagId));

    public void SetFlag(string? flagId)
    {
        var row = Row;
        if (row < 0) return;
        FlagError = null;
        // Analyze's store would overwrite what another store saved, so it takes the change when it has the file open
        if (_analyze?.TrySetFlag(_csv, row, flagId) != true && (flagId != null || LeavesFindings(row)))
            WithStore(store => { store.SetFlag(new[] { row }, flagId); store.Flush(); });
        var error = FlagError;
        ReadFlag();
        FlagError ??= error;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Asks, as Analyze does, when the row is in a finding. False when the flag has to stay.</summary>
    private bool LeavesFindings(long row)
    {
        if (_analyze == null) return true;
        try { return _analyze.ConfirmUnflagIn(Path.GetDirectoryName(_index.Profile.Info.Dir)!, _csv, row); }
        catch (Exception ex)
        {
            AppLog.Error("Could not take the row out of its findings", ex);
            FlagError = "Could not read or save the flag.";
            return false;
        }
    }

    private void ReadFlag()
    {
        var row = Row;
        FlagId = null;
        FlagError = null;
        if (row < 0) return;
        if (_analyze?.HasOpen(_csv) == true) FlagId = _analyze.FlagIdOf(row);
        else WithStore(store => FlagId = store.GetFlagId(row));
    }

    private void WithStore(Action<RowFlagStore> use)
    {
        if (!File.Exists(_csv)) return;
        try
        {
            using var store = RowFlagStore.Open(_csv);
            use(store);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Could not use the flags of " + _csv, ex);
            FlagError = "Could not read or save the flag.";
        }
    }
}
