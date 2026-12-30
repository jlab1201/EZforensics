using System.Text.Json;
using System.Text.Json.Nodes;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>What a scan reads besides the resources.</summary>
public sealed record ScanParts(bool Activity, bool Checks);

/// <summary>The read-only access a scan needs, and the AWS CloudShell scripts that create and remove a user with it.</summary>
public static class AwsPolicy
{
    private const string Name = "EzForensicsScan";
    private const string PolicyFile = "ezforensics-policy.json";

    /// <summary>Prowler's published extra permissions, without the one that writes (securityhub:BatchImportFindings). Its wildcards are its own.</summary>
    public static readonly IReadOnlyList<string> ProwlerActions = new[]
    {
        "account:Get*", "amplify:ListApps", "amplify:ListBranches", "appstream:Describe*", "appstream:List*", "backup:List*", "backup:Get*", "bedrock-agentcore:GetAgentRuntime",
        "bedrock-agentcore:GetBrowser", "bedrock-agentcore:GetCodeInterpreter", "bedrock-agentcore:GetGateway", "bedrock-agentcore:GetGatewayTarget", "bedrock-agentcore:GetMemory",
        "bedrock-agentcore:GetTokenVault", "bedrock-agentcore:ListAgentRuntimes", "bedrock-agentcore:ListBrowsers", "bedrock-agentcore:ListCodeInterpreters",
        "bedrock-agentcore:ListGatewayTargets", "bedrock-agentcore:ListGateways", "bedrock-agentcore:ListMemories", "bedrock-agentcore:ListTagsForResource", "bedrock:List*", "bedrock:Get*",
        "cloudtrail:GetInsightSelectors", "codeartifact:List*", "codebuild:BatchGet*", "codebuild:ListReportGroups", "cognito-idp:GetUserPoolMfaConfig", "datapipeline:DescribePipelines",
        "datapipeline:GetPipelineDefinition", "datapipeline:ListPipelines", "dlm:Get*", "drs:Describe*", "ds:Get*", "ds:Describe*", "ds:List*", "dynamodb:GetResourcePolicy",
        "ec2:GetEbsEncryptionByDefault", "ec2:GetSnapshotBlockPublicAccessState", "ec2:GetInstanceMetadataDefaults", "ecr:Describe*", "ecr:GetRegistryScanningConfiguration",
        "ecr:BatchGetImage", "ecr:GetDownloadUrlForLayer", "elasticfilesystem:DescribeBackupPolicy", "glue:GetConnections", "glue:GetSecurityConfiguration*", "glue:SearchTables",
        "glue:GetMLTransforms", "inspector2:BatchGetFindingDetails", "inspector2:SearchVulnerabilities", "lambda:GetFunction*", "lambda:GetLayerVersion", "logs:FilterLogEvents",
        "lightsail:GetRelationalDatabases", "macie2:GetMacieSession", "macie2:GetAutomatedDiscoveryConfiguration", "oam:GetSinkPolicy", "oam:ListTagsForResource",
        "rolesanywhere:ListProfiles", "rolesanywhere:ListTagsForResource", "rolesanywhere:ListTrustAnchors", "s3:GetAccountPublicAccessBlock", "s3:GetObjectAcl", "s3:ListBucket",
        "shield:DescribeProtection", "shield:GetSubscriptionState", "securityhub:GetFindings", "servicecatalog:Describe*", "servicecatalog:List*", "ssm:GetDocument", "ssm-incidents:List*",
        "states:ListTagsForResource", "support:Describe*", "tag:GetTagKeys", "wellarchitected:List*",
    };

    private static readonly string[] ApiGateway =
    {
        "arn:*:apigateway:*::/restapis/*", "arn:*:apigateway:*::/apis/*", "arn:*:apigateway:*::/domainnames", "arn:*:apigateway:*::/domainnames/*",
    };

