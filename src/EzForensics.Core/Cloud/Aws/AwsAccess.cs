namespace EzForensics.Core.Cloud.Aws;

/// <summary>
/// The access one scan reads AWS with: a profile of this computer, or an access key held in memory only. It reaches the AWS CLI and Prowler
/// through <see cref="Apply"/> (their environment, never their arguments); <see cref="Scrub"/> every line they print before keeping it.
/// </summary>
public sealed class AwsAccess : IDisposable
{
    private const string Hidden = "[hidden]";
    private const string ConfigFile = "AWS_CONFIG_FILE", CredentialsFile = "AWS_SHARED_CREDENTIALS_FILE";

    private volatile string[]? _keys;   // key ID, secret, then the token if there is one; null for a profile and after Dispose
    private volatile bool _disposed;

    private AwsAccess(string? profileName, string[]? keys) { ProfileName = profileName; _keys = keys; }

    public static AwsAccess FromProfile(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return new AwsAccess(name, null);
    }

    public static AwsAccess FromKeys(string keyId, string secret, string? token)
    {
        if (Problem(keyId, secret, token) is { } problem) throw new ArgumentException(problem);
        return new AwsAccess(null, string.IsNullOrWhiteSpace(token) ? new[] { keyId.Trim(), secret.Trim() } : new[] { keyId.Trim(), secret.Trim(), token.Trim() });
    }

    /// <summary>Why the key can't be used (null = usable). Never repeats a value: a secret may have been pasted in the wrong box.</summary>
    public static string? Problem(string keyId, string secret, string? token)
    {
        if (string.IsNullOrWhiteSpace(keyId)) return "Enter the access key ID.";
        if (string.IsNullOrWhiteSpace(secret)) return "Enter the secret access key.";
        keyId = keyId.Trim();
        bool temporary = keyId.StartsWith("ASIA", StringComparison.Ordinal);
        if (!temporary && !keyId.StartsWith("AKIA", StringComparison.Ordinal)) return "An access key ID starts with AKIA or ASIA.";
        if (temporary && string.IsNullOrWhiteSpace(token)) return "A temporary key (ASIA) also needs its session token.";
        if (HasBreak(keyId) || HasBreak(secret) || HasBreak(token)) return "The key has a space or line break in it. Copy each value again.";
        return null;
    }

    private static bool HasBreak(string? s) => s != null && s.Trim().Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    public string? ProfileName { get; }

    /// <summary>Gives a process this access and nothing of the computer's own AWS settings.</summary>
    public void Apply(IDictionary<string, string?> env)
    {
        var keys = _keys;
        ObjectDisposedException.ThrowIf(_disposed, this);

        RemoveAwsVariables(env, keepFiles: ProfileName != null);

        env["AWS_PAGER"] = "";
        env["AWS_EC2_METADATA_DISABLED"] = "true";
        env["AWS_IGNORE_CONFIGURED_ENDPOINT_URLS"] = "true";
        env["AWS_RETRY_MODE"] = "standard";
        env["AWS_MAX_ATTEMPTS"] = "5";
        if (keys == null) { env["AWS_PROFILE"] = ProfileName; return; }

        env["AWS_ACCESS_KEY_ID"] = keys[0];
        env["AWS_SECRET_ACCESS_KEY"] = keys[1];
        if (keys.Length > 2) env["AWS_SESSION_TOKEN"] = keys[2];
        // unset, the tools would read the default profile in the user's .aws folder
        var missing = Path.Combine(Path.GetTempPath(), "ezf-no-aws-" + Guid.NewGuid().ToString("N"));
        env[ConfigFile] = Path.Combine(missing, "config");
        env[CredentialsFile] = Path.Combine(missing, "credentials");
    }

    /// <summary>Removes the computer's own AWS_ variables. A profile lives in the files two of them name, so those two can be kept.</summary>
    internal static void RemoveAwsVariables(IDictionary<string, string?> env, bool keepFiles)
    {
        bool Keep(string name) => keepFiles
            && (name.Equals(ConfigFile, StringComparison.OrdinalIgnoreCase) || name.Equals(CredentialsFile, StringComparison.OrdinalIgnoreCase));
        foreach (var name in env.Keys.Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase) && !Keep(k)).ToList()) env.Remove(name);
    }

    /// <summary>The line with the key ID, secret and token hidden. Output can still arrive after <see cref="Dispose"/>: such a line is hidden whole.</summary>
    public string Scrub(string line)
    {
        if (ProfileName != null) return line;
        if (_keys is not { } keys) return Hidden;
        // longest first: a value that contains another must not leave its rest behind
        foreach (var value in keys.OrderByDescending(k => k.Length)) line = line.Replace(value, Hidden, StringComparison.Ordinal);
        return line;
    }

    public override string ToString() => ProfileName != null ? "AWS profile " + ProfileName : "Access key";

    public void Dispose()
    {
        _disposed = true;
        _keys = null;
    }
}
