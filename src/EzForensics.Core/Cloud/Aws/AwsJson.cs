using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>Forgiving reads: a missing or oddly typed value is null, never an exception (the files are untrusted).</summary>
internal static class AwsJson
{
    public static JsonNode? Get(JsonNode? n, string key) =>
        n is JsonObject o ? o.TryGetPropertyValue(key, out var v) ? v : null
        : n is JsonArray a && int.TryParse(key, out var i) && i >= 0 && i < a.Count ? a[i] : null;

    /// <summary>"A.0.C" steps through objects and lists.</summary>
    public static JsonNode? At(JsonNode? n, string path) => path.Split('.').Aggregate(n, Get);

    public static string? Text(JsonNode? n, string path)
    {
        if (At(n, path) is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return string.IsNullOrWhiteSpace(s) ? null : s;
        return v.GetValueKind() is JsonValueKind.Number ? v.ToJsonString() : v.GetValueKind() is JsonValueKind.True ? "Yes" : v.GetValueKind() is JsonValueKind.False ? "No" : null;
    }

    public static string? First(JsonNode? n, params string[] paths) => paths.Select(p => Text(n, p)).FirstOrDefault(s => s != null);

    public static IEnumerable<JsonNode> Items(JsonNode? n, string path) => At(n, path) is JsonArray a ? a.Where(x => x != null)! : Enumerable.Empty<JsonNode>();

    public static IEnumerable<string> Strings(JsonNode? n, string path) =>
        Items(n, path).Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).Where(s => s != null)!;

    /// <summary>A policy document: an object, or text (plain or URL-encoded).</summary>
    public static JsonObject? Document(JsonNode? n)
    {
        if (n is JsonObject o) return o;
        if (n is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
        try { return CloudFiles.Checked(JsonNode.Parse(s.StartsWith('%') ? Uri.UnescapeDataString(s) : s)) as JsonObject; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
    }

    public static DateTimeOffset? Date(string? s)
    {
        if (s == null) return null;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var epoch))
        {
            if (epoch > 1e11) epoch /= 1000;
            return epoch is > 0 and < 4e9 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(epoch * 1000)) : null;
        }
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
    }
}

/// <summary>arn:partition:service:region:account:resource</summary>
internal readonly record struct AwsArn(string Service, string Region, string Account, string Resource)
{
    public static AwsArn? Parse(string? s)
    {
        if (s == null || !s.StartsWith("arn:", StringComparison.Ordinal)) return null;
        var p = s.Split(':', 6);
        return p.Length == 6 ? new AwsArn(p[2], p[3], p[4], p[5]) : null;
    }

    public static bool IsAccount(string? s) => s is { Length: 12 } && s.All(char.IsAsciiDigit);
    /// <summary>"role/service-role/x" and "function:x" → "x".</summary>
    public string Name => Resource[(Resource.LastIndexOfAny(new[] { '/', ':' }) + 1)..];
}
