using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.App.Views;
using EzForensics.App.Views.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;

namespace EzForensics.App.ViewModels.Cloud;

public enum CloudRowState { Ready, Waiting, Running, Failed, Stopped }

/// <summary>A profile, or an import or scan that is not one (yet). A scan's profile can be listed while parts of it still run.</summary>
public sealed record CloudProfileRow(string Name, string Source, string Account, DateTimeOffset Started, CloudRowState State)
{
    public CloudProfileInfo? Info { get; init; }
    public string Resources { get; init; } = "";
    public string FailedChecks { get; init; } = "";
    public string? Reason { get; init; }
    public string Date => Started.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public bool IsReady => State == CloudRowState.Ready;
    public bool IsRunning => State == CloudRowState.Running;
    /// <summary>A part of the profile is still waiting or running.</summary>
    public bool IsBusy { get; init; }
    public bool HasStatus => State is CloudRowState.Waiting or CloudRowState.Failed or CloudRowState.Stopped;
    public string Status => State switch
    {
        CloudRowState.Waiting => "Waiting",
        CloudRowState.Failed => WithReason("Failed"),
        CloudRowState.Stopped => WithReason("Stopped"),
        _ => "",
    };
    private string WithReason(string word) => string.IsNullOrWhiteSpace(Reason) ? word : $"{word}: {Reason}";
}

/// <summary>The Cloud page: the open case's cloud profiles, and the one that is open.</summary>
public sealed partial class CloudViewModel : PageViewModel
{
    private readonly AppServices _s = S;
    private readonly Func<string?> _caseDir;
    private string? _shownCase;
    private readonly object _refreshLock = new();
    private Task _refreshing = Task.CompletedTask;
    private bool _refreshRuns, _refreshAgain;

    private readonly ResultsViewModel? _analyze;
    private readonly CloudToolCardViewModel? _awsCli, _prowler;

    /// <summary>"Waiting", "Still running" and so on: what stands in place of a part's number. Empty for a finished part.</summary>
    internal static string Word(CloudPartState state) => state switch
    {
        CloudPartState.NotIncluded => "Not included",
        CloudPartState.Waiting => "Waiting",
        CloudPartState.Running => "Still running",
        CloudPartState.Stopped => "Stopped",
        CloudPartState.Failed => "Failed",
        _ => "",
    };

    internal static string Describe(CloudPart part) => string.IsNullOrWhiteSpace(part.Reason) ? Word(part.State) : $"{Word(part.State)}: {CloudProfileIndex.Clip(part.Reason)}";

    /// <param name="awsCli">The cards of the Tools page; without them there is no "Run a scan".</param>
    public CloudViewModel(Func<string?> caseDir, ResultsViewModel? analyze = null, CloudToolCardViewModel? awsCli = null, CloudToolCardViewModel? prowler = null)
    {
        _analyze = analyze;
        (_awsCli, _prowler) = (awsCli, prowler);
        _caseDir = caseDir;
        _s.Queue.Jobs.CollectionChanged += OnJobsChanged;
        foreach (var j in _s.Queue.Jobs.Where(IsMine)) j.PropertyChanged += OnJobChanged;
    }

