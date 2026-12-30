using System.Text.Json;
using System.Text.Json.Nodes;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;
using FluentAssertions;

namespace EzForensics.Core.Tests;

public static class CloudTestData
{
    public static string Aws => Path.Combine(TriageTestData.Root, "cloud", "aws");
    public static string Demo => Path.Combine(Aws, "cloudmapper-demo");
    public static string Synthetic => Path.Combine(Aws, "synthetic");

    public static List<AwsDocument> Docs(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
        .Where(f => Path.GetFileName(f) is not ("LICENSE" or "README.md"))
        .Select(f => new AwsDocument(Path.GetRelativePath(dir, f), (JsonObject)JsonNode.Parse(File.ReadAllText(f))!)).ToList();

    public static CloudSnapshot DemoSnapshot() => AwsConfigParser.Parse(Docs(Demo), null).Snapshot;
    public static AwsDocument Doc(string json, string path = "x.json") => new(path, (JsonObject)JsonNode.Parse(json)!);
}

public class CloudAwsParserTests
{
    private static readonly AwsParseResult Demo = AwsConfigParser.Parse(CloudTestData.Docs(CloudTestData.Demo), null);
    private static IEnumerable<CloudResource> Of(AwsParseResult r, string type) => r.Snapshot.Resources.Where(x => x.Type == type);

    [Theory]
    [InlineData("AWS account", 1)]
    [InlineData("IAM user", 2)]
    [InlineData("IAM group", 1)]
    [InlineData("IAM role", 4)]
    [InlineData("IAM policy", 2)]
    [InlineData("VPC", 1)]
    [InlineData("Subnet", 4)]
    [InlineData("Security group", 8)]
    [InlineData("VPC endpoint", 2)]
    [InlineData("Load balancer", 2)]
    [InlineData("EC2 instance", 3)]
    [InlineData("Lambda function", 1)]
    [InlineData("RDS database", 1)]
    [InlineData("S3 bucket", 1)]
    [InlineData("Secret", 1)]
    [InlineData("CloudTrail trail", 1)]
    [InlineData("SNS topic", 2)]
    [InlineData("Redshift cluster", 1)]
    [InlineData("SQS queue", 1)]
    public void Demo_account_types(string type, int count) => Of(Demo, type).Should().HaveCount(count);

    [Theory]
    [InlineData("2026-02-01T10:00:00.000+0000", "2026-02-01 10:00:00 UTC")]
    [InlineData("2026-02-01T12:30:00+02:00", "2026-02-01 10:30:00 UTC")]
    [InlineData("2026-02-01T10:00:00Z", "2026-02-01 10:00:00 UTC")]
    [InlineData("1769940000", "2026-02-01 10:00:00 UTC")]
    [InlineData("2026-02-01", "2026-02-01")]
    [InlineData("01/02/2026 10:00", "01/02/2026 10:00")]
    [InlineData("5", "5")]
    [InlineData("N/A", "N/A")]
    public void Date_facts_are_shown_in_utc_and_unclear_values_stay(string value, string shown)
    {
        var doc = CloudTestData.Doc($$"""{"Functions":[{"FunctionName":"f","FunctionArn":"arn:aws:lambda:us-east-1:123456789012:function:f","LastModified":"{{value}}","Description":"2026-02-01T10:00:00Z"}]}""");
        var facts = AwsConfigParser.Parse(new[] { doc }, null).Snapshot.Resources.Single(r => r.Type == "Lambda function").Facts;
        facts.Single(f => f.Label == "Changed").Value.Should().Be(shown);
        facts.Single(f => f.Label == "Description").Value.Should().Be("2026-02-01T10:00:00Z", "only date facts are read as dates");
    }

    [Fact]
    public void An_empty_rule_list_is_kept()
    {
        var r = AwsConfigParser.Parse(new[] { CloudTestData.Doc("""{"SecurityGroups":[{"GroupId":"sg-0123456789abcdef0","IpPermissions":[]}]}""") }, "123456789012").Snapshot.Resources;
        r.Single(x => x.Type == "Security group").Json.ToJsonString().Should().Contain("\"IpPermissions\":[]");
    }

