using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using EzForensics.App.Services;
using EzForensics.App.ViewModels;
using EzForensics.App.ViewModels.Cloud;
using EzForensics.App.Views.Cloud;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.App.Tests;

/// <summary>"Run a scan". A scan here runs the fake AWS CLI and the fake Prowler: nothing contacts AWS.</summary>
[Collection("WpfApp")]
public sealed class CloudScanViewModelTests : IDisposable
{
    // made up; the shape is what the app checks
    private const string KeyId = "AKIAEXAMPLEEXAMPLE1", Secret = "MarkerSecret/abc+DEF0123456789abcdefghij";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ezf-scanvm-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly AppServices? _previous = AppServices.Current;
    private readonly AppServices _s;
    private readonly string _case;

    public CloudScanViewModelTests()
    {
        _case = Path.Combine(_dir, "case");
        Directory.CreateDirectory(_case);
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);   // the job list then changes on the job's own thread
        _s = new AppServices(new Core.Settings.JsonSettingsStore(Path.Combine(_dir, "settings.json")),
            new Core.Settings.AppSettings { CaseRoot = Path.Combine(_dir, "cases"), MaxParallel = 4 });
        SynchronizationContext.SetSynchronizationContext(context);
        AppServices.Current = _s;
    }

    public void Dispose()
    {
        foreach (var j in _s.Queue.Jobs.ToList()) j.Cancel();
        _s.Queue.WhenAllAsync().Wait(TimeSpan.FromSeconds(30));
        AppServices.Current = _previous!;
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal sealed class Card(string? location, Func<string?>? install = null) : CloudToolCardViewModel((_, _) => { }, (_, _) => { })
    {
        private string? _location = location;
        public string? Used { get; init; }
        public override string? InUse => Used;
        public int Uninstalls { get; private set; }
        protected override Task UninstallCoreAsync() { Uninstalls++; return Task.CompletedTask; }
        public override string Name => "tool";
        public override string Usage => "";
        public override string SourceHelp => "";
        public override string Headline => "";
        public override string TestedText => "";
        protected override (string?, string?) Find() => (_location, _location == null ? null : "2.0.0");
        protected override Task InstallCoreAsync(CancellationToken ct)
        {
            _location = install?.Invoke();
            return Task.CompletedTask;
        }
    }

    internal sealed class Boxes : IScanSecrets
    {
        public string Secret { get; set; } = "";
        public string Token { get; set; } = "";
        public void Clear() => Secret = Token = "";
    }

    private async Task<CloudScanViewModel> Window(Card? aws = null, Card? prowler = null, string? openCase = "case", string[]? profiles = null,
        Action<string>? copy = null)
    {
        var vm = new CloudScanViewModel(openCase == null ? null : _case, aws ?? new Card(@"C:\aws.exe"), prowler ?? new Card(@"C:\prowler.exe"),
            (_, _) => Task.FromResult<IReadOnlyList<string>>(profiles ?? new[] { "incident-readonly" }), copy ?? (_ => { }), Path.Combine(_dir, "temp"))
        { Secrets = new Boxes() };
        await vm.Detection;
        return vm;
    }

    private static async Task ToStep(CloudScanViewModel vm, int step)
    {
        while (vm.Step < step) vm.NextCommand.Execute(null);
        await vm.ProfilesLoading;
    }

    private static void Type(CloudScanViewModel vm, string keyId, string secret, string token = "")
    {
        vm.UseKeys = true;
        vm.KeyId = keyId;
        var boxes = (Boxes)vm.Secrets!;
        (boxes.Secret, boxes.Token) = (secret, token);
        vm.KeysChanged();
    }

    /// <summary>The fake tool in its own folder, answering as an account with one region.</summary>
    private string FakeTool()
    {
        var bin = Path.Combine(_dir, "aws");
        var answers = Directory.CreateDirectory(Path.Combine(bin, "answers", "us-east-1")).FullName;
        var test = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var built = Path.Combine(test.Parent!.Parent!.Parent!.Parent!.FullName, "EzForensics.FakeTool", "bin", test.Parent.Name, "net8.0");
        foreach (var f in Directory.GetFiles(built)) File.Copy(f, Path.Combine(bin, Path.GetFileName(f)), true);
        File.WriteAllText(Path.Combine(answers, "sts-get-caller-identity.json"),
            """{"UserId":"AIDA","Account":"123456789012","Arn":"arn:aws:iam::123456789012:user/scan"}""");
        File.WriteAllText(Path.Combine(answers, "ec2-describe-regions.json"), """{"Regions":[{"RegionName":"us-east-1","OptInStatus":"opt-in-not-required"}]}""");
        File.WriteAllText(Path.Combine(answers, "s3api-list-buckets.json"), """{"Buckets":[{"Name":"logs"}]}""");
        return Path.Combine(bin, "EzForensics.FakeTool.exe");
    }

    [Fact]
    public async Task Changing_what_to_scan_changes_the_policy_at_once()
    {
        var vm = await Window();
        await ToStep(vm, 2);
        var told = new List<string?>();
        vm.PropertyChanged += (_, e) => told.Add(e.PropertyName);

        vm.AccessText.Should().Be(AwsPolicy.Json(new(true, true)));
        vm.AccessHint.Should().Be("Paste into IAM > Policies. Also attach the AWS policies SecurityAudit and ViewOnlyAccess.");

        vm.IncludeActivity = false;
        told.Should().Contain(nameof(vm.AccessText));
        vm.AccessText.Should().Be(AwsPolicy.Json(new(false, true)));
        vm.RunChecks = false;
        vm.AccessText.Should().Be(AwsPolicy.Json(new(false, false)));
        vm.AccessHint.Should().Be("Paste into IAM > Policies.");

        told.Clear();
        vm.ShowScript = true;
        told.Should().Contain(nameof(vm.AccessText)).And.Contain(nameof(vm.AccessHint));
        vm.AccessText.Should().Be(AwsPolicy.Script(new(false, false)));
        vm.AccessHint.Should().Contain("Paste into AWS CloudShell").And.Contain("access keys for EzForensicsScan in IAM");
        vm.RemoveText.Should().Be(AwsPolicy.RemoveScript(new(false, false)));
    }

    [Fact]
    public async Task Run_scan_needs_a_profile_or_usable_keys()
    {
        var vm = await Window(profiles: new[] { "other", "default" });
        vm.Name.Should().BeEmpty();
        await ToStep(vm, 3);

        vm.UseProfile.Should().BeTrue("it is the first choice");
        vm.SelectedProfile.Should().Be("default");
        vm.RunScanCommand.CanExecute(null).Should().BeTrue();

        vm.UseKeys = true;
        vm.RunScanCommand.CanExecute(null).Should().BeFalse();
        vm.KeyProblem.Should().BeNull("nothing is typed yet");
        Type(vm, "  " + KeyId + "\r\n", "\n " + Secret + " \r\n");
        vm.RunScanCommand.CanExecute(null).Should().BeTrue("spaces around a pasted value don't count");
        Type(vm, "BAD", Secret);
        vm.RunScanCommand.CanExecute(null).Should().BeFalse();
        vm.KeyProblem.Should().Contain("AKIA").And.NotContain(Secret);
        Type(vm, "ASIAEXAMPLEEXAMPLE1", Secret);
        vm.RunScanCommand.CanExecute(null).Should().BeFalse("a temporary key needs its token");
        Type(vm, "ASIAEXAMPLEEXAMPLE1", Secret, "token");
        vm.RunScanCommand.CanExecute(null).Should().BeTrue();

        vm.BackCommand.Execute(null);
        await ToStep(vm, 3);
        vm.RunScanCommand.CanExecute(null).Should().BeTrue("Back and Next keep what was entered");

        var none = await Window(profiles: Array.Empty<string>());
        await ToStep(none, 3);
        none.RunScanCommand.CanExecute(null).Should().BeFalse();
        none.ProfilesText.Should().Be("No AWS sign-in was found on this computer.");
    }

    [Fact]
    public async Task A_missing_tool_is_installed_from_step_1_or_says_why_not()
    {
        var aws = new Card(null, () => @"C:\aws.exe");
        var prowler = new Card(null, () => throw new InvalidOperationException("Prowler needs Windows long paths."));
        var vm = await Window(aws, prowler);
        (vm.CliMissing, vm.ProwlerMissing).Should().Be((true, true));
        vm.ProwlerLine.Should().Contain("16 minutes").And.Contain("2.2 GB");
        vm.NextCommand.CanExecute(null).Should().BeFalse("the scan reads with the AWS CLI");

        await aws.InstallCommand.ExecuteAsync(null);
        vm.CliMissing.Should().BeFalse();
        vm.NextCommand.CanExecute(null).Should().BeTrue("Prowler is not needed to go on");

        await prowler.InstallCommand.ExecuteAsync(null);
        vm.ProwlerMissing.Should().BeTrue();
        prowler.Problem.Should().Be("Prowler needs Windows long paths.");
    }

    [Fact]
    public async Task A_locked_clipboard_is_said_instead_of_Copied()
    {
        var copied = "";
        var vm = await Window(copy: t => copied = t);
        vm.CopyCommand.Execute(null);
        (vm.CopyText, copied, vm.CopyProblem).Should().Be(("Copied", vm.AccessText, null));

        vm = await Window(copy: _ => throw new COMException("OpenClipboard failed"));
        vm.CopyCommand.Execute(null);
        vm.CopyText.Should().Be("Copy");
        vm.CopyProblem.Should().Contain("clipboard");
    }

    [Fact]
    public async Task A_tool_a_scan_uses_is_not_replaced_or_removed()
    {
        var installs = 0;
        var card = new Card(@"C:\prowler.exe", () => { installs++; return "x"; }) { Used = "A scan is using it." };
        await card.InstallCommand.ExecuteAsync(null);
        await card.UninstallCommand.ExecuteAsync(null);
        (installs, card.Uninstalls, card.Problem).Should().Be((0, 0, "A scan is using it."));

        // what the real cards say: from the scan's first job on, also while it waits
        var (cli, prowler) = (new AwsCliCardViewModel((_, _) => { }, (_, _) => { }), new ProwlerCardViewModel((_, _) => { }, (_, _) => { }));
        (cli.InUse, prowler.InUse).Should().Be((null, null));
        var gate = new TaskCompletionSource();
        _s.Queue.MaxParallel = 1;
        _s.Queue.Enqueue(new JobSpec("x", "", Array.Empty<string>(), _case, "x", "x", InProcess: (_, _) => gate.Task), _case);
        var scan = CloudScan.Start(_s.Queue, AwsAccess.FromProfile("x"), new ScanParts(false, true), "Prod", _case, @"C:\missing\aws.exe", tempRoot: Path.Combine(_dir, "temp"));
        cli.InUse.Should().Contain("using the AWS CLI");
        prowler.InUse.Should().Contain("using Prowler");
        scan.Cancel();
        await scan.Recorded;
        (cli.InUse, prowler.InUse).Should().Be((null, null));
        gate.SetResult();
    }

    [Fact]
    public async Task Without_Prowler_the_scan_runs_and_checks_are_Not_included()
    {
        var fake = FakeTool();
        var vm = await Window(new Card(fake), new Card(null), openCase: null);
        vm.CaseName = "scan case";
        var caseDir = vm.CaseFolder;
        await ToStep(vm, 2);
        (vm.CanRunChecks, vm.RunChecks).Should().Be((false, false));
        vm.AccessText.Should().Be(AwsPolicy.Json(new(true, false)));
        vm.IncludeActivity = false;
        await ToStep(vm, 3);
        var closed = false;
        vm.CloseRequested += () => closed = true;
        Type(vm, KeyId, Secret);

        vm.RunScanCommand.Execute(null);

        vm.Error.Should().BeNull();
        closed.Should().BeTrue();
        (vm.KeyId, vm.Secrets!.Secret).Should().Be(("", ""), "the scan has the key now");
        await _s.Queue.WhenAllAsync().WaitAsync(TimeSpan.FromSeconds(60));
        var info = CloudProfileStore.List(caseDir).Single();
        Path.GetFileName(info.Dir).Should().Be("AWS scan");
        (info.ResourcesPart!.State, info.ActivityPart!.State, info.ChecksPart!.State).Should().Be((CloudPartState.Done, CloudPartState.NotIncluded, CloudPartState.NotIncluded));
        var list = new CloudViewModel(() => caseDir);
        await list.RefreshAsync();
        list.Rows.Single().FailedChecks.Should().Be("Not included");
    }

    [Fact]
    public async Task A_running_scan_shows_progress_and_opens_when_resources_are_ready()
    {
        var fake = FakeTool();
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fake)!, "prowler-script"), "hang");
        var vm = await Window(new Card(fake), new Card(fake));
        vm.Name = "Prod AWS";
        await ToStep(vm, 2);
        vm.IncludeActivity = false;
        await ToStep(vm, 3);
        Type(vm, KeyId, Secret);
        vm.RunScanCommand.Execute(null);

        var end = DateTime.UtcNow.AddSeconds(60);
        CloudViewModel list;
        while (true)
        {
            // a new list each time: without a UI thread, the jobs' own refreshes of an older one run beside this one
            list = new CloudViewModel(() => _case);
            await list.RefreshAsync();
            if (list.Rows is [{ Info: not null, FailedChecks: "Still running" }] || DateTime.UtcNow > end) break;
            await Task.Delay(50);
        }
        var row = list.Rows.Single();
        (row.Name, row.Source, row.IsBusy, row.FailedChecks).Should().Be(("Prod AWS", "Scan", true, "Still running"));
        list.OpenCommand.Execute(row);
        await list.Opened!.Loading;
        list.Opened.Error.Should().BeNull();
        (row.Info!.ResourcesState.State, row.Info.ResourcesIncluded).Should().Be((CloudPartState.Done, true), row.Resources + row.Info.ResourcesState.Reason);
        list.Opened.Resources!.Rows.Should().Contain(r => r.Resource.Name == "logs");
    }

    /// <summary>The three steps with and without the tools, light and dark, to artifacts/snapshots; no binding errors.</summary>
    [Fact]
    public void Run_a_scan_screens_render()
    {
        Exception? failure = null;
        var listener = new CloudViewSmokeTests.Collector();
        var t = UiThread.Create(() =>
        {
            try
            {
                if (Application.Current == null) CloudViewSmokeTests.NewAppWithoutStartup();
                SynchronizationContext.SetSynchronizationContext(null);

                (CloudScanViewModel, FrameworkElement) Screen(bool tools, int step, bool keys = false)
                {
                    var vm = new CloudScanViewModel(tools ? _case : null, new Card(tools ? @"C:\aws.exe" : null), new Card(tools ? @"C:\prowler.exe" : null),
                        (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { "incident-readonly" }), _ => { });
                    var window = new CloudScanWindow(vm);
                    vm.Detection.GetAwaiter().GetResult();
                    // without the AWS CLI there is no way past step 1
                    if (step > 1 && !tools) vm = Move(vm, window, step);
                    else while (vm.Step < step) vm.NextCommand.Execute(null);
                    if (keys)
                    {
                        vm.UseKeys = true;
                        vm.KeyId = KeyId;
                        ((PasswordBox)window.FindName("SecretBox")).Password = Secret;
                    }
                    var content = (FrameworkElement)window.Content;
                    window.Content = null;
                    content.DataContext = vm;
                    return (vm, content);
                }

                static CloudScanViewModel Move(CloudScanViewModel vm, Window window, int step)
                {
                    var with = new CloudScanViewModel(null, new Card(@"C:\aws.exe"), new Card(null),
                        (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { "incident-readonly" }), _ => { }) { Secrets = (IScanSecrets)window };
                    with.Detection.GetAwaiter().GetResult();
                    while (with.Step < step) with.NextCommand.Execute(null);
                    return with;
                }

                System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
                System.Diagnostics.PresentationTraceSources.DataBindingSource.Switch.Level = System.Diagnostics.SourceLevels.Error;
                foreach (var theme in new[] { Core.Settings.AppTheme.Light, Core.Settings.AppTheme.Dark })
                {
                    ThemeManager.Apply(theme);
                    var suffix = theme.ToString().ToLowerInvariant();
                    foreach (var tools in new[] { true, false })
                    {
                        var kind = (tools ? "" : "-missing") + "-" + suffix;
                        for (var step = 1; step <= 3; step++)
                            CloudViewSmokeTests.Render(Screen(tools, step).Item2, 804, 581, $"scan{step}{kind}");
                    }
                    CloudViewSmokeTests.Render(Screen(true, 3, keys: true).Item2, 804, 581, "scan3-keys-" + suffix);
                    var (script, view) = Screen(true, 2);
                    script.ShowScript = true;
                    CloudViewSmokeTests.Render(view, 804, 581, "scan2-script-" + suffix);
                    var (_, opened) = Screen(true, 2);
                    ((Expander)LogicalTreeHelper.FindLogicalNode(opened, "Remove")!).IsExpanded = true;
                    CloudViewSmokeTests.Render(opened, 804, 581, "scan2-remove-" + suffix);
                }
            }
            catch (Exception ex) { failure = ex; }
            finally { System.Diagnostics.PresentationTraceSources.DataBindingSource.Listeners.Remove(listener); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) throw new Exception(failure.ToString());
        listener.Lines.Should().BeEmpty("binding errors: " + string.Join("\n", listener.Lines));
    }

    [Fact]
    public void Closing_the_window_clears_the_keys()
    {
        Exception? failure = null;
        var t = UiThread.Create(() =>
        {
            try
            {
                if (Application.Current == null) CloudViewSmokeTests.NewAppWithoutStartup();
                SynchronizationContext.SetSynchronizationContext(null);
                var vm = new CloudScanViewModel(_case, new Card(@"C:\aws.exe"), new Card(null),
                    (_, _) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()), _ => { });
                var window = new CloudScanWindow(vm);
                var secret = (PasswordBox)window.FindName("SecretBox");
                var token = (PasswordBox)window.FindName("TokenBox");
                var keyId = (TextBox)window.FindName("KeyIdBox");

                // a line break at the start would leave a password box with nothing
                foreach (FrameworkElement box in new FrameworkElement[] { keyId, secret, token })
                {
                    var paste = new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText, "\r\n  value \r\n"), false, DataFormats.UnicodeText);
                    box.RaiseEvent(paste);
                    paste.DataObject.GetData(DataFormats.UnicodeText).Should().Be("value");
                }

                secret.Password = Secret;
                token.Password = "token";
                vm.KeyId = KeyId;
                (vm.Secrets!.Secret, vm.Secrets.Token).Should().Be((Secret, "token"));

                window.Close();

                (secret.Password, token.Password, vm.KeyId).Should().Be(("", "", ""));
            }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) throw new Exception(failure.ToString());
    }

    /// <summary>The real card in a window with its own thread, as in the app: Prowler's setup goes on in the background, the window's buttons may not.</summary>
    [Fact]
    public void Install_Prowler_works_from_the_window()
    {
        const string rootVariable = "EZFORENSICS_PROWLER_ROOT";
        var root = Environment.GetEnvironmentVariable(rootVariable);
        Environment.SetEnvironmentVariable(rootVariable, Path.Combine(_dir, "prowler"));
        var python = new Core.Plaso.PythonInfo(FakeTool(), new Version(3, 12, 10), "test");
        Exception? failure = null;
        var t = UiThread.Create(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            async Task Go()
            {
                try
                {
                    var card = new ProwlerCardViewModel((_, _) => { }, (_, _) => { }, () => python, () => true);
                    var vm = new CloudScanViewModel(_case, new Card(@"C:\aws.exe"), card, (_, _) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()), _ => { });
                    var (next, run) = (new Button { Command = vm.NextCommand }, new Button { Command = vm.RunScanCommand });
                    await vm.Detection;
                    vm.ProwlerMissing.Should().BeTrue();
                    var steps = new List<string>();
                    card.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(card.StepText)) steps.Add(vm.ProwlerLine + (dispatcher.CheckAccess() ? "" : " on another thread"));
                    };

                    await card.InstallCommand.ExecuteAsync(null);

                    card.Problem.Should().BeNull();
                    (card.Found, card.Version, vm.ProwlerMissing, vm.CanRunChecks, card.StepText).Should().Be((true, Prowler.PinnedVersion, false, true, ""));
                    steps.Should().HaveCount(4).And.NotContain(s => s.EndsWith("on another thread"));
                    steps[0].Should().Contain("Create Prowler venv");
                    GC.KeepAlive((next, run));
                }
                catch (Exception ex) { failure = ex; }
                finally { dispatcher.InvokeShutdown(); }
            }
            _ = Go();
            System.Windows.Threading.Dispatcher.Run();
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Environment.SetEnvironmentVariable(rootVariable, root);
        if (failure != null) throw new Exception(failure.ToString());
    }
}
