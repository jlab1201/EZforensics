using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static EzForensics.Core.Cloud.Aws.AwsJson;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>What is linked to what, and the first facts shown for each resource.</summary>
internal static class AwsRelations
{
    public static IReadOnlyList<CloudRelation> Build(IEnumerable<(string Id, string Type, JsonObject Json)> items, Func<string, string?, string, string?> find)
    {
        var all = items.ToList();
        var result = new HashSet<CloudRelation>();
        void Link(string from, string? type, string? target, string kind, string reverse, bool flip = false)
        {
            if (target == null || find(from, type, target) is not { } to || to == from) return;
            result.Add(flip ? new CloudRelation(to, from, kind, reverse) : new CloudRelation(from, to, kind, reverse));
        }

        var profileRole = new Dictionary<string, string>();
        foreach (var (_, _, j) in all) foreach (var p in Items(j, "InstanceProfileList")) if (Text(p, "Arn") is { } a && Text(j, "Arn") is { } role) profileRole[a] = role;

        foreach (var (id, type, j) in all)
        {
            foreach (var p in Items(j, "AttachedManagedPolicies")) Link(id, "IAM policy", Text(p, "PolicyArn"), "Has policy", "Attached to");
            foreach (var g in Strings(j, "GroupList")) Link(id, "IAM group", g, "Member of", "Has member");
            foreach (var p in Principals(j).Where(p => p.Kind == "AWS")) Link(id, p.Value.Contains(":user/") ? "IAM user" : "IAM role", p.Value, "Can be used by", "Can use");
            if (type == "IAM access key") Link(id, "IAM user", Text(j, "UserName"), "Has access key", "Belongs to", flip: true);

            foreach (var sg in SecurityGroups(j)) Link(id, "Security group", sg, "Protected by", "Attached to");
            if (type is "Network ACL" or "Route table")
                foreach (var a in Items(j, "Associations")) Link(id, "Subnet", Text(a, "SubnetId"), "Attached to", type == "Network ACL" ? "Filtered by" : "Uses route table");
            foreach (var s in Strings(j, "VpcConfig.SubnetIds").Concat(Items(j, "DBSubnetGroup.Subnets").Select(x => Text(x, "SubnetIdentifier")!).Where(x => x != null))
                         .Concat(type == "Load balancer" ? Strings(j, "Subnets").Concat(Items(j, "AvailabilityZones").Select(z => Text(z, "SubnetId")!).Where(x => x != null)) : Array.Empty<string>()))
                Link(id, "Subnet", s, "Uses subnet", "Used by");
            if (type == "Load balancer") foreach (var i in Items(j, "Instances")) Link(id, "EC2 instance", Text(i, "InstanceId"), "Sends traffic to", "Receives traffic from");
            if (type == "VPC peering") foreach (var side in new[] { "RequesterVpcInfo.VpcId", "AccepterVpcInfo.VpcId" }) Link(id, "VPC", Text(j, side), "Connects", "Connected by");

            Link(id, "IAM role", Text(j, "Role"), "Uses role", "Used by");
            if (Text(j, "IamInstanceProfile.Arn") is { } prof) Link(id, "IAM role", profileRole.GetValueOrDefault(prof), "Uses role", "Used by");
            foreach (var k in new[] { "KmsKeyId", "KMSKeyArn" }) Link(id, "KMS key", Text(j, k), "Encrypted with", "Encrypts");
            if (type == "CloudTrail trail") Link(id, "S3 bucket", Text(j, "S3BucketName") is { } b ? "arn:aws:s3:::" + b : null, "Writes logs to", "Receives logs from");
            if (type == "Elastic IP") Link(id, "EC2 instance", Text(j, "InstanceId"), "Attached to", "Has address");
            if (type == "Network interface") Link(id, "EC2 instance", Text(j, "Attachment.InstanceId"), "Attached to", "Has network interface");
            if (type == "EBS snapshot") Link(id, "EBS volume", Text(j, "VolumeId"), "Copy of", "Has snapshot");
            foreach (var a in Items(j, "Attachments")) if (type == "EBS volume") Link(id, "EC2 instance", Text(a, "InstanceId"), "Attached to", "Has volume");
        }
        return result.ToList();
    }

