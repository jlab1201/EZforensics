using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EzForensics.Core.Plaso;
using EzForensics.Core.Setup;
using EzForensics.Core.Tools;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>Installs or updates AWS CLI v2 with AWS's own installer. It installs for all users, so Windows asks for administrator once.</summary>
public static class AwsCliSetup
{
    public const string InstallerUrl = "https://awscli.amazonaws.com/AWSCLIV2.msi";
    private const string Signer = "Amazon Web Services, Inc.";
    /// <summary>Sizes of AWS CLI 2.44.9.</summary>
    public const int DownloadMB = 54, DiskMB = 220;

    /// <summary>
    /// Downloads the installer into <paramref name="workDir"/>, checks that Amazon signed it and runs it elevated. The checked file stays
    /// open without write or delete sharing until msiexec ends, so what runs is what was checked. Throws <see cref="OperationCanceledException"/>
    /// when the user declines or cancels.
    /// </summary>
    public static async Task InstallAsync(HttpClient http, string workDir, Action<string> log, IProgress<double>? progress, CancellationToken ct,
        IElevatedLauncher? elevation = null, IPeSignatureVerifier? verifier = null)
    {
        var msi = Path.Combine(Path.GetFullPath(workDir), "AWSCLIV2.msi");
        Directory.CreateDirectory(workDir);
        try
        {
            await DownloadAsync(http, msi, log, progress, ct).ConfigureAwait(false);
            using var locked = new FileStream(msi, FileMode.Open, FileAccess.Read, FileShare.Read);
            var signature = (verifier ?? WinTrustSignatureVerifier.Instance).Verify(msi);
            if (!signature.Trusted || !SignedByAmazon(signature.SignerSubject))
                throw new InvalidOperationException($"The installer was not run: it is not signed by Amazon ({signature.Problem ?? signature.SignerSubject ?? "no signer"}).");
            log($"Signed by {signature.SignerSubject}. Installing (Windows asks for administrator)…");
            ct.ThrowIfCancellationRequested();
            // no cancelling from here: the file must stay locked until msiexec ends
            var code = await (elevation ?? new WindowsElevatedLauncher())
                .RunElevatedAsync(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), new[] { "/i", msi, "/qn", "/norestart" }, CancellationToken.None)
                .ConfigureAwait(false);
            if (code == 1602) throw new OperationCanceledException("The installation was cancelled.");
            if (code is not (0 or 3010)) throw new InvalidOperationException($"The AWS CLI installer failed (msiexec exit code {code}).");
            log(code == 3010 ? "Installed. Windows asks for a restart to finish." : "Installed.");
        }
        finally { File.Delete(msi); }
    }

    private static async Task DownloadAsync(HttpClient http, string dest, Action<string> log, IProgress<double>? progress, CancellationToken ct)
    {
        log($"Downloading {InstallerUrl}");
        using var response = await http.GetAsync(InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var final = response.RequestMessage?.RequestUri;
        var official = new Uri(InstallerUrl);
        if (final?.Scheme != official.Scheme || final.Host != official.Host)
            throw new InvalidOperationException($"The download was redirected to an unexpected address ({final?.Host}); stopped.");
        long total = response.Content.Headers.ContentLength ?? 0, done = 0;
        await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var target = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 17];
        int n;
        while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            done += n;
            if (total > 0) progress?.Report(Math.Min(1, done / (double)total));
        }
    }

    /// <summary>The certificate's organisation is Amazon's, whole: not a name that only contains it.</summary>
    private static bool SignedByAmazon(string? subject)
    {
        if (subject == null) return false;
        try
        {
            var organisations = new X500DistinguishedName(subject).EnumerateRelativeDistinguishedNames()
                .Where(n => !n.HasMultipleElements && n.GetSingleElementType().Value == "2.5.4.10")
                .Select(n => n.GetSingleElementValue())
                .ToList();
            return organisations is [Signer];
        }
        catch (CryptographicException) { return false; }
    }
}
