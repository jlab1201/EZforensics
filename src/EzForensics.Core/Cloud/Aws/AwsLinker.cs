using System.Text.RegularExpressions;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>Matches an ARN first, then an ID in the same account and region.</summary>
public sealed partial class AwsLinker : ICloudLinker
{
    private readonly Dictionary<string, string> _arn = new();
    private readonly Dictionary<(string Account, string Region, string Type, string Native), string> _typed = new();
    private readonly Dictionary<(string Account, string Region, string Native), string> _untyped = new();
    /// <summary>By made ID alone; the ID is null when its region is known or two resources have it.</summary>
    private readonly Dictionary<(string Account, string Native), string?> _anyRegion = new();

    /// <summary>i-0abc..., sg-..., vpc-...: IDs AWS makes, never a name someone chose.</summary>
    [GeneratedRegex("^[a-z]{1,10}-[0-9a-f]{8,}$")] private static partial Regex MadeId();

    public AwsLinker(CloudSnapshot s)
    {
        foreach (var r in s.Resources)
        {
            if (r.Arn != null) _arn[r.Arn] = r.Id;
            _typed[(r.Account, r.Region, r.Type, r.NativeId)] = r.Id;
            if (MadeId().IsMatch(r.NativeId)) _untyped[(r.Account, r.Region, r.NativeId)] = r.Id;
            if (AwsTypes.HasMadeId(r.Type, r.NativeId))
                _anyRegion[(r.Account, r.NativeId)] = r.Region == CloudResource.UnknownRegion && !_anyRegion.ContainsKey((r.Account, r.NativeId)) ? r.Id : null;
            if (r.Service == CloudServices.Account) _arn[$"arn:aws:iam::{r.Account}:root"] = r.Id;
        }
    }

    public string? Find(string value, string? type, string account, string region)
    {
        if (_arn.TryGetValue(value, out var id)) return id;
        if (AwsArn.Parse(value) is { } a)
        {
            // arn:aws:sts::123:assumed-role/<role>/<session>
            if (a is { Service: "sts" } && a.Resource.StartsWith("assumed-role/")) return Typed(a.Account, CloudResource.GlobalRegion, "IAM role", a.Resource.Split('/')[1]);
            if (a.Service == "iam") return a.Resource[..Math.Max(0, a.Resource.IndexOf('/'))] is var k && k is "user" or "role" or "group" ? Typed(a.Account, CloudResource.GlobalRegion, "IAM " + k, a.Name) : null;
            if (a is { Service: "s3", Region.Length: 0, Account.Length: 0 }) return _arn.GetValueOrDefault("arn:aws:s3:::" + a.Resource.Split('/')[0]);
            return Untyped(a.Account, a.Region, a.Name);
        }
        // bucket names are unique across AWS, so the region doesn't matter
        if (type == "S3 bucket") return _arn.GetValueOrDefault("arn:aws:s3:::" + value);
        return (type != null ? Typed(account, region, type, value) ?? Typed(account, CloudResource.GlobalRegion, type, value) : null) ?? Untyped(account, region, value);
    }

    private string? Untyped(string account, string region, string native) =>
        _untyped.GetValueOrDefault((account, region, native)) ?? _anyRegion.GetValueOrDefault((account, native));
    private string? Typed(string account, string region, string type, string native) => _typed.GetValueOrDefault((account, region, type, native));
}
