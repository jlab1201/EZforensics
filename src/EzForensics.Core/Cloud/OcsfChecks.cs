using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using EzForensics.Core.Cloud.Aws;
using static EzForensics.Core.Cloud.Aws.AwsJson;

namespace EzForensics.Core.Cloud;

/// <summary>Failed checks from Prowler's JSON-OCSF results. Passed and muted ones are left out.</summary>
public static class OcsfChecks
{
    public static bool IsResults(IReadOnlyList<string> keys, IReadOnlyList<string> itemKeys) => keys.Count == 0 && itemKeys.Contains("finding_info") && itemKeys.Contains("status_code");

    public static async IAsyncEnumerable<CloudCheck> ReadAsync(Stream s, string rawFile, ICloudLinker linker, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var o in CloudFiles.ReadItemsAsync(s, Array.Empty<string>(), ct).ConfigureAwait(false))
        {
            if (Text(o, "status_code") != "FAIL" || Text(o, "status") == "Suppressed") continue;
            var account = Text(o, "cloud.account.uid") ?? "";
            foreach (var r in Items(o, "resources").DefaultIfEmpty(new JsonObject()))
            {
                var region = First(r, "region") ?? Text(o, "cloud.region") ?? CloudResource.UnknownRegion;
                var uid = Text(r, "uid") ?? "";
                // a result can quote what it found
                string Said(params string[] paths) => CloudSecrets.RedactText(First(o, paths) ?? "");
                yield return new CloudCheck(Text(o, "metadata.event_code") ?? "", Severity(Text(o, "severity")), Said("finding_info.title", "message") is { Length: > 0 } title ? title : "Failed check",
                    Said("risk_details", "finding_info.desc"), Said("remediation.desc"), account, region,
                    linker.Find(uid, null, account, region) ?? uid, Text(r, "name") ?? uid, Text(r, "type") ?? "", rawFile, Said("status_detail", "message"));
            }
        }
    }

    public static readonly IReadOnlyList<string> Severities = new[] { "Critical", "High", "Medium", "Low", "Informational" };
    private static string Severity(string? s) => Severities.FirstOrDefault(x => x.Equals(s, StringComparison.OrdinalIgnoreCase)) ?? "Informational";
}
