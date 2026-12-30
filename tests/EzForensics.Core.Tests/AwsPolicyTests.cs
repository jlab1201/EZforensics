using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using EzForensics.Core.Cloud.Aws;
using FluentAssertions;

namespace EzForensics.Core.Tests;

public class AwsPolicyTests
{
    private static readonly ScanParts[] Choices = { new(false, false), new(true, false), new(false, true), new(true, true) };
    private static readonly ScanParts All = new(true, true);

    private static JsonArray Statements(ScanParts p) => (JsonArray)JsonNode.Parse(AwsPolicy.Json(p))!["Statement"]!;
    private static List<string> Actions(ScanParts p) => Statements(p).SelectMany(s => s!["Action"]!.AsArray().Select(a => (string)a!)).ToList();
    private static IEnumerable<AwsCall> Calls => AwsCollection.Resources.Append(AwsCollection.Identity).Append(AwsCollection.Regions).Append(AwsCollection.Events);

    [Fact]
    public void The_policy_has_exactly_the_actions_of_the_calls()
    {
        foreach (var p in Choices)
        {
            var expected = AwsCollection.Resources.Append(AwsCollection.Regions).Select(c => c.Action).ToHashSet();
            if (p.Activity) expected.Add(AwsCollection.Events.Action);
            if (p.Checks) expected.UnionWith(AwsPolicy.ProwlerActions.Append("apigateway:GET"));
            Actions(p).Should().OnlyHaveUniqueItems().And.BeEquivalentTo(expected, p.ToString());
        }
    }

    [Fact]
    public void Our_actions_have_no_wildcard_and_only_read() =>
        Calls.Should().OnlyContain(c => Regex.IsMatch(c.Action, "^[a-z0-9]+:(Get|List|Describe|Lookup)[A-Za-z0-9]*$"));

    [Fact]
    public void It_never_reads_a_secret_value() =>
        Actions(All).Should().NotContain(a => a == "secretsmanager:GetSecretValue" || a.StartsWith("ssm:GetParameter") || a == "kms:Decrypt" || a == "s3:GetObject");

    [Fact]
    public void Every_choice_is_under_6144_characters()
    {
        foreach (var p in Choices) AwsPolicy.Json(p).Count(c => !char.IsWhiteSpace(c)).Should().BeLessThan(6144, p.ToString());
    }

    [Fact]
    public void With_checks_it_adds_Prowlers_list_without_BatchImportFindings()
    {
        Actions(All).Should().Contain(new[] { "account:Get*", "bedrock:List*", "lambda:GetFunction*", "s3:GetAccountPublicAccessBlock", "wellarchitected:List*", "apigateway:GET" })
            .And.NotContain("securityhub:BatchImportFindings");
        var gateway = Statements(All).Single(s => (string)s!["Action"]![0]! == "apigateway:GET")!;
        gateway["Resource"]!.AsArray().Select(r => (string)r!).Should().Equal(
            "arn:*:apigateway:*::/restapis/*", "arn:*:apigateway:*::/apis/*", "arn:*:apigateway:*::/domainnames", "arn:*:apigateway:*::/domainnames/*");
        Actions(new(true, false)).Should().NotContain("account:Get*");
    }

    [Fact]
    public void The_script_creates_no_access_key()
    {
        foreach (var p in Choices)
        {
            var script = AwsPolicy.Script(p);
            script.Should().NotContain("create-access-key").And.NotContain("create-login-profile").And.NotContain("\r");
            script.Should().Contain(AwsPolicy.Json(p).ReplaceLineEndings("\n"));
            script.Contains("policy/SecurityAudit").Should().Be(p.Checks);
            script.Contains("policy/job-function/ViewOnlyAccess").Should().Be(p.Checks);
        }
    }

    [Fact]
    public void RemoveScript_undoes_everything_the_script_creates()
    {
        foreach (var p in Choices)
        {
            var remove = AwsPolicy.RemoveScript(p);
            var created = Regex.Matches(AwsPolicy.Script(p), "aws iam ([a-z-]+)").Select(m => m.Groups[1].Value).ToHashSet();
            created.Where(c => c.StartsWith("create") || c.StartsWith("attach")).Should().BeEquivalentTo("create-user", "create-policy", "create-policy-version", "attach-user-policy");
            remove.Should().Contain("delete-user ").And.Contain("delete-policy ").And.Contain("rm -f ezforensics-policy.json").And.NotContain("\r");
            // every policy attached to the user is detached, whatever was chosen when it was created
            remove.Should().Contain("list-attached-user-policies").And.Contain("detach-user-policy");
            remove.IndexOf("delete-access-key").Should().BePositive().And.BeLessThan(remove.IndexOf("delete-user "));
            remove.IndexOf("detach-user-policy").Should().BeLessThan(remove.IndexOf("delete-user "));
            Regex.Matches(remove, "--user-name (\\S+)").Should().OnlyContain(m => m.Groups[1].Value == "EzForensicsScan");
            remove.Should().Contain(":policy/EzForensicsScan");
        }
    }

