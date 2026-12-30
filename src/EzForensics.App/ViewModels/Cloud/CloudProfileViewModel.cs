using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.Core.Cloud;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>The open profile. Its tabs bind to <see cref="Profile"/>, which is null while loading and when it can't be read.</summary>
public sealed partial class CloudProfileViewModel : ObservableObject
{
    private readonly AppServices _s = AppServices.Current;
    private readonly CancellationTokenSource _cts = new();

    private readonly ResultsViewModel? _analyze;
    private CloudProfileIndex? _index;
    private bool _hasActivity, _hasChecks;

    public CloudProfileViewModel(CloudProfileInfo info, ResultsViewModel? analyze = null)
    {
        _analyze = analyze;
        Info = info;
        Loading = Updating = LoadAsync();
    }

    public CloudProfileInfo Info { get; private set; }
    public string Name => Info.Name;
    public string CaseDir => Path.GetDirectoryName(Info.Dir)!;
    /// <summary>Completes when the profile is loaded or <see cref="Error"/> is set.</summary>
    public Task Loading { get; }
    /// <summary>Completes when the latest <see cref="Update"/> is applied.</summary>
    public Task Updating { get; private set; }

    [ObservableProperty] private CloudProfile? _profile;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private string? _error;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDetails))] private int _selectedTab;
    private const int ResourcesTab = 0, GraphTab = 1, ChecksTab = 2;
    public CloudSelection Selection { get; } = new();
    /// <summary>Null until loaded, and when there are no resources.</summary>
    [ObservableProperty] private CloudResourcesViewModel? _resources;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowDetails))] private CloudDetailsViewModel? _details;
    [ObservableProperty] private CloudChecksViewModel? _checks;
    /// <summary>The Security checks tab has its own panel.</summary>
    public bool ShowDetails => Details != null && SelectedTab != ChecksTab;
    [ObservableProperty] private CloudGraphViewModel? _graph;

    public string ResourcesText => Info.ResourcesState.State == CloudPartState.Done
        ? CloudViewModel.CountText(Info.ResourcesState, Info.Resources) : CloudViewModel.Describe(Info.ResourcesState);
    /// <summary>Logs but no configuration: the activity is read in Analyze.</summary>
    public bool ActivityOnly => Info.ActivityIncluded && !Info.ResourcesIncluded;
    public string ActivityOnlyText => (Info.SourceKind == "import" ? "No configuration files were imported, so there are no resources." : "No resources were read.")
        + (Period(Info) is { Length: > 0 } period ? " " + period : "");

    /// <summary>The period the log covers, and that it is incomplete when its part did not finish. Empty when neither is known.</summary>
    internal static string Period(CloudProfileInfo info)
    {
        var lines = new List<string>();
        if (info.ActivityState.State is CloudPartState.Stopped or CloudPartState.Failed) lines.Add("Incomplete. " + CloudViewModel.Describe(info.ActivityState));
        if (info is { ActivityFrom: { } from, ActivityTo: { } to }) lines.Add($"Period covered: {Utc(from)} to {Utc(to)}");
        if (info.ActivityGaps is { Count: > 0 } gaps) lines.Add("Not read: " + Gaps(gaps));
        return string.Join('\n', lines);
    }

    internal static string Gaps(IEnumerable<CloudActivityGap> gaps) =>
        string.Join(", ", gaps.OrderBy(g => g.From != null).Select(g => g.Region + (g.From is { } from ? " before " + Utc(from) : "")));

    internal static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    private IEnumerable<(string Name, CloudPart Part, bool Included)> Unfinished => new[]
    {
        ("Resources", Info.ResourcesState, Info.ResourcesIncluded), ("Activity", Info.ActivityState, Info.ActivityIncluded),
        ("Security checks", Info.ChecksState, Info.ChecksIncluded),
    }.Where(p => p.Item2.State is CloudPartState.Stopped or CloudPartState.Failed);

    /// <summary>One line on what is missing; empty when nothing is. It opens to <see cref="Notes"/>.</summary>
    public string NotesHeader
    {
        get
        {
            var parts = Unfinished.Select(p => p.Included ? p.Name + " incomplete" : $"{p.Name}: {CloudViewModel.Word(p.Part.State)}").ToList();
            var denied = Info.NotRead?.Count(n => n.Denied) ?? 0;
            var other = (Info.NotRead?.Count ?? 0) - denied;
            if (denied > 0) parts.Add($"Not allowed to read: {denied:N0}");
            if (other > 0) parts.Add($"Could not read: {other:N0}");
            return string.Join(" · ", parts);
        }
    }

    public IReadOnlyList<string> Notes => Unfinished
        .Select(p => $"{p.Name}: {CloudViewModel.Describe(p.Part)}" + (p.Included ? ". What was read is shown and is incomplete." : ""))
        .Concat((Info.NotRead ?? Array.Empty<CloudNotRead>()).OrderByDescending(n => n.Denied).Select(n =>
            $"{(n.Denied ? "Not allowed to read" : "Could not read")}: {CloudProfileIndex.Clip(n.What)} ({CloudProfileIndex.Clip(n.Region)}). {CloudProfileIndex.Clip(n.Reason)}"))
        .ToList();

    /// <summary>The profile as the list just read it. A part that has arrived is loaded alone; what is on screen stays.</summary>
    public void Update(CloudProfileInfo info)
    {
        // the list is read again often: without news, the lists on screen are not rebuilt
        var news = !Shown(info).Equals(Shown(Info));
        Info = info;
        if (news) Updating = ApplyAsync(Updating);
    }

    private static object Shown(CloudProfileInfo i) => (i.ResourcesState, i.ActivityState, i.ChecksState, i.ActivityIncluded, i.ChecksIncluded,
        i.NotRead?.Count, i.ActivityFrom, i.ActivityTo, i.ActivityGaps?.Count, i.FinishedUtc, i.ScanIdentity);

    private async Task ApplyAsync(Task earlier)
    {
        await earlier;
        if (Profile is not { } profile) return;
        var info = Info;
        try
        {
            var activity = info.ActivityIncluded && !_hasActivity && _index != null;
            var checks = info.ChecksIncluded && !_hasChecks;
            profile = profile with
            {
                Info = info,
                Activity = activity ? await CloudProfileStore.LoadActivityAsync(info.Dir, _cts.Token) : profile.Activity,
                Checks = checks ? await CloudProfileStore.LoadChecksAsync(info.Dir, _cts.Token) : profile.Checks,
            };
            _hasActivity |= activity;
            _hasChecks |= checks;
            _index?.Update(profile);
            Profile = profile;
            Details?.Reload();
            if (checks)
            {
                Checks = NewChecks(profile);
                Graph?.Redraw();
            }
            else Checks?.Update(info);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Could not load the new part of the cloud profile", ex);
            Error = "Could not load the new part of this profile. " + ex.Message;
        }
        OnPropertyChanged(nameof(ResourcesText));
        OnPropertyChanged(nameof(ActivityOnly));
        OnPropertyChanged(nameof(ActivityOnlyText));
        OnPropertyChanged(nameof(NotesHeader));
        OnPropertyChanged(nameof(Notes));
    }

    private CloudChecksViewModel NewChecks(CloudProfile profile) => new(profile, _index, ShowInGraph, ShowResource, _analyze);

    [RelayCommand]
    private void OpenActivity() => _s.OpenInResults(CaseDir, Path.Combine(Info.Dir, CloudPaths.Category, CloudPaths.Activity));

    public void Cancel() => _cts.Cancel();

    partial void OnSelectedTabChanged(int value)
    {
        if (Details != null) Details.GraphShown = value == GraphTab;
        if (Graph != null) Graph.IsShown = value == GraphTab;
    }

    private void ShowInGraph(CloudResource r)
    {
        Graph!.ShowResource(r);
        SelectedTab = GraphTab;
    }

    private void ShowResource(CloudResource r)
    {
        SelectedTab = ResourcesTab;
        Resources!.Show(r);
    }

    private async Task LoadAsync()
    {
        try
        {
            var profile = await CloudProfileStore.LoadAsync(Info.Dir, _cts.Token);
            _hasActivity = profile.Info.ActivityIncluded;
            _hasChecks = profile.Info.ChecksIncluded;
            // the parts as the job queue knows them, not as the file has them
            profile = profile with { Info = Info };
            var token = _cts.Token;
            CloudProfileIndex? index = null;
            if (Info.ResourcesIncluded)
            {
                _index = index = await Task.Run(() => CloudProfileIndex.Build(profile, token), token);
                Resources = new CloudResourcesViewModel(index, Selection);
                var details = new CloudDetailsViewModel(Selection, index, _analyze) { GraphShown = SelectedTab == GraphTab };
                Graph = new CloudGraphViewModel(index, Selection, () => details.Section = 1) { IsShown = SelectedTab == GraphTab };
                details.OpenNode = Graph.ShowNode;
                Details = details;
            }
            // the checks also list without resources (a profile of Prowler results only)
            Checks = await Task.Run(() => NewChecks(profile), token);
            Profile = profile;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Could not open the cloud profile", ex);
            Error = "Could not open this profile. " + ex.Message;
        }
        finally { IsLoading = false; }
    }
}
