using System.Text.RegularExpressions;
using EzForensics.Core.Execution;
using EzForensics.Core.Memory;
using EzForensics.Core.Plaso;
using EzForensics.Core.Settings;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>
/// Prowler in EZ Forensics' own environment (<c>%LOCALAPPDATA%\EzForensicsData\prowler\venv</c>), based on the same private Python as plaso.
/// It runs with PYTHONUTF8=1: its banner can't be written in the Windows code page.
/// </summary>
public static class Prowler
{
    /// <summary>The version the read-only policy's list was taken from.</summary>
    public const string PinnedVersion = "5.55.0";
    public const string ToolIdVenv = "prowler-venv", ToolIdPip = "prowler-pip";
    /// <summary>Measured with 5.55.0 on Python 3.12.10.</summary>
    public const int DownloadMB = 250, DiskMB = 2200;

    /// <summary>The pinned packages need Python 3.12: 3.10 and 3.11 are enough for plaso only.</summary>
    public static bool RunsOn(PythonInfo p) => p.IsSupported && p.Version >= new Version(3, 12);

    public static string ManagedRoot => AppPaths.ComponentRoot("prowler", "PROWLER_ROOT");

    private static string Venv(string? root) => Path.Combine(Path.GetFullPath(root ?? ManagedRoot), "venv");

    /// <summary>Our prowler.exe, or null when it is not installed.</summary>
    public static string? Find(string? root = null)
    {
        var exe = Path.Combine(Venv(root), "Scripts", "prowler.exe");
        return File.Exists(exe) && InstalledVersion(root) != null ? exe : null;
    }

    public static string? InstalledVersion(string? root = null)
    {
        var packages = Path.Combine(Venv(root), "Lib", "site-packages");
        if (!Directory.Exists(packages)) return null;
        // pip names the folder prowler-<version>.dist-info
        var info = Directory.EnumerateDirectories(packages, "prowler-*.dist-info").Select(d => Path.GetFileName(d)).FirstOrDefault();
        return info?["prowler-".Length..^".dist-info".Length];
    }

    /// <summary>
    /// All checks of all enabled regions, results as JSON-OCSF into <paramref name="outputDir"/>. It only reads: no option sends anything to
    /// Prowler Cloud or Security Hub, and no PROWLER_ variable of the computer reaches it. Stop ends its whole process tree.
    /// </summary>
    /// <param name="tempDir">Its TEMP and working folder.</param>
    /// <param name="log">Gets each line of its output with the access hidden.</param>
    internal static Task<ProcessResult> RunAsync(string exe, AwsAccess access, string outputDir, string tempDir, Action<string> log, CancellationToken ct)
    {
        // naming every severity selects no fewer checks, and keeps Prowler from also writing dozens of compliance tables
        var args = new[]
        {
            "aws", "--severity", "critical", "high", "medium", "low", "informational", "--output-formats", "json-ocsf",
            "--output-directory", outputDir, "--output-filename", "prowler", "--no-banner", "--no-color",
        };
        log(access.Scrub("> prowler " + string.Join(' ', args)));
        return ProcessRunner.RunAsync(exe, args, tempDir, (_, line) => { if (!string.IsNullOrWhiteSpace(line)) log(access.Scrub(line)); },
            Timeout.InfiniteTimeSpan, ct, prepareEnvironment: env =>
            {
                foreach (var name in env.Keys.Where(k => k.StartsWith("PROWLER_", StringComparison.OrdinalIgnoreCase)).ToList()) env.Remove(name);
                env["PYTHONUTF8"] = "1";
                env["PYTHONNOUSERSITE"] = "1";
                // by default it logs critical errors only, and nothing would say that checks could not finish; this wins over --log-level
                env["LOG_LEVEL"] = "ERROR";
                env["TEMP"] = env["TMP"] = tempDir;
                access.Apply(env);
            });
    }

