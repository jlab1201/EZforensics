using System.ComponentModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>The password boxes of the window. The view model reads them when it needs them and keeps no copy.</summary>
public interface IScanSecrets
{
    string Secret { get; }
    string Token { get; }
    void Clear();
}

/// <summary>The three steps of Run a scan. <see cref="Close"/> must be called when the window goes away.</summary>
public sealed partial class CloudScanViewModel : CloudCaseViewModel
{
    private const string DefaultName = "AWS scan";

    private readonly Func<string, CancellationToken, Task<IReadOnlyList<string>>> _listProfiles;
    private readonly Action<string> _copy;
    private readonly string? _tempRoot;
    private readonly CancellationTokenSource _closed = new();
    private bool _wantChecks = true, _profilesListed;
    private int _copies;

    /// <param name="openCase">The open case; null = step 1 asks for a new one.</param>
    public CloudScanViewModel(string? openCase, CloudToolCardViewModel awsCli, CloudToolCardViewModel prowler,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>>? listProfiles = null, Action<string>? copy = null, string? tempRoot = null)
        : base(openCase)
    {
        (AwsCli, Prowler) = (awsCli, prowler);
        _listProfiles = listProfiles ?? ((exe, ct) => Core.Cloud.Aws.AwsCli.ProfilesAsync(ct, exe));
        _copy = copy ?? (text => System.Windows.Clipboard.SetDataObject(text, true));
        _tempRoot = tempRoot;
        AwsCli.PropertyChanged += OnToolChanged;
        Prowler.PropertyChanged += OnToolChanged;
        // a running install is the card's: looking again now would see half of it
        Detection = Task.WhenAll(new[] { AwsCli, Prowler }.Where(c => !c.IsBusy).Select(c => c.DetectCommand.ExecuteAsync(null)));
    }

