using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.Core.Tests;

/// <summary>The access of one scan: what the AWS CLI and Prowler get, and that it never shows up in text.</summary>
public class AwsAccessTests
{
    // AWS's published example values
    private const string TemporaryId = "ASIAIOSFODNN7EXAMPLE", LongTermId = "AKIAIOSFODNN7EXAMPLE";
    private const string Secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Token = "FwoGZXIvYXdzEXAMPLETOKEN//////////wEaDEXAMPLE==";

    private static Dictionary<string, string?> Inherited() => new()
    {
        ["PATH"] = @"C:\Windows",
        ["AWS_ACCESS_KEY_ID"] = "other", ["aws_secret_access_key"] = "other", ["AWS_SESSION_TOKEN"] = "other", ["Aws_Profile"] = "other",
        ["AWS_DEFAULT_PROFILE"] = "other", ["AWS_ENDPOINT_URL"] = "http://other", ["AWS_CONFIG_FILE"] = @"D:\aws\config", ["aws_shared_credentials_file"] = @"D:\aws\credentials",
    };

    private static readonly Dictionary<string, string?> Always = new()
    {
        ["PATH"] = @"C:\Windows", ["AWS_PAGER"] = "", ["AWS_EC2_METADATA_DISABLED"] = "true", ["AWS_IGNORE_CONFIGURED_ENDPOINT_URLS"] = "true",
        ["AWS_RETRY_MODE"] = "standard", ["AWS_MAX_ATTEMPTS"] = "5",
    };

    [Fact]
    public void Inherited_AWS_variables_are_gone_except_the_config_files_for_a_profile()
    {
        var env = Inherited();
        using var access = AwsAccess.FromProfile("audit");
        access.Apply(env);
        env.Should().BeEquivalentTo(new Dictionary<string, string?>(Always)
        {
            ["AWS_PROFILE"] = "audit", ["AWS_CONFIG_FILE"] = @"D:\aws\config", ["aws_shared_credentials_file"] = @"D:\aws\credentials",
        });
    }

    [Fact]
    public void Keys_ignore_the_computers_own_profiles()
    {
        var env = Inherited();
        using var access = AwsAccess.FromKeys(TemporaryId, Secret, Token);
        access.Apply(env);
        foreach (var name in new[] { "AWS_CONFIG_FILE", "AWS_SHARED_CREDENTIALS_FILE" })
        {
            Path.IsPathFullyQualified(env[name]!).Should().BeTrue();
            File.Exists(env[name]).Should().BeFalse();
            env.Remove(name);
        }
        (env.Remove("AWS_ACCESS_KEY_ID", out var id) && id == TemporaryId).Should().BeTrue();
        (env.Remove("AWS_SECRET_ACCESS_KEY", out var secret) && secret == Secret).Should().BeTrue();
        (env.Remove("AWS_SESSION_TOKEN", out var token) && token == Token).Should().BeTrue();
        env.Should().BeEquivalentTo(Always);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_key_without_a_token_sets_no_token(string? token)
    {
        var env = Inherited();
        using var access = AwsAccess.FromKeys(LongTermId, Secret, token);
        access.Apply(env);
        env.Should().NotContainKey("AWS_SESSION_TOKEN");
        access.Scrub("an ordinary line").Should().Be("an ordinary line");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void A_temporary_key_needs_a_session_token(string? none)
    {
        AwsAccess.Problem(TemporaryId, Secret, none).Should().Contain("session token");
        AwsAccess.Problem(TemporaryId, Secret, Token).Should().BeNull();
        AwsAccess.Problem(LongTermId, Secret, none).Should().BeNull();
        AwsAccess.Problem(" " + LongTermId + "\r\n", Secret + "\n", none).Should().BeNull("pasted values often carry spaces");
    }

    [Theory]
    [InlineData("", Secret, null)]
    [InlineData(LongTermId, " ", null)]
    [InlineData(Secret, LongTermId, null)]
    [InlineData(LongTermId, "two\nlines", null)]
    [InlineData(TemporaryId, Secret, "two\nlines")]
    public void Unusable_keys_are_refused_without_repeating_them(string id, string secret, string? token)
    {
        var problem = AwsAccess.Problem(id, secret, token);
        problem.Should().NotBeNullOrEmpty();
        var message = FluentActions.Invoking(() => AwsAccess.FromKeys(id, secret, token)).Should().Throw<ArgumentException>().Which.Message;
        foreach (var value in new[] { id, secret, token }.Where(v => !string.IsNullOrWhiteSpace(v)))
            (problem + message).Contains(value!).Should().BeFalse();
    }

    [Fact]
    public void Scrub_hides_all_three_values()
    {
        using var access = AwsAccess.FromKeys(" " + TemporaryId, Secret + "\n", Token);
        access.Scrub($"id={TemporaryId} secret={Secret} token={Token} id={TemporaryId}").Should().Be("id=[hidden] secret=[hidden] token=[hidden] id=[hidden]");
        using var nested = AwsAccess.FromKeys(TemporaryId, Secret, Secret + "tail");
        nested.Scrub(Secret + "tail").Should().Be("[hidden]");
        using var profile = AwsAccess.FromProfile("audit");
        profile.Scrub("profile audit").Should().Be("profile audit");
    }

    [Fact]
    public void ToString_has_no_key()
    {
        using var keys = AwsAccess.FromKeys(TemporaryId, Secret, Token);
        keys.ToString().Should().Be("Access key");
        using var profile = AwsAccess.FromProfile("audit");
        profile.ToString().Should().Be("AWS profile audit");
    }

    [Fact]
    public void Disposed_access_starts_nothing_and_a_late_line_shows_nothing()
    {
        var access = AwsAccess.FromKeys(TemporaryId, Secret, Token);
        access.Dispose();
        access.Dispose();
        var env = Inherited();
        access.Invoking(a => a.Apply(env)).Should().Throw<ObjectDisposedException>();
        env.Should().BeEquivalentTo(Inherited());
        access.Scrub("late " + Secret).Should().Be("[hidden]");
        access.ToString().Should().Be("Access key");
    }

    [Fact]
    public async Task The_fake_tool_sees_the_removed_variables_as_missing()
    {
        const string inherited = "aws_ezf_access_test";
        Environment.SetEnvironmentVariable(inherited, "other");
        try
        {
            var names = new[] { inherited, "AWS_SESSION_TOKEN", "AWS_PROFILE", "AWS_MAX_ATTEMPTS", "EZF_OTHER" };
            var lines = new List<string>();
            using var access = AwsAccess.FromKeys(LongTermId, Secret, null);
            var res = await ProcessRunner.RunAsync(FakeToolPaths.Exe, names.SelectMany(n => new[] { "--env", n }).ToList(), FakeToolPaths.Dir, (_, l) => lines.Add(l),
                TimeSpan.FromSeconds(30), CancellationToken.None,
                new Dictionary<string, string> { ["AWS_SESSION_TOKEN"] = "other", ["AWS_PROFILE"] = "other", ["EZF_OTHER"] = "kept" }, prepareEnvironment: access.Apply);
            res.ExitCode.Should().Be(0);
            lines.Should().Equal(inherited + " missing", "AWS_SESSION_TOKEN missing", "AWS_PROFILE missing", "AWS_MAX_ATTEMPTS=5", "EZF_OTHER=kept");
        }
        finally { Environment.SetEnvironmentVariable(inherited, null); }
    }
}
