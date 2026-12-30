using System.Text.Json.Nodes;
using static EzForensics.Core.Cloud.Aws.AwsJson;

namespace EzForensics.Core.Cloud.Aws;

/// <summary>How one kind of AWS CLI list is read. Paths are "A.B"; the first that has a value wins.</summary>
internal sealed record AwsType(string Type, string Service, string[] Id, string? Arn, string[] Created, bool Global = false,
    string? Vpc = null, string? Subnet = null, (string Label, string Path)[]? Facts = null, string? Requires = null);

internal static class AwsTypes
{
    private static readonly string[] None = Array.Empty<string>();
    private static string[] P(params string[] p) => p;

    private static readonly AwsType User = new("IAM user", CloudServices.Iam, P("UserName"), "Arn", P("CreateDate"), true,
        Facts: new[] { ("User ID", "UserId"), ("Path", "Path"), ("Password last used", "PasswordLastUsed") }, Requires: "UserName");
    private static readonly AwsType Group = new("IAM group", CloudServices.Iam, P("GroupName"), "Arn", P("CreateDate"), true, Facts: new[] { ("Group ID", "GroupId"), ("Path", "Path") }, Requires: "GroupName");
    private static readonly AwsType Role = new("IAM role", CloudServices.Iam, P("RoleName"), "Arn", P("CreateDate"), true,
        Facts: new[] { ("Role ID", "RoleId"), ("Path", "Path"), ("Last used", "RoleLastUsed.LastUsedDate") }, Requires: "RoleName");
    private static readonly AwsType Policy = new("IAM policy", CloudServices.Iam, P("PolicyName"), "Arn", P("CreateDate"), true,
        Facts: new[] { ("Attached to", "AttachmentCount"), ("Version", "DefaultVersionId"), ("Updated", "UpdateDate") }, Requires: "PolicyName");

    private static readonly AwsType Function = new("Lambda function", CloudServices.Compute, P("FunctionName"), "FunctionArn", None, Vpc: "VpcConfig.VpcId",
        Facts: new[] { ("Runtime", "Runtime"), ("Handler", "Handler"), ("Changed", "LastModified"), ("Description", "Description") }, Requires: "FunctionName");

