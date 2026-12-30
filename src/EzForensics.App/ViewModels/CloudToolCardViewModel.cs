using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;
using EzForensics.Core.Plaso;

namespace EzForensics.App.ViewModels;

/// <summary>Tools card of a program "Run a scan" needs: status, version, location, Install / Update from the tools table.</summary>
public abstract partial class CloudToolCardViewModel : ObservableObject
{
    protected readonly Action<string, Exception> OnError;
    protected readonly Action<string, InfoSeverity> OnMessage;
    private CancellationTokenSource? _cts;

    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isDetecting;
    [ObservableProperty] private LogBuffer? _log;
    [ObservableProperty] private string _stepText = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ProgressIndeterminate))] private bool _progressDeterminate;
    [ObservableProperty] private double _progress;
    public bool ProgressIndeterminate => !ProgressDeterminate;
    /// <summary>Why the last install failed or was cancelled, for a window that offers the install.</summary>
    [ObservableProperty] private string? _problem;

    protected CloudToolCardViewModel(Action<string, Exception> onError, Action<string, InfoSeverity> onMessage)
    {
        OnError = onError;
        OnMessage = onMessage;
    }

    protected static AppServices S => AppServices.Current;

    public abstract string Name { get; }
    public abstract string Usage { get; }
    public abstract string SourceHelp { get; }
    public string? Location { get; private set; }
    public string? Version { get; private set; }
    private bool _probed;
    public bool Found => Location != null;
    public virtual bool UpdateAvailable => false;
    public string Status => IsDetecting || !_probed ? "Detecting" : !Found ? "NotInstalled" : UpdateAvailable ? "UpdateAvailable" : "Installed";
    public string StatusLabel => Status switch
    {
        "Detecting" => "Detecting…",
        "NotInstalled" => "Not installed",
        "UpdateAvailable" => "Update available",
        _ => "Installed",
    };
    public string VersionText => Version ?? "-";
    public abstract string TestedText { get; }
    public string LocationText => Location ?? "-";
    public abstract string Headline { get; }
    public virtual bool ShowUninstall => false;

    /// <summary>Why it can't be replaced or removed now; null when it can.</summary>
    public virtual string? InUse => null;

    /// <summary>Blocking: where the program is and which version it is.</summary>
    protected abstract (string? Location, string? Version) Find();

    /// <summary>Installs or updates it, reporting through <see cref="Log"/>, <see cref="StepText"/> and <see cref="Progress"/>.</summary>
    protected abstract Task InstallCoreAsync(CancellationToken ct);

    public void OnNavigatedTo()
    {
        if (!_probed && !IsDetecting) _ = RefreshAsync();
    }

    protected async Task RefreshAsync()
    {
        IsDetecting = true;
        Raise();
        try
        {
            (Location, Version) = await Task.Run(Find);
            _probed = true;
        }
        catch (Exception ex) { OnError($"{Name} detection failed", ex); }
        finally
        {
            IsDetecting = false;
            Raise();
        }
    }

    protected void Raise()
    {
        foreach (var n in new[] { nameof(Found), nameof(Status), nameof(StatusLabel), nameof(VersionText), nameof(LocationText), nameof(Headline), nameof(ShowUninstall) })
            OnPropertyChanged(n);
        InstallCommand.NotifyCanExecuteChanged();
        UninstallCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => Raise();

    private bool CanRun() => !IsBusy;
    private bool CanCancel() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private Task DetectAsync() => RefreshAsync();

    /// <summary>Install, update and repair are the same steps.</summary>
    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task InstallAsync()
    {
        if (IsBusy) return;
        Problem = null;
        IsBusy = true;
        _cts = new CancellationTokenSource();
        Progress = 0;
        ProgressDeterminate = false;
        Log?.Dispose();
        Log = new LogBuffer();
        Log.Enqueue($"> Install {Name}");
        try
        {
            if (InUse is { } why) throw new InvalidOperationException(why);
            await InstallCoreAsync(_cts.Token);
            await RefreshAsync();
            if (Found) OnMessage($"{Name} {Version} installed.", InfoSeverity.Success);
            else OnMessage($"The installer finished, but {Name} was not found. See the log, then click Detect again.", InfoSeverity.Warning);
        }
        catch (OperationCanceledException ex)
        {
            Problem = ex.Message;
            OnMessage($"Install of {Name} cancelled. {ex.Message}", InfoSeverity.Warning);
        }
        catch (Exception ex)
        {
            Problem = ex.Message;
            Log?.Enqueue("ERROR: " + ex.Message);
            OnError($"Install {Name} failed", ex);
        }
        finally
        {
            IsBusy = false;
            StepText = "";
            ProgressDeterminate = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task UninstallAsync()
    {
        if (InUse is { } why) OnMessage(why, InfoSeverity.Warning);
        else await UninstallCoreAsync();
    }

    protected virtual Task UninstallCoreAsync() => Task.CompletedTask;
}

/// <summary>Tools card "AWS CLI". It has no Uninstall: it is installed for all users and may have been there before EZ Forensics.</summary>
public sealed class AwsCliCardViewModel(Action<string, Exception> onError, Action<string, InfoSeverity> onMessage) : CloudToolCardViewModel(onError, onMessage)
{
    public override string Name => "AWS CLI";
    public override string Usage => "Reads the account. Importing files does not need it.";
    public override string SourceHelp => "Found in the install folder for all users, then on PATH. Version 1 is not used.";
    public override string Headline => Found
        ? $"Ready: AWS CLI {Version}."
        : $"Not installed. Install it from the Tools table (≈{AwsCliSetup.DownloadMB} MB download from AWS, ≈{AwsCliSetup.DiskMB} MB on disk). Windows asks for administrator once.";
    public override string TestedText => "Version 2 (AWS's latest)";
    public override string? InUse => CloudScan.UsesAwsCli(S.Queue.Jobs) ? "A cloud scan is using the AWS CLI. Wait for it or stop it, then try again." : null;

    protected override (string?, string?) Find()
    {
        var exe = AwsCli.Find();
        return (exe, exe == null ? null : AwsCli.Version(exe));
    }

    protected override async Task InstallCoreAsync(CancellationToken ct)
    {
        StepText = $"Downloading and installing (≈{AwsCliSetup.DownloadMB} MB)";
        ProgressDeterminate = true;
        var log = Log!;
        var workDir = S.Maintenance.NewLogDir("awscli");
        using var http = S.CreateHttpClient();
        http.Timeout = Timeout.InfiniteTimeSpan;
        await AwsCliSetup.InstallAsync(http, workDir, line =>
        {
            log.Enqueue(line);
            AppLog.Info("AWS CLI setup: " + line);
        }, new Progress<double>(p => { Progress = p; ProgressDeterminate = p < 1; }), ct);
    }
}

/// <summary>Tools card "Prowler".</summary>
/// <param name="findPython">The Python to base it on; null = look for one, or download the private one.</param>
/// <param name="longPaths">Whether Windows long paths are on; null = ask Windows.</param>
public sealed class ProwlerCardViewModel(Action<string, Exception> onError, Action<string, InfoSeverity> onMessage,
    Func<PythonInfo?>? findPython = null, Func<bool>? longPaths = null) : CloudToolCardViewModel(onError, onMessage)
{
    public override string Name => "Prowler";
    public override string Usage => "Checks the account's security. Importing Prowler results does not need it.";
    public override string SourceHelp => "EZ Forensics' own environment (%LOCALAPPDATA%\\EzForensicsData\\prowler\\venv), based on the private Python shared with plaso.";
    public override bool UpdateAvailable => Found && Version != Prowler.PinnedVersion;
    public override string Headline => Status switch
    {
        "NotInstalled" => $"Not installed. Install it from the Tools table (≈{Prowler.DownloadMB} MB, ≈{Prowler.DiskMB / 1000.0:0.0} GB on disk; can take 20 minutes). Needs Windows long paths.",
        "UpdateAvailable" => $"Update available: {Version} → {Prowler.PinnedVersion}.",
        _ => $"Ready: Prowler {Version}.",
    };
    public override string TestedText => Prowler.PinnedVersion;
    public override bool ShowUninstall => Directory.Exists(Path.Combine(Prowler.ManagedRoot, "venv"));

    public override string? InUse => S.HasActiveJob("prowler") ? "A Prowler job is still running. Wait for it or stop it, then try again."
        : CloudScan.UsesProwler(S.Queue.Jobs) ? "A cloud scan with security checks is using Prowler. Wait for it or stop it, then try again." : null;

    protected override (string?, string?) Find() => (Prowler.Find(), Prowler.InstalledVersion());

    protected override async Task InstallCoreAsync(CancellationToken ct)
    {
        var log = Log!;
        var outDir = S.Maintenance.NewLogDir("prowler");
        using var http = S.CreateHttpClient();
        // the setup goes on in the background, and a window that shows this card updates its buttons with it
        IProgress<string> onStep = new Progress<string>(label => (StepText, ProgressDeterminate) = (label, false));
        await Prowler.InstallAsync(async step =>
        {
            onStep.Report(step.Label);
            log.Enqueue("> " + step.Label);
            var job = await MaintenanceRunner.RunAsync(S.Maintenance.Queue, step.ToJobSpec(outDir), outDir, log.Enqueue, ct);
            return job.State == JobState.Succeeded ? null : job.StatusReason ?? job.State.ToString();
        }, http, log.Enqueue, new Progress<double>(p => { Progress = p; ProgressDeterminate = p < 1; }), ct, findPython: findPython, longPaths: longPaths);
    }

    protected override async Task UninstallCoreAsync()
    {
        if (!Dialogs.Confirm("Uninstall Prowler?", "Removes EZ Forensics' copy. Scan results are kept.", "Uninstall",
                details: Path.Combine(Prowler.ManagedRoot, "venv"), defaultNo: true)) return;
        IsBusy = true;
        try
        {
            var removed = await Task.Run(() => Prowler.Uninstall());
            await RefreshAsync();
            OnMessage(removed.Count > 0 ? $"Removed {removed[0]}." : "Nothing to remove.", InfoSeverity.Success);
        }
        catch (Exception ex) { OnError("Uninstall Prowler failed", ex); }
        finally { IsBusy = false; }
    }
}
