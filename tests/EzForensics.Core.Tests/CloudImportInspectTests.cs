using System.IO.Compression;
using System.Text;
using EzForensics.Core.Cloud;
using EzForensics.Core.Cloud.Aws;
using FluentAssertions;

namespace EzForensics.Core.Tests;

public sealed class CloudImportInspectTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ezcloudin").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Put(string name, string text) { var p = Path.Combine(_dir, name); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); return p; }
    private const string Vpc = """{"Vpcs":[{"VpcId":"vpc-1"}]}""";
    private static async Task<List<T>> All<T>(IAsyncEnumerable<T> s) { var l = new List<T>(); await foreach (var x in s) l.Add(x); return l; }
    private static async Task<List<CloudEvent>> Events(string file, CloudSnapshot s)
    {
        await using var f = File.OpenRead(file);
        return await All(CloudTrailReader.ReadAsync(f, Path.GetFileName(file), new AwsLinker(s), default));
    }
    private static string LogFile => Path.Combine(CloudTestData.Synthetic, "logs", "events.json");

    [Fact]
    public async Task Public_samples_are_recognised()
    {
        var p = await CloudImport.InspectAsync(CloudTestData.Aws, null, default);
        p.LogFiles.Should().Be(37);
        p.CheckFiles.Should().Be(1);
        p.Snapshot.Resources.Should().NotBeEmpty();
        p.Skipped.Should().OnlyContain(s => s.Path.EndsWith("LICENSE") || s.Path.EndsWith(".md") || s.Path.EndsWith(".csv") || s.Path.EndsWith("NOTICE") || s.Path.Contains("last-accessed") || s.Path.EndsWith("app-demo.json"),   // renamed when downloaded, so its name no longer says whose it is
            string.Join("\n", p.Skipped));
    }

    [Fact]
    public async Task Only_files_that_are_used_count_towards_the_total_limit()
    {
        var big = new string('x', 600_000);
        for (int i = 0; i < 4; i++) Put($"a{i}.json", $$"""{"notes":["{{big}}"]}""");
        Put("b.json", Vpc);
        Put("c.json", $$"""{"Vpcs":[{"VpcId":"vpc-2","Note":"{{big}}"}]}""");
        Put("d.json", $$"""{"Vpcs":[{"VpcId":"vpc-3","Note":"{{big}}"}]}""");
        var p = await CloudImport.InspectAsync(_dir, "111122223333", default, 1 << 20);
        p.Snapshot.Resources.Where(r => r.Type == "VPC").Select(r => r.NativeId).Should().BeEquivalentTo("vpc-1", "vpc-2");
        p.Files.Select(f => f.RelPath).Should().BeEquivalentTo("b.json", "c.json");
        p.Skipped.Single(s => s.Path == "d.json").Reason.Should().Contain("larger than 1 MB together");
        p.Skipped.Should().HaveCount(5);
    }

    [Fact]
    public async Task All_stratus_events_are_read()
    {
        int n = 0;
        foreach (var f in Directory.GetFiles(Path.Combine(CloudTestData.Aws, "stratus-logs"), "*.json")) n += (await Events(f, CloudSnapshot.Empty)).Count;
        n.Should().Be(311);
    }

    [Fact]
    public async Task Gzip_reads_like_plain()
    {
        var gz = Path.Combine(_dir, "e.json.gz");
        await using (var o = new GZipStream(File.Create(gz), CompressionLevel.Fastest)) await o.WriteAsync(File.ReadAllBytes(LogFile));
        var p = await CloudImport.InspectAsync(_dir, null, default);
        p.LogFiles.Should().Be(1);
        await using var s = CloudFiles.Open(gz);
        (await All(CloudTrailReader.ReadAsync(s, "e.json.gz", new AwsLinker(CloudSnapshot.Empty), default))).Should().HaveCount(5);
    }

    [Fact]
    public async Task Events_link_by_arn_and_by_id_in_the_same_region()
    {
        var snap = CloudTestData.DemoSnapshot();
        var e = await Events(LogFile, snap);
        string[] Names(int i) => e[i].ResourceIds.Select(id => snap.Resources.Single(r => r.Id == id).Name).ToArray();
        Names(0).Should().BeEquivalentTo("USER", "cloudmapper_demo");
        Names(1).Should().BeEquivalentTo("USER", "Web1");
        Names(2).Should().Equal("USER");
        Names(3).Should().BeEquivalentTo("USER", "invpclambda");
        e[3].Request.Should().NotContain("S3CRET").And.Contain("DB");
        e[4].Error.Should().Be("AccessDenied");
        e[0].Time.Should().Be(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        e[0].Actor.Should().Be("USER");
    }

    [Fact]
    public async Task Lookup_events_output_is_read()
    {
        var inner = """{\"eventVersion\":\"1\",\"eventID\":\"x\",\"eventName\":\"A\",\"eventTime\":\"2026-01-01T00:00:00Z\"}""";
        var f = Put("l.json", $$"""{"Events":[{"EventId":"x","CloudTrailEvent":"{{inner}}"}]}""");
        (await CloudImport.InspectAsync(_dir, null, default)).LogFiles.Should().Be(1);
        (await Events(f, CloudSnapshot.Empty)).Single().Name.Should().Be("A");
    }

    [Fact]
    public async Task Prowler_failed_checks_are_read_and_linked()
    {
        var snap = CloudTestData.DemoSnapshot();
        await using var f = File.OpenRead(Path.Combine(CloudTestData.Synthetic, "prowler", "checks.ocsf.json"));
        var c = await All(OcsfChecks.ReadAsync(f, "checks.ocsf.json", new AwsLinker(snap), default));
        c.Select(x => x.CheckId).Should().Equal("s3_bucket_public_access", "ec2_securitygroup_open", "iam_root_keys");
        c.Select(x => snap.Resources.Single(r => r.Id == x.ResourceId).Type).Should().Equal("S3 bucket", "Security group", "AWS account");
        c[0].Should().Match<CloudCheck>(x => x.Severity == "Critical" && x.Fix.StartsWith("Fix") && x.Meaning.StartsWith("Risk") && x.Title.StartsWith("S3"));
    }

    [Fact]
    public async Task Bad_files_are_skipped_with_a_reason_and_the_rest_import()
    {
        Put("good.json", Vpc);
        Put("cut.json", Vpc[..^4]);
        Put("deep.json", new string('[', 10_000) + new string(']', 10_000));
        Put("deepobj.json", "{\"Vpcs\":" + string.Concat(Enumerable.Repeat("[", 5000)) + string.Concat(Enumerable.Repeat("]", 5000)) + "}");
        Put("empty.json", "");
        Put("photo.jpg", "\u0001\u0002");
        var p = await CloudImport.InspectAsync(_dir, "111122223333", default);
        p.Snapshot.Resources.Should().Contain(r => r.Type == "VPC");
        p.Skipped.Select(s => s.Path).Should().BeEquivalentTo("cut.json", "deep.json", "deepobj.json", "empty.json", "photo.jpg");
        p.Skipped.Should().OnlyContain(s => s.Reason.Length > 5);
    }

    [Fact]
    public async Task Thousands_of_unrelated_files_are_listed_and_it_finishes()
    {
        for (int i = 0; i < 5000; i++) Put($"a/{i}.json", """{"hello":"world","n":[1,2]}""");
        Put("vpcs.json", Vpc);
        var p = await CloudImport.InspectAsync(_dir, "111122223333", default).WaitAsync(TimeSpan.FromSeconds(60));
        p.Skipped.Should().HaveCount(5000);
        p.Snapshot.Resources.Should().Contain(r => r.Type == "VPC");
    }

    [Fact]
    public async Task Huge_single_line_file_is_skipped_quickly()
    {
        var path = Path.Combine(_dir, "big.json");
        await using (var f = File.Create(path))
        {
            f.Write("{\"Vpcs\":[\""u8);
            var block = Encoding.ASCII.GetBytes(new string('x', 1 << 20));
            for (int i = 0; i < 300; i++) f.Write(block);
            f.Write("\"]}"u8);
        }
        var before = GC.GetTotalAllocatedBytes();
        var p = await CloudImport.InspectAsync(_dir, null, default).WaitAsync(TimeSpan.FromSeconds(30));
        p.Skipped.Should().ContainSingle().Which.Reason.Should().Contain("large");
        (GC.GetTotalAllocatedBytes() - before).Should().BeLessThan(150_000_000);
    }

    [Fact]
    public async Task Gzip_bomb_is_refused()
    {
        var path = Path.Combine(_dir, "bomb.json.gz");
        await using (var g = new GZipStream(File.Create(path), CompressionLevel.Fastest))
        {
            g.Write("{\"Records\":[{\"eventVersion\":\"1\",\"eventName\":\""u8);
            var block = new byte[1 << 20]; Array.Fill(block, (byte)'x');
            for (int i = 0; i < 400; i++) g.Write(block);
        }
        await using var s = CloudFiles.Open(path);
        var act = async () => await All(CloudTrailReader.ReadAsync(s, "bomb", new AwsLinker(CloudSnapshot.Empty), default));
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task Cut_off_log_keeps_what_came_before()
    {
        var text = File.ReadAllText(LogFile);
        await using var s = new MemoryStream(Encoding.UTF8.GetBytes(text[..(text.Length * 3 / 4)]));
        var got = new List<CloudEvent>();
        var act = async () => { await foreach (var e in CloudTrailReader.ReadAsync(s, "x", new AwsLinker(CloudSnapshot.Empty), default)) got.Add(e); };
        await act.Should().ThrowAsync<InvalidDataException>();
        got.Should().HaveCountGreaterThan(1);
    }

    [Fact]
    public async Task Link_to_outside_is_not_followed()
    {
        var outside = Directory.CreateTempSubdirectory("ezout").FullName;
        try
        {
            File.WriteAllText(Path.Combine(outside, "v.json"), Vpc);
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(_dir, "link")}\" \"{outside}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var pr = System.Diagnostics.Process.Start(psi)!) { await pr.WaitForExitAsync(); pr.ExitCode.Should().Be(0); }
            var p = await CloudImport.InspectAsync(_dir, "111122223333", default);
            p.Snapshot.Resources.Should().BeEmpty();
            p.Skipped.Should().ContainSingle(s => s.Path == "link");
        }
        finally { Directory.Delete(Path.Combine(_dir, "link")); Directory.Delete(outside, true); }
    }

    [Fact]
    public async Task Account_is_asked_for_only_when_unknown()
    {
        Put("v.json", Vpc);
        (await CloudImport.InspectAsync(_dir, null, default)).AccountNeeded.Should().BeTrue();
        (await CloudImport.InspectAsync(_dir, "111122223333", default)).AccountNeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Unrelated_json_with_an_empty_list_is_skipped()
    {
        Put("settings.json", """{"plugins":[],"theme":"dark"}""");
        Put("none.json", """{"Vpcs":[]}""");
        var p = await CloudImport.InspectAsync(_dir, null, default);
        p.Skipped.Select(s => s.Path).Should().Equal("settings.json");
    }

    [Fact]
    public async Task Bucket_event_links_when_the_buckets_region_is_unknown()
    {
        var snap = AwsConfigParser.Parse(new[] { CloudTestData.Doc("""{"Buckets":[{"Name":"cloudmapper_demo"}]}""") }, "123456789012").Snapshot;
        snap.Resources.Should().Contain(r => r.Type == "S3 bucket" && r.Region == "Unknown");
        (await Events(LogFile, snap))[0].ResourceIds.Should().Equal("arn:aws:s3:::cloudmapper_demo");
    }

    private const string Acc = "111122223333";
    private static CloudSnapshot Snap(string? account, params (string Path, string Json)[] docs) =>
        AwsConfigParser.Parse(docs.Select(d => CloudTestData.Doc(d.Json, d.Path)).ToArray(), account).Snapshot;

    [Fact]
    public async Task Made_ids_link_to_a_resource_of_unknown_region_and_names_do_not()
    {
        const string Sg = "sg-0123456789abcdef0", Arn = "arn:aws:ec2:us-east-1:111122223333:security-group/" + Sg;
        const string Groups = """{"SecurityGroups":[{"GroupId":"sg-0123456789abcdef0"}]}""";
        const string Elb = """{"LoadBalancerDescriptions":[{"LoadBalancerName":"web-20240101"}]}""";   // a name that looks like a made ID
        var one = Snap(Acc, ("sg.json", Groups), ("elb.json", Elb));
        var id = one.Resources.Single(r => r.Type == "Security group").Id;
        var linker = new AwsLinker(one);
        linker.Find(Sg, null, Acc, "us-east-1").Should().Be(id);
        linker.Find(Arn, null, Acc, "us-east-1").Should().Be(id);
        linker.Find(Sg, null, "444455556666", "us-east-1").Should().BeNull("another account");
        linker.Find("web-20240101", null, Acc, "us-east-1").Should().BeNull();
        linker.Find("web-20240101", "Load balancer", Acc, "us-east-1").Should().BeNull();

        new AwsLinker(Snap(Acc, ("sg.json", Groups), ("eu-west-1/sg.json", Groups))).Find(Sg, null, Acc, "us-east-1").Should().BeNull("two resources could be meant");

        var f = Put("log.json", """{"Records":[{"eventVersion":"1","eventName":"AuthorizeSecurityGroupIngress","eventSource":"ec2.amazonaws.com","awsRegion":"us-east-1","recipientAccountId":"111122223333","requestParameters":{"groupId":"sg-0123456789abcdef0"}}]}""");
        (await Events(f, one)).Single().ResourceIds.Should().Equal(id);
    }

    [Fact]
    public void An_access_point_does_not_link_to_a_bucket_of_that_name()
    {
        var linker = new AwsLinker(Snap(Acc, ("b.json", """{"Buckets":[{"Name":"accesspoint"}]}""")));
        linker.Find("arn:aws:s3:us-east-1:111122223333:accesspoint/ap", null, Acc, "us-east-1").Should().BeNull();
        linker.Find("arn:aws:s3:::accesspoint/key", null, Acc, "us-east-1").Should().Be("arn:aws:s3:::accesspoint");
    }

    [Fact]
    public async Task An_event_links_to_the_access_key_that_made_it()
    {
        var s = Snap(null, ("k.json", """{"AccessKeyMetadata":[{"UserName":"ann","AccessKeyId":"AKIAIOSFODNN7EXAMPLE"},{"UserName":"ann","AccessKeyId":"AKIAI44QH8DHBEXAMPLE"}]}"""), (Acc + "/u.json", """{"Users":[{"UserName":"ann","Arn":"arn:aws:iam::111122223333:user/ann"}]}"""));
        // the call was made in another account: the key still belongs to its own
        var f = Put("log.json", """{"Records":[{"eventVersion":"1","eventName":"GetObject","eventSource":"s3.amazonaws.com","awsRegion":"us-east-1","recipientAccountId":"444455556666","userIdentity":{"type":"IAMUser","accountId":"111122223333","arn":"arn:aws:iam::111122223333:user/ann","accessKeyId":"AKIAI44QH8DHBEXAMPLE"}}]}""");
        (await Events(f, s)).Single().ResourceIds.Select(id => s.Resources.Single(r => r.Id == id).NativeId).Should().Equal("ann", "AKIAI44QH8DHBEXAMPLE");
    }

    [Theory]
    [InlineData("""{"Events":[]}""")]
    [InlineData("""{"Records":[]}""")]
    [InlineData("""{"Events":[],"NextToken":"x"}""")]
    public async Task An_empty_log_answer_is_a_log(string json)
    {
        Put("events.json", json);
        var p = await CloudImport.InspectAsync(_dir, null, default);
        p.Files.Should().ContainSingle().Which.Kind.Should().Be(CloudFileKind.Log);
        p.Skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_list_that_is_not_from_a_cloud_is_skipped()
    {
        Put("a.json", """{"plugins":[]}""");
        (await CloudImport.InspectAsync(_dir, null, default)).Skipped.Should().ContainSingle();
    }

    [Fact]
    public async Task Entries_without_their_own_id_are_listed_as_skipped()
    {
        Put("x.json", """{"Vpcs":[{"VpcId":"vpc-1"}],"FlowLogs":[{"DeliverLogsPermissionArn":"arn:aws:iam::111122223333:role/flow"}]}""");
        Put("y.json", """{"Things":[{"ServiceRoleArn":"arn:aws:iam::111122223333:role/flow"},{"ServiceRoleArn":"arn:aws:iam::111122223333:role/flow"}]}""");
        var p = await CloudImport.InspectAsync(_dir, Acc, default);
        p.Files.Select(f => f.RelPath).Should().Equal("x.json");
        p.Snapshot.Resources.Select(r => r.Type).Should().BeEquivalentTo("AWS account", "VPC");
        p.Skipped.Select(s => s.Path).Should().BeEquivalentTo("x.json", "y.json");
        p.Skipped.Single(s => s.Path == "x.json").Reason.Should().Contain("FlowLogs").And.Contain("1");
        p.Skipped.Single(s => s.Path == "y.json").Reason.Should().Contain("Things").And.Contain("2");
    }

    [Fact]
    public async Task A_check_keeps_the_reason_it_failed()
    {
        var f = Put("c.json", """[{"status_code":"FAIL","severity":"High","message":"m","status_detail":"Port 22 is open to 0.0.0.0/0. DB_PASSWORD=S3CRET","risk_details":"Risk","finding_info":{"title":"T"},"cloud":{"account":{"uid":"111122223333"}},"resources":[{"uid":"u"}]}]""");
        await using var s = File.OpenRead(f);
        var c = (await All(OcsfChecks.ReadAsync(s, "c.json", new AwsLinker(CloudSnapshot.Empty), default))).Single();
        c.Meaning.Should().Be("Risk");
        c.ToString().Should().Contain("Port 22 is open to 0.0.0.0/0").And.NotContain("S3CRET");
    }
}

/// <summary>Alone: it measures the memory of the whole process, other tests' included.</summary>
[CollectionDefinition("ProcessMemory", DisableParallelization = true)]
[Collection("ProcessMemory")]
public class CloudLogMemoryTests
{
    [Fact]
    public async Task Two_hundred_thousand_events_stream()
    {
        using var tmp = new TempDir();
        var path = Path.Combine(tmp.Path, "many.json");
        await using (var w = new StreamWriter(path))
        {
            w.Write("{\"Records\":[");
            var pad = new string('v', 200);
            for (int i = 0; i < 200_000; i++) w.Write((i > 0 ? "," : "") + "{\"eventVersion\":\"1\",\"eventID\":\"" + i + "\",\"eventName\":\"GetObject\",\"eventTime\":\"2026-01-01T00:00:00Z\",\"userIdentity\":{\"type\":\"Root\"},\"requestParameters\":{\"k\":\"" + pad + "\"}}");
            w.Write("]}");
        }
        await using var f = File.OpenRead(path);
        long n = 0, peak = 0, start = GC.GetTotalMemory(true);
        await foreach (var e in CloudTrailReader.ReadAsync(f, "many", new AwsLinker(CloudSnapshot.Empty), default))
            if (++n % 50_000 == 0) peak = Math.Max(peak, GC.GetTotalMemory(true) - start);
        n.Should().Be(200_000);
        peak.Should().BeLessThan(20_000_000, "events are not kept");
    }
}