    /// <summary>Top-level key of the CLI output → how its items are read.</summary>
    public static readonly IReadOnlyDictionary<string, AwsType> ByKey = new Dictionary<string, AwsType>
    {
        ["UserDetailList"] = User, ["Users"] = User, ["User"] = User,
        ["GroupDetailList"] = Group, ["Groups"] = Group, ["Group"] = Group,
        ["RoleDetailList"] = Role, ["Roles"] = Role, ["Role"] = Role,
        ["Policies"] = Policy, ["Policy"] = Policy,
        ["AccessKeyMetadata"] = new("IAM access key", CloudServices.Iam, P("AccessKeyId"), null, P("CreateDate"), true, Facts: new[] { ("User", "UserName"), ("Status", "Status") }),

        ["Vpcs"] = new("VPC", CloudServices.Network, P("VpcId"), null, None, Facts: new[] { ("VPC ID", "VpcId"), ("Address range", "CidrBlock"), ("Default", "IsDefault"), ("State", "State") }),
        ["Subnets"] = new("Subnet", CloudServices.Network, P("SubnetId"), null, None, Vpc: "VpcId",
            Facts: new[] { ("Subnet ID", "SubnetId"), ("Address range", "CidrBlock"), ("Zone", "AvailabilityZone"), ("Gives public IPs", "MapPublicIpOnLaunch") }),
        ["SecurityGroups"] = new("Security group", CloudServices.Network, P("GroupId"), null, None, Vpc: "VpcId", Facts: new[] { ("Group ID", "GroupId"), ("Description", "Description") }),
        ["NetworkAcls"] = new("Network ACL", CloudServices.Network, P("NetworkAclId"), null, None, Vpc: "VpcId", Facts: new[] { ("ACL ID", "NetworkAclId"), ("Default", "IsDefault") }),
        ["RouteTables"] = new("Route table", CloudServices.Network, P("RouteTableId"), null, None, Vpc: "VpcId", Facts: new[] { ("Route table ID", "RouteTableId") }),
        ["InternetGateways"] = new("Internet gateway", CloudServices.Network, P("InternetGatewayId"), null, None, Vpc: "Attachments.0.VpcId", Facts: new[] { ("Gateway ID", "InternetGatewayId") }),
        ["EgressOnlyInternetGateways"] = new("Internet gateway", CloudServices.Network, P("EgressOnlyInternetGatewayId"), null, None, Vpc: "Attachments.0.VpcId", Facts: new[] { ("Gateway ID", "EgressOnlyInternetGatewayId") }),
        ["NatGateways"] = new("NAT gateway", CloudServices.Network, P("NatGatewayId"), null, P("CreateTime"), Vpc: "VpcId", Subnet: "SubnetId", Facts: new[] { ("Gateway ID", "NatGatewayId"), ("State", "State") }),
        ["VpcEndpoints"] = new("VPC endpoint", CloudServices.Network, P("VpcEndpointId"), null, P("CreationTimestamp"), Vpc: "VpcId", Facts: new[] { ("Endpoint ID", "VpcEndpointId"), ("Service", "ServiceName"), ("Kind", "VpcEndpointType"), ("State", "State") }),
        ["VpcPeeringConnections"] = new("VPC peering", CloudServices.Network, P("VpcPeeringConnectionId"), null, None, Facts: new[] { ("From", "RequesterVpcInfo.VpcId"), ("To", "AccepterVpcInfo.VpcId"), ("State", "Status.Code") }),
        ["TransitGateways"] = new("Transit gateway", CloudServices.Network, P("TransitGatewayId"), "TransitGatewayArn", P("CreationTime"), Facts: new[] { ("Gateway ID", "TransitGatewayId"), ("State", "State") }),
        ["NetworkInterfaces"] = new("Network interface", CloudServices.Network, P("NetworkInterfaceId"), null, None, Vpc: "VpcId", Subnet: "SubnetId",
            Facts: new[] { ("Interface ID", "NetworkInterfaceId"), ("Private IP", "PrivateIpAddress"), ("Public IP", "Association.PublicIp"), ("Description", "Description") }),
        ["Addresses"] = new("Elastic IP", CloudServices.Network, P("AllocationId", "PublicIp"), null, None, Facts: new[] { ("Public IP", "PublicIp"), ("Instance", "InstanceId") }),
        ["LoadBalancerDescriptions"] = new("Load balancer", CloudServices.Network, P("LoadBalancerName"), null, P("CreatedTime"), Vpc: "VPCId", Facts: new[] { ("Address", "DNSName"), ("Reachable from", "Scheme") }),
        ["LoadBalancers"] = new("Load balancer", CloudServices.Network, P("LoadBalancerName"), "LoadBalancerArn", P("CreatedTime"), Vpc: "VpcId", Facts: new[] { ("Address", "DNSName"), ("Reachable from", "Scheme"), ("Kind", "Type"), ("State", "State.Code") }),
        ["HostedZones"] = new("Route 53 zone", CloudServices.Network, P("Id"), null, None, true, Facts: new[] { ("Zone ID", "Id"), ("Private", "Config.PrivateZone") }),
        ["HostedZoneSummaries"] = new("Route 53 zone", CloudServices.Network, P("HostedZoneId"), null, None, true, Facts: new[] { ("Zone ID", "HostedZoneId") }),
        ["DistributionList"] = new("CloudFront distribution", CloudServices.Network, P("Id"), "ARN", None, true, Facts: new[] { ("Address", "DomainName"), ("Enabled", "Enabled"), ("Status", "Status") }),

        ["Reservations"] = new("EC2 instance", CloudServices.Compute, P("InstanceId"), null, P("LaunchTime"), Vpc: "VpcId", Subnet: "SubnetId",
            Facts: new[] { ("Instance ID", "InstanceId"), ("State", "State.Name"), ("Size", "InstanceType"), ("Private IP", "PrivateIpAddress"), ("Public IP", "PublicIpAddress"), ("Image", "ImageId"), ("Key pair", "KeyName") }),
        ["Functions"] = Function, ["Configuration"] = Function,
        ["Volumes"] = new("EBS volume", CloudServices.Data, P("VolumeId"), null, P("CreateTime"), Facts: new[] { ("Volume ID", "VolumeId"), ("Size (GB)", "Size"), ("Encrypted", "Encrypted"), ("State", "State") }),
        ["Snapshots"] = new("EBS snapshot", CloudServices.Data, P("SnapshotId"), null, P("StartTime"), Facts: new[] { ("Snapshot ID", "SnapshotId"), ("Volume", "VolumeId"), ("Encrypted", "Encrypted") }),
        ["DBInstances"] = new("RDS database", CloudServices.Data, P("DBInstanceIdentifier"), "DBInstanceArn", P("InstanceCreateTime"), Vpc: "DBSubnetGroup.VpcId",
            Facts: new[] { ("Engine", "Engine"), ("Version", "EngineVersion"), ("State", "DBInstanceStatus"), ("Address", "Endpoint.Address"), ("Reachable from internet", "PubliclyAccessible"), ("Encrypted", "StorageEncrypted"), ("Admin user", "MasterUsername") }),
        ["Clusters"] = new("Redshift cluster", CloudServices.Data, P("ClusterIdentifier"), "ClusterNamespaceArn", P("ClusterCreateTime"), Vpc: "VpcId",
            Facts: new[] { ("State", "ClusterStatus"), ("Database", "DBName"), ("Address", "Endpoint.Address"), ("Reachable from internet", "PubliclyAccessible"), ("Encrypted", "Encrypted"), ("Admin user", "MasterUsername") }, Requires: "ClusterIdentifier"),
        ["Buckets"] = new("S3 bucket", CloudServices.Data, P("Name"), null, P("CreationDate")),
        ["SecretList"] = new("Secret", CloudServices.Data, P("Name"), "ARN", P("CreatedDate"), Facts: new[] { ("Last read", "LastAccessedDate"), ("Changed", "LastChangedDate"), ("Rotates", "RotationEnabled") }),
        ["Keys"] = new("KMS key", CloudServices.Data, P("KeyId"), "KeyArn", None, Requires: "KeyId"),
        ["KeyMetadata"] = new("KMS key", CloudServices.Data, P("KeyId"), "Arn", P("CreationDate"), Facts: new[] { ("Description", "Description"), ("State", "KeyState"), ("Managed by", "KeyManager") }),
        ["trailList"] = new("CloudTrail trail", CloudServices.Logging, P("Name"), "TrailARN", None,
            Facts: new[] { ("Logs to bucket", "S3BucketName"), ("All regions", "IsMultiRegionTrail"), ("Checks log integrity", "LogFileValidationEnabled"), ("Home region", "HomeRegion") }),
    };

