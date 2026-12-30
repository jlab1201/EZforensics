using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static EzForensics.Core.Cloud.Aws.AwsJson;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>One JSON file. <paramref name="RelPath"/> is relative to the import source; its folder names may say the account and region.</summary>
public sealed record AwsDocument(string RelPath, JsonObject Root);

/// <param name="AccountNeeded">Some resources belong to an account the files do not name: ask, then parse again with it.</param>
/// <param name="Unused">Files in which nothing was recognised.</param>
/// <param name="Skipped">What was left out of the other files.</param>
public sealed record AwsParseResult(CloudSnapshot Snapshot, bool AccountNeeded, IReadOnlyList<string> Unused, IReadOnlyList<SkippedFile> Skipped);

/// <summary>Reads AWS CLI JSON output (and folders laid out like CloudMapper's) into the provider-neutral model.</summary>
public static partial class AwsConfigParser
{
    public const string Provider = "AWS";
    private const string UnknownAccount = "Unknown";

    [GeneratedRegex(@"^[a-z]{2}(-[a-z]+)+-\d$")] private static partial Regex RegionName();
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*-(get|describe|list)-")] private static partial Regex DetailFolder();

    private sealed class Item
    {
        public required AwsType Type;
        public required string Id, Account, Region, NativeId;
        public string? Arn;
        public readonly JsonObject Json = new();
        public readonly List<string> Files = new();
        /// <summary>The files that say different things about it.</summary>
        public readonly HashSet<string> Disagree = new();
        private readonly Dictionary<string, string> _from = new();

        /// <summary>Fills in what is missing or empty; a value that is there stays.</summary>
        public void Merge(JsonObject from, string file)
        {
            if (!Files.Contains(file)) Files.Add(file);
            foreach (var (k, v) in from)
            {
                if (IsEmpty(v))
                {
                    if (v != null) Json.TryAdd(k, v.DeepClone());   // "no rules" is not "rules not in the file"
                    continue;
                }
                if (!Json.TryGetPropertyValue(k, out var old) || IsEmpty(old)) { Json[k] = v!.DeepClone(); _from[k] = file; }
                else if (_from[k] != file && !Same(old, v)) { Disagree.Add(_from[k]); Disagree.Add(file); }
            }
        }

        private static bool IsEmpty(JsonNode? n) => n is null or JsonArray { Count: 0 } or JsonObject { Count: 0 };
    }