    [Fact]
    public void A_stack_is_listed_by_its_name()
    {
        var r = AwsConfigParser.Parse(new[] { CloudTestData.Doc("""{"Stacks":[{"StackId":"arn:aws:cloudformation:us-east-1:123456789012:stack/web/0f1e-22","StackName":"web"}]}""") }, "123456789012").Snapshot.Resources;
        r.Select(x => x.Name).Should().Contain("web");
    }

    [Fact]
    public void Demo_account_is_one_account_with_known_regions()
    {
        Demo.AccountNeeded.Should().BeFalse();
        Demo.Snapshot.Resources.Select(r => r.Account).Distinct().Should().Equal("123456789012");
        Demo.Snapshot.Resources.Select(r => r.Id).Should().OnlyHaveUniqueItems();
        Of(Demo, "EC2 instance").Should().OnlyContain(r => r.Region == "us-east-1");
        Of(Demo, "IAM role").Should().OnlyContain(r => r.Region == CloudResource.GlobalRegion);
    }

    [Fact]
    public void Names_created_and_facts_are_read()
    {
        var web1 = Of(Demo, "EC2 instance").Single(r => r.Name == "Web1");
        web1.Created.Should().NotBeNull();
        web1.Facts.Should().Contain(new CloudFact("Size", "t2.micro"));
        web1.RawFiles.Should().ContainSingle().Which.Should().EndWith("ec2-describe-instances.json");
        Of(Demo, "AWS account").Single().Facts.Select(f => f.Label).Should().Contain(new[] { "Root MFA", "Root access keys" });
        Of(Demo, "IAM role").Single(r => r.Name == "bad_role").Facts.Should().Contain(f => f.Label == "Can be used by" && f.Value.Contains("from any AWS account"));
    }

    [Fact]
    public void Bucket_details_are_merged_from_the_per_bucket_files()
    {
        var b = Of(Demo, "S3 bucket").Single();
        b.Region.Should().Be("us-east-1");
        b.RawFiles.Count.Should().BeGreaterThan(2);
        b.Json.ContainsKey("s3-get-bucket-policy").Should().BeTrue();
    }

    [Fact]
    public void Relations_connect_what_uses_what()
    {
        var s = Demo.Snapshot;
        string Name(string id) => s.Resources.Single(r => r.Id == id).Name;
        var rel = s.Relations.Select(r => (Name(r.FromId), r.Kind, Name(r.ToId))).ToList();
        rel.Should().Contain(("USER", "Member of", "GROUP_WITH_BAD_INLINE_POLICY"));
        rel.Should().Contain(r => r.Item1 == "Web1" && r.Kind == "Protected by" && r.Item3 == "Internal web");
        rel.Should().Contain(r => r.Kind == "Has policy");
        s.Relations.Should().OnlyHaveUniqueItems();
    }

    private static ScopeNode Find(ScopeNode n, params string[] path) => path.Aggregate(n, (x, label) => x.Children.Single(c => c.Label == label));

    [Fact]
    public void Hierarchy_follows_how_aws_attaches_things()
    {
        var root = CloudHierarchy.Build(Demo.Snapshot).Should().ContainSingle().Which;
        var vpc = Find(root, "Network", "VPC · Prod");
        Find(vpc, "Security groups").Count.Should().Be(8);
        Find(vpc, "Subnets").Children.SelectMany(s => s.Children).Select(c => c.Label).Should().NotContain("Security groups");
        Find(vpc, "Subnets").Children.Sum(s => s.ResourceIds.Count(id => id.Contains("|EC2 instance|"))).Should().Be(3);
        Find(vpc, "Lambda functions").Count.Should().Be(1);
        Find(root, "Compute", "Lambda functions").Count.Should().Be(1);
        root.Count.Should().Be(Demo.Snapshot.Resources.Count, "a resource in two places counts once");
    }

    [Fact]
    public void Every_scope_count_is_its_distinct_resources()
    {
        void Check(ScopeNode n)
        {
            n.Count.Should().Be(n.ResourceIds.Count);
            foreach (var c in n.Children) { n.ResourceIds.Should().Contain(c.ResourceIds); Check(c); }
        }
        Check(CloudHierarchy.Build(Demo.Snapshot).Single());
    }

