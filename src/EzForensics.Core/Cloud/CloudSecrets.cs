using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EzForensics.Core.Cloud;

/// <summary>
/// The one place that hides passwords found in cloud settings. Every resource, event and check passes through it before it is shown, written
/// to a CSV or read by Spectre. The key stays; the value becomes <see cref="Marker"/>. Keys are matched by their words, and when in doubt a
/// value is hidden, but not what identifies something: names, IDs, ARNs, access key IDs, dates and yes/no values.
/// </summary>
public static partial class CloudSecrets
{
    public const string Marker = "[hidden value]";

    private static readonly HashSet<string> SecretWords = new()
    {
        "password", "passwords", "passwd", "pwd", "passphrase", "passcode", "secret", "secrets", "token", "tokens", "credential", "credentials",
        "apikey", "apikeys", "secretkey", "privatekey", "accesskey", "authkey",
    };
    /// <summary>What a key ends with when it names, dates or counts a secret instead of holding it.</summary>
    private static readonly HashSet<string> HarmlessEnds = new()
    {
        "arn", "arns", "id", "ids", "name", "names", "identifier", "identifiers", "username", "user", "users", "type", "types", "status", "state", "provider", "algorithm", "spec",
        "date", "time", "timestamp", "used", "changed", "created", "updated", "modified", "rotated", "rotation", "rotates", "expires", "expiration", "expiry", "expired", "validity", "units",
        "count", "length", "size", "age", "days", "hours", "minutes", "seconds", "prevention", "limit", "quota",
        "enabled", "disabled", "required", "active", "present", "policy", "policies", "version", "versions", "stage", "stages", "region", "regions",
    };
    /// <summary>"... key" that is a secret. Others ("KMS key", "public key", "key") are not.</summary>
    private static readonly HashSet<string> SecretKeyKinds = new() { "api", "private", "auth", "authentication", "shared", "signing", "secret", "access", "license", "customer", "account", "host" };
    /// <summary>Whole keys, written without separators.</summary>
    private static readonly HashSet<string> SecretKeys = new()
    {
        "userdata", "parametervalue", "outputvalue", "resolvedvalue", "keymaterial", "passworddata", "connectionstring", "customergatewayconfiguration", "authorization",
    };
    /// <summary>HttpTokens is the metadata service setting; the others only number a request or a page.</summary>
    private static readonly HashSet<string> NotSecret = new() { "httptokens", "clienttoken", "clientrequesttoken", "nexttoken", "idempotencytoken" };
    /// <summary>Maps and lists in which every value was chosen by the user and any can be a secret.</summary>
    private static readonly HashSet<string> ValueMaps = new() { "environment", "env", "envvars", "variables", "stagevariables", "defaultarguments", "nonoverridablearguments", "arguments" };
    private static readonly HashSet<string> NameKeys = new() { "name", "key", "parametername", "parameterkey", "optionname", "variablename" };

    [GeneratedRegex(@"[A-Z]+s?(?![a-z])|[A-Z]?[a-z]+")] private static partial Regex Word();
    [GeneratedRegex(@"^(arn:aws[a-z-]*:[a-z0-9-]+:[a-z0-9-]*:[0-9a-z]*:[^\s""'=&?]+|(AKIA|ASIA)[A-Z0-9]{12,})$")] private static partial Regex Identifies();
    /// <summary>A key and what separates it from its value: <c>a=</c>, <c>"a": "</c>, <c>--a </c>. Not the parts of an ARN or a URL.</summary>
    [GeneratedRegex(@"(?<![\w:./-])(?<key>-{0,2}[A-Za-z_](?>[\w.-]*))(?<sep>(?>[\\""']*)(?>\s*)[=:](?>\s*)|(?>\s+))(?<quote>\\*[""'])?")] private static partial Regex Assignment();
    /// <summary>The site a policy condition is about: <c>token.actions.githubusercontent.com:sub</c>. Its words say nothing about the value.</summary>
    [GeneratedRegex(@"^([\w-]+\.)+(com|net|org|io|dev|cloud|app|gov|edu)(/[^:]*)?(:|$)", RegexOptions.IgnoreCase)] private static partial Regex Host();
    [GeneratedRegex(@"^(true|false|null|none|yes|no|enabled|disabled|optional|required)[.,;)]*$", RegexOptions.IgnoreCase)] private static partial Regex Setting();
    [GeneratedRegex(@"(?<=://[^/\s:@]{0,128}:)[^/\s@]{1,512}(?=@)")] private static partial Regex UrlPassword();