    /// <summary>IDs AWS makes, which no other resource in any region has, by what they start with. Anything else can be a name someone chose.</summary>
    private static readonly Dictionary<string, string> Made = new()
    {
        ["i"] = "EC2 instance", ["sg"] = "Security group", ["vpc"] = "VPC", ["subnet"] = "Subnet", ["acl"] = "Network ACL", ["rtb"] = "Route table", ["igw"] = "Internet gateway",
        ["eigw"] = "Internet gateway", ["nat"] = "NAT gateway", ["vpce"] = "VPC endpoint", ["pcx"] = "VPC peering", ["tgw"] = "Transit gateway", ["eni"] = "Network interface",
        ["eipalloc"] = "Elastic IP", ["vol"] = "EBS volume", ["snap"] = "EBS snapshot",
    };

    /// <summary>How a resource with this made ID is read; null for a prefix this table does not have.</summary>
    public static AwsType? OfMadeId(string id) => Made.TryGetValue(id[..id.LastIndexOf('-')], out var type) ? ByKey.Values.First(t => t.Type == type) : null;

    public static bool HasMadeId(string type, string id) => LooksMade(id) && Made.GetValueOrDefault(id[..id.LastIndexOf('-')]) == type;

    /// <summary>"fl-0123456789abcdef0": a prefix and 8 or 17 hexadecimal digits.</summary>
    public static bool LooksMade(string id) =>
        id.LastIndexOf('-') is > 0 and var dash && id.Length - dash - 1 is 8 or 17 && id.AsSpan(dash + 1).IndexOfAnyExcept("0123456789abcdef") < 0 && id.AsSpan(0, dash).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyz-") < 0;