    [Fact]
    public void Located_in_names_the_vpc_and_subnet()
    {
        var located = CloudHierarchy.LocatedIn(Demo.Snapshot);
        string L(string type, string name) => located[Of(Demo, type).Single(r => r.Name == name).Id];
        L("EC2 instance", "Web1").Should().Be("Prod › Private 1a");
        L("Security group", "Database").Should().Be("Prod");
        L("VPC", "Prod").Should().Be("us-east-1");
        L("IAM user", "USER").Should().Be("Global");
    }

    [Fact]
    public void Types_missing_from_the_demo_account()
    {
        var docs = CloudTestData.Docs(CloudTestData.Demo).Concat(CloudTestData.Docs(Path.Combine(CloudTestData.Synthetic, "config"))).ToList();
        var r = AwsConfigParser.Parse(docs, null);
        string Parent(string type) => r.Snapshot.Resources.Single(x => x.Id == Of(r, type).Single().ParentId).Name;
        Parent("Network ACL").Should().Be("Prod");
        Parent("Route table").Should().Be("Prod");
        Parent("Internet gateway").Should().Be("Prod");
        Parent("NAT gateway").Should().Be("Public 1a");
        foreach (var t in new[] { "Transit gateway", "Route 53 zone", "CloudFront distribution" })
        {
            Of(r, t).Single().ParentId.Should().BeNull();
            Of(r, t).Single().Service.Should().Be(CloudServices.Network);
        }
        Of(r, "KMS key").Should().ContainSingle();
        var key = Of(r, "IAM access key").Single();
        r.Snapshot.Relations.Should().Contain(x => x.ToId == key.Id && x.Kind == "Has access key");
        var acl = Of(r, "Network ACL").Single();
        r.Snapshot.Relations.Should().Contain(x => x.FromId == acl.Id && x.ToId.Contains("subnet-00000001") && x.Kind == "Attached to");
        r.Snapshot.Resources.Select(x => x.Account).Distinct().Should().ContainSingle();
    }

    [Fact]
    public void Same_resource_in_two_files_is_one_with_merged_properties()
    {
        var r = AwsConfigParser.Parse(new[]
        {
            CloudTestData.Doc("""{"Roles":[{"Arn":"arn:aws:iam::111122223333:role/a","RoleName":"a"}]}""", "1.json"),
            CloudTestData.Doc("""{"Role":{"Arn":"arn:aws:iam::111122223333:role/a","RoleName":"a","MaxSessionDuration":3600}}""", "2.json"),
        }, null);
        var a = Of(r, "IAM role").Should().ContainSingle().Which;
        a.Json["MaxSessionDuration"]!.GetValue<int>().Should().Be(3600);
        a.RawFiles.Should().Equal("1.json", "2.json");
    }

    [Fact]
    public void Unknown_account_is_asked_for_and_unknown_region_is_not_guessed()
    {
        var doc = CloudTestData.Doc("""{"Vpcs":[{"VpcId":"vpc-1","CidrBlock":"10.0.0.0/16"}]}""");
        AwsConfigParser.Parse(new[] { doc }, null).AccountNeeded.Should().BeTrue();
        var r = AwsConfigParser.Parse(new[] { doc }, "111122223333");
        r.AccountNeeded.Should().BeFalse();
        var vpc = Of(r, "VPC").Single();
        vpc.Account.Should().Be("111122223333");
        vpc.Region.Should().Be("Unknown");
    }

    [Fact]
    public void Two_accounts_stay_apart()
    {
        var r = AwsConfigParser.Parse(new[]
        {
            CloudTestData.Doc("""{"Vpcs":[{"VpcId":"vpc-1"}]}""", "111122223333/us-east-1/vpcs.json"),
            CloudTestData.Doc("""{"Vpcs":[{"VpcId":"vpc-1"}]}""", "444455556666/eu-west-1/vpcs.json"),
        }, null);
        Of(r, "VPC").Select(v => (v.Account, v.Region)).Should().BeEquivalentTo(new[] { ("111122223333", "us-east-1"), ("444455556666", "eu-west-1") });
        CloudHierarchy.Build(r.Snapshot).Should().HaveCount(2);
    }

