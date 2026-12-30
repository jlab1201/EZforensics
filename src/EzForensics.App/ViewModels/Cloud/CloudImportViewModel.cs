using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.Core.Archives;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>The two steps of Import files. <see cref="Close"/> must be called when the window goes away.</summary>
public sealed partial class CloudImportViewModel : CloudCaseViewModel
{
    private const string DefaultName = "Imported files";

    private readonly Func<string?> _pickSource;
    private readonly Func<ArchivePasswordRequest, CancellationToken, Task<string?>> _password;
    private CancellationTokenSource? _cts;
    private CloudImportPreview? _preview;
    private string? _appliedAccount;
    /// <summary>Case folders that did not exist before an archive was unpacked into them.</summary>
    private readonly List<string> _madeFolders = new();

    /// <param name="openCase">The open case; null = step 1 asks for a new one.</param>
    public CloudImportViewModel(string? openCase, Func<string?> pickSource, Func<ArchivePasswordRequest, CancellationToken, Task<string?>> password)
        : base(openCase)
    {
        _pickSource = pickSource;
        _password = password;
    }

    public event Action? CloseRequested;
    /// <summary>Completes when the latest inspection has ended.</summary>
    public Task Inspection { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepText), nameof(IsFirstStep), nameof(IsSecondStep))]
    private int _step = 1;
    public string StepText => $"Step {Step} of 2";
    public bool IsFirstStep => Step == 1;
    public bool IsSecondStep => Step == 2;

    [ObservableProperty] private string _sourcePath = "";
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ImportCommand))] private bool _isInspecting;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private string? _error;

    /// <summary>Something was inspected: the "Found" part is shown.</summary>
    [ObservableProperty] private bool _found;
    [ObservableProperty] private string _accountText = "";
    [ObservableProperty] private string _resourcesText = "";
    [ObservableProperty] private string _logsText = "";
    [ObservableProperty] private string _checksText = "";
    [ObservableProperty] private string? _note;
    [ObservableProperty] private IReadOnlyList<SkippedFile> _skipped = Array.Empty<SkippedFile>();
    [ObservableProperty] private string _skippedTitle = "";
    [ObservableProperty] private bool _showAccountBox;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(ImportCommand))] private string _accountId = "";

    [GeneratedRegex(@"^[0-9]{12}\z")] private static partial Regex TwelveDigits();

    protected override void OnCaseFolderSet()
    {
        // an unpacked archive sits in the case folder chosen before
        Reset();
        NextCommand.NotifyCanExecuteChanged();
    }

    partial void OnAccountIdChanged(string value)
    {
        if (_preview == null || value == _appliedAccount || !TwelveDigits().IsMatch(value)) return;
        var preview = _preview;
        Inspection = RunAsync(async ct =>
        {
            var next = await CloudImport.WithAccountAsync(preview, value, ct);
            ct.ThrowIfCancellationRequested();
            _appliedAccount = value;
            Show(next);
        });
    }

    [RelayCommand(CanExecute = nameof(CanNext))]
    private void Next() => Step = 2;

    private bool CanNext() => CaseChosen;

    [RelayCommand]
    private void Back() => Step = 1;

    [RelayCommand]
    private Task Browse() => _pickSource() is { } p ? InspectAsync(p) : Task.CompletedTask;

    /// <summary>Reads a folder or an archive off the UI thread. Nothing is imported yet.</summary>
    public Task InspectAsync(string source)
    {
        Reset();
        SourcePath = source;
        var caseDir = CaseDir;
        if (!Directory.Exists(source) && !Directory.Exists(caseDir)) _madeFolders.Add(caseDir);
        var progress = new Progress<ArchiveProgress>(p =>
        {
            if (IsInspecting) ProgressText = p.EntriesTotal > 0 ? $"Unpacking: {p.EntriesDone:N0} of {p.EntriesTotal:N0} files" : "Unpacking...";
        });
        return Inspection = RunAsync(async ct =>
        {
            var preview = await CloudImport.InspectSourceAsync(source, caseDir, r => _password(r, ct), progress, ct);
            if (ct.IsCancellationRequested) { CloudImport.Discard(preview); ct.ThrowIfCancellationRequested(); }
            Show(preview);
        });
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsInspecting = true;
        ProgressText = "Reading files...";
        Error = null;
        try { await work(cts.Token); }
        catch (OperationCanceledException) { if (cts == _cts) SourcePath = _preview?.Source ?? ""; }
        catch (Exception ex)
        {
            AppLog.Error("Reading cloud files failed", ex);
            if (cts == _cts) Error = ex.Message;
        }
        finally
        {
            if (cts == _cts) IsInspecting = false;
            RemoveEmptyFolders();
        }
    }

    private void Show(CloudImportPreview p)
    {
        _preview = p;
        var accounts = string.Join(", ", p.Accounts.Where(a => a.Length > 0));
        AccountText = accounts.Length > 0 ? accounts : "Unknown";
        var config = p.Files.Any(f => f.Kind == CloudFileKind.Config);
        ResourcesText = config ? p.Snapshot.Resources.Count.ToString("N0") : "None found";
        LogsText = p.LogFiles > 0 ? p.LogFiles.ToString("N0") : "none";
        ChecksText = p.CheckFiles > 0 ? p.CheckFiles.ToString("N0") + (p.CheckFiles == 1 ? " file" : " files") : "none";
        Note = p.Files.Count == 0 ? "No cloud files were found."
            : !config && p.LogFiles > 0 ? "No configuration files, so there will be no resources. The activity can be read in Analyze."
            : null;
        Skipped = p.Skipped;
        SkippedTitle = $"Skipped files ({p.Skipped.Count:N0})";
        if (p.AccountNeeded) ShowAccountBox = true;
        Found = true;
        ImportCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void CancelInspect() => _cts?.Cancel();

    private bool CanImport() => !IsInspecting && _preview is { Files.Count: > 0 } && (!ShowAccountBox || AccountId == _appliedAccount);

    [RelayCommand(CanExecute = nameof(CanImport))]
    private void Import()
    {
        var caseDir = CaseDir;
        try
        {
            if (NeedsCase)
            {
                Directory.CreateDirectory(caseDir);
                CaseLayout.EnsureMarker(caseDir);
            }
            var spec = CloudImport.CreateJob(_preview!, string.IsNullOrWhiteSpace(Name) ? DefaultName : Name.Trim(), caseDir);
            _s.Queue.Enqueue(spec, caseDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AppLog.Error("Could not start the cloud import", ex);
            Error = ex.Message;
            return;
        }
        _preview = null;   // the job owns it now
        _madeFolders.Clear();
        if (NeedsCase) _s.OpenCase(caseDir);
        CloseRequested?.Invoke();
    }

    /// <summary>Stops an inspection and deletes what was unpacked and not imported.</summary>
    public void Close() => Reset();

    private void Reset()
    {
        _cts?.Cancel();
        _cts = null;
        IsInspecting = false;
        if (_preview != null) CloudImport.Discard(_preview);
        _preview = null;
        _appliedAccount = null;
        ShowAccountBox = false;
        AccountId = "";
        SourcePath = "";
        Error = null;
        Found = false;
        Skipped = Array.Empty<SkippedFile>();
        RemoveEmptyFolders();
        ImportCommand.NotifyCanExecuteChanged();
    }

    private void RemoveEmptyFolders()
    {
        foreach (var dir in _madeFolders)
        {
            try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Warn("Could not remove the empty folder " + dir + ": " + ex.Message); }
        }
    }
}
