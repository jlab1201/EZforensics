using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EzForensics.App.Services;
using EzForensics.Core.Cloud.Aws;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>Step 1 of Import files and Run a scan: the profile's name and, when no case is open, the new case.</summary>
public abstract partial class CloudCaseViewModel : ObservableObject
{
    private readonly string? _openCase;
    private bool _caseFolderEdited, _settingCaseFolder;
    protected readonly AppServices _s = AppServices.Current;

    /// <param name="openCase">The open case; null = step 1 asks for a new one.</param>
    protected CloudCaseViewModel(string? openCase)
    {
        _openCase = openCase;
        if (NeedsCase) UpdateCaseFolder();
    }

    [ObservableProperty] private string _name = "";
    public IReadOnlyList<string> Providers { get; } = new[] { AwsConfigParser.Provider };

    public bool NeedsCase => _openCase == null;
    [ObservableProperty] private string _caseName = "case";
    [ObservableProperty] private string _caseFolder = "";
    protected string CaseDir => _openCase ?? CaseFolder.Trim();
    protected bool CaseChosen => !NeedsCase || Path.IsPathFullyQualified(CaseFolder.Trim());

    partial void OnCaseNameChanged(string value)
    {
        if (NeedsCase && !_caseFolderEdited) UpdateCaseFolder();
    }

    partial void OnCaseFolderChanged(string value)
    {
        if (!_settingCaseFolder) _caseFolderEdited = true;
        OnCaseFolderSet();
    }

    protected virtual void OnCaseFolderSet() { }

    private void UpdateCaseFolder()
    {
        _settingCaseFolder = true;
        CaseFolder = AppServices.NewCaseFolder(_s.Settings.CaseRoot, CaseName);
        _settingCaseFolder = false;
    }

    [RelayCommand]
    private void BrowseCaseFolder()
    {
        var d = Dialogs.PickFolder("Select the case folder", CaseFolder);
        if (d != null) CaseFolder = d;
    }
}
