using System.Text.RegularExpressions;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>None: the resource has none of what was asked. Expired: AWS does not accept the access (any more).</summary>
public enum AwsOutcome { Ok, None, Denied, Expired, Failed }

/// <param name="Code">AWS's error code; null when the CLI failed before AWS answered.</param>
/// <param name="Message">What the CLI said, without the access.</param>
public sealed record AwsAnswer(AwsOutcome Outcome, string? Code, string? Message);

public sealed partial class AwsCli
{
    /// <summary>Global services are asked here.</summary>
    public const string HomeRegion = "us-east-1";
    private const int MaxMessage = 600;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromHours(1);

    private static readonly string[] DeniedCodes = { "AccessDenied", "AccessDeniedException", "UnauthorizedOperation", "AuthorizationError", "AuthorizationErrorException" };
    private static readonly string[] SignatureCodes = { "SignatureDoesNotMatch", "InvalidSignatureException" };
    private static readonly string[] UnknownKeyCodes = { "InvalidClientTokenId", "UnrecognizedClientException", "AuthFailure", "InvalidAccessKeyId", "InvalidToken" };
    private static readonly string[] ExpiredCodes = { "ExpiredToken", "ExpiredTokenException", "RequestExpired" };

    [GeneratedRegex(@"An error occurred \((?<code>[^)]+)\) when calling the (?<op>\S+) operation(?: \(reached max retries: \d+\))?[^:]*:\s*(?<text>.*)")] private static partial Regex ServiceError();
    /// <summary>The CLI's own words when a saved sign-in is over: they come without a code.</summary>
    [GeneratedRegex(@"\bSSO\b.*(expired|invalid|does not exist)|(token|session|sign-in) has expired|aws (sso )?login\b", RegexOptions.IgnoreCase)] private static partial Regex SignInOver();

    private readonly string _exe;
    private readonly AwsAccess _access;
    private readonly Action<string> _log;
    private readonly bool _debug;

    /// <param name="log">Gets each command and how it ended, never the access.</param>
    /// <param name="debug">Also log every line the CLI prints as an error or warning.</param>
    public AwsCli(string exe, AwsAccess access, Action<string> log, bool debug = false) { _exe = exe; _access = access; _log = log; _debug = debug; }

