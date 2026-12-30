using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using static EzForensics.Core.Cloud.Aws.AwsJson;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>Streams CloudTrail events: log files (<c>Records</c>), plain lists, and <c>aws cloudtrail lookup-events</c> output (<c>Events</c>).</summary>
public static class CloudTrailReader
{
    /// <summary>Request values that are names, and what they name.</summary>
    private static readonly Dictionary<string, string> Named = new()
    {
        ["bucketName"] = "S3 bucket", ["functionName"] = "Lambda function", ["secretId"] = "Secret", ["dBInstanceIdentifier"] = "RDS database",
        ["keyId"] = "KMS key", ["loadBalancerName"] = "Load balancer", ["trailName"] = "CloudTrail trail",
    };
    private static readonly Dictionary<string, string> IamNamed = new() { ["userName"] = "IAM user", ["roleName"] = "IAM role", ["groupName"] = "IAM group", ["accessKeyId"] = "IAM access key" };

    public static bool IsLog(IReadOnlyList<string> keys, IReadOnlyList<string> itemKeys) =>
        (keys.Count == 0 || keys.Contains("Records")) && itemKeys.Contains("eventVersion") || keys.Contains("Events") && itemKeys.Contains("CloudTrailEvent");

    /// <summary>What <c>lookup-events</c> answers in a quiet region, or a log file without events.</summary>
    public static bool IsEmptyLog(JsonObject root) =>
        root.Any(p => p.Key is "Records" or "Events") && root.All(p => p.Key is "Records" or "Events" ? p.Value is JsonArray { Count: 0 } : p.Key is "NextToken" or "ResponseMetadata");

    /// <param name="unreadable">Called for each entry that is not a readable event.</param>
    public static async IAsyncEnumerable<CloudEvent> ReadAsync(Stream s, string rawFile, ICloudLinker linker, [EnumeratorCancellation] CancellationToken ct, Action? unreadable = null)
    {
        await foreach (var o in CloudFiles.ReadItemsAsync(s, new[] { "Records", "Events" }, ct).ConfigureAwait(false))
        {
            var e = Text(o, "CloudTrailEvent") is { } inner ? Parse(inner) : o;
            if (e != null && Text(e, "eventName") != null) yield return Read(e, rawFile, linker);
            else unreadable?.Invoke();
        }
    }

    /// <summary>The actor column of an event without a user name: the user, or for a session "role/session".</summary>
    private static string? ActorOf(string? arn) =>
        AwsArn.Parse(arn) is { } a ? a.Service == "sts" ? a.Resource[(a.Resource.IndexOf('/') + 1)..] : a.Name : null;

    /// <summary>True when the event's actor is the identity with this ARN, in its account. A tables' row keeps no ARN of the actor.</summary>
    public static bool IsBy(CloudEvent e, string identityArn) =>
        AwsArn.Parse(identityArn) is { } me && me.Account == e.Account && ActorOf(identityArn) == e.Actor;

    private static readonly string[] Reads = { "Get", "List", "Describe", "Lookup", "Head", "BatchGet", "Search" };
    /// <summary>They read a secret or give new access. No scan calls them, so whoever did is not the scan.</summary>
    private static readonly string[] NeverScanned = { "GetSecretValue", "GetSessionToken", "GetFederationToken", "GetParameter" };
    public static bool OnlyReads(CloudEvent e) =>
        Reads.Any(verb => e.Name.StartsWith(verb, StringComparison.Ordinal)) && !NeverScanned.Any(name => e.Name.StartsWith(name, StringComparison.Ordinal));

    /// <summary>
    /// The region whose log has every event about the resource; null when they can be in several: what a user or role does is logged where it
    /// does it, and calls to a bucket can be logged outside its region.
    /// </summary>
    public static string? LogRegion(CloudResource r) => r.Type != "S3 bucket" && AwsConfigParser.IsRegion(r.Region) ? r.Region : null;

    private static JsonObject? Parse(string json) { try { return CloudFiles.Checked(JsonNode.Parse(json)) as JsonObject; } catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; } }

    private static CloudEvent Read(JsonObject e, string rawFile, ICloudLinker linker)
    {
        var region = Text(e, "awsRegion") ?? CloudResource.UnknownRegion;
        var account = First(e, "recipientAccountId", "userIdentity.accountId") ?? "";
        var source = Text(e, "eventSource") ?? "";
        var ids = new List<string>();
        void Add(string? value, string? type) { if (value != null && linker.Find(value, type, account, region) is { } id && !ids.Contains(id)) ids.Add(id); }

        foreach (var who in new[] { "userIdentity.arn", "userIdentity.sessionContext.sessionIssuer.arn" }) Add(Text(e, who), null);
        var accessKey = Text(e, "userIdentity.accessKeyId");
        if (accessKey != null && linker.Find(accessKey, "IAM access key", Text(e, "userIdentity.accountId") ?? account, CloudResource.GlobalRegion) is { } keyId) ids.Add(keyId);
        foreach (var r in Items(e, "resources")) Add(First(r, "ARN", "arn"), null);
        bool iam = source.StartsWith("iam.") || source.StartsWith("sts.");
        void Walk(string key, JsonNode? n)
        {
            if (n is JsonObject o) foreach (var (k, v) in o) Walk(k, v);
            else if (n is JsonArray a) foreach (var x in a) Walk(key, x);
            else if (n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length < 2048) Add(s, Named.GetValueOrDefault(key) ?? (iam ? IamNamed.GetValueOrDefault(key) : null));
        }
        Walk("", Get(e, "requestParameters"));
        Walk("", Get(e, "responseElements"));

        var actor = First(e, "userIdentity.userName") ?? ActorOf(Text(e, "userIdentity.arn"))
                    ?? First(e, "userIdentity.invokedBy", "userIdentity.type") ?? "";
        var request = Get(e, "requestParameters") is JsonObject rp ? CloudSecrets.Redact(rp).ToJsonString(Compact) : "";
        return new CloudEvent(Text(e, "eventID") ?? "", Date(Text(e, "eventTime")), Text(e, "eventName")!, source, actor, Text(e, "sourceIPAddress") ?? "", Text(e, "userAgent") ?? "",
            account, region, Text(e, "errorCode") ?? "", request, ids, rawFile, accessKey ?? "");
    }

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
