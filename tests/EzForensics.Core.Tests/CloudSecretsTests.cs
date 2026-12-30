using System.Text.Json.Nodes;
using EzForensics.Core.Archives;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.Core.Tests;

/// <summary>What is hidden and what stays, in the shapes AWS uses. The CSVs can go to an online AI model.</summary>
public sealed class CloudSecretsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ezsecret").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>Every S3CRET must be gone; every KEEP must stay.</summary>
    public static TheoryData<string> Hidden => new()
    {
        """{"environmentVariables":{"DB_PASS":"S3CRET","PLAIN":"S3CRET"}}""",                                             // Amplify
        """{"SourceConfiguration":{"ImageRepository":{"ImageConfiguration":{"RuntimeEnvironmentVariables":{"A":"S3CRET"}}}}}""",   // App Runner
        """{"environmentVariablesOverride":[{"name":"KEEP","value":"S3CRET","type":"PLAINTEXT"}]}""",                     // CodeBuild
        """{"environment":{"image":"KEEP","environmentVariables":[{"name":"KEEP","value":"S3CRET"}]}}""",
        """{"environment":["DB=S3CRET"]}""",
        """{"optionSettings":[{"namespace":"aws:elasticbeanstalk:application:environment","optionName":"KEEP","value":"S3CRET"},{"namespace":"aws:rds:dbinstance","optionName":"DBPassword","value":"S3CRET"},{"namespace":"aws:rds:dbinstance","optionName":"DBUser","value":"KEEP"}]}""",
        """{"defaultArguments":{"--conn":"S3CRET","--key":"S3CRET"}}""",                                                  // Glue
        """{"Parameters":[{"ParameterKey":"KEEP","ParameterValue":"S3CRET","ResolvedValue":"S3CRET"}]}""",
        """{"Options":{"TunnelOptions":[{"OutsideIpAddress":"KEEP","PreSharedKey":"S3CRET"}]},"CustomerGatewayConfiguration":"<pre_shared_key>S3CRET</pre_shared_key>"}""",
        """{"ServicePassword":"S3CRET","UserName":"KEEP"}""",
        """{"masterUserPassword":"S3CRET","dbMasterPassword":"S3CRET","MASTER_PASSWORD":"S3CRET","admin-password":"S3CRET","adminpassword":"S3CRET","password1":"S3CRET"}""",
        """{"oauthToken":"S3CRET","GitHubToken":"S3CRET","api_key":"S3CRET","apiKey":"S3CRET","x-api-key":"S3CRET","SSHPrivateKey":"S3CRET","clientSecret":"S3CRET","DB_PWD":"S3CRET","passphrase":"S3CRET"}""",
        """{"password":12345678,"x":"S3CRE","credentials":{"username":"KEEP","password":"S3CRET"}}""",
        """{"Tags":[{"Key":"db-password","Value":"S3CRET"},{"Key":"Name","Value":"KEEP"}]}""",
        """{"tags":{"password":"S3CRET","team":"KEEP"}}""",
        """{"containerDefinitions":[{"command":["KEEP","--db-password","S3CRET","--token=S3CRET"]}]}""",
        """{"Command":"curl -H 'Authorization: Bearer S3CRET' KEEP; run password=ab&S3CRET KEEP","Url":"https://h/?token=S3CRET&x=KEEP"}""",
        """{"Description":"KEEP password=S3CRET and postgres://admin:S3CRET@db.example.com/x"}""",
        """{"Settings":"{\"password\":\"S3CRET\",\"host\":\"KEEP\"}"}""",
        """{"Passwords":["S3CRET"],"secrets":["S3CRET"]}""",
        """{"stageVariables":{"url":"S3CRET"}}""",
        """{"Description":"app.db.password:S3CRET password=[S3CRET","app.db.password":"S3CRET","api.example.com:password":"S3CRET"}""",
    };

    /// <summary>What an investigator needs to identify things: nothing here may change.</summary>
    public static TheoryData<string> Shown => new()
    {
        """{"KeyName":"web-key","KeyPairId":"key-0123456789abcdef0","KmsKeyId":"1234abcd-12ab-34cd-56ef-1234567890ab","KMSMasterKeyID":"alias/aws/sns"}""",
        """{"AccessKeyId":"AKIAIOSFODNN7EXAMPLE","accessKey":{"accessKeyId":"AKIAIOSFODNN7EXAMPLE","status":"Active","userName":"ann"}}""",
        """{"accessKey":"ASIAIOSFODNN7EXAMPLE"}""",
        """{"SecretARN":"arn:aws:secretsmanager:us-east-1:111122223333:secret:prod/db-AbCdEf","SecretName":"prod/db","secretId":"prod/db","SecretVersionsToStages":{"a1":["AWSCURRENT"]}}""",
        """{"MasterUserSecret":{"SecretArn":"arn:aws:secretsmanager:us-east-1:111122223333:secret:rds-1","SecretStatus":"active","KmsKeyId":"alias/x"}}""",
        """{"secrets":[{"name":"DB_PASSWORD","valueFrom":"arn:aws:ssm:us-east-1:111122223333:parameter/db"}]}""",
        """{"PasswordLastUsed":"2026-01-01T00:00:00Z","PasswordEnabled":true,"password_last_changed":"2026-01-01","PasswordResetRequired":false,"HasPassword":true}""",
        """{"PasswordPolicy":{"MinimumPasswordLength":14,"MaxPasswordAge":90,"PasswordReusePrevention":24,"RequireSymbols":true}}""",
        """{"MetadataOptions":{"HttpTokens":"required"},"ClientToken":"","clientToken":"abc","NextToken":"n"}""",
        """{"environment":{"type":"LINUX_CONTAINER","image":"aws/codebuild/standard:7.0","environmentVariables":[]}}""",
        """{"AssumeRolePolicyDocument":"{\"Statement\":[{\"Action\":\"secretsmanager:GetSecretValue\",\"Resource\":\"arn:aws:secretsmanager:us-east-1:111122223333:secret:prod/db\"}]}"}""",
        """{"Description":"Rotates the password. See https://example.com:8080/a@b","Compass":"north","Tokenizer":"x","SSHPublicKeyId":"APKA1"}""",
        """{"Condition":{"StringLike":{"token.actions.githubusercontent.com:sub":"repo:evil/*:*","token.actions.githubusercontent.com:aud":"sts.amazonaws.com"}}}""",
        """{"policyDocument":"{\"Condition\":{\"StringLike\":{\"token.actions.githubusercontent.com:sub\":\"repo:evil/*:*\"}}}"}""",
        """{"Description":"HTTP token: optional, password: Enabled."}""",
    };

    [Theory, MemberData(nameof(Hidden))]
    public void Secret_shapes_are_hidden(string json)
    {
        var node = JsonNode.Parse(json)!;
        var r = CloudSecrets.Redact(node).ToJsonString();
        r.Should().NotContain("S3CRET").And.NotContain("12345678").And.Contain("hidden");
        if (json.Contains("KEEP")) System.Text.RegularExpressions.Regex.Matches(r, "KEEP").Count.Should().Be(System.Text.RegularExpressions.Regex.Matches(json, "KEEP").Count, r);
        CloudSecrets.HasHidden(CloudSecrets.Redact(node)).Should().BeTrue();
        CloudSecrets.Redact(CloudSecrets.Redact(node)).ToJsonString().Should().Be(r);
    }

    [Theory, MemberData(nameof(Shown))]
    public void Identifying_values_stay(string json)
    {
        var node = JsonNode.Parse(json)!;
        CloudSecrets.Redact(node).ToJsonString().Should().Be(node.ToJsonString());
        CloudSecrets.HasHidden(node).Should().BeFalse();
    }

    [Fact]
    public void A_crafted_text_does_not_stall()
    {
        var text = string.Concat(Enumerable.Repeat("password=[ ", 1_500_000));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        CloudSecrets.RedactText(text);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Both_tables_hide_and_keep_the_same()
    {
        var src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName;
        var caseDir = Directory.CreateDirectory(Path.Combine(_root, "Case")).FullName;
        var all = Hidden.Concat(Shown).Select(x => (string)((object[])x)[0]).ToList();
        File.WriteAllText(Path.Combine(src, "apps.json"), new JsonObject { ["Functions"] = new JsonArray(all.Select((j, i) =>
        {
            var o = (JsonObject)JsonNode.Parse(j)!;
            o["FunctionName"] = "f" + i;
            o["FunctionArn"] = "arn:aws:lambda:us-east-1:111122223333:function:f" + i;
            return (JsonNode)o;
        }).ToArray()) }.ToJsonString());
        File.WriteAllText(Path.Combine(src, "log.json"), new JsonObject { ["Records"] = new JsonArray(all.Select((j, i) => (JsonNode)new JsonObject
            { ["eventVersion"] = "1", ["eventID"] = "e" + i, ["eventName"] = "X", ["requestParameters"] = JsonNode.Parse(j) }).ToArray()) }.ToJsonString());

        var q = new JobQueue(new FakeLocator(null), 1, TimeSpan.FromMinutes(1));
        var job = q.Enqueue(CloudImport.CreateJob(await CloudImport.InspectAsync(src, null, default), "Prod", caseDir), caseDir);
        await job.Recorded.WaitAsync(TimeSpan.FromMinutes(1));
        job.State.Should().Be(JobState.Succeeded, job.StatusReason);
        foreach (var name in new[] { "Resources.csv", "Activity.csv" })
        {
            var csv = File.ReadAllText(Path.Combine(caseDir, "Prod", "Cloud", name));
            csv.Should().NotContain("S3CRET", name).And.NotContain("12345678,");
            foreach (var kept in new[] { "web-key", "AKIAIOSFODNN7EXAMPLE", "ASIAIOSFODNN7EXAMPLE", "secret:prod/db-AbCdEf", "alias/aws/sns", "2026-01-01T00:00:00Z", "LINUX_CONTAINER", "KEEP" })
                csv.Should().Contain(kept, name);
        }
    }
}