    public static CloudResource Redact(CloudResource r) => r with
    {
        Json = (JsonObject)Redact(r.Json), Facts = r.Facts.Select(f => f with { Value = RedactText(f.Value) }).ToList(),
    };

    /// <summary>A redacted copy; the input is not changed.</summary>
    public static JsonNode Redact(JsonNode node) => Walk(node.DeepClone())!;

    public static bool HasHidden(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => HasHidden(p.Value)),
        JsonArray a => a.Any(HasHidden),
        JsonValue v => v.TryGetValue<string>(out var s) && s.Contains(Marker),
        _ => false,
    };

    /// <summary>Hides the values of secret keys inside a text: <c>password=x</c>, <c>"token": "x"</c>, <c>--password x</c>, <c>://user:x@host</c>.</summary>
    public static string RedactText(string text)
    {
        if (text.Contains("PRIVATE KEY-----")) return Marker;
        if (text.AsSpan().IndexOfAny('=', ':', '-') < 0) return text;
        if (text.Contains("://")) text = UrlPassword().Replace(text, Marker);
        var result = new System.Text.StringBuilder();
        int done = 0;
        for (var m = Assignment().Match(text); m.Success; m = m.NextMatch())
        {
            int start = m.Index + m.Length;
            foreach (var scheme in new[] { "Bearer ", "Basic ", "Token " })   // the secret is the word after it
                if (text.AsSpan(start).StartsWith(scheme, StringComparison.OrdinalIgnoreCase)) start += scheme.Length;
            if (m.Index < done || !IsSecret(m.Groups["key"].Value) || string.IsNullOrWhiteSpace(m.Groups["sep"].Value) && !m.Value.StartsWith('-')) continue;
            var rest = text.AsSpan(start);
            int length = m.Groups["quote"] is { Success: true } q ? rest.IndexOf(q.Value) : rest.IndexOfAny(m.Index > 0 && text[m.Index - 1] is '?' or '&' ? " \t\r\n&\"'<}" : " \t\r\n\"'<}");
            if (rest.StartsWith("[") && !rest.StartsWith(Marker)) length = rest.IndexOf(']') + 1 is > 0 and var end ? end : rest.Length;
            if (length < 0) length = rest.Length;
            var value = rest[..length];
            if (length == 0 || rest.StartsWith(Marker) || Setting().IsMatch(value) || Identifies().IsMatch(value.TrimEnd(".,;)"))) continue;
            result.Append(text, done, start - done).Append(Marker);
            done = start + length;
        }
        return done == 0 ? text : result.Append(text, done, text.Length - done).ToString();
    }

    private static List<string> Words(string key) => Word().Matches(key).Select(m => m.Value.ToLowerInvariant()).ToList();
    private static string Joined(string key) => string.Concat(key.Where(char.IsAsciiLetter)).ToLowerInvariant();

    private static bool IsSecret(string key)
    {
        key = Host().Replace(key, "");
        var joined = Joined(key);
        if (SecretKeys.Contains(joined)) return true;
        if (NotSecret.Contains(joined)) return false;
        var words = Words(key);
        if (words.Count > 1 && words[^1] == "list") words.RemoveAt(words.Count - 1);
        if (words.Count == 0 || HarmlessEnds.Contains(words[^1])) return false;
        // names written in one piece ("dbpassword") only show it at their end
        return words.Any(w => SecretWords.Contains(w) || w.EndsWith("password") || w.EndsWith("passwd") || w.EndsWith("secret") || w.EndsWith("token"))
            || words[^1] is "pass" || words.Count > 1 && words[^1] is "key" or "keys" && SecretKeyKinds.Contains(words[^2]);
    }

    private static bool IsValueMap(string key) => Joined(key) is var j && (ValueMaps.Contains(j) || j.Contains("environmentvariable"));

    private static JsonNode? Walk(JsonNode? node)
    {
        if (node is JsonArray a)
        {
            for (int i = 0; i < a.Count; i++)
            {
                // a command line in pieces: "--password", "x"
                bool secret = i > 0 && String(a[i]) != null && String(a[i - 1]) is { } flag && flag.StartsWith('-') && !flag.Contains('=') && IsSecret(flag);
                Set(a[i], secret ? HideAll(a[i]) : Walk(a[i]), x => a[i] = x);
            }
            return a;
        }
        if (node is not JsonObject o) return String(node) is { } text && RedactText(text) is var t && t != text ? JsonValue.Create(t) : node;

        var name = o.Where(p => NameKeys.Contains(Joined(p.Key))).Select(p => String(p.Value)).FirstOrDefault(s => s != null);
        bool secretValue = name != null && (IsSecret(name) || Text(o, "Type") is "String" or "SecureString" or "StringList" || Text(o, "Namespace")?.EndsWith(":environment") == true);
        foreach (var (key, value) in o.ToList())
            Set(value, value is JsonArray or JsonObject && IsValueMap(key) ? HideMap(value)
                : IsValueMap(key) && Joined(key).Contains("environmentvariable") || secretValue && Words(key).LastOrDefault() is "value" or "values" ? HideAll(value)
                : IsSecret(key) ? HideSecret(value) : Walk(value), x => o[key] = x);
        return o;
    }

    private static void Set(JsonNode? old, JsonNode? now, Action<JsonNode?> set) { if (!ReferenceEquals(old, now)) set(now); }

    /// <summary>
    /// <c>{ NAME: value }</c>, <c>[ { name, value } ]</c> or <c>[ "NAME=value" ]</c>. Lambda and CodeBuild keep the variables one level down,
    /// next to settings that are not secret.
    /// </summary>
    private static JsonNode? HideMap(JsonNode value)
    {
        if (value is JsonArray list)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] is JsonObject item)
                    foreach (var (k, v) in item.ToList()) { if (Joined(k) is not ("name" or "key" or "type")) Set(v, HideAll(v), x => item[k] = x); }
                else Set(list[i], HideAll(list[i]), x => list[i] = x);
            return list;
        }
        return value is JsonObject o && o.Any(p => p.Value is JsonObject or JsonArray && IsValueMap(p.Key)) ? Walk(o) : HideAll(value);
    }

    /// <summary>The value of a secret key. Inside a list or object, what only names or dates it stays.</summary>
    private static JsonNode? HideSecret(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            foreach (var (k, v) in o.ToList()) Set(v, Words(k).LastOrDefault() is { } end && HarmlessEnds.Contains(end) ? Walk(v) : HideSecret(v), x => o[k] = x);
            return o;
        }
        if (node is JsonArray a)
        {
            for (int i = 0; i < a.Count; i++) Set(a[i], HideSecret(a[i]), x => a[i] = x);
            return a;
        }
        return HideAll(node);
    }

    /// <summary>Keeps the keys, hides every value below.</summary>
    private static JsonNode? HideAll(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            foreach (var (k, v) in o.ToList()) Set(v, HideAll(v), x => o[k] = x);
            return o;
        }
        if (node is JsonArray a)
        {
            for (int i = 0; i < a.Count; i++) Set(a[i], HideAll(a[i]), x => a[i] = x);
            return a;
        }
        return node == null || node.GetValueKind() is JsonValueKind.True or JsonValueKind.False || String(node) is { } s && (s.Length == 0 || Identifies().IsMatch(s)) ? node : JsonValue.Create(Marker);
    }

    private static string? String(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string? Text(JsonObject o, string key) => o.Where(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Select(p => String(p.Value)).FirstOrDefault();
}