    [Fact]
    public void Lambda_environment_is_redacted_in_the_snapshot()
    {
        var r = AwsConfigParser.Parse(new[] { CloudTestData.Doc("""{"Functions":[{"FunctionArn":"arn:aws:lambda:us-east-1:111122223333:function:f","FunctionName":"f","Environment":{"Variables":{"DB":"S3CRET"}}}]}""") }, null);
        JsonSerializer.Serialize(r.Snapshot).Should().NotContain("S3CRET");
    }

    [Fact]
    public void Odd_shapes_do_not_throw()
    {
        foreach (var j in new[] { """{"Vpcs":{}}""", """{"Vpcs":[1,null,{"VpcId":5}]}""", """{"Policies":"x"}""", """{"Role":null}""", """{"Functions":[{"FunctionName":"f","VpcConfig":[],"Tags":3}]}""", """{"a":1}""",
                     """{"RoleDetailList":[{"Arn":"arn:aws:iam::111122223333:role/r","RoleName":"r","AssumeRolePolicyDocument":"%7Bbad"}]}""" })
            FluentActions.Invoking(() => AwsConfigParser.Parse(new[] { CloudTestData.Doc(j) }, "111122223333")).Should().NotThrow(j);
    }

    [Fact]
    public void Cloudsplaining_export_matches_the_file()
    {
        var file = Path.Combine(CloudTestData.Aws, "cloudsplaining-iam", "example-authz-details.json");
        var j = JsonNode.Parse(File.ReadAllText(file))!;
        var r = AwsConfigParser.Parse(new[] { new AwsDocument("a.json", (JsonObject)j) }, null);
        foreach (var (key, type) in new[] { ("UserDetailList", "IAM user"), ("GroupDetailList", "IAM group"), ("RoleDetailList", "IAM role"), ("Policies", "IAM policy") })
            Of(r, type).Should().HaveCount(j[key]!.AsArray().Select(x => (string)x!["Arn"]!).Distinct().Count(), key);
    }

    [Fact]
    public void A_resource_is_never_identified_by_the_role_it_uses()
    {
        var r = AwsConfigParser.Parse(new[]
        {
            CloudTestData.Doc("""{"Roles":[{"RoleName":"deploy","Arn":"arn:aws:iam::111122223333:role/deploy"},{"RoleName":"flow","Arn":"arn:aws:iam::111122223333:role/flow"}]}""", "roles.json"),
            CloudTestData.Doc("""{"Stacks":[{"StackId":"arn:aws:cloudformation:us-east-1:111122223333:stack/web/1","StackName":"web","RoleARN":"arn:aws:iam::111122223333:role/deploy"},{"StackId":"arn:aws:cloudformation:us-east-1:111122223333:stack/db/2","StackName":"db","RoleARN":"arn:aws:iam::111122223333:role/deploy"}]}""", "stacks.json"),
            CloudTestData.Doc("""{"FlowLogs":[{"FlowLogId":"fl-0123456789abcdef0","ResourceId":"vpc-1","DeliverLogsPermissionArn":"arn:aws:iam::111122223333:role/flow"},{"FlowLogId":"fl-0123456789abcdef1","DeliverLogsPermissionArn":"arn:aws:iam::111122223333:role/flow"}]}""", "flow.json"),
        }, null);
        r.Snapshot.Resources.Where(x => x.Id.Contains(":stack/")).Should().HaveCount(2);
        Of(r, "Flow log").Select(x => x.NativeId).Should().Equal("fl-0123456789abcdef0", "fl-0123456789abcdef1");
        Of(r, "IAM role").Should().HaveCount(2).And.OnlyContain(x => x.Json.Count == 2 && x.RawFiles.Count == 1);
    }

