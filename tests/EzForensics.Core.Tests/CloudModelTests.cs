using System.Text.Json.Nodes;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud;
using FluentAssertions;

namespace EzForensics.Core.Tests;

public sealed class CloudModelTests : IDisposable
{
    private readonly string _case = Directory.CreateTempSubdirectory("ezcloud").FullName;
    public void Dispose() => Directory.Delete(_case, true);

    private static CloudResource Res(string region = "us-east-1", string? arn = null, string json = "{}") => new()
    {
        Provider = "AWS", Account = "123456789012", Region = region, Service = CloudServices.Compute, Type = "EC2 instance",
        NativeId = "i-1", Arn = arn, Name = "Web1", Json = (JsonObject)JsonNode.Parse(json)!,
    };

    [Fact]
    public void Identity_is_the_arn_when_there_is_one() =>
        Res(arn: "arn:aws:s3:::b").Id.Should().Be("arn:aws:s3:::b");

    [Fact]
    public void Identity_without_arn_keeps_regions_apart()
    {
        Res("us-east-1").Id.Should().Be(Res("us-east-1").Id);
        Res("us-east-1").Id.Should().NotBe(Res("eu-west-1").Id);
    }

    [Theory]
    [InlineData("a/b:c*?", null)]
    [InlineData("CON", null)]
    [InlineData("logs", null)]
    [InlineData("_Case", null)]
    [InlineData("Network", null)]
    [InlineData("  ", null)]
    [InlineData("..", null)]
    [InlineData(".hidden", null)]
    [InlineData("Prod AWS", "Prod AWS")]
    public void Profile_name_is_always_a_usable_folder(string wanted, string? expected)
    {
        var name = CloudPaths.UniqueProfileName(_case, wanted);
        if (expected != null) name.Should().Be(expected);
        name.Should().NotBeNullOrWhiteSpace().And.NotStartWith(".");
        CaseIndex.CaseLevelFolders.Should().NotContain(name);
        CaseIndex.IsKnownCategory(name).Should().BeFalse();
        CaseIndex.IsCaseWideFolder(name).Should().BeFalse();
        var dir = Directory.CreateDirectory(Path.Combine(_case, name));
        dir.Parent!.FullName.Should().Be(_case);
        dir.Name.Should().Be(name);
    }

    [Fact]
    public void Used_name_gets_a_number()
    {
        Directory.CreateDirectory(Path.Combine(_case, "Prod"));
        CloudPaths.UniqueProfileName(_case, "Prod").Should().Be("Prod 2");
        Directory.CreateDirectory(Path.Combine(_case, "Prod 2"));
        CloudPaths.UniqueProfileName(_case, "prod").Should().Be("prod 3");
    }

    [Fact]
    public void Long_name_is_shortened() => CloudPaths.UniqueProfileName(_case, new string('x', 200)).Length.Should().BeLessThanOrEqualTo(60);

    [Fact]
    public void Only_a_profiles_raw_folder_is_raw()
    {
        CloudPaths.IsRaw(@"C:\Case\Prod\Cloud\raw\iam.json").Should().BeTrue();
        CloudPaths.IsRaw("Prod/cloud/RAW/sub/x.csv").Should().BeTrue();
        CloudPaths.IsRaw(@"C:\Case\Prod\Cloud\raw").Should().BeTrue();
        CloudPaths.IsRaw(@"C:\Case\Prod\Cloud\Resources.csv").Should().BeFalse();
        CloudPaths.IsRaw(@"C:\Case\raw\x.csv").Should().BeFalse();
    }

    [Theory]
    [InlineData("""{"Environment":{"Variables":{"DB":"S3CRET"}}}""")]
    [InlineData("""{"environment":{"variables":{"DB":"S3CRET"}}}""")]
    [InlineData("""{"containerDefinitions":[{"environment":[{"name":"DB","value":"S3CRET"}]}]}""")]
    [InlineData("""{"overrides":{"containerOverrides":[{"environment":[{"name":"DB","value":"S3CRET"}]}]}}""")]
    [InlineData("""{"UserData":{"Value":"S3CRET"}}""")]
    [InlineData("""{"userData":"S3CRET"}""")]
    [InlineData("""{"Parameters":[{"ParameterKey":"DB","ParameterValue":"S3CRET"}]}""")]
    [InlineData("""{"Outputs":[{"OutputKey":"DB","OutputValue":"S3CRET"}]}""")]
    [InlineData("""{"Name":"DB","Type":"SecureString","Value":"S3CRET"}""")]
    [InlineData("""{"SecretString":"S3CRET","sessionToken":"S3CRET","SecretAccessKey":"S3CRET","masterUserPassword":"S3CRET"}""")]
    public void Secret_values_are_replaced_and_the_key_stays(string json)
    {
        var original = Res(json: json);
        var r = CloudSecrets.Redact(original);
        r.Json.ToJsonString().Should().NotContain("S3CRET").And.Contain("hidden");
        original.Json.ToJsonString().Should().Contain("S3CRET", "the input is not changed");
        CloudSecrets.HasHidden(r.Json).Should().BeTrue();
        if (json.Contains("DB")) r.Json.ToJsonString().Should().Contain("DB");
    }

    [Fact]
    public void Ordinary_values_stay()
    {
        const string json = """{"State":{"Name":"running"},"Tags":[{"Key":"Name","Value":"Web1"}],"Type":"network","Parameters":["a"]}""";
        CloudSecrets.Redact(Res(json: json)).Json.ToJsonString().Should().Be(JsonNode.Parse(json)!.ToJsonString());
        CloudSecrets.HasHidden(Res(json: json).Json).Should().BeFalse();
    }

    [Theory]
    [InlineData(@"P\Cloud\raw::$INDEX_ALLOCATION\x.csv")]
    [InlineData(@"P\Cloud:s:$DATA\raw\x.csv")]
    [InlineData("P/Cloud/raw./x.csv")]
    [InlineData("P/Cloud /raw /x.csv")]
    public void Other_spellings_of_raw_are_raw(string path) => CloudPaths.IsRaw(path).Should().BeTrue();
}