    /// <summary>Equal, whatever the order of a list, the way a time is written, or whether a policy is text.</summary>
    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b) || Plain(a) == Plain(b);

    private static string Plain(JsonNode? n) => n switch
    {
        JsonObject o => "{" + string.Join(',', o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonValue.Create(p.Key).ToJsonString() + ":" + Plain(p.Value))) + "}",
        JsonArray a => "[" + string.Join(',', a.Select(Plain).Order(StringComparer.Ordinal)) + "]",
        JsonValue v when String(v) is { } s => s.StartsWith('{') || s.StartsWith('%') ? Document(v) is { } d ? Plain(d) : v.ToJsonString()
            : s.Length > 9 && s[4] == '-' && Date(s) is { } t ? t.UtcTicks.ToString() : v.ToJsonString(),
        JsonValue v when v.TryGetValue<double>(out var epoch) && epoch is > 1e9 and < 4e9 => Date(v.ToJsonString())!.Value.UtcTicks.ToString(),   // CLI version 1 writes times this way
        _ => n?.ToJsonString() ?? "null",
    };

    /// <param name="redact">False only to show one resource's hidden values to the user on a click; such a result is never stored.</param>
    public static AwsParseResult Parse(IReadOnlyList<AwsDocument> docs, string? accountId, bool redact = true)
    {
        var accounts = new AccountFinder(docs, accountId);
        var items = new Dictionary<string, Item>();
        var details = new List<(AwsDocument Doc, string Folder, string Target)>();
        var unused = new List<string>();
        var skipped = new List<SkippedFile>();
        var summaries = new List<(string Account, AwsDocument Doc, JsonObject Json)>();

        foreach (var d in docs)
        {
            var account = accounts.For(d) ?? UnknownAccount;
            if (Get(d.Root, "SummaryMap") is JsonObject sum) { summaries.Add((account, d, sum)); continue; }
            if (Text(d.Root, "Account") is { } acc && Text(d.Root, "Arn") != null && AwsArn.IsAccount(acc)) { summaries.Add((acc, d, new JsonObject())); continue; }
            if (DetailsOf(d) is { } folder)
            {
                details.Add((d, folder, Uri.UnescapeDataString(StripJson(Path.GetFileName(d.RelPath)))));
                continue;
            }
            if (!AddAll(items, d, account, skipped) && !KnownEmpty(d.Root)) unused.Add(d.RelPath);
        }

        AttachDetails(items, details, accounts, unused, skipped);
        foreach (var account in items.Values.Select(i => i.Account).Concat(summaries.Select(s => s.Account)).Distinct().ToList())
        {
            var root = new Item { Type = AccountType, Id = CloudResource.MakeId(Provider, account, CloudResource.GlobalRegion, AccountType.Type, account), Account = account, Region = CloudResource.GlobalRegion, NativeId = account };
            foreach (var s in summaries.Where(s => s.Account == account)) root.Merge(s.Json, s.Doc.RelPath);
            items[root.Id] = root;
        }

        var index = new Index(items.Values);
        var relations = AwsRelations.Build(items.Values.Select(i => (i.Id, i.Type.Type, i.Json)), index.Find);
        var resources = items.Values.Select(i => new CloudResource
        {
            Provider = Provider, Account = i.Account, Region = i.Region, Service = i.Type.Service, Type = i.Type.Type, NativeId = i.NativeId, Arn = i.Id == i.Arn ? i.Arn : null,
            Name = AwsTypes.DisplayName(i.Json, i.NativeId, i.Type), Created = i.Type.Created.Select(p => Date(Text(i.Json, p))).FirstOrDefault(t => t != null),
            ParentId = Parent(i, index), Facts = Facts(i), Json = i.Json, RawFiles = i.Files,
        }).Select(r => redact ? CloudSecrets.Redact(r) : r).OrderBy(r => r.Account).ThenBy(r => r.Service == CloudServices.Account ? 0 : 1).ToList();
        return new AwsParseResult(new CloudSnapshot(resources, relations), items.Values.Any(i => i.Account == UnknownAccount), unused, skipped);
    }

    private static IReadOnlyList<CloudFact> Facts(Item i)
    {
        var facts = AwsRelations.Facts(i.Type, i.Json);
        return i.Disagree.Count == 0 ? facts
            : facts.Append(new CloudFact("Files disagree", string.Join(", ", i.Files.Where(i.Disagree.Contains)) + ". The values of the first are shown.")).ToList();
    }

    private static bool IsAccountInfo(JsonObject root) => Get(root, "SummaryMap") is JsonObject || Text(root, "Arn") != null && AwsArn.IsAccount(Text(root, "Account"));

    /// <summary>Whether <see cref="Parse"/> can use the file, looking at nothing but the file. When not, <paramref name="reason"/> can say why.</summary>
    public static bool Recognises(AwsDocument d, out string? reason)
    {
        reason = null;
        if (IsAccountInfo(d.Root) || DetailsOf(d) != null) return true;
        var nameless = new Nameless();
        if (Read(d.Root, nameless).Any() || KnownEmpty(d.Root)) return true;
        if (nameless.FromAws) reason = nameless.ToString();
        return false;
    }

    /// <summary>The entries of one file that have no ID or ARN of their own, by list.</summary>
    private sealed class Nameless
    {
        public readonly Dictionary<string, int> Lists = new();
        /// <summary>One of them names something in AWS, so the file is not just any JSON.</summary>
        public bool FromAws;
        public override string ToString() => "Without an ID or ARN of their own, not imported: " + string.Join(", ", Lists.Select(l => $"{l.Value:N0} in {l.Key}")) + ".";
    }

    /// <summary>The folder name when it is a command whose answers are kept one file per resource (<see cref="AttachDetails"/>).</summary>
    private static string? DetailsOf(AwsDocument d) => Path.GetFileName(Path.GetDirectoryName(d.RelPath)) is { } folder && DetailFolder().IsMatch(folder) ? folder : null;

    private static readonly AwsType AccountType = new("AWS account", CloudServices.Account, new[] { "Account" }, null, Array.Empty<string>(), true);

    private static string StripJson(string name) => name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;

    /// <summary>A recognised list with nothing in it is a valid file.</summary>
    private static bool KnownEmpty(JsonObject root) =>
        root.Any(p => AwsTypes.References.Contains(p.Key) || p.Value is JsonArray { Count: 0 } && (AwsTypes.ByKey.ContainsKey(p.Key) || AwsTypes.EmptyLists.Contains(p.Key))) || Get(root, "ReportFormat") != null;

    private static IEnumerable<(AwsType Type, JsonObject Json)> Read(JsonObject root, Nameless? nameless = null)
    {
        foreach (var (key, value) in root)
        {
            if (AwsTypes.References.Contains(key)) continue;
            IEnumerable<JsonNode?> list = key switch
            {
                "Reservations" => Items(root, key).SelectMany(r => Items(r, "Instances")),
                "DistributionList" => Items(value, "Items"),
                _ => value is JsonArray a ? a : value is JsonObject ? new[] { value } : Enumerable.Empty<JsonNode?>(),
            };
            AwsTypes.ByKey.TryGetValue(key, out var known);
            foreach (var x in list)
            {
                var o = x as JsonObject;
                if (o != null && known != null && (known.Requires == null || Text(o, known.Requires) != null) && known.Id.Any(p => Text(o, p) != null)) yield return (known, o);
                else if (Generic(key, x) is { } g) yield return g;
                else if (o != null && nameless != null)
                {
                    bool aws = known != null || o.Any(p => String(p.Value)?.StartsWith("arn:") == true);
                    nameless.FromAws |= aws;
                    if (aws || value is JsonArray) nameless.Lists[key] = nameless.Lists.GetValueOrDefault(key) + 1;
                }
            }
        }
    }

    private static string? String(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>What an entry of this list can be called in its own fields: "MetricAlarms" → MetricAlarm; "StackSummaries" → StackSummary, Stack.</summary>
    private static IEnumerable<string> Singular(string key)
    {
        yield return key;
        if (key.EndsWith("ies")) yield return key[..^3] + "y";
        if (key.EndsWith("s")) yield return key[..^1];
        if (key.EndsWith("es")) yield return key[..^2];
        foreach (var end in new[] { "List", "Summary", "Summaries", "Info", "Description", "Descriptions", "Status" })
            if (key.Length > end.Length && key.EndsWith(end)) foreach (var name in Singular(key[..^end.Length])) yield return name;
    }

    /// <summary>True for <c>AlarmArn</c> in MetricAlarms, false for <c>RoleArn</c> in Stacks: an entry is never known by what it refers to.</summary>
    private static bool IsOwn(string key, string field, string end)
    {
        if (!field.EndsWith(end, StringComparison.OrdinalIgnoreCase)) return false;
        var name = field[..^end.Length];
        return name.Length > 0 && Singular(key).Any(s => s.EndsWith(name, StringComparison.OrdinalIgnoreCase) && (s.Length == name.Length || char.IsUpper(s[^name.Length])));
    }

    /// <summary>SQS and SNS answer with "Attributes" of one resource; a subscription also names its topic.</summary>
    private static readonly string[] AttributesOf = { "SubscriptionArn", "QueueArn", "TopicArn" };
    private static readonly string[] CreatedFields = { "createdAt", "CreatedAt", "CreateDate", "CreationTime", "ClusterCreateTime", "CreationDate" };

    /// <summary>Anything else that carries its own ARN, or its own ID in the form AWS makes.</summary>
    private static (AwsType, JsonObject)? Generic(string key, JsonNode? x)
    {
        string? arn, field;
        var o = x as JsonObject;
        if (o != null)
        {
            var arns = o.Where(p => String(p.Value)?.StartsWith("arn:") == true).Select(p => p.Key).ToList();
            field = arns.FirstOrDefault(k => k.Equals("arn", StringComparison.OrdinalIgnoreCase)) ?? arns.FirstOrDefault(k => IsOwn(key, k, "Arn")) ?? arns.FirstOrDefault(k => IsOwn(key, k, "Id"))
                ?? (key == "Attributes" ? AttributesOf.FirstOrDefault(arns.Contains) : null);
            arn = field == null ? null : Text(o, field);
            if (field == null && Singular(key).Select(s => o.FirstOrDefault(p => p.Key.Equals(s + "Id", StringComparison.OrdinalIgnoreCase)).Key).FirstOrDefault(k => k != null) is { } id
                && Text(o, id) is { } native && AwsTypes.LooksMade(native))
            {
                if (AwsTypes.OfMadeId(native) is { } made) return made.Id.Contains(id) ? (made, o) : null;
                var name = Regex.Replace(id[..^2], "(?<=[a-z0-9])(?=[A-Z])", " ").ToLowerInvariant();
                return (new AwsType(char.ToUpperInvariant(name[0]) + name[1..], CloudServices.Other, new[] { id }, null, CreatedFields), o);
            }
        }
        else
        {
            arn = String(x);
            field = "Arn";
            o = arn == null ? null : new JsonObject { ["Arn"] = arn };
        }
        if (field == null || o == null || AwsArn.Parse(arn) is not { } a || a.Resource.Length == 0) return null;
        var (service, type) = AwsTypes.FromArn(a);
        return (new AwsType(type, service, new[] { field }, field, CreatedFields), o);
    }

    /// <summary>False when the file has no resource in it.</summary>
    private static bool AddAll(Dictionary<string, Item> items, AwsDocument d, string account, List<SkippedFile> skipped)
    {
        var nameless = new Nameless();
        bool any = false;
        foreach (var (type, json) in Read(d.Root, nameless)) any |= Add(items, d, account, type, json);
        if (any && nameless.Lists.Count > 0) skipped.Add(new SkippedFile(d.RelPath, nameless.ToString()));
        return any;
    }

    private static bool Add(Dictionary<string, Item> items, AwsDocument d, string account, AwsType type, JsonObject json)
    {
        var native = type.Id.Select(p => Text(json, p)).FirstOrDefault(s => s != null);
        if (native == null) return false;
        var arn = type.Arn == null ? null : Text(json, type.Arn);
        if (type.Type == "S3 bucket") arn ??= "arn:aws:s3:::" + native;
        var parsed = AwsArn.Parse(arn);
        // anonymised exports write "aws" where the account ID was; the same user must still be one resource
        if (parsed is { Service: "iam", Account: "aws" } p0 && type.Type is not "IAM policy" && account != UnknownAccount) { arn = $"arn:aws:iam::{account}:{p0.Resource}"; parsed = AwsArn.Parse(arn); }
        if (type.Arn != null && type.Id[0] == type.Arn && parsed is { } g) native = g.Name;
        // newer CLI versions give a security group or subnet its ARN too; its identity stays the ID
        var own = parsed ?? (AwsTypes.HasMadeId(type.Type, native) ? json.Select(p => AwsArn.Parse(String(p.Value))).FirstOrDefault(a => a?.Name == native) : null);
        if (account == UnknownAccount && AwsArn.IsAccount(own?.Account)) account = own!.Value.Account;
        var region = type.Global || parsed is { Service: "iam" or "cloudfront" or "route53" } ? CloudResource.GlobalRegion
            : type.Type == "S3 bucket" ? BucketRegion(Text(json, "BucketRegion")) ?? CloudResource.UnknownRegion   // the list has the buckets of all regions, whatever folder it is in
            : own is { Region.Length: > 0 } r ? r.Region : RegionFromPath(d.RelPath) ?? RegionFromZone(json) ?? CloudResource.UnknownRegion;
        var id = parsed != null ? arn! : CloudResource.MakeId(Provider, account, region, type.Type, native);
        if (!items.TryGetValue(id, out var item))
            items[id] = item = new Item { Type = type, Id = id, Account = account, Region = region, NativeId = native, Arn = parsed != null ? arn : null };
        else if (item.Region == CloudResource.UnknownRegion && parsed != null) item.Region = region;
        item.Merge(json, d.RelPath);
        return true;
    }

    internal static bool IsRegion(string? s) => s != null && RegionName().IsMatch(s);

    /// <summary>The region of a LocationConstraint: "EU" is its old name for Ireland.</summary>
    internal static string? BucketRegion(string? s) => s == "EU" ? "eu-west-1" : s != null && RegionName().IsMatch(s) ? s : null;

    /// <summary>CloudMapper keeps per-resource answers as <c>s3-get-bucket-policy\&lt;name&gt;</c>: the folder says what it is, the file name whose it is.</summary>
    private static void AttachDetails(Dictionary<string, Item> items, List<(AwsDocument Doc, string Folder, string Target)> details, AccountFinder accounts, List<string> unused, List<SkippedFile> skipped)
    {
        foreach (var (doc, folder, target) in details)
        {
            var account = accounts.For(doc) ?? UnknownAccount;
            var name = AwsArn.Parse(target)?.Name ?? target[(target.LastIndexOf('/') + 1)..];
            var service = folder[..folder.IndexOf('-')];
            // a full ARN means that one, also when another region has a resource of the same name
            var match = items.TryGetValue(target, out var exact) && exact.Account == account && ServiceOf(exact).Contains(service) ? new List<Item> { exact }
                : items.Values.Where(i => (i.Account == account) && (i.Id == target || i.NativeId == name) && ServiceOf(i).Contains(service)).Take(2).ToList();
            if (match.Count != 1)
            {
                if (!AddAll(items, doc, account, skipped)) unused.Add(doc.RelPath);
                continue;
            }
            var it = match[0];
            // a single-object answer ({"Role": {...}}) is the resource itself
            if (doc.Root.Count == 1 && doc.Root.First() is { Value: JsonObject self } first && AwsTypes.ByKey.ContainsKey(first.Key)) it.Merge(self, doc.RelPath);
            else it.Merge(new JsonObject { [folder] = doc.Root.DeepClone() }, doc.RelPath);
            // AWS answers null for us-east-1
            if (folder == "s3-get-bucket-location" && it.Region == CloudResource.UnknownRegion && doc.Root.TryGetPropertyValue("LocationConstraint", out var where))
                it.Region = where == null ? "us-east-1" : BucketRegion(String(where)) ?? CloudResource.UnknownRegion;
        }
    }

    private static string ServiceOf(Item i) => i.Type.Type switch
    {
        "S3 bucket" => "s3 s3api", "Secret" => "secretsmanager", "Lambda function" => "lambda", "RDS database" => "rds", "KMS key" => "kms", "CloudTrail trail" => "cloudtrail",
        "Load balancer" => i.Arn != null ? "elbv2" : "elb", var t when t.StartsWith("IAM ") => "iam",
        _ => AwsArn.Parse(i.Arn)?.Service ?? "ec2",
    };

    private static string? RegionFromPath(string rel) => rel.Split('/', '\\').SkipLast(1).LastOrDefault(p => RegionName().IsMatch(p));
    private static string? RegionFromZone(JsonObject json) => First(json, "AvailabilityZone", "Placement.AvailabilityZone", "HomeRegion") is { } z && RegionName().IsMatch(z.TrimEnd('a', 'b', 'c', 'd', 'e', 'f')) ? z.TrimEnd('a', 'b', 'c', 'd', 'e', 'f') : null;

    private static string? Parent(Item i, Index index)
    {
        foreach (var (path, type) in new[] { (i.Type.Subnet, "Subnet"), (i.Type.Vpc, "VPC") })
            if (path != null && Text(i.Json, path) is { } native && index.Find(i.Id, type, native) is { } id) return id;
        return null;
    }

    /// <summary>Finds what a resource refers to: an ARN, or an ID of a given type in the same account and region.</summary>
    private sealed class Index
    {
        private readonly Dictionary<string, Item> _byId = new();
        private readonly Dictionary<(string Account, string Type, string Native), List<Item>> _byNative = new();

        public Index(IEnumerable<Item> items)
        {
            foreach (var i in items)
            {
                _byId[i.Id] = i;
                var key = (i.Account, i.Type.Type, i.NativeId);
                if (!_byNative.TryGetValue(key, out var l)) _byNative[key] = l = new();
                l.Add(i);
            }
        }

        /// <summary>Global, or a file that did not say its region: the only resource with that ID is the one meant.</summary>
        private static bool AnyRegion(Item i) => i.Region is CloudResource.GlobalRegion or CloudResource.UnknownRegion;

        public string? Find(string from, string? type, string value)
        {
            if (_byId.TryGetValue(value, out var hit)) return hit.Id;
            if (!_byId.TryGetValue(from, out var f)) return null;
            if (AwsArn.Parse(value) is { } a) { if (a.Service != "iam" || a.Account != f.Account) return null; value = a.Name; }
            if (type == null || !_byNative.TryGetValue((f.Account, type, value), out var l)) return null;
            return (l.FirstOrDefault(x => x.Region == f.Region) ?? (l.Count == 1 && (AnyRegion(l[0]) || AnyRegion(f)) ? l[0] : null))?.Id;
        }
    }

    /// <summary>Which account a file belongs to: a folder named after it, the nearest saved caller identity, the ARNs in it, then its neighbours.</summary>
    private sealed class AccountFinder
    {
        private readonly Dictionary<string, string> _identity = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _own = new(StringComparer.OrdinalIgnoreCase);
        private readonly string? _only, _given;

        public AccountFinder(IReadOnlyList<AwsDocument> docs, string? given)
        {
            _given = given;
            foreach (var d in docs)
            {
                if (Text(d.Root, "Account") is { } a && AwsArn.IsAccount(a) && Text(d.Root, "Arn") != null) _identity[Dir(d.RelPath)] = a;
                var arns = Read(d.Root).Select(x => x.Type.Arn == null ? null : AwsArn.Parse(Text(x.Json, x.Type.Arn))?.Account).Where(AwsArn.IsAccount)
                    .GroupBy(x => x!).OrderByDescending(g => g.Count()).FirstOrDefault();
                if (arns != null) _own[d.RelPath] = arns.Key;
            }
            var all = (_identity.Count > 0 ? _identity.Values : _own.Values.AsEnumerable()).Distinct().Take(2).ToList();
            _only = all.Count == 1 ? all[0] : null;
        }

        private static string Dir(string rel) => Path.GetDirectoryName(rel) ?? "";

        public string? For(AwsDocument d)
        {
            if (d.RelPath.Split('/', '\\').SkipLast(1).LastOrDefault(AwsArn.IsAccount) is { } folder) return folder;
            for (var dir = Dir(d.RelPath); ; dir = Path.GetDirectoryName(dir) ?? "")
            {
                if (_identity.TryGetValue(dir, out var a)) return a;
                if (dir.Length == 0) break;
            }
            return _own.TryGetValue(d.RelPath, out var own) ? own : _only ?? _given;
        }
    }
}
