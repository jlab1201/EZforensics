using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Memory;
using EzForensics.Core.Plaso;
using FluentAssertions;
using Xunit;

namespace EzForensics.Core.Tests;

public sealed class ProwlerSetupTests : IDisposable
{
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    private static readonly PythonInfo Python = new(@"C:\py\python.exe", new Version(3, 12, 10), "test");

    private string Root => Path.Combine(_tmp.Path, "prowler");

    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    /// <summary>Does on disk what venv and pip would.</summary>
    private Task<string?> Run(VolatilitySetupStep step)
    {
        var venv = Path.Combine(Root, "venv");
        if (step.Args.Contains("venv")) Touch(Path.Combine(venv, "Scripts", "python.exe"));
        else
        {
            Touch(Path.Combine(venv, "Scripts", "prowler.exe"));
            Directory.CreateDirectory(Path.Combine(venv, "Lib", "site-packages", $"prowler-{Prowler.PinnedVersion}.dist-info"));
        }
        return Task.FromResult<string?>(null);
    }

    private Task Install(Func<VolatilitySetupStep, Task<string?>> run, bool longPaths = true) =>
        Prowler.InstallAsync(run, new HttpClient(), _ => { }, null, CancellationToken.None, Root, () => Python, () => longPaths);

    [Fact]
    public async Task Prowler_installs_the_pinned_version_into_its_own_folder()
    {
        var steps = new List<VolatilitySetupStep>();
        Prowler.Find(Root).Should().BeNull();
        await Install(s => { steps.Add(s); return Run(s); });
        var venv = Path.Combine(Root, "venv");
        steps.Should().HaveCount(3);
        steps[0].Exe.Should().Be(Python.Exe);
        steps[0].Args.Should().Equal("-m", "venv", venv);
        var (requirements, build) = (Path.Combine(venv, "requirements.txt"), Path.Combine(venv, "requirements-build.txt"));
        steps.Skip(1).Should().OnlyContain(s => s.Exe == Path.Combine(venv, "Scripts", "python.exe"));
        // from pypi.org only, whatever pip's settings on this computer say, and only files whose hash is known
        foreach (var s in steps.Skip(1))
            s.Args.Should().StartWith(new[] { "-m", "pip", "install" }).And.Contain("--isolated").And.Contain("--require-hashes")
                .And.ContainInConsecutiveOrder("--index-url", "https://pypi.org/simple");
        // --isolated still reads the computer-wide pip.ini, which can name another index
        steps.Skip(1).Should().OnlyContain(s => s.ToJobSpec(Root).Environment!["PIP_CONFIG_FILE"] == "nul");
        steps[1].Args.Should().EndWith(new[] { "-r", build });
        // without this pip downloads what builds a source package, unchecked
        steps[2].Args.Should().Contain("--no-build-isolation").And.EndWith(new[] { "-r", requirements });
        System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(build), @"\Asetuptools==[\d.]+( \\\r?\n    --hash=sha256:[0-9a-f]{64})+\z").Should().BeTrue();
        // every package at one version with its hashes, so that an install is the same tomorrow
        var packages = File.ReadAllText(requirements).ReplaceLineEndings("\n").Replace(" \\\n", "").Split('\n').Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        packages.Should().HaveCount(246).And.Contain(l => l.StartsWith("prowler==5.55.0 ")).And.Contain(l => l.StartsWith("boto3=="))
            .And.OnlyContain(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^[^ ]+==[^ ]+( +--hash=sha256:[0-9a-f]{64})+$"));
        Prowler.Find(Root).Should().Be(Path.Combine(venv, "Scripts", "prowler.exe"));
        Prowler.InstalledVersion(Root).Should().Be("5.55.0");
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(14, false)]
    public void Only_a_Python_that_the_pinned_packages_support_is_used(int minor, bool used) =>
        Prowler.RunsOn(new PythonInfo(@"C:\py\python.exe", new Version(3, minor, 1), "test")).Should().Be(used);

    [Fact]
    public async Task A_failed_install_leaves_nothing_behind()
    {
        await FluentActions.Awaiting(() => Install(s => s.Args.Contains("venv") ? Run(s) : Task.FromResult<string?>("exit code 1")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*exit code 1*");
        Directory.Exists(Path.Combine(Root, "venv")).Should().BeFalse();
    }

    [Fact]
    public async Task Without_Windows_long_paths_nothing_is_installed()
    {
        var steps = 0;
        await FluentActions.Awaiting(() => Install(s => { steps++; return Run(s); }, longPaths: false))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*long paths*");
        steps.Should().Be(0);
    }

    [Fact]
    public void Uninstall_removes_only_our_Prowler()
    {
        var ours = Path.Combine(Root, "venv", "Scripts", "prowler.exe");
        var kept = new[] { Path.Combine(Root, "other.txt"), Path.Combine(_tmp.Path, "Amazon", "AWSCLIV2", "aws.exe"), Path.Combine(_tmp.Path, "plaso", "python", "python.exe") };
        foreach (var f in kept.Append(ours)) Touch(f);
        Prowler.Uninstall(Root).Should().Equal(Path.Combine(Root, "venv"));
        File.Exists(ours).Should().BeFalse();
        kept.Should().OnlyContain(f => File.Exists(f));
        Prowler.Uninstall(Root).Should().BeEmpty();
    }

    [Fact]
    public void Removing_plaso_keeps_the_Python_that_Prowler_runs_on()
    {
        var loc = new PlasoLocator(SystemPlasoProbe.Instance, Path.Combine(_tmp.Path, "plaso", "venv"));
        Touch(Path.Combine(loc.ManagedVenv, "pyvenv.cfg"));
        Touch(loc.PrivatePythonExe);
        Touch(Path.Combine(Root, "venv", "Scripts", "python.exe"));
        PlasoSetup.Uninstall(loc).Should().Equal(Path.GetFullPath(loc.ManagedVenv));
        File.Exists(loc.PrivatePythonExe).Should().BeTrue();
    }
}
