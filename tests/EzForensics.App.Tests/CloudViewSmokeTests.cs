using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.App.Views.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;
using EzForensics.Core.Settings;
using FluentAssertions;

namespace EzForensics.App.Tests;

/// <summary>
/// Renders the Cloud list, its empty state, an open profile and both import steps in light and dark to artifacts/snapshots, without
/// binding errors; a long list of skipped files only builds the rows on screen.
/// </summary>
[Collection("WpfApp")]
public sealed class CloudViewSmokeTests
{
    internal sealed class Collector : TraceListener
    {
        public readonly List<string> Lines = new();
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { if (message != null) lock (Lines) Lines.Add(message); }
    }

    internal static void NewAppWithoutStartup()
    {
        var posted = new List<System.Windows.Threading.DispatcherOperation>();
        var hooks = System.Windows.Threading.Dispatcher.CurrentDispatcher.Hooks;
        void OnPosted(object? s, System.Windows.Threading.DispatcherHookEventArgs e) => posted.Add(e.Operation);
        hooks.OperationPosted += OnPosted;
        try { new App().InitializeComponent(); }
        finally { hooks.OperationPosted -= OnPosted; }
        foreach (var op in posted) op.Abort();
    }

    [Fact]
    public void Cloud_screens_render()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ezf-cloud-shots-" + Guid.NewGuid().ToString("N")[..8]);
        Exception? failure = null;
        var listener = new Collector();
        var t = UiThread.Create(() =>
        {
            var previous = AppServices.Current;
            using var release = new ManualResetEventSlim();
            try
            {
                if (Application.Current == null) NewAppWithoutStartup();
                SynchronizationContext.SetSynchronizationContext(null);
                var s = new AppServices(new JsonSettingsStore(Path.Combine(dir, "settings.json")), new AppSettings { CaseRoot = dir, MaxParallel = 1 });
                AppServices.Current = s;
                var caseDir = Path.Combine(dir, "case");
                Directory.CreateDirectory(caseDir);

                CloudImportPreview Inspect(string source) => CloudImport.InspectAsync(source, "123456789012", default).GetAwaiter().GetResult();
                void Import(CloudImportPreview p, string name) => s.Queue.Enqueue(CloudImport.CreateJob(p, name, caseDir), caseDir);
                var demo = Inspect(CloudViewModelTests.TestData("cloudmapper-demo"));
                Import(demo, "Prod account");
                Import(Inspect(CloudViewModelTests.TestData("synthetic", "logs")), "Client export");
                var gone = Path.Combine(dir, "gone");
                Directory.CreateDirectory(gone);
                File.Copy(CloudViewModelTests.TestData("synthetic", "config", "keys.json"), Path.Combine(gone, "keys.json"));
                var broken = Inspect(gone);
                Directory.Delete(gone, true);
                Import(broken, "Old export");
                s.Queue.WhenAllAsync().GetAwaiter().GetResult();

                using var started = new ManualResetEventSlim();
                s.Queue.Jobs.CollectionChanged += (_, e) =>
                {
                    if (e.NewItems?[0] is Job j) j.Output += (_, _) => { started.Set(); release.Wait(TimeSpan.FromSeconds(60)); };
                };
                Import(demo, "Staging account");
                Import(demo, "Test account");
                started.Wait(TimeSpan.FromSeconds(30));

                var list = new CloudViewModel(() => caseDir, null, new CloudScanViewModelTests.Card(null), new CloudScanViewModelTests.Card(null));
                list.RefreshAsync().GetAwaiter().GetResult();
                var empty = new CloudViewModel(() => null);
                empty.RefreshAsync().GetAwaiter().GetResult();
                var opened = new CloudViewModel(() => caseDir);
                opened.RefreshAsync().GetAwaiter().GetResult();
                opened.OpenCommand.Execute(opened.Rows.Single(r => r.Name == "Client export"));
                opened.Opened!.Loading.GetAwaiter().GetResult();

                var step1 = new CloudImportViewModel(null, () => null, (_, _) => Task.FromResult<string?>(null)) { Name = "Prod AWS", CaseName = "intrusion" };
                var step2 = new CloudImportViewModel(caseDir, () => null, (_, _) => Task.FromResult<string?>(null));
                var source = Path.Combine(dir, "aws-export");
                Directory.CreateDirectory(source);
                for (var i = 0; i < 5000; i++) File.WriteAllText(Path.Combine(source, $"notes-{i:0000}.json"), "{\"a\":1}");
                File.WriteAllText(Path.Combine(source, "vpcs.json"), "{\"Vpcs\":[{\"VpcId\":\"vpc-1\",\"CidrBlock\":\"10.0.0.0/16\"}]}");
                step2.NextCommand.Execute(null);
                step2.InspectAsync(source).GetAwaiter().GetResult();
                step2.Skipped.Should().HaveCount(5000);

                PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
                foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark })
                {
                    ThemeManager.Apply(theme);
                    var suffix = theme.ToString().ToLowerInvariant();
                    var listView = new CloudView { DataContext = list };
                    Render(listView, 1352, 500, "list-" + suffix);
                    Find<CloudProfileView>(listView).Should().BeNull("no profile is open");
                    Render(new CloudView { DataContext = empty }, 1352, 300, "empty-" + suffix);
                    var profileView = new CloudView { DataContext = opened };
                    Render(profileView, 1352, 300, "profile-" + suffix);
                    var back = FindButton(profileView, "Cloud.Back")!;
                    back.Command.Should().BeSameAs(opened.BackCommand);
                    Render(Content(step1), 624, 540, "import1-" + suffix);
                    var second = Content(step2);
                    Render(second, 624, 540, "import2-" + suffix);
                    var skipped = Find<ListBox>(second)!;
                    Count<ListBoxItem>(skipped).Should().BeInRange(1, 100, "the list is virtualized");
                }
                step2.Close();
                release.Set();
                s.Queue.WhenAllAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                release.Set();
                PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                AppServices.Current = previous;
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (failure != null) throw new Exception("Cloud render failed: " + failure, failure);
        listener.Lines.Should().BeEmpty("binding errors: " + string.Join("\n", listener.Lines));
    }

    private static FrameworkElement Content(CloudImportViewModel vm)
    {
        var window = new CloudImportWindow(vm);
        var content = (FrameworkElement)window.Content;
        window.Content = null;
        content.DataContext = vm;
        return content;
    }

    internal static void Render(FrameworkElement view, int width, int height, string name)
    {
        var host = new Border { Child = view, Width = width, Height = height };
        host.SetResourceReference(Border.BackgroundProperty, "Brush.Window");
        host.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Brush.Text");
        host.SetResourceReference(System.Windows.Documents.TextElement.FontFamilyProperty, "Font.UI");
        host.SetResourceReference(System.Windows.Documents.TextElement.FontSizeProperty, "FontSize.Body");
        for (var i = 0; i < 3; i++) { host.Measure(new Size(width, height)); host.Arrange(new Rect(0, 0, width, height)); host.UpdateLayout(); }
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(host);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bmp));
        var path = Path.Combine(FindingsSnapshotTests.SnapshotDir(), $"cloud-{name}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        png.Save(file);
    }

    private static Button? FindButton(DependencyObject root, string id)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button b && System.Windows.Automation.AutomationProperties.GetAutomationId(b) == id) return b;
            if (FindButton(child, id) is { } hit) return hit;
        }
        return null;
    }

    internal static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) return hit;
            if (Find<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    internal static int Count<T>(DependencyObject root) where T : DependencyObject
    {
        var n = 0;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            n += (child is T ? 1 : 0) + Count<T>(child);
        }
        return n;
    }
}