    [Theory]
    [InlineData("""{"MetricAlarms":[{"AlarmName":"cpu","AlarmArn":"arn:aws:cloudwatch:us-east-1:111122223333:alarm:cpu"}]}""", "arn:aws:cloudwatch:us-east-1:111122223333:alarm:cpu")]
    [InlineData("""{"CertificateSummaryList":[{"CertificateArn":"arn:aws:acm:us-east-1:111122223333:certificate/1","DomainName":"a"}]}""", "arn:aws:acm:us-east-1:111122223333:certificate/1")]
    [InlineData("""{"StackSummaries":[{"StackId":"arn:aws:cloudformation:us-east-1:111122223333:stack/web/1","StackName":"web"}]}""", "arn:aws:cloudformation:us-east-1:111122223333:stack/web/1")]
    [InlineData("""{"DBClusters":[{"KmsKeyArn":"arn:aws:kms:us-east-1:111122223333:key/1","DBClusterArn":"arn:aws:rds:us-east-1:111122223333:cluster:c"}]}""", "arn:aws:rds:us-east-1:111122223333:cluster:c")]
    public void Its_own_arn_is_found_whatever_the_list_is_called(string json, string id) =>
        AwsConfigParser.Parse(new[] { CloudTestData.Doc(json) }, null).Snapshot.Resources.Select(x => x.Id).Should().Contain(id).And.HaveCount(2);

    [Fact]
    public void An_access_point_is_not_a_bucket()
    {
        var r = AwsConfigParser.Parse(new[] { CloudTestData.Doc("""{"AccessPointList":[{"Name":"ap","Bucket":"b","AccessPointArn":"arn:aws:s3:us-east-1:111122223333:accesspoint/ap"}]}""") }, null);
        Of(r, "S3 bucket").Should().BeEmpty();
        r.Snapshot.Resources.Should().Contain(x => x.NativeId == "ap");
    }

    [Theory]
    [InlineData("""{\"Statement\":[],\"Statement\":[]}""")]
    [InlineData("""{\"Statement\":\"\\ud800\"}""")]
    public void A_damaged_policy_inside_a_role_does_not_stop_the_rest(string policy)
    {
        var r = AwsConfigParser.Parse(new[] { CloudTestData.Doc($$"""{"Roles":[{"RoleName":"r","Arn":"arn:aws:iam::111122223333:role/r","AssumeRolePolicyDocument":"{{policy}}"}]}"""), CloudTestData.Doc("""{"Vpcs":[{"VpcId":"vpc-1"}]}""", "v.json") }, null);
        r.Snapshot.Resources.Select(x => x.Type).Should().Contain(new[] { "IAM role", "VPC" });
    }

    [Fact]
    public void Region_comes_from_the_resources_own_arn_field()
    {
        var r = AwsConfigParser.Parse(new[]
        {
            CloudTestData.Doc("""{"SecurityGroups":[{"GroupId":"sg-0123456789abcdef0","SecurityGroupArn":"arn:aws:ec2:eu-west-1:111122223333:security-group/sg-0123456789abcdef0"}]}""", "sg.json"),
            CloudTestData.Doc("""{"Subnets":[{"SubnetId":"subnet-0123456789abcdef0","SubnetArn":"arn:aws:ec2:eu-west-1:111122223333:subnet/subnet-0123456789abcdef0","OutpostArn":"arn:aws:outposts:us-west-2:111122223333:outpost/op-1"}]}""", "sub.json"),
        }, null);
        r.AccountNeeded.Should().BeFalse();
        r.Snapshot.Resources.Where(x => x.Service == "Network").Should().HaveCount(2).And.OnlyContain(x => x.Region == "eu-west-1" && x.Account == "111122223333");
    }

