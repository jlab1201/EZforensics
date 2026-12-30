namespace EzForensics.Core.Cloud.Aws;

public enum AwsScope { Global, Region, PerResource }

/// <summary>One read-only AWS CLI command: <c>aws Service Command Args</c>.</summary>
/// <param name="Action">The IAM action it needs; not always the command's name.</param>
/// <param name="ForType">The resource type it is asked for, one answer each; <paramref name="IdOption"/> takes the resource's ID.</param>
/// <param name="NoneCodes">Error codes that mean the resource has none, not that the call failed.</param>
/// <param name="What">What it asks of a resource, as the resource's facts name it.</param>
public sealed record AwsCall(string Service, string Command, string Action, AwsScope Scope,
    IReadOnlyList<string> Args, string? ForType = null, string? IdOption = null, IReadOnlyList<string>? NoneCodes = null, string What = "");

/// <summary>Every command a scan can run. The policy the user is given is made from this table.</summary>
public static class AwsCollection
{
    private static readonly string[] None = Array.Empty<string>();

    public static readonly IReadOnlyList<AwsCall> Resources = new AwsCall[]
    {
        new("iam", "get-account-authorization-details", "iam:GetAccountAuthorizationDetails", AwsScope.Global, None),
        new("iam", "get-account-summary", "iam:GetAccountSummary", AwsScope.Global, None),
        new("iam", "list-users", "iam:ListUsers", AwsScope.Global, None),
        new("s3api", "list-buckets", "s3:ListAllMyBuckets", AwsScope.Global, None),
        new("route53", "list-hosted-zones", "route53:ListHostedZones", AwsScope.Global, None),
        new("cloudfront", "list-distributions", "cloudfront:ListDistributions", AwsScope.Global, None),
        new("ec2", "describe-vpcs", "ec2:DescribeVpcs", AwsScope.Region, None),
        new("ec2", "describe-subnets", "ec2:DescribeSubnets", AwsScope.Region, None),
        new("ec2", "describe-security-groups", "ec2:DescribeSecurityGroups", AwsScope.Region, None),
        new("ec2", "describe-network-acls", "ec2:DescribeNetworkAcls", AwsScope.Region, None),
        new("ec2", "describe-route-tables", "ec2:DescribeRouteTables", AwsScope.Region, None),
        new("ec2", "describe-internet-gateways", "ec2:DescribeInternetGateways", AwsScope.Region, None),
        new("ec2", "describe-egress-only-internet-gateways", "ec2:DescribeEgressOnlyInternetGateways", AwsScope.Region, None),
        new("ec2", "describe-nat-gateways", "ec2:DescribeNatGateways", AwsScope.Region, None),
        new("ec2", "describe-vpc-endpoints", "ec2:DescribeVpcEndpoints", AwsScope.Region, None),
        new("ec2", "describe-vpc-peering-connections", "ec2:DescribeVpcPeeringConnections", AwsScope.Region, None),
        new("ec2", "describe-transit-gateways", "ec2:DescribeTransitGateways", AwsScope.Region, None),
        new("ec2", "describe-network-interfaces", "ec2:DescribeNetworkInterfaces", AwsScope.Region, None),
        new("ec2", "describe-addresses", "ec2:DescribeAddresses", AwsScope.Region, None),
        new("ec2", "describe-instances", "ec2:DescribeInstances", AwsScope.Region, None),
        new("ec2", "describe-volumes", "ec2:DescribeVolumes", AwsScope.Region, None),
        new("ec2", "describe-snapshots", "ec2:DescribeSnapshots", AwsScope.Region, new[] { "--owner-ids", "self" }),
        new("elb", "describe-load-balancers", "elasticloadbalancing:DescribeLoadBalancers", AwsScope.Region, None),
        new("elbv2", "describe-load-balancers", "elasticloadbalancing:DescribeLoadBalancers", AwsScope.Region, None),
        new("lambda", "list-functions", "lambda:ListFunctions", AwsScope.Region, None),
        new("rds", "describe-db-instances", "rds:DescribeDBInstances", AwsScope.Region, None),
        new("redshift", "describe-clusters", "redshift:DescribeClusters", AwsScope.Region, None),
        new("secretsmanager", "list-secrets", "secretsmanager:ListSecrets", AwsScope.Region, None),
        new("kms", "list-keys", "kms:ListKeys", AwsScope.Region, None),
        new("cloudtrail", "describe-trails", "cloudtrail:DescribeTrails", AwsScope.Region, None),
        new("iam", "list-access-keys", "iam:ListAccessKeys", AwsScope.PerResource, None, "IAM user", "--user-name", What: "access keys"),
        new("s3api", "get-bucket-location", "s3:GetBucketLocation", AwsScope.PerResource, None, "S3 bucket", "--bucket", What: "region"),
        new("s3api", "get-bucket-policy", "s3:GetBucketPolicy", AwsScope.PerResource, None, "S3 bucket", "--bucket", new[] { "NoSuchBucketPolicy" }, "bucket policy"),
        new("s3api", "get-bucket-acl", "s3:GetBucketAcl", AwsScope.PerResource, None, "S3 bucket", "--bucket", What: "access control list"),
        new("s3api", "get-public-access-block", "s3:GetBucketPublicAccessBlock", AwsScope.PerResource, None, "S3 bucket", "--bucket", new[] { "NoSuchPublicAccessBlockConfiguration" }, "public access block"),
        new("lambda", "get-policy", "lambda:GetPolicy", AwsScope.PerResource, None, "Lambda function", "--function-name", new[] { "ResourceNotFoundException" }, "function policy"),
        new("secretsmanager", "get-resource-policy", "secretsmanager:GetResourcePolicy", AwsScope.PerResource, None, "Secret", "--secret-id", What: "resource policy"),
        new("kms", "describe-key", "kms:DescribeKey", AwsScope.PerResource, None, "KMS key", "--key-id", What: "key details"),
        new("cloudtrail", "get-trail-status", "cloudtrail:GetTrailStatus", AwsScope.PerResource, None, "CloudTrail trail", "--name", What: "logging status"),
    };

    /// <summary>Who the access belongs to. AWS answers this whatever the policy says.</summary>
    public static readonly AwsCall Identity = new("sts", "get-caller-identity", "sts:GetCallerIdentity", AwsScope.Global, None);
    public static readonly AwsCall Regions = new("ec2", "describe-regions", "ec2:DescribeRegions", AwsScope.Global, None);
    public static readonly AwsCall Events = new("cloudtrail", "lookup-events", "cloudtrail:LookupEvents", AwsScope.Region, None);

    /// <summary>Whether it is one of the commands above: nothing else is ever run.</summary>
    public static bool Has(AwsCall call) => call == Identity || call == Regions || call == Events || Resources.Contains(call);
}