    public event Action? CloseRequested;
    /// <summary>Completes when the tools have been looked for.</summary>
    public Task Detection { get; }
    /// <summary>Completes when the profiles of this computer have been listed.</summary>
    public Task ProfilesLoading { get; private set; } = Task.CompletedTask;
    public IScanSecrets? Secrets { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText), nameof(IsFirstStep), nameof(IsSecondStep), nameof(IsThirdStep), nameof(CanGoBack), nameof(CanGoOn))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand), nameof(RunScanCommand))]
    private int _step = 1;
    public string StepText => $"Step {Step} of 3";
    public bool IsFirstStep => Step == 1;
    public bool IsSecondStep => Step == 2;
    public bool IsThirdStep => Step == 3;
    public bool CanGoBack => Step > 1;
    public bool CanGoOn => Step < 3;

    // ---------------------------------------------------------------- the tools

    public CloudToolCardViewModel AwsCli { get; }
    public CloudToolCardViewModel Prowler { get; }
    private static bool Ready(CloudToolCardViewModel c) => c.Found && !c.IsBusy;
    private static bool Missing(CloudToolCardViewModel c) => c.IsBusy || c.Status == "NotInstalled";
    public bool CliMissing => Missing(AwsCli);
    public bool ProwlerMissing => Missing(Prowler);

    public string CliLine => AwsCli.IsBusy ? Installing("the AWS CLI", AwsCli)
        : $"The AWS CLI is not installed. It is a {AwsCliSetup.DownloadMB} MB download, {AwsCliSetup.DiskMB} MB on disk, and Windows asks for administrator once.";

    public string ProwlerLine => Prowler.IsBusy ? Installing("Prowler", Prowler)
        : $"Prowler is not installed, so there are no security checks. Installing takes about 16 minutes and {Core.Cloud.Aws.Prowler.DiskMB / 1000.0:0.0} GB, and needs Windows long paths.";

    private static string Installing(string what, CloudToolCardViewModel c) => $"Installing {what}. {c.StepText}. It goes on if you close this window.";

    private void OnToolChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(CloudToolCardViewModel.Status) or nameof(CloudToolCardViewModel.IsBusy) or nameof(CloudToolCardViewModel.StepText))) return;
        OnPropertyChanged(string.Empty);
        NextCommand.NotifyCanExecuteChanged();
        RunScanCommand.NotifyCanExecuteChanged();
    }

    // ---------------------------------------------------------------- step 2

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AccessText), nameof(RemoveText))] private bool _includeActivity = true;
    public bool CanRunChecks => Ready(Prowler);
    public bool RunChecks
    {
        get => CanRunChecks && _wantChecks;
        set
        {
            _wantChecks = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AccessText));
            OnPropertyChanged(nameof(AccessHint));
            OnPropertyChanged(nameof(RemoveText));
        }
    }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AccessText), nameof(AccessHint), nameof(ShowPolicy))] private bool _showScript;
    public bool ShowPolicy
    {
        get => !ShowScript;
        set => ShowScript = !value;
    }

    private ScanParts Parts => new(IncludeActivity, RunChecks);
    public string AccessText => ShowScript ? AwsPolicy.Script(Parts) : AwsPolicy.Json(Parts);
    public string RemoveText => AwsPolicy.RemoveScript(Parts);
    public string AccessHint =>
        ShowScript ? "Paste into AWS CloudShell. It creates a scan user with this access. It makes no keys: make the access keys for EzForensicsScan in IAM."
        : RunChecks ? "Paste into IAM > Policies. Also attach the AWS policies SecurityAudit and ViewOnlyAccess."
        : "Paste into IAM > Policies.";

    [ObservableProperty] private string _copyText = "Copy";
    [ObservableProperty] private string? _copyProblem;

    [RelayCommand]
    private void Copy()
    {
        try { _copy(AccessText); }
        catch (ExternalException ex)
        {
            AppLog.Warn("Could not copy the access text: " + ex.Message);
            CopyProblem = "The clipboard is in use by another program. Try again.";
            return;
        }
        CopyProblem = null;
        CopyText = "Copied";
        _ = RestoreCopyTextAsync(++_copies);
    }

    private async Task RestoreCopyTextAsync(int copy)
    {
        await Task.Delay(1500);
        if (copy == _copies) CopyText = "Copy";
    }

    // ---------------------------------------------------------------- step 3

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseKeys), nameof(KeyProblem), nameof(AccessNote))]
    [NotifyCanExecuteChangedFor(nameof(RunScanCommand))]
    private bool _useProfile = true;
    public bool UseKeys
    {
        get => !UseProfile;
        set => UseProfile = !value;
    }

    public string AccessNote => UseProfile ? "No keys are typed into EzForensics." : "Keys are used for this scan only and are not saved.";

    [ObservableProperty] private IReadOnlyList<string> _profiles = Array.Empty<string>();
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(RunScanCommand))] private string? _selectedProfile;
    /// <summary>Why there is nothing to choose; null when there is.</summary>
    [ObservableProperty] private string? _profilesText;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(KeyProblem))] [NotifyCanExecuteChangedFor(nameof(RunScanCommand))] private string _keyId = "";

    /// <summary>A password box changed.</summary>
    public void KeysChanged()
    {
        OnPropertyChanged(nameof(KeyProblem));
        RunScanCommand.NotifyCanExecuteChanged();
    }

    private string Secret => Secrets?.Secret ?? "";
    private string Token => Secrets?.Token ?? "";
    /// <summary>Why the typed key can't be used; null before anything is typed. It never repeats a value.</summary>
    public string? KeyProblem => UseKeys && (KeyId.Length > 0 || Secret.Length > 0 || Token.Length > 0) ? AwsAccess.Problem(KeyId, Secret, Token) : null;

    private async Task ListProfilesAsync()
    {
        _profilesListed = true;
        ProfilesText = null;
        try
        {
            var names = await _listProfiles(AwsCli.Location!, _closed.Token);
            Profiles = names;
            SelectedProfile = names.Contains("default") ? "default" : names.FirstOrDefault();
            if (names.Count == 0) ProfilesText = "No AWS sign-in was found on this computer.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error("Could not list the AWS profiles", ex);
            ProfilesText = ex.Message;
            _profilesListed = false;   // the next visit of this step tries again
        }
    }

    // ---------------------------------------------------------------- the buttons

    private bool CanNext() => Step == 1 ? CaseChosen && Ready(AwsCli) : Step == 2;

    [RelayCommand(CanExecute = nameof(CanNext))]
    private void Next()
    {
        Step++;
        Error = null;
        if (Step == 3 && !_profilesListed) ProfilesLoading = ListProfilesAsync();
    }

    [RelayCommand]
    private void Back() => Step--;

    protected override void OnCaseFolderSet() => NextCommand.NotifyCanExecuteChanged();

    [ObservableProperty] private string? _error;

    private bool CanRunScan() => Step == 3 && CaseChosen && Ready(AwsCli)
        && (UseProfile ? SelectedProfile != null : AwsAccess.Problem(KeyId, Secret, Token) == null);

    [RelayCommand(CanExecute = nameof(CanRunScan))]
    private void RunScan()
    {
        var caseDir = CaseDir;
        try
        {
            if (NeedsCase)
            {
                Directory.CreateDirectory(caseDir);
                CaseLayout.EnsureMarker(caseDir);
            }
            var access = UseProfile ? AwsAccess.FromProfile(SelectedProfile!) : AwsAccess.FromKeys(KeyId, Secret, Token);
            CloudScan.Start(_s.Queue, access, Parts, string.IsNullOrWhiteSpace(Name) ? DefaultName : Name.Trim(), caseDir,
                AwsCli.Location, prowlerExe: Prowler.Location, tempRoot: _tempRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AppLog.Error("Could not start the cloud scan", ex);
            Error = ex.Message;
            return;
        }
        ClearKeys();
        if (NeedsCase) _s.OpenCase(caseDir);
        CloseRequested?.Invoke();
    }

    private void ClearKeys()
    {
        KeyId = "";
        Secrets?.Clear();
    }

    /// <summary>Forgets what was typed. A running install goes on: it belongs to the Tools page's card.</summary>
    public void Close()
    {
        ClearKeys();
        _closed.Cancel();
        AwsCli.PropertyChanged -= OnToolChanged;
        Prowler.PropertyChanged -= OnToolChanged;
    }
}