    public static string Json(ScanParts p)
    {
        var used = new HashSet<string>();
        var statements = new JsonArray();
        void Add(string sid, IEnumerable<string> actions, params string[] resources) => statements.Add(new JsonObject
        {
            ["Sid"] = sid, ["Effect"] = "Allow", ["Action"] = Array(actions.Where(used.Add)),
            ["Resource"] = resources.Length == 0 ? "*" : Array(resources),
        });

        // sts:GetCallerIdentity is left out: it needs no permission
        Add("Resources", AwsCollection.Resources.Append(AwsCollection.Regions).Select(c => c.Action));
        if (p.Activity) Add("ActivityLogs", new[] { AwsCollection.Events.Action });
        if (p.Checks)
        {
            Add("SecurityChecks", ProwlerActions);
            Add("SecurityChecksApiGateway", new[] { "apigateway:GET" }, ApiGateway);
        }
        return new JsonObject { ["Version"] = "2012-10-17", ["Statement"] = statements }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonArray Array(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private const string FindPolicy = $"POLICY=arn:aws:iam::$(aws sts get-caller-identity --query Account --output text):policy/{Name}";

    private static readonly string[] DetachAll =
    {
        $"for ARN in $(aws iam list-attached-user-policies --user-name {Name} --query 'AttachedPolicies[].PolicyArn' --output text); do",
        $"  aws iam detach-user-policy --user-name {Name} --policy-arn \"$ARN\"",
        "done",
    };

    /// <summary>AWS keeps at most 5 versions of a policy, and deletes no policy that has more than its default one.</summary>
    private static readonly string[] DeleteOldVersions =
    {
        "for V in $(aws iam list-policy-versions --policy-arn \"$POLICY\" --query 'Versions[?IsDefaultVersion==`false`].VersionId' --output text); do",
        "  aws iam delete-policy-version --policy-arn \"$POLICY\" --version-id \"$V\"",
        "done",
    };

    /// <summary>Whatever an earlier paste left, the user ends with exactly this access.</summary>
    public static string Script(ScanParts p)
    {
        var attach = new List<string> { "\"$POLICY\"" };
        if (p.Checks) attach.AddRange(new[] { "arn:aws:iam::aws:policy/SecurityAudit", "arn:aws:iam::aws:policy/job-function/ViewOnlyAccess" });
        return Bash(new[]
        {
            $"cat > {PolicyFile} <<'EOF'",
            Json(p),
            "EOF",
            FindPolicy,
            $"if aws iam get-user --user-name {Name} > /dev/null 2>&1; then",
        }.Concat(DetachAll.Select(l => "  " + l)).Concat(new[]
        {
            "else",
            $"  aws iam create-user --user-name {Name}",
            "fi",
            "if aws iam get-policy --policy-arn \"$POLICY\" > /dev/null 2>&1; then",
        }).Concat(DeleteOldVersions.Select(l => "  " + l)).Concat(new[]
        {
            $"  aws iam create-policy-version --policy-arn \"$POLICY\" --policy-document file://{PolicyFile} --set-as-default",
            "else",
            $"  aws iam create-policy --policy-name {Name} --policy-document file://{PolicyFile}",
            "fi",
        }).Concat(attach.Select(arn => $"aws iam attach-user-policy --user-name {Name} --policy-arn {arn}")));
    }

    /// <summary>The same for every choice: it removes whatever the user has, so it still works when the choice has changed since.</summary>
    public static string RemoveScript(ScanParts p) => Bash(new[]
    {
        FindPolicy,
        // AWS does not delete a user who has keys or attached policies
        $"for KEY in $(aws iam list-access-keys --user-name {Name} --query 'AccessKeyMetadata[].AccessKeyId' --output text); do",
        $"  aws iam delete-access-key --user-name {Name} --access-key-id \"$KEY\"",
        "done",
    }.Concat(DetachAll).Append($"aws iam delete-user --user-name {Name}").Concat(DeleteOldVersions).Concat(new[]
    {
        "aws iam delete-policy --policy-arn \"$POLICY\"",
        $"rm -f {PolicyFile}",
    }));

    // CloudShell is bash: a Windows line ending would become part of the command
    private static string Bash(IEnumerable<string> lines) => (string.Join('\n', lines) + "\n").ReplaceLineEndings("\n");
}