    [Fact]
    public void A_buckets_region_is_only_what_the_location_answer_says()
    {
        static AwsDocument Answer(string bucket, string json) => CloudTestData.Doc(json, @"111122223333\us-east-1\s3-get-bucket-location\" + bucket);
        var r = AwsConfigParser.Parse(new[]
        {
            CloudTestData.Doc("""{"Buckets":[{"Name":"plain"},{"Name":"null"},{"Name":"eu"},{"Name":"old"},{"Name":"error"},{"Name":"listed","BucketRegion":"ap-south-1"}]}""", @"111122223333\us-east-1\s3-list-buckets.json"),
            Answer("null", """{"LocationConstraint":null}"""), Answer("eu", """{"LocationConstraint":"eu-central-1"}"""), Answer("old", """{"LocationConstraint":"EU"}"""),
            Answer("error", """{"Error":{"Code":"AccessDenied"}}"""),
        }, null);
        Of(r, "S3 bucket").ToDictionary(b => b.NativeId, b => b.Region).Should().BeEquivalentTo(new Dictionary<string, string>
            { ["plain"] = "Unknown", ["null"] = "us-east-1", ["eu"] = "eu-central-1", ["old"] = "eu-west-1", ["error"] = "Unknown", ["listed"] = "ap-south-1" });
    }

    [Fact]
    public void Addresses_interfaces_and_snapshots_link_to_what_they_belong_to()
    {
        var r = AwsConfigParser.Parse(new[]
        {
            CloudTestData.Doc("""{"Reservations":[{"Instances":[{"InstanceId":"i-0123456789abcdef0"}]}]}""", "us-east-1/i.json"),
            CloudTestData.Doc("""{"Addresses":[{"AllocationId":"eipalloc-0123456789abcdef0","PublicIp":"192.0.2.1","InstanceId":"i-0123456789abcdef0"}]}""", "us-east-1/a.json"),
            CloudTestData.Doc("""{"NetworkInterfaces":[{"NetworkInterfaceId":"eni-0123456789abcdef0","Attachment":{"InstanceId":"i-0123456789abcdef0"}}]}""", "us-east-1/n.json"),
            CloudTestData.Doc("""{"Volumes":[{"VolumeId":"vol-0123456789abcdef0"}]}""", "us-east-1/v.json"),
            CloudTestData.Doc("""{"Snapshots":[{"SnapshotId":"snap-0123456789abcdef0","VolumeId":"vol-0123456789abcdef0"}]}""", "us-east-1/s.json"),
        }, "111122223333");
        string Type(string id) => r.Snapshot.Resources.Single(x => x.Id == id).Type;
        r.Snapshot.Relations.Select(x => (Type(x.FromId), Type(x.ToId))).Should().BeEquivalentTo(new[]
            { ("Elastic IP", "EC2 instance"), ("Network interface", "EC2 instance"), ("EBS snapshot", "EBS volume") });
    }

    [Theory]
    [InlineData("""{"StringEquals":{"aws:PrincipalOrgID":"o-1"}}""", true)]
    [InlineData("{}", false)]
    public void Trust_with_a_condition_says_so(string condition, bool shown)
    {
        var r = AwsConfigParser.Parse(new[] { CloudTestData.Doc($$$"""{"Roles":[{"RoleName":"r","Arn":"arn:aws:iam::111122223333:role/r","AssumeRolePolicyDocument":{"Statement":[{"Effect":"Allow","Principal":"*","Condition":{{{condition}}}}]}}]}""") }, null);
        Of(r, "IAM role").Single().Facts.Single(f => f.Label == "Can be used by").Value.Should().Be("Anyone, from any AWS account" + (shown ? " (with conditions)" : ""));
    }

    [Fact]
    public void Files_that_disagree_about_a_resource_are_named()
    {
        static AwsDocument Sg(string range, string path, string created = "2026-01-01T00:00:00Z") => CloudTestData.Doc($$"""{"SecurityGroups":[{"GroupId":"sg-1","Created":"{{created}}","Tags":[{"Key":"a","Value":"1"}],"IpPermissions":[{"IpRanges":[{"CidrIp":"{{range}}"}]}]}]}""", path);
        AwsParseResult Parse(params AwsDocument[] d) => AwsConfigParser.Parse(d, "111122223333");
        var sg = Of(Parse(Sg("10.0.0.0/8", "2026-01/sg.json"), Sg("0.0.0.0/0", "2026-06/sg.json")), "Security group").Single();
        sg.Json.ToJsonString().Should().Contain("10.0.0.0/8").And.NotContain("0.0.0.0/0");
        sg.Facts.Should().ContainSingle(f => f.Label == "Files disagree").Which.Value.Should().Contain("2026-01/sg.json").And.Contain("2026-06/sg.json");
        Of(Parse(Sg("10.0.0.0/8", "a.json"), Sg("10.0.0.0/8", "b.json", "2026-01-01T00:00:00+00:00")), "Security group").Single()
            .Facts.Should().NotContain(f => f.Label == "Files disagree", "the same time written in two ways is the same");
        Demo.Snapshot.Resources.Where(x => x.Facts.Any(f => f.Label == "Files disagree")).Select(x => x.Name).Should()
            .BeEquivalentTo(new[] { "bad_role", "exfiller", "level1", "level3" }, "their iam-get-role files have other trust policies than the account's list");
    }
}
