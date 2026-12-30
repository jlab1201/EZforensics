using System.Net;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Plaso;
using EzForensics.Core.Setup;
using EzForensics.Core.Tools;
using FluentAssertions;
using Xunit;

namespace EzForensics.Core.Tests;

public sealed class AwsCliSetupTests : IDisposable
{
    private const string Amazon = "CN=\"Amazon Web Services, Inc.\", OU=AWS, O=\"Amazon Web Services, Inc.\", L=Seattle, S=Washington, C=US";
    private readonly TempDir _tmp = new();
    public void Dispose() => _tmp.Dispose();

    private sealed class Verifier(PeSignature sig) : IPeSignatureVerifier
    {
        public PeSignature Verify(string path) => sig;
    }

    private sealed class Server : HttpMessageHandler
    {
        public Uri? Final;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Final != null) request.RequestUri = Final;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }), RequestMessage = request });
        }
    }

    private sealed class Elevation(int code = 0, Action<string>? during = null) : IElevatedLauncher
    {
        public string? Exe;
        public IReadOnlyList<string>? Args;
        public Task<int> RunElevatedAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
        {
            Exe = exe;
            Args = args;
            during?.Invoke(args[1]);
            return Task.FromResult(code);
        }
    }

    private Task Install(Elevation elevation, PeSignature sig, Server? server = null) =>
        AwsCliSetup.InstallAsync(new HttpClient(server ?? new Server()), _tmp.Path, _ => { }, null, CancellationToken.None, elevation, new Verifier(sig));

    [Theory]
    [InlineData(false, Amazon)]
    [InlineData(true, null)]
    [InlineData(true, "CN=Someone, O=Someone, C=US")]
    [InlineData(true, "CN=Someone, O=\"Amazon Web Services, Inc. Updates\", C=US")]
    [InlineData(true, "CN=\"Amazon Web Services, Inc.\", O=Someone, C=US")]
    [InlineData(true, "CN=Someone, OU=\"O=Amazon Web Services, Inc.\", O=Someone, C=US")]
    public async Task An_installer_not_signed_by_Amazon_is_refused(bool trusted, string? subject)
    {
        var elevation = new Elevation();
        await FluentActions.Awaiting(() => Install(elevation, new PeSignature(trusted, subject, trusted ? null : "bad hash")))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not run*");
        elevation.Exe.Should().BeNull();
        Directory.GetFiles(_tmp.Path).Should().BeEmpty();
    }

    [Fact]
    public async Task The_installer_cant_be_swapped_after_the_check()
    {
        var swaps = new List<bool>();
        var elevation = new Elevation(3010, msi =>
        {
            swaps.Add(Succeeds(() => File.WriteAllBytes(msi, new byte[] { 9 })));
            swaps.Add(Succeeds(() => File.Delete(msi)));
            swaps.Add(Succeeds(() => File.Move(msi, msi + ".x")));
            File.ReadAllBytes(msi).Should().Equal(1, 2, 3);
        });
        await Install(elevation, new PeSignature(true, Amazon, null));
        swaps.Should().Equal(false, false, false);
        Path.GetFileName(elevation.Exe).Should().Be("msiexec.exe");
        elevation.Args.Should().Equal("/i", Path.Combine(_tmp.Path, "AWSCLIV2.msi"), "/qn", "/norestart");
        Directory.GetFiles(_tmp.Path).Should().BeEmpty();
    }

    private static bool Succeeds(Action a)
    {
        try { a(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    [Fact]
    public async Task A_failed_install_is_reported()
    {
        await FluentActions.Awaiting(() => Install(new Elevation(1603), new PeSignature(true, Amazon, null)))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*1603*");
    }

    [Fact]
    public async Task A_download_redirected_elsewhere_is_refused()
    {
        var elevation = new Elevation();
        await FluentActions.Awaiting(() => Install(elevation, new PeSignature(true, Amazon, null), new Server { Final = new Uri("https://example.com/a.msi") }))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*example.com*");
        elevation.Exe.Should().BeNull();
    }

    // ------------------------------------------------------------------ finding the CLI

    private sealed class Probe(Dictionary<string, string> versions) : IPlasoProbe
    {
        public bool FileExists(string path) => versions.ContainsKey(path);
        public bool DirectoryExists(string path) => false;
        public string? FindOnPath(string fileName) => null;
        public string? Run(string exe, IReadOnlyList<string> args, TimeSpan timeout) => $"aws-cli/{versions[exe]} Python/3.12 Windows/11 exe/AMD64";
    }

    [Fact]
    public void A_version_1_CLI_is_not_used()
    {
        var probe = new Probe(new() { [@"C:\pf\cli\aws.exe"] = "1.32.0", [@"C:\one\aws.exe"] = "1.40.1" });
        AwsCli.Find(probe, @"C:\pf\cli", @"C:\one").Should().BeNull();
        var both = new Probe(new() { [@"C:\one\aws.exe"] = "1.40.1", [@"C:\two\aws.exe"] = "2.44.9" });
        AwsCli.Find(both, @"C:\pf\cli", @"C:\one;C:\two").Should().Be(@"C:\two\aws.exe");
    }

    [Fact]
    public void The_machine_wide_install_is_preferred_and_the_current_folder_is_never_searched()
    {
        var probe = new Probe(new() { [@"C:\pf\cli\aws.exe"] = "2.1.0", [@"C:\one\aws.exe"] = "2.44.9", ["aws.exe"] = "2.44.9", [@".\aws.exe"] = "2.44.9", [@"bin\aws.exe"] = "2.44.9" });
        AwsCli.Find(probe, @"C:\pf\cli", @"C:\one").Should().Be(@"C:\pf\cli\aws.exe");
        AwsCli.Find(probe, @"C:\none", @".;;bin;\one;C:one").Should().BeNull();
    }

    [Fact]
    public async Task Profiles_are_listed_without_the_inherited_AWS_variables()
    {
        const string marker = "AWS_EZF_TEST_MARKER";
        Environment.SetEnvironmentVariable(marker, "1");
        try
        {
            // the fake prints the AWS_ variables it got after its two profiles
            var lines = await AwsCli.ProfilesAsync(CancellationToken.None, FakeToolPaths.Exe);
            lines.Should().StartWith(new[] { "default", "alpha" });
            lines.Should().NotContain(marker).And.Contain("AWS_PAGER");
        }
        finally { Environment.SetEnvironmentVariable(marker, null); }
    }
}