    private static IEnumerable<string> SecurityGroups(JsonObject j) =>
        Strings(j, "VpcConfig.SecurityGroupIds").Concat(Strings(j, "SecurityGroups"))
            .Concat(Items(j, "SecurityGroups").Concat(Items(j, "Groups")).Select(g => Text(g, "GroupId")!))
            .Concat(Items(j, "VpcSecurityGroups").Select(g => Text(g, "VpcSecurityGroupId")!)).Where(s => s != null);

    /// <summary>Who a role trusts, from the statements that allow it.</summary>
    private static IEnumerable<(string Kind, string Value, bool Conditions)> Principals(JsonObject j)
    {
        var statement = Get(Document(Get(j, "AssumeRolePolicyDocument")), "Statement");
        foreach (var s in statement is JsonArray a ? a : new JsonArray(statement?.DeepClone()))
        {
            if (Text(s, "Effect") != "Allow") continue;
            var p = Get(s, "Principal");
            bool conditions = Get(s, "Condition") is JsonObject { Count: > 0 };
            if (p is JsonValue v && v.TryGetValue<string>(out var star)) yield return ("AWS", star, conditions);
            else if (p is JsonObject o)
                foreach (var (kind, value) in o)
                    foreach (var x in value is JsonArray l ? Strings(o, kind) : new[] { Text(o, kind) }) if (x != null) yield return (kind, x, conditions);
        }
    }

    private static readonly string[] DatePaths = { "PasswordLastUsed", "RoleLastUsed.LastUsedDate", "UpdateDate", "LastModified", "LastAccessedDate", "LastChangedDate" };

    /// <summary>A date with a time, or epoch seconds, in the app's UTC format; anything less clear stays as written.</summary>
    private static string? Utc(string? value) =>
        value != null && Regex.IsMatch(value, @"^(\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}|\d{10}(\.\d+)?$|\d{13}$)", RegexOptions.None, TimeSpan.FromSeconds(1)) && Date(value) is { } t
            ? t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) : value;

    public static IReadOnlyList<CloudFact> Facts(AwsType type, JsonObject j)
    {
        var facts = new List<CloudFact>();
        void F(string label, string? value) { if (!string.IsNullOrEmpty(value)) facts.Add(new CloudFact(label, value)); }
        foreach (var (label, path) in type.Facts ?? Array.Empty<(string, string)>()) F(label, DatePaths.Contains(path) ? Utc(Text(j, path)) : Text(j, path));
        if (type.Type == "AWS account")
        {
            F("Root MFA", Text(j, "AccountMFAEnabled") switch { null => null, "0" => "Off", _ => "On" });
            F("Root access keys", Text(j, "AccountAccessKeysPresent") switch { null => null, "0" => "None", _ => "Present" });
        }
        var trusted = Principals(j).Select(p => (p.Value == "*" ? "Anyone, from any AWS account" : AwsArn.Parse(p.Value) is { } a ? $"{a.Name} ({a.Account})" : p.Value) + (p.Conditions ? " (with conditions)" : "")).Distinct().ToList();
        if (trusted.Count > 0) F("Can be used by", string.Join(", ", trusted));
        F("Policies", string.Join(", ", Items(j, "AttachedManagedPolicies").Select(p => Text(p, "PolicyName"))
            .Concat(new[] { "UserPolicyList", "RolePolicyList", "GroupPolicyList" }.SelectMany(l => Items(j, l)).Select(p => Text(p, "PolicyName") is { } n ? n + " (inline)" : null)).Where(x => x != null)));
        return facts;
    }
}