    /// <summary>
    /// Stands in for AWS in CloudShell and keeps what IAM would: users\&lt;name&gt; (attached ARNs, a line each), keys\&lt;name&gt; and
    /// policies\&lt;name&gt;\&lt;version&gt;, "default" naming the version in use. It refuses what IAM refuses.
    /// </summary>
    private const string StandIn = """
        #!/bin/bash
        cd "$IAM_STATE" || exit 9
        echo "$1 $2" >> calls
        fail() { echo "An error occurred ($1)" >&2; exit 254; }
        while [ $# -gt 0 ]; do case "$1" in
          --user-name) USER="$2"; shift;; --policy-arn) ARN="$2"; shift;; --policy-name) NAME="$2"; shift;; --version-id) ID="$2"; shift;;
          --access-key-id) KEY="$2"; shift;; --policy-document) DOC="$OLDPWD/${2#file://}"; shift;; --query) QUERY="$2"; shift;; --output) shift;;
          --set-as-default) DEFAULT=1;; iam|sts) ;; -*) fail "Unknown $1";; *) DO="$1";;
        esac; shift; done
        case "$ARN" in arn:aws:iam::123456789012:policy/*) NAME="${ARN##*/}";; esac
        user() { [ -f "users/$USER" ] || fail NoSuchEntity; }
        policy() { [ -d "policies/$NAME" ] || fail NoSuchEntity; }
        versions() { ls "policies/$NAME" | grep '^v' | sort -V; }
        case "$DO" in
          get-caller-identity) echo 123456789012;;
          get-user) user; echo '{"User":{}}';;
          create-user) [ -f "users/$USER" ] && fail EntityAlreadyExists; touch "users/$USER";;
          delete-user) user; [ -s "users/$USER" ] || [ -s "keys/$USER" ] && fail DeleteConflict; rm "users/$USER";;
          list-access-keys) user; cat "keys/$USER" 2>/dev/null; true;;
          delete-access-key) sed -i "/^$KEY\$/d" "keys/$USER";;
          list-attached-user-policies) user; paste -s "users/$USER";;
          attach-user-policy) user; case "$ARN" in arn:aws:iam::aws:*) ;; *) policy;; esac; grep -qxF "$ARN" "users/$USER" || echo "$ARN" >> "users/$USER";;
          detach-user-policy) user; grep -qxF "$ARN" "users/$USER" || fail NoSuchEntity; grep -vxF "$ARN" "users/$USER" > t; mv t "users/$USER";;
          get-policy) policy; echo '{"Policy":{}}';;
          create-policy) [ -d "policies/$NAME" ] && fail EntityAlreadyExists; mkdir -p "policies/$NAME"; cp "$DOC" "policies/$NAME/v1"; echo v1 > "policies/$NAME/default";;
          list-policy-versions) policy; [ "$QUERY" = 'Versions[?IsDefaultVersion==`false`].VersionId' ] || fail "Query $QUERY"; versions | grep -vx "$(cat "policies/$NAME/default")" | paste -s;;
          delete-policy-version) policy; [ "$ID" = "$(cat "policies/$NAME/default")" ] && fail DeleteConflict; rm "policies/$NAME/$ID";;
          create-policy-version) policy; [ "$(versions | wc -l)" -ge 5 ] && fail LimitExceeded
            N="v$(( $(versions | tail -1 | tr -d v) + 1 ))"; cp "$DOC" "policies/$NAME/$N"; [ -n "$DEFAULT" ] && echo "$N" > "policies/$NAME/default"; true;;
          delete-policy) policy; [ "$(versions | wc -l)" -gt 1 ] && fail DeleteConflict; grep -rqxF "$ARN" users && fail DeleteConflict; rm -r "policies/$NAME";;
          *) fail "Unknown $DO";;
        esac
        """;