    /// <summary>Some of Prowler's own files have paths longer than Windows allows unless long paths are on.</summary>
    public static bool LongPathsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return true;
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
        return key?.GetValue("LongPathsEnabled") is 1;
    }

    /// <summary>
    /// Installs the pinned version, or repairs it: Python (downloaded if none is found), the environment, pip. <paramref name="run"/> runs one
    /// step and returns why it failed, or null. A first install that fails or is cancelled leaves no environment behind.
    /// </summary>
    public static async Task InstallAsync(Func<VolatilitySetupStep, Task<string?>> run, HttpClient http, Action<string> log, IProgress<double>? progress,
        CancellationToken ct, string? root = null, Func<PythonInfo?>? findPython = null, Func<bool>? longPaths = null)
    {
        if (!(longPaths ?? LongPathsEnabled)())
            throw new InvalidOperationException("Prowler needs Windows long paths, which are off on this computer. Turn on the policy \"Enable Win32 long paths\" " +
                @"(or set LongPathsEnabled to 1 under HKLM\SYSTEM\CurrentControlSet\Control\FileSystem), then try again.");

        var venv = Venv(root);
        var python = Path.Combine(venv, "Scripts", "python.exe");
        bool created = !File.Exists(python);
        async Task Step(VolatilitySetupStep step)
        {
            ct.ThrowIfCancellationRequested();
            var problem = await run(step).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (problem != null) throw new InvalidOperationException($"{step.Label} failed: {problem}");
        }
        try
        {
            if (created)
            {
                var plaso = new PlasoLocator();
                findPython ??= () => plaso.FindPythons().FirstOrDefault(RunsOn);
                var found = await Task.Run(findPython, ct).ConfigureAwait(false);
                if (found == null)
                {
                    await PrivatePython.ProvisionAsync(http, PrivatePython.Default, plaso.PrivatePythonDir, log, progress, ct).ConfigureAwait(false);
                    found = await Task.Run(findPython, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The private Python was extracted but does not start.");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(venv)!);
                await Step(new(ToolIdVenv, found.Exe, new[] { "-m", "venv", venv }, "Create Prowler venv", TimeSpan.FromMinutes(15), found.Version.ToString())).ConfigureAwait(false);
            }
            var (list, buildList) = (Path.Combine(venv, "requirements.txt"), Path.Combine(venv, "requirements-build.txt"));
            var packages = await RequirementsAsync(ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(list, packages, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(buildList, SetuptoolsEntry.Match(packages).Value, ct).ConfigureAwait(false);
            // only pypi.org, whatever this computer's pip is set to; the list is complete, so nothing is looked up besides it
            var pip = new[] { "-m", "pip", "install", "--isolated", "--disable-pip-version-check", "--index-url", "https://pypi.org/simple", "--require-hashes", "--no-deps" };
            // some packages only exist as source; pip would download what builds them without checking a hash
            await Step(new(ToolIdPip, python, pip.Concat(new[] { "-r", buildList }).ToArray(), "pip install setuptools", TimeSpan.FromMinutes(15), PipConfig: NoPipConfig)).ConfigureAwait(false);
            // pip takes a long time here: Prowler pulls in the SDKs of every cloud it knows
            await Step(new(ToolIdPip, python, pip.Concat(new[] { "--no-build-isolation", "-r", list }).ToArray(),
                $"pip install prowler=={PinnedVersion}", TimeSpan.FromMinutes(90), PipConfig: NoPipConfig)).ConfigureAwait(false);
        }
        catch when (created)
        {
            PrivatePython.TryDelete(venv);
            throw;
        }
    }

    /// <summary>pip then reads no settings file at all; --isolated alone still reads the computer-wide one.</summary>
    private const string NoPipConfig = "nul";

    private static readonly Regex SetuptoolsEntry = new(@"^setuptools==[^\r\n]*(\r?\n +--hash=[^\r\n]*)+", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <summary>Every package at the version Prowler was tried with, and the hashes of its files.</summary>
    private static async Task<string> RequirementsAsync(CancellationToken ct)
    {
        using var list = new StreamReader(typeof(Prowler).Assembly.GetManifestResourceStream("prowler-requirements.txt")!);
        return await list.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Removes our environment only. Returns the folders removed; throws <see cref="IOException"/> when it is in use.</summary>
    public static IReadOnlyList<string> Uninstall(string? root = null)
    {
        var venv = Venv(root);
        if (!Directory.Exists(venv)) return Array.Empty<string>();
        try { Directory.Delete(venv, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"Could not remove {venv}: {ex.Message} Close anything that uses Prowler and try again.", ex);
        }
        return new[] { venv };
    }
}
