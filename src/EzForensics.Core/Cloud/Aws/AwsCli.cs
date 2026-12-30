using System.Text.RegularExpressions;
using EzForensics.Core.Execution;
using EzForensics.Core.Plaso;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>The AWS CLI on this computer. Only version 2 or later is used. An instance runs commands with the access of one scan.</summary>
public sealed partial class AwsCli
{
    public const string ExeName = "aws.exe";
    private static readonly Regex VersionRx = new(@"aws-cli/(?<v>(\d+)\.[\d.]+)", RegexOptions.Compiled);

    /// <summary>Where AWS's installer puts it for all users.</summary>
    public static string MachineDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Amazon", "AWSCLIV2");

    /// <summary>
    /// The aws.exe to run: the machine-wide install, then PATH; null when there is none. A relative PATH entry is skipped, so nothing is
    /// ever run from the current folder. Blocking (starts aws.exe): call from a background thread.
    /// </summary>
    public static string? Find(IPlasoProbe? probe = null, string? machineDir = null, string? searchPath = null)
    {
        probe ??= SystemPlasoProbe.Instance;
        var path = searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? "";
        var dirs = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(d => d.Trim('"'));
        return dirs.Prepend(machineDir ?? MachineDir)
            .Where(Path.IsPathFullyQualified)
            .Select(d => Path.Combine(d, ExeName))
            .FirstOrDefault(exe => probe.FileExists(exe) && int.TryParse(Version(exe, probe)?.Split('.')[0], out var major) && major >= 2);
    }

    /// <summary>"2.44.9", or null when it does not answer.</summary>
    public static string? Version(string exe, IPlasoProbe? probe = null)
    {
        var output = (probe ?? SystemPlasoProbe.Instance).Run(exe, new[] { "--version" }, TimeSpan.FromSeconds(60));
        var m = VersionRx.Match(output ?? "");
        return m.Success ? m.Groups["v"].Value : null;
    }

    /// <summary>The names of this computer's AWS profiles, read the way a scan with a profile will see them.</summary>
    public static async Task<IReadOnlyList<string>> ProfilesAsync(CancellationToken ct, string? exe = null)
    {
        exe ??= await Task.Run(() => Find(), ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The AWS CLI is not installed.");
        var names = new List<string>();
        string? error = null;
        var result = await ProcessRunner.RunAsync(exe, new[] { "configure", "list-profiles" }, Path.GetDirectoryName(exe),
            (isError, line) =>
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                if (isError) error = line.Trim();
                else names.Add(line.Trim());
            },
            TimeSpan.FromSeconds(60), ct,
            prepareEnvironment: env =>
            {
                AwsAccess.RemoveAwsVariables(env, keepFiles: true);
                env["AWS_PAGER"] = "";
            }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (result.ExitCode != 0) throw new InvalidOperationException($"The AWS CLI could not list the profiles (exit code {result.ExitCode}). {error}");
        return names;
    }
}
