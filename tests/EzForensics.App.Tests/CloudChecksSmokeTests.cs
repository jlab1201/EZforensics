using System.Diagnostics;
using System.IO;
using System.Windows;
using EzForensics.App.Controls;
using EzForensics.App.Services;
using EzForensics.App.ViewModels;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.App.Views.Analyze;
using EzForensics.App.Views.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Settings;
using FluentAssertions;

namespace EzForensics.App.Tests;

/// <summary>Renders the Security checks tab, the filled finding editor, a far-out graph selection and a selected group, without binding errors.</summary>
[Collection("WpfApp")]
public sealed class CloudChecksSmokeTests
{
    [Fact]
    public void Checks_tab_renders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ezf-cloudchecks-shots-" + Guid.NewGuid().ToString("N")[..8]);
        Exception? failure = null;
        var listener = new CloudViewSmokeTests.Collector();
        var t = UiThread.Create(() =>
        {
            var previous = AppServices.Current;
            try
            {
                if (Application.Current == null) CloudViewSmokeTests.NewAppWithoutStartup();
                SynchronizationContext.SetSynchronizationContext(null);
                var s = new AppServices(new JsonSettingsStore(Path.Combine(dir, "settings.json")), new AppSettings { CaseRoot = dir, MaxParallel = 1 });
                AppServices.Current = s;
                var caseDir = Path.Combine(dir, "case");
                var demo = CloudViewModelTests.TestData("cloudmapper-demo");
                string Import(string name, bool prowler)
                {
                    var source = Path.Combine(dir, name);
                    var files = Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories);
                    if (prowler) files = files.Append(CloudViewModelTests.TestData("synthetic", "prowler", "checks.ocsf.json"));
                    foreach (var file in files)
                    {
                        var to = Path.Combine(source, file.StartsWith(demo) ? Path.GetRelativePath(demo, file) : Path.GetFileName(file));
                        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                        File.Copy(file, to);
                    }
                    var preview = CloudImport.InspectAsync(source, "123456789012", default).GetAwaiter().GetResult();
                    s.Queue.Enqueue(CloudImport.CreateJob(preview, name, caseDir), caseDir);
                    s.Queue.WhenAllAsync().GetAwaiter().GetResult();
                    return name;
                }
                Directory.CreateDirectory(caseDir);
                Import("Prod account", true);
                Import("No checks", false);
                var analyze = new ResultsViewModel();

                (CloudViewModel Page, CloudProfileViewModel Open) OpenProfile(string name)
                {
                    var page = new CloudViewModel(() => caseDir, analyze);
                    page.RefreshAsync().GetAwaiter().GetResult();
                    page.OpenCommand.Execute(page.Rows.Single(r => r.Name == name));
                    page.Opened!.Loading.GetAwaiter().GetResult();
                    return (page, page.Opened);
                }

                PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
                {
                    ThemeManager.Apply(theme);
                    var suffix = theme.ToString().ToLowerInvariant();
                    var (page, open) = OpenProfile("Prod account");
                    var (emptyPage, emptyOpen) = OpenProfile("No checks");
                    void Shot(CloudViewModel p, string name) => CloudViewSmokeTests.Render(new CloudView { DataContext = p }, 1352, 800, $"task9-{name}-{suffix}");

                    var checks = open.Checks!;
                    checks.SelectedRow = checks.Rows.First(r => r.Title.StartsWith("Security group"));
                    open.SelectedTab = 2;
                    Shot(page, "checks");
                    if (checks.Rows.FirstOrDefault(r => r.Target == null) is { } stray)
                    {
                        checks.SelectedRow = stray;
                        Shot(page, "not-in-profile");
                    }
                    emptyOpen.SelectedTab = 2;
                    Shot(emptyPage, "no-results");

                    checks.SelectedRow = checks.Rows.First(r => r.Title.StartsWith("Security group"));
                    checks.Editor = draft =>
                    {
                        var window = new KeyEventEditorWindow("New finding", draft);
                        var content = (FrameworkElement)window.Content;
                        window.Content = null;
                        CloudViewSmokeTests.Render(content, 444, 540, $"task9-editor-{suffix}");
                        return null;
                    };
                    checks.AddFindingCommand.Execute(null);
                    checks.Error.Should().BeEmpty();

                    var graph = open.Graph!;
                    open.Selection.Resource = open.Resources!.Rows.Single(r => r.Name == "Web1").Resource;
                    open.SelectedTab = 1;
                    var view = new CloudView { DataContext = page };
                    CloudViewSmokeTests.Render(view, 1352, 800, $"task9-near-{suffix}");
                    var canvas = CloudViewSmokeTests.Find<CloudGraphCanvas>(view)!;
                    canvas.Fit();
                    canvas.Zoom = 0.35;
                    Shot(page, "far-selected");

                    graph.View = graph.Views.Single(v => v.Name == "Network");
                    CloudGraphItem Item(string name) => graph.View.Layout(false).Positions.Keys.Cast<CloudGraphItem>().First(i => i.Name == name);
                    Item("Prod").ToggleCommand!.Execute(null);
                    graph.View.SelectItem(Item("Subnets"));
                    graph.View.Camera = null;
                    Shot(page, "group");
                }
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                AppServices.Current = previous;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (failure != null) throw new Exception("Checks render failed: " + failure, failure);
        listener.Lines.Should().BeEmpty("binding errors: " + string.Join("\n", listener.Lines));
    }
}