    /// <summary>Lists that are only recognised when empty; what is in them is read by its own ARN.</summary>
    public static readonly IReadOnlySet<string> EmptyLists = new HashSet<string> { "DetectorIds", "ClusterInfoList", "SAMLProviderList", "analyzers", "repositories", "clusterArns", "taskArns", "Topics" };

    /// <summary>Lists that name resources described elsewhere.</summary>
    public static readonly IReadOnlySet<string> References = new HashSet<string> { "AttachedPolicies", "AttachedManagedPolicies", "PolicyNames", "Regions", "AvailabilityZones", "failures", "ClusterSubnetGroups", "QueueUrls", "DomainNames" };

    /// <summary>Group and name for a resource known only by its ARN.</summary>
    public static (string Service, string Type) FromArn(AwsArn a)
    {
        var kind = a.Resource.IndexOfAny(new[] { '/', ':' }) is > 0 and var i ? a.Resource[..i] : "";
        return a.Service switch
        {
            "iam" => (CloudServices.Iam, "IAM " + kind), "sts" => (CloudServices.Iam, "STS " + kind),
            "sns" => (CloudServices.Data, "SNS topic"), "sqs" => (CloudServices.Data, "SQS queue"), "s3" => (CloudServices.Data, a.Account.Length == 0 ? "S3 bucket" : "S3 " + kind),
            "ecr" => (CloudServices.Compute, "ECR repository"), "ecs" => (CloudServices.Compute, "ECS " + kind), "eks" => (CloudServices.Compute, "EKS " + kind),
            "autoscaling" or "batch" or "ec2" or "lambda" or "elasticbeanstalk" => (CloudServices.Compute, Label(a.Service, kind)),
            "kafka" => (CloudServices.Data, "Kafka " + kind), "es" => (CloudServices.Data, "OpenSearch " + kind),
            "dynamodb" or "rds" or "redshift" or "elasticache" or "elasticfilesystem" or "backup" or "secretsmanager" or "kms" or "ssm" => (CloudServices.Data, Label(a.Service, kind)),
            "cloudtrail" or "guardduty" or "access-analyzer" or "logs" or "config" or "securityhub" or "events" or "cloudwatch" => (CloudServices.Logging, Label(a.Service, kind)),
            "elasticloadbalancing" or "cloudfront" or "route53" or "apigateway" or "wafv2" => (CloudServices.Network, Label(a.Service, kind)),
            _ => (CloudServices.Other, Label(a.Service, kind)),
        };
    }

    private static string Label(string service, string kind)
    {
        var name = service switch { "dynamodb" => "DynamoDB", "elasticloadbalancing" => "Load balancer", "guardduty" => "GuardDuty", "access-analyzer" => "Access Analyzer", "logs" => "CloudWatch", "redshift" => "Redshift", _ => service.ToUpperInvariant() };
        return (name + " " + (kind.Length == 0 ? "resource" : kind.Replace('-', ' '))).Trim();
    }

    public static string DisplayName(JsonNode item, string id, AwsType t)
    {
        foreach (var list in new[] { "Tags", "TagSet" })
            foreach (var tag in Items(item, list))
                if (Text(tag, "Key") == "Name" && Text(tag, "Value") is { } n) return n;
        if (t.Id[0] == "StackId") return Text(item, "StackName") ?? id;
        return t.Type is "Security group" ? Text(item, "GroupName") ?? id : t.Type is "Route 53 zone" ? Text(item, "Name")?.TrimEnd('.') ?? id : id;
    }
}
