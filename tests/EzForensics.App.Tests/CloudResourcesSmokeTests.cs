using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.App.Views.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Settings;
using FluentAssertions;

namespace EzForensics.App.Tests;

/// <summary>Renders the Resources tab and its details in light and dark, without binding errors; only the rows on screen are built.</summary>
[Collection("WpfApp")]
public sealed class CloudResourcesSmokeTests
{
    [Fact]
    public void Resources_tab_renders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ezf-cloudres-shots-" + Guid.NewGuid().ToString("N")[..8]);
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
                var source = Path.Combine(dir, "source");
                Directory.CreateDirectory(caseDir);
                var demo = CloudViewModelTests.TestData("cloudmapper-demo");
                foreach (var file in Directory.EnumerateFiles(demo, "*", SearchOption.AllDirectories)
                             .Concat(new[] { CloudViewModelTests.TestData("synthetic", "logs", "events.json"), CloudViewModelTests.TestData("synthetic", "prowler", "checks.ocsf.json") }))
                {
                    var to = Path.Combine(source, file.StartsWith(demo) ? Path.GetRelativePath(demo, file) : Path.GetFileName(file));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(file, to);
                }
                File.WriteAllText(Path.Combine(source, "us-east-1", "lambda-list-functions.json"),
                    """{"Functions":[{"FunctionName":"nightly-export","FunctionArn":"arn:aws:lambda:us-east-1:123456789012:function:nightly-export","Runtime":"python3.12","Role":"arn:aws:iam::123456789012:role/export","LastModified":"2026-02-01T10:00:00.000+0000","Environment":{"Variables":{"DB_PASSWORD":"not-a-real-password"}}}]}""");
                var preview = CloudImport.InspectAsync(source, "123456789012", default).GetAwaiter().GetResult();
                s.Queue.Enqueue(CloudImport.CreateJob(preview, "Prod account", caseDir), caseDir);
                s.Queue.WhenAllAsync().GetAwaiter().GetResult();

                var page = new CloudViewModel(() => caseDir);
                page.RefreshAsync().GetAwaiter().GetResult();
                page.OpenCommand.Execute(page.Rows.Single());
                var open = page.Opened!;
                open.Loading.GetAwaiter().GetResult();
                var vm = open.Resources!;
                var details = open.Details!;

                PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
                {
                    ThemeManager.Apply(theme);
                    var suffix = theme.ToString().ToLowerInvariant();

                    void Shot(string name) => CloudViewSmokeTests.Render(new CloudView { DataContext = page }, 1352, 760, $"res-{name}-{suffix}");

                    open.Selection.Resource = vm.Rows.Single(r => r.Name == "nightly-export").Resource;
                    details.Section = 0;
                    Shot("hidden");
                    details.RevealCommand.Execute(null);
                    details.Revealing.GetAwaiter().GetResult();
                    details.IsRevealed.Should().BeTrue();
                    details.Section = 4;
                    Shot("revealed-json");
                    details.HideCommand.Execute(null);

                    foreach (var (section, name, pick) in new (int, string, Func<CloudResourceRow, bool>)[]
                             {
                                 (1, "related", r => r.Name == "Web1"),
                                 (2, "activity", r => open.Profile!.Activity.ContainsKey(r.Resource.Id)),
                                 (3, "checks", r => r.Severity != null && r.Type == "Security group"),
                             })
                    {
                        open.Selection.Resource = vm.Rows.First(pick).Resource;
                        details.Section = section;
                        Shot(name);
                    }
                    details.Section = 0;

                    var network = vm.Scope[0].Children.Single(c => c.Label == "Network");
                    network.IsSelected = true;
                    vm.Scope[0].IsSelected = false;
                    vm.Filtering.GetAwaiter().GetResult();
                    Shot("scope");
                    vm.SearchText = "nothing like this";
                    vm.Filtering.GetAwaiter().GetResult();
                    Shot("empty");
                    vm.SearchText = "";
                    network.IsSelected = false;
                    vm.Scope[0].IsSelected = true;
                    vm.Filtering.GetAwaiter().GetResult();
                }

                // 50,000 resources: only what is on screen is built
                var many = Enumerable.Range(0, 50_000).Select(i => new CloudResource
                {
                    Provider = "AWS", Account = "1", Region = "us-east-1", Service = "Compute", Type = "EC2 instance", NativeId = "i-" + i, Name = "vm-" + i,
                }).ToList();
                var profile = open.Profile! with { Snapshot = new CloudSnapshot(many, Array.Empty<CloudRelation>()), Checks = Array.Empty<CloudCheckRow>() };
                var big = new CloudResourcesViewModel(CloudProfileIndex.Build(profile, default), new CloudSelection());
                var table = new CloudResourcesView { DataContext = big };
                CloudViewSmokeTests.Render(table, 1000, 600, "res-many");
                CloudViewSmokeTests.Count<DataGridRow>(table).Should().BeInRange(1, 100, "the table is virtualized");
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
        if (failure != null) throw new Exception("Resources render failed: " + failure, failure);
        listener.Lines.Should().BeEmpty("binding errors: " + string.Join("\n", listener.Lines));
    }
}
