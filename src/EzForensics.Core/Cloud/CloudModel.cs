using System.Text.Json.Nodes;

namespace EzForensics.Core.Cloud;

/// <summary>The groups a resource is shown under (Scope tree, graph views). The same for every provider.</summary>
public static class CloudServices
{
    public const string Account = "Account", Iam = "IAM", Network = "Network", Compute = "Compute", Data = "Data", Logging = "Logging", Other = "Other";
    /// <summary>Display order. <see cref="Other"/> is only shown when something is in it.</summary>
    public static readonly IReadOnlyList<string> Ordered = new[] { Iam, Network, Compute, Data, Logging, Other };
}

/// <summary>One thing in a cloud account. Immutable identity: the ARN (or other global ID), else provider + account + region + type + native ID.</summary>
public sealed record CloudResource
{
    public const string UnknownRegion = "Unknown", GlobalRegion = "Global";

    public required string Provider { get; init; }
    public required string Account { get; init; }
    public required string Region { get; init; }
    public required string Service { get; init; }
    /// <summary>Singular display name, e.g. "EC2 instance".</summary>
    public required string Type { get; init; }
    public required string NativeId { get; init; }
    public string? Arn { get; init; }
    public required string Name { get; init; }
    public DateTimeOffset? Created { get; init; }
    /// <summary><see cref="Id"/> of the network resource it sits in (a VPC or subnet); null when it is not inside one.</summary>
    public string? ParentId { get; init; }
    /// <summary>The few facts shown first in the details panel, in order.</summary>
    public IReadOnlyList<CloudFact> Facts { get; init; } = Array.Empty<CloudFact>();
    public JsonObject Json { get; init; } = new();
    /// <summary>Files it was read from, relative to the import source (and to <c>raw</c>).</summary>
    public IReadOnlyList<string> RawFiles { get; init; } = Array.Empty<string>();

    public string Id => Arn ?? MakeId(Provider, Account, Region, Type, NativeId);

    public static string MakeId(string provider, string account, string region, string type, string nativeId) =>
        string.Join('|', provider, account, region, type, nativeId);
}

public sealed record CloudFact(string Label, string Value);

/// <summary>A link between two resources, worded from both ends ("Uses" / "Used by").</summary>
public sealed record CloudRelation(string FromId, string ToId, string Kind, string Reverse);

/// <summary>One activity log event. <paramref name="Request"/> is redacted JSON; <paramref name="AccessKey"/> is the ID of the key that signed the call.</summary>
public sealed record CloudEvent(
    string EventId, DateTimeOffset? Time, string Name, string Source, string Actor, string SourceIp, string UserAgent,
    string Account, string Region, string Error, string Request, IReadOnlyList<string> ResourceIds, string RawFile, string AccessKey = "");

/// <summary>A failed security check. A weakness in the configuration, never proof of an attack. <paramref name="Reason"/> says what was found on this resource.</summary>
public sealed record CloudCheck(
    string CheckId, string Severity, string Title, string Meaning, string Fix, string Account, string Region,
    string ResourceId, string ResourceName, string ResourceType, string RawFile, string Reason = "");

/// <summary>The configuration of one or more accounts.</summary>
public sealed record CloudSnapshot(IReadOnlyList<CloudResource> Resources, IReadOnlyList<CloudRelation> Relations)
{
    public static readonly CloudSnapshot Empty = new(Array.Empty<CloudResource>(), Array.Empty<CloudRelation>());
}