    public override string Title => PageNames.Cloud;
    public ObservableCollection<CloudProfileRow> Rows { get; } = new();
    /// <summary>The list was read and there is nothing in it.</summary>
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsListShown))] private CloudProfileViewModel? _opened;
    public bool IsListShown => Opened == null;

    public override void OnNavigatedTo()
    {
        Opened?.Details?.RefreshFlag();
        _ = RefreshAsync();
    }

    /// <summary>
    /// Completes when the list is newer than this call. Only one refresh reads at a time; however many are asked for meanwhile, one more follows.
    /// </summary>
    public Task RefreshAsync()
    {
        ShowCase();
        lock (_refreshLock)
        {
            _refreshAgain = true;
            if (_refreshRuns) return _refreshing;
            _refreshRuns = true;
            return _refreshing = RefreshUntilNewestAsync();
        }
    }

    private async Task RefreshUntilNewestAsync()
    {
        try
        {
            while (IsRefreshWanted()) await ReadListAsync();
        }
        catch
        {
            lock (_refreshLock) _refreshRuns = false;
            throw;
        }
    }

    private bool IsRefreshWanted()
    {
        lock (_refreshLock)
        {
            _refreshRuns = _refreshAgain;
            _refreshAgain = false;
            return _refreshRuns;
        }
    }

    /// <summary>Clears the list when another case is open now.</summary>
    private string? ShowCase()
    {
        var caseDir = _caseDir();
        caseDir = string.IsNullOrWhiteSpace(caseDir) ? null : Path.GetFullPath(caseDir);
        if (!string.Equals(caseDir, _shownCase, StringComparison.OrdinalIgnoreCase))
        {
            _shownCase = caseDir;
            Close();
            Rows.Clear();
            IsEmpty = false;
            Banner = null;
        }
        return caseDir;
    }

    private async Task ReadListAsync()
    {
        var caseDir = ShowCase();
        IReadOnlyList<CloudProfileInfo> profiles = Array.Empty<CloudProfileInfo>();
        IReadOnlyList<CloudUnfinished> unfinished = Array.Empty<CloudUnfinished>();
        var jobs = CloudScan.Snapshot(_s.Queue.Jobs);
        if (caseDir != null)
        {
            try
            {
                (profiles, unfinished) = await Task.Run(() =>
                {
                    CloudImport.ClearLeftovers(caseDir);
                    var cut = CloudProfileStore.Unfinished(caseDir);   // first: an import can finish in between
                    return ((IReadOnlyList<CloudProfileInfo>)CloudProfileStore.List(caseDir).Select(p => CloudScan.Live(p, jobs)).ToList(), cut);
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowError("Could not read the case", ex); }
        }
        if (!string.Equals(caseDir, _shownCase, StringComparison.OrdinalIgnoreCase)) return;   // another case was opened meanwhile; its own read follows
        // renamed or deleted in Analyze
        if (Opened is { } open)
        {
            if (profiles.FirstOrDefault(p => string.Equals(p.Dir, open.Info.Dir, StringComparison.OrdinalIgnoreCase)) is { } now) open.Update(now);
            else Close();
        }
        var rows = profiles.Select(Row).Concat(JobRows(caseDir, profiles)).Concat(CutOffRows(unfinished, profiles)).OrderByDescending(r => r.Started).ToList();
        if (!rows.SequenceEqual(Rows))
        {
            Rows.Clear();
            foreach (var r in rows) Rows.Add(r);
        }
        IsEmpty = Rows.Count == 0;
    }

    private static CloudProfileRow Row(CloudProfileInfo p)
    {
        var row = new CloudProfileRow(p.Name, p.SourceKind == "import" ? "Import" : "Scan", Account(p.Provider, string.Join(", ", p.Accounts)), p.StartedUtc, CloudRowState.Ready);
        if (p.Failure != null) return row with { State = CloudRowState.Failed, Reason = p.Failure };
        var resources = p.ResourcesState.State;
        return row with
        {
            // a scan's profile opens as soon as its resources are there
            Info = resources is CloudPartState.Waiting or CloudPartState.Running ? null : p,
            Resources = CountText(p.ResourcesState, p.Resources) + Incomplete(p, p.ResourcesState, CloudPartKind.Resources),
            FailedChecks = CountText(p.ChecksState, p.Checks) + Incomplete(p, p.ChecksState, CloudPartKind.Checks),
            IsBusy = new[] { p.ResourcesState, p.ActivityState, p.ChecksState }.Any(x => x.State is CloudPartState.Waiting or CloudPartState.Running),
        };
    }

    private static string Incomplete(CloudProfileInfo p, CloudPart part, CloudPartKind kind) => part.State == CloudPartState.Done && p.IsIncomplete(kind) ? " · incomplete" : "";

    internal static string CountText(CloudPart part, long count) =>
        part.State == CloudPartState.Done ? count.ToString("N0", CultureInfo.CurrentCulture) : Word(part.State);

    private static string Account(string provider, string accounts) => $"{provider} · {(accounts.Length > 0 ? accounts : "Unknown")}";

    /// <summary>Imports and scans of this case that have no profile.json: the latest job of each profile folder.</summary>
    private IEnumerable<CloudProfileRow> JobRows(string? caseDir, IReadOnlyList<CloudProfileInfo> profiles)
    {
        if (caseDir == null) return Array.Empty<CloudProfileRow>();
        var done = profiles.Select(p => p.Dir).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _s.Queue.Jobs.Where(j => IsMine(j) && string.Equals(j.CaseDir, caseDir, StringComparison.OrdinalIgnoreCase))
            .GroupBy(j => Path.GetDirectoryName(j.Spec.OutputDir)!, StringComparer.OrdinalIgnoreCase)
            .Where(g => !done.Contains(g.Key))
            .Select(g => (Dir: g.Key, Job: g.MaxBy(j => j.QueueSequence)!))
            .Where(x => x.Job.State != JobState.Succeeded)   // finished, then renamed or deleted in Analyze
            .Select(x => new CloudProfileRow(Path.GetFileName(x.Dir), x.Job.Spec.ToolId == CloudImport.ToolId ? "Import" : "Scan",
                Account(x.Job.Details.GetValueOrDefault("cloud.provider", ""), x.Job.Details.GetValueOrDefault("cloud.accounts", "")),
                x.Job.StartUtc is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : DateTimeOffset.UtcNow,
                x.Job.State switch
                {
                    JobState.Queued => CloudRowState.Waiting,
                    JobState.Running => CloudRowState.Running,
                    JobState.Cancelled or JobState.Skipped => CloudRowState.Stopped,
                    _ => CloudRowState.Failed,
                }) { Reason = x.Job.StatusReason });
    }

    /// <summary>Imports that ended with the app. One with a job in the list is shown by <see cref="JobRows"/>.</summary>
    private IEnumerable<CloudProfileRow> CutOffRows(IReadOnlyList<CloudUnfinished> unfinished, IReadOnlyList<CloudProfileInfo> profiles)
    {
        var known = _s.Queue.Jobs.Where(IsMine).Select(j => Path.GetDirectoryName(j.Spec.OutputDir)!).Concat(profiles.Select(p => p.Dir)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return unfinished.Where(u => !known.Contains(u.Dir)).Select(u => new CloudProfileRow(Path.GetFileName(u.Dir), "Import", "Unknown", u.StartedUtc, CloudRowState.Stopped) { Reason = u.Reason });
    }

    private static bool IsMine(Job j) => j.Spec.ToolId == CloudImport.ToolId || CloudScan.IsScan(j.Spec.ToolId);

    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var added = e.NewItems?.OfType<Job>().Where(IsMine).ToList() ?? new();
        foreach (var j in added) j.PropertyChanged += OnJobChanged;
        if (added.Count > 0 || e.OldItems?.OfType<Job>().Any(IsMine) == true || e.Action == NotifyCollectionChangedAction.Reset)
            AppServices.OnUi(() => _ = RefreshAsync());
    }

    private void OnJobChanged(object? sender, PropertyChangedEventArgs e)
    {
        // not StatusReason: a running job changes it with every line of progress, and it is set before the state that ends the job
        if (e.PropertyName != nameof(Job.State)) return;
        AppServices.OnUi(() => _ = RefreshAsync());
        if (sender is Job { IsFinished: true } job) _ = RefreshWhenRecordedAsync(job);
    }

    /// <summary>A scan's job can still write to profile.json after its state says that it ended.</summary>
    private async Task RefreshWhenRecordedAsync(Job job)
    {
        await job.Recorded;
        AppServices.OnUi(() => _ = RefreshAsync());
    }

    [RelayCommand]
    private void Open(CloudProfileRow row)
    {
        Banner = null;
        if (row.Info is { } info) Opened = new CloudProfileViewModel(info, _analyze);
        else if (row.State is CloudRowState.Failed or CloudRowState.Stopped) ShowMessage($"{row.Name}. {row.Status}", InfoSeverity.Error);
    }

    [RelayCommand]
    private void Back() => Close();

    private void Close()
    {
        Opened?.Cancel();
        Opened = null;
    }

    private bool CanRunScan() => _awsCli != null && _prowler != null;

    [RelayCommand(CanExecute = nameof(CanRunScan))]
    private async Task RunScanAsync()
    {
        var caseDir = _caseDir();
        var vm = new CloudScanViewModel(string.IsNullOrWhiteSpace(caseDir) ? null : caseDir, _awsCli!, _prowler!);
        new CloudScanWindow(vm) { Owner = System.Windows.Application.Current?.MainWindow }.ShowDialog();
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var caseDir = _caseDir();
        var owner = System.Windows.Application.Current?.MainWindow;
        var vm = new CloudImportViewModel(string.IsNullOrWhiteSpace(caseDir) ? null : caseDir,
            () => Dialogs.PickFileOrFolder("Select an archive, or open a folder and click Open to use the folder", "Archives and folders|*.zip;*.7z;*.rar;*.tar;*.tgz;*.tar.gz;*.gz|All files|*.*"),
            (request, ct) => System.Windows.Application.Current!.Dispatcher.InvokeAsync(() => ArchivePasswordWindow.Ask(
                System.Windows.Application.Current.Windows.OfType<CloudImportWindow>().FirstOrDefault() ?? owner, request, ct)).Task);
        new CloudImportWindow(vm) { Owner = owner }.ShowDialog();
        await RefreshAsync();
    }
}
