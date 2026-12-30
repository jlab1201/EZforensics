using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.App.Views.Analyze;
using EzForensics.Core.Analysis;
using EzForensics.Core.Cloud;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>One failed check. <paramref name="Row"/> is its 0-based row in SecurityChecks.csv; <paramref name="Target"/> is null when the profile has no such resource.</summary>
public sealed record CloudCheckItem(long Row, CloudCheck Check, string Severity, string Title, string Resource, string Type, CloudResource? Target);

/// <summary>The Security checks tab. The texts come from the Prowler files: plain text only, never a link.</summary>
public sealed partial class CloudChecksViewModel : ObservableObject
{
    private const int TextLimit = 4_000;
    private CloudProfileInfo _info;
    private readonly Action<CloudResource> _showInGraph, _showResource;
    private readonly ResultsViewModel? _analyze;

    public CloudChecksViewModel(CloudProfile profile, CloudProfileIndex? index, Action<CloudResource> showInGraph, Action<CloudResource> showResource, ResultsViewModel? analyze)
    {
        _info = profile.Info;
        _showInGraph = showInGraph;
        _showResource = showResource;
        _analyze = analyze;
        Rows = profile.Checks.OrderBy(c => Rank(c.Check.Severity)).Select(c =>
        {
            var found = index?.ById.GetValueOrDefault(c.Check.ResourceId);
            return new CloudCheckItem(c.Row, c.Check, c.Check.Severity, CloudProfileIndex.Clip(c.Check.Title),
                found?.Name ?? CloudProfileIndex.Clip(c.Check.ResourceName), found?.Type ?? CloudProfileIndex.Clip(c.Check.ResourceType), found?.Resource);
        }).ToList();
        _selectedRow = Rows.FirstOrDefault();
    }

    private static int Rank(string severity)
    {
        var i = 0;
        while (i < OcsfChecks.Severities.Count && OcsfChecks.Severities[i] != severity) i++;
        return i;
    }

    public IReadOnlyList<CloudCheckItem> Rows { get; }
    public string CountText => Rows.Count == 0 ? "" : $"{Rows.Count:N0} failed check{(Rows.Count == 1 ? "" : "s")} from Prowler";
    internal const string NoneButIncomplete = "No failed checks, but some checks could not finish.";
    public string EmptyText => Rows.Count > 0 ? "" : _info.ChecksState is { State: CloudPartState.Done } ? _info.IsIncomplete(CloudPartKind.Checks) ? NoneButIncomplete : "No failed checks."
        : _info.ChecksState.State == CloudPartState.NotIncluded ? "No Prowler results in this profile." : CloudViewModel.Describe(_info.ChecksState);

    /// <summary>The same checks, with the part's state as it is now.</summary>
    public void Update(CloudProfileInfo info)
    {
        _info = info;
        OnPropertyChanged(nameof(EmptyText));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(Reason), nameof(Meaning), nameof(Fix), nameof(CanShow), nameof(NotShownReason))]
    [NotifyCanExecuteChangedFor(nameof(ShowInGraphCommand), nameof(ShowResourceCommand), nameof(AddFindingCommand))]
    private CloudCheckItem? _selectedRow;

    /// <summary>What the last "Add as finding" did.</summary>
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _error = "";

    partial void OnSelectedRowChanged(CloudCheckItem? value) => Status = Error = "";

    public bool HasSelection => SelectedRow != null;
    public string Reason => CloudProfileIndex.Clip(SelectedRow?.Check.Reason ?? "", TextLimit);
    public string Meaning => CloudProfileIndex.Clip(SelectedRow?.Check.Meaning ?? "", TextLimit);
    public string Fix => CloudProfileIndex.Clip(SelectedRow?.Check.Fix ?? "", TextLimit);
    public bool CanShow => SelectedRow?.Target != null;
    public string NotShownReason => SelectedRow != null && !CanShow ? "This resource is not in the profile." : "";

    [RelayCommand(CanExecute = nameof(CanShow))]
    private void ShowInGraph() => _showInGraph(SelectedRow!.Target!);

    [RelayCommand(CanExecute = nameof(CanShow))]
    private void ShowResource() => _showResource(SelectedRow!.Target!);

    /// <summary>The finding editor of Analyze; null when cancelled. Tests replace it.</summary>
    public Func<KeyEventDraft, KeyEventDraft?> Editor { get; set; } = draft => KeyEventEditorWindow.Edit("New finding", draft, Application.Current?.MainWindow);

    private bool CanAddFinding => SelectedRow != null && _analyze != null;

    [RelayCommand(CanExecute = nameof(CanAddFinding))]
    private void AddFinding()
    {
        var row = SelectedRow!;
        Status = Error = "";
        try
        {
            if (Editor(DraftOf(row)) is not { } draft) return;
            _analyze!.CreateFindingInCase(Path.GetDirectoryName(_info.Dir)!, draft);
            Status = "Finding added.";
        }
        catch (Exception ex)
        {
            AppLog.Error("Could not add the finding", ex);
            Error = "Could not add the finding. " + ex.Message;
        }
    }

    /// <summary>A weakness, so the words are "failed check". The check's "why it matters" is left out: it talks about what an attacker could do.</summary>
    private KeyEventDraft DraftOf(CloudCheckItem row)
    {
        var c = row.Check;
        var notes = $"Failed check from Prowler: {CloudProfileIndex.Clip(c.CheckId)}\n\nResource: {row.Resource} ({row.Type})\n\n" +
                    $"Account: {CloudProfileIndex.Clip(c.Account)}, region: {CloudProfileIndex.Clip(c.Region)}" +
                    (c.Fix.Length == 0 ? "" : "\n\nHow to fix: " + CloudProfileIndex.Clip(c.Fix, TextLimit));
        var file = new FindingFileRows(CloudProfileIndex.ChecksPath(_info), new[] { row.Row }, Rows.Count);
        // the editor's own levels end in "Info"
        return new KeyEventDraft("Failed check: " + row.Title, c.Severity == "Informational" ? "Info" : c.Severity, Array.Empty<string>(), notes, Rows: new[] { file });
    }
}