    /// <summary>Pastes a script into bash with the stand-in; returns what was printed.</summary>
    private static string Paste(string dir, string script)
    {
        var git = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(d => d.Trim('"')).First(d => File.Exists(Path.Combine(d, "git.exe")));
        // not the bash.exe of Windows, which starts WSL
        var bash = new DirectoryInfo(git).Parent!.FullName is var parent && File.Exists(Path.Combine(parent, "bin", "bash.exe")) ? Path.Combine(parent, "bin", "bash.exe")
            : Path.Combine(Path.GetDirectoryName(parent)!, "bin", "bash.exe");
        foreach (var d in new[] { "bin", "home", @"iam\users", @"iam\keys", @"iam\policies" }) Directory.CreateDirectory(Path.Combine(dir, d));
        File.WriteAllText(Path.Combine(dir, "bin", "aws"), StandIn.ReplaceLineEndings("\n"));
        File.WriteAllText(Path.Combine(dir, "paste.sh"), "export PATH=\"$(cygpath \"$BIN\"):$PATH\" IAM_STATE=\"$(cygpath \"$IAM_STATE\")\"\ncd \"$HERE\"\n" + script);
        var start = new System.Diagnostics.ProcessStartInfo(bash) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Path.Combine(dir, "paste.sh"));
        (start.Environment["BIN"], start.Environment["IAM_STATE"], start.Environment["HERE"]) = (Path.Combine(dir, "bin"), Path.Combine(dir, "iam"), Path.Combine(dir, "home"));
        using var p = System.Diagnostics.Process.Start(start)!;
        var errors = p.StandardError.ReadToEndAsync();
        var text = p.StandardOutput.ReadToEnd() + errors.Result;
        p.WaitForExit();
        return text;
    }

    [Fact]
    public void Pasting_the_script_again_ends_with_exactly_the_access_shown()
    {
        using var tmp = new TempDir();
        var iam = Path.Combine(tmp.Path, "iam");
        string[] Attached(string user) => File.ReadAllLines(Path.Combine(iam, "users", user));
        const string Ours = "arn:aws:iam::123456789012:policy/EzForensicsScan", Audit = "arn:aws:iam::aws:policy/SecurityAudit", View = "arn:aws:iam::aws:policy/job-function/ViewOnlyAccess";
        Directory.CreateDirectory(Path.Combine(iam, "users"));
        File.WriteAllText(Path.Combine(iam, "users", "someone"), Audit + "\n");

        var policy = Path.Combine(iam, "policies", "EzForensicsScan");
        void FillVersions() { for (int v = 2; v <= 5; v++) if (!File.Exists(Path.Combine(policy, "v" + v))) File.WriteAllText(Path.Combine(policy, "v" + v), "{}"); }
        foreach (var p in new[] { All, Choices[1], Choices[2] })
        {
            // a policy has at most 5 versions; the first paste finds nothing at all
            if (Directory.Exists(policy)) FillVersions();
            Paste(tmp.Path, AwsPolicy.Script(p)).Should().NotContain("error").And.NotContain("command not found");

            Attached("EzForensicsScan").Should().BeEquivalentTo(p.Checks ? new[] { Ours, Audit, View } : new[] { Ours }, p.ToString());
            var used = File.ReadAllText(Path.Combine(policy, "default")).Trim();
            File.ReadAllText(Path.Combine(policy, used)).Trim().Should().Be(AwsPolicy.Json(p).ReplaceLineEndings("\n"));
        }
        FillVersions();
        File.WriteAllText(Path.Combine(iam, "keys", "EzForensicsScan"), "AKIAMADEUP1\nAKIAMADEUP2\n");
        Paste(tmp.Path, AwsPolicy.RemoveScript(All)).Should().NotContain("error");

        Directory.GetFiles(Path.Combine(iam, "users")).Select(Path.GetFileName).Should().Equal("someone");
        Directory.GetDirectories(Path.Combine(iam, "policies")).Should().BeEmpty();
        Directory.GetFiles(Path.Combine(tmp.Path, "home")).Should().BeEmpty();
        Attached("someone").Should().Equal(Audit);
        File.ReadAllText(Path.Combine(iam, "calls")).Should().NotContain("create-access-key").And.NotContain("create-login-profile");
    }

    [Fact]
    public void Every_list_call_is_read_by_the_parser()
    {
        var keys = new Dictionary<string, string>
        {
            ["iam get-account-authorization-details"] = "UserDetailList", ["iam list-users"] = "Users", ["s3api list-buckets"] = "Buckets",
            ["route53 list-hosted-zones"] = "HostedZones", ["cloudfront list-distributions"] = "DistributionList",
            ["ec2 describe-vpcs"] = "Vpcs", ["ec2 describe-subnets"] = "Subnets", ["ec2 describe-security-groups"] = "SecurityGroups", ["ec2 describe-network-acls"] = "NetworkAcls",
            ["ec2 describe-route-tables"] = "RouteTables", ["ec2 describe-internet-gateways"] = "InternetGateways", ["ec2 describe-egress-only-internet-gateways"] = "EgressOnlyInternetGateways",
            ["ec2 describe-nat-gateways"] = "NatGateways", ["ec2 describe-vpc-endpoints"] = "VpcEndpoints", ["ec2 describe-vpc-peering-connections"] = "VpcPeeringConnections",
            ["ec2 describe-transit-gateways"] = "TransitGateways", ["ec2 describe-network-interfaces"] = "NetworkInterfaces", ["ec2 describe-addresses"] = "Addresses",
            ["ec2 describe-instances"] = "Reservations", ["ec2 describe-volumes"] = "Volumes", ["ec2 describe-snapshots"] = "Snapshots",
            ["elb describe-load-balancers"] = "LoadBalancerDescriptions", ["elbv2 describe-load-balancers"] = "LoadBalancers", ["lambda list-functions"] = "Functions",
            ["rds describe-db-instances"] = "DBInstances", ["redshift describe-clusters"] = "Clusters", ["secretsmanager list-secrets"] = "SecretList",
            ["kms list-keys"] = "Keys", ["cloudtrail describe-trails"] = "trailList",
        };
        var lists = AwsCollection.Resources.Where(c => c.Scope != AwsScope.PerResource && c.Command != "get-account-summary").Select(c => c.Service + " " + c.Command);
        lists.Should().BeEquivalentTo(keys.Keys);
        foreach (var key in keys.Values)
            AwsConfigParser.Recognises(CloudTestData.Doc($"{{\"{key}\":[]}}"), out _).Should().BeTrue(key);
    }
}