    /// <summary>
    /// Runs one command of <see cref="AwsCollection"/> and writes its answer, as it came, to <paramref name="toFile"/>. There is a file only
    /// when the outcome is Ok.
    /// </summary>
    /// <param name="region">Null for a global service.</param>
    /// <param name="extra">Write an option and its value as one "--option=value": a value from AWS that starts with "-" must not become an option.</param>
    public async Task<AwsAnswer> CallAsync(AwsCall call, string? region, IReadOnlyList<string> extra, string toFile, CancellationToken ct)
    {
        if (!AwsCollection.Has(call)) throw new ArgumentException("Not a command of the collection table.", nameof(call));
        ct.ThrowIfCancellationRequested();
        var what = new[] { call.Service, call.Command }.Concat(call.Args).Concat(extra).ToList();
        var args = what.Concat(new[] { "--region", region ?? HomeRegion, "--output", "json", "--no-cli-pager", "--no-cli-auto-prompt" }).ToList();
        var name = _access.Scrub(string.Join(' ', what) + " (" + (region ?? "global") + ")");
        var unfinished = toFile + ".part";
        var folder = Path.GetDirectoryName(toFile)!;
        var errors = new List<string>();
        AwsAnswer answer;
        try
        {
            var result = await ProcessRunner.RunAsync(_exe, args, Path.GetDirectoryName(_exe), (_, line) =>
            {
                line = _access.Scrub(line);
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (errors) errors.Add(line.Trim());
                if (_debug) _log("# Debug: " + name + ": " + line);
            }, CallTimeout, ct, stdoutPath: unfinished, prepareEnvironment: _access.Apply).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.TimedOut) answer = new AwsAnswer(AwsOutcome.Failed, null, $"No answer in {CallTimeout.TotalMinutes:N0} minutes.");
            else if (result.ExitCode != 0) lock (errors) answer = Classify(call, errors, result.ExitCode);
            // the CLI prints nothing at all for an empty answer
            else if (new FileInfo(unfinished).Length == 0) answer = new AwsAnswer(AwsOutcome.None, null, null);
            else
            {
                HeldFile.Use(folder, () => File.Move(unfinished, toFile));
                answer = new AwsAnswer(AwsOutcome.Ok, null, null);
            }
        }
        finally { HeldFile.Use(folder, () => File.Delete(unfinished)); }
        _log(name + ": " + answer.Outcome switch
        {
            AwsOutcome.Ok => "read", AwsOutcome.None => "none", AwsOutcome.Denied => "not allowed. " + answer.Message, _ => "failed. " + answer.Message,
        });
        return answer;
    }

    private static AwsAnswer Classify(AwsCall call, IReadOnlyList<string> errors, int exitCode)
    {
        var m = errors.Select(e => ServiceError().Match(e)).FirstOrDefault(x => x.Success);
        if (m == null)
            return errors.FirstOrDefault(e => SignInOver().IsMatch(e)) is { } over ? new AwsAnswer(AwsOutcome.Expired, null, Short(over))
                : new AwsAnswer(AwsOutcome.Failed, null, errors.Count > 0 ? Short(errors[^1]) : $"The AWS CLI ended with code {exitCode} and no message.");
        var code = m.Groups["code"].Value;
        if (code.StartsWith("Client.", StringComparison.Ordinal)) code = code[7..];
        var text = Short(m.Groups["text"].Value);
        if (call.NoneCodes?.Contains(code) == true) return new AwsAnswer(AwsOutcome.None, code, text);
        // the saved sign-in could not be turned into access
        bool signIn = code == "UnauthorizedException" && m.Groups["op"].Value is "GetRoleCredentials";
        var outcome = signIn || ExpiredCodes.Contains(code) || UnknownKeyCodes.Contains(code) || SignatureCodes.Contains(code) ? AwsOutcome.Expired
            : DeniedCodes.Contains(code) || text.Contains("explicit deny", StringComparison.OrdinalIgnoreCase) ? AwsOutcome.Denied : AwsOutcome.Failed;
        return new AwsAnswer(outcome, code, text.Length > 0 ? text : code);
    }

    /// <summary>Without EC2's encoded details, which only an administrator can decode.</summary>
    private static string Short(string s)
    {
        s = s.Split("Encoded authorization failure message")[0].Trim();
        return s.Length > MaxMessage ? s[..MaxMessage] + "..." : s;
    }

    /// <summary>AWS refused the call as one too many: it can be made again later.</summary>
    internal static bool IsThrottled(AwsAnswer a) => a.Outcome == AwsOutcome.Failed && a.Code is "ThrottlingException" or "Throttling" or "RequestLimitExceeded" or "TooManyRequestsException";

    /// <summary>True when the access itself is over, so that every other call would fail too. The other Expired codes can come from one region.</summary>
    internal static bool IsOver(AwsAnswer a) => a.Outcome == AwsOutcome.Expired && (a.Code == null || !UnknownKeyCodes.Contains(a.Code) && !SignatureCodes.Contains(a.Code));

    /// <summary>Why AWS does not accept the access, and what to do about it.</summary>
    public static string Explain(AwsAnswer a, AwsAccess access)
    {
        var answer = a.Message == null ? "" : " Answer: " + a.Message;
        if (a.Outcome != AwsOutcome.Expired) return "The access could not be used." + answer;
        if (a.Code != null && SignatureCodes.Contains(a.Code)) return "The secret access key does not belong to the access key ID, or this computer's clock is wrong." + answer;
        if (a.Code != null && UnknownKeyCodes.Contains(a.Code))
            return "AWS does not know this access. The key may be wrong, turned off or deleted, or come from AWS GovCloud or China, which a scan can't read." + answer;
        return access.ProfileName is { } profile ? $"The sign-in has expired.{(answer.Length == 0 || answer.EndsWith('.') ? answer : answer + ".")} To sign in again, run: aws sso login --profile {ToolDebugLog.Quote(profile)}"
            : "The access has expired. Run a new scan with new keys." + answer;
    }
}
