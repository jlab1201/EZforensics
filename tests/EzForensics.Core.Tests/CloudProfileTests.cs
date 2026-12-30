using System.Security.Cryptography;
using System.Text.Json.Nodes;
using EzForensics.Core.Archives;
using EzForensics.Core.Case;
using EzForensics.Core.Cloud;
using EzForensics.Core.Execution;
using FluentAssertions;

namespace EzForensics.Core.Tests;

/// <summary>Import job and profile store, run through the real job queue.</summary>
public sealed class CloudProfileTests : IDisposable
{
    private const string Account = "111122223333";
    private readonly string _root = Directory.CreateTempSubdirectory("ezprof").FullName;
    private readonly string _src, _case;
    public CloudProfileTests() { _src = Directory.CreateDirectory(Path.Combine(_root, "src")).FullName; _case = Directory.CreateDirectory(Path.Combine(_root, "Case")).FullName; }
    public void Dispose() => Directory.Delete(_root, true);

    private void Put(string rel, string text) { var p = Path.Combine(_src, rel); Directory.CreateDirectory(Path.GetDirectoryName(p)!); File.WriteAllText(p, text); }
    private const string Vpc = """{"Vpcs":[{"VpcId":"vpc-1"}]}""";
    private const string Bucket = """{"Buckets":[{"Name":"b1","CreationDate":"2026-01-01T00:00:00.123Z"}]}""";
    private static string Event(string? id, string time = "2026-01-01T00:00:00Z", string request = """{"bucketName":"b1"}""", string name = "GetObject") =>
        $$"""{"eventVersion":"1",{{(id == null ? "" : $"\"eventID\":\"{id}\",")}}"eventName":"{{name}}","eventTime":"{{time}}","recipientAccountId":"{{Account}}","awsRegion":"us-east-1","eventSource":"s3.amazonaws.com","requestParameters":{{request}}}""";
    private static string Log(params string[] events) => "{\"Records\":[" + string.Join(",", events) + "]}";

    /// <summary>Configuration, logs and check results of one account.</summary>
    private void PutDemo()
    {
        foreach (var from in new[] { CloudTestData.Demo, Path.Combine(CloudTestData.Synthetic, "logs"), Path.Combine(CloudTestData.Synthetic, "prowler") })
            foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(_src, Path.GetFileName(from), Path.GetRelativePath(from, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to);
            }
    }

    private Task<CloudImportPreview> Inspect() => CloudImport.InspectAsync(_src, Account, default);

    private async Task<Job> Run(CloudImportPreview preview, string name = "Prod", Action<Job, string>? onLine = null)
    {
        var q = new JobQueue(new FakeLocator(null), 1, TimeSpan.FromMinutes(1));
        var spec = CloudImport.CreateJob(preview, name, _case);
        var job = q.Enqueue(spec with { Enqueued = j => { if (onLine != null) j.Output += onLine; } }, _case);
        await job.Recorded.WaitAsync(TimeSpan.FromMinutes(1));
        return job;
    }

    private async Task<CloudProfile> Import(string name = "Prod")
    {
        var job = await Run(await Inspect(), name);
        job.State.Should().Be(JobState.Succeeded, job.StatusReason);
        return await Load(name);
    }

    private async Task<CloudProfile> Load(string name = "Prod") => await CloudProfileStore.LoadAsync(CloudProfileStore.List(_case).Single(p => p.Name == name).Dir, default);
    private string Cloud(string name = "Prod") => Path.Combine(_case, name, "Cloud");

    [Fact]
    public async Task An_import_that_was_cut_off_is_listed_as_unfinished()
    {
        PutDemo();
        await Import();
        Directory.CreateDirectory(Path.Combine(_case, "Cut", "Cloud", "raw"));
        Directory.CreateDirectory(Path.Combine(_case, "Broken", "Cloud", "raw"));
        File.WriteAllText(Path.Combine(_case, "Broken", "Cloud", "profile.json"), "{");
        Directory.CreateDirectory(Path.Combine(_case, "PC1", "Prefetch"));
        CloudProfileStore.Unfinished(_case).Select(u => (Path.GetFileName(u.Dir), u.Reason)).Should()
            .BeEquivalentTo(new[] { ("Cut", "The import did not finish."), ("Broken", "Its profile.json can't be read.") });
    }

    [Fact]
    public async Task Leftovers_go_only_when_nothing_uses_the_case_and_nothing_else_is_touched()
    {
        Put("vpc.json", Vpc);
        var zip = Path.Combine(_root, "a.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(_src, zip);
        var staging = Path.Combine(_case, ".ezstaging");
        var old = Directory.CreateDirectory(Path.Combine(staging, "Cloud", "raw", "old111")).FullName;
        var preview = await CloudImport.InspectSourceAsync(zip, _case, _ => Task.FromResult<string?>(null), null, default);
        Directory.Exists(old).Should().BeFalse("a new preview starts clean");

        CloudImport.ClearLeftovers(_case);
        Directory.Exists(preview.Folder).Should().BeTrue("the preview is open");
        CloudImport.Discard(preview);
        Directory.Exists(staging).Should().BeFalse();

        var other = Directory.CreateDirectory(Path.Combine(staging, "PC1-1234")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        var kept = Path.Combine(outside, "keep.txt");
        File.WriteAllText(kept, "x");
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        Directory.CreateDirectory(old);
        Junction(Path.Combine(old, "link"), outside);
        CloudImport.ClearLeftovers(_case);
        Directory.Exists(Path.Combine(staging, "Cloud")).Should().BeFalse();
        Directory.Exists(other).Should().BeTrue();
        File.GetAttributes(kept).Should().HaveFlag(FileAttributes.ReadOnly);

        Junction(Path.Combine(staging, "Cloud"), outside);
        CloudImport.ClearLeftovers(_case);
        File.Exists(kept).Should().BeTrue();
        File.SetAttributes(kept, FileAttributes.Normal);
        Directory.Delete(Path.Combine(staging, "Cloud"));
    }

    private static void Junction(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true })!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0);
    }

    private static string Text(CloudResource r) => string.Join("\n", r.Id, r.Provider, r.Account, r.Region, r.Service, r.Type, r.NativeId, r.Arn, r.Name, r.Created?.ToString("o"), r.ParentId,
        string.Join("|", r.Facts), string.Join("|", r.RawFiles), r.Json.ToJsonString());

    [Fact]
    public async Task What_is_written_is_what_is_loaded()
    {
        PutDemo();
        var before = await Inspect();
        var p = await Import();

        p.Snapshot.Resources.Select(Text).Should().Equal(before.Snapshot.Resources.Select(Text));
        p.Snapshot.Relations.Should().Equal(before.Snapshot.Relations);
        p.ResourceRows.Should().HaveCount(before.Snapshot.Resources.Count);
        p.ResourceRows[before.Snapshot.Resources[3].Id].Should().Be(3);
        p.Checks.Select(c => (c.Row, c.Check.CheckId)).Should().Equal((0, "s3_bucket_public_access"), (1, "ec2_securitygroup_open"), (2, "iam_root_keys"));
        p.Checks[0].Check.Should().Match<CloudCheck>(c => c.Severity == "Critical" && c.Fix.StartsWith("Fix") && c.Meaning.StartsWith("Risk") && c.RawFile.EndsWith("checks.ocsf.json"));

        var user = p.Snapshot.Resources.Single(r => r.Type == "IAM user" && r.Name == "USER");
        var a = p.Activity[user.Id];
        a.Total.Should().Be(a.Newest.Count).And.BeGreaterThan(3);
        a.Newest.Select(e => e.Time).Should().BeInDescendingOrder();
        var first = a.Newest[^1];
        first.Time.Should().Be(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        first.ResourceIds.Should().HaveCount(2).And.Contain(user.Id);

        var i = p.Info;
        (i.Provider, i.SourceKind, i.SourcePath).Should().Be(("AWS", "import", _src));
        i.Accounts.Should().Equal(before.Accounts);
        (i.Resources, i.Relations, i.Events, i.Checks).Should().Be((before.Snapshot.Resources.Count, before.Snapshot.Relations.Count, 5, 3));
        (i.ResourcesIncluded, i.ActivityIncluded, i.ChecksIncluded).Should().Be((true, true, true));
        i.FinishedUtc.Should().BeOnOrAfter(i.StartedUtc);
        i.Files.Should().HaveCount(before.Files.Count);
        foreach (var f in i.Files)
        {
            var raw = Path.Combine(Cloud(), "raw", f.Path);
            File.ReadAllBytes(raw).Should().Equal(File.ReadAllBytes(Path.Combine(_src, f.Path)));
            f.Sha256.Should().Be(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(raw))).ToLowerInvariant());
        }
        File.ReadLines(Path.Combine(Cloud(), "Resources.csv")).First().Should().StartWith("Name,Type,Service,Located in,Region,Account,Created UTC,");
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse("staging is cleaned up");
    }

    [Fact]
    public async Task Parts_that_were_not_in_the_files_are_not_included()
    {
        Put("vpc.json", Vpc);
        var p = await Import();
        (p.Info.ResourcesIncluded, p.Info.ActivityIncluded, p.Info.ChecksIncluded).Should().Be((true, false, false));
        File.Exists(Path.Combine(Cloud(), "Activity.csv")).Should().BeFalse("an empty table would say that nothing happened");
        p.Snapshot.Resources.Single(r => r.Type == "VPC").Should().Match<CloudResource>(r => r.Region == "Unknown" && r.Created == null);

        Directory.Delete(_src, true);
        Put("log.json", Log(Event("1")));
        p = await Import("Trail");
        (p.Info.ResourcesIncluded, p.Info.ActivityIncluded, p.Info.Events).Should().Be((false, true, 1));
        p.Info.Accounts.Should().Equal(Account);
        p.Snapshot.Resources.Should().BeEmpty();
    }

    [Fact]
    public async Task Secret_values_are_in_raw_and_nowhere_else_in_the_case()
    {
        const string Secret = "S3CRETVALUE";
        Put("lambda.json", """{"Functions":[{"FunctionName":"f","FunctionArn":"arn:aws:lambda:us-east-1:@A:function:f","Environment":{"Variables":{"DB":"@S"}}}]}""".Replace("@S", Secret).Replace("@A", Account));
        Put("ec2.json", """{"Reservations":[{"Instances":[{"InstanceId":"i-0123456789","UserData":"@S"}]}]}""".Replace("@S", Secret).Replace("@A", Account));
        Put("log.json", Log(Event("1", request: """{"functionName":"f","environment":{"variables":{"DB":"@S"}}}""".Replace("@S", Secret))));
        Put("cut.json", Log(Event("2", request: """{"environment":{"variables":{"DB":"@S"}}}""".Replace("@S", Secret)), Event("3"))[..^30]);
        var p = await Import();
        p.Info.Events.Should().Be(2);
        var with = Directory.EnumerateFiles(_case, "*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(Secret)).ToList();
        with.Should().HaveCount(4).And.OnlyContain(f => CloudPaths.IsRaw(_case, f));
    }

    [Theory]
    [InlineData("Copying")]
    [InlineData("Writing resources")]
    [InlineData("Reading activity")]
    [InlineData("Reading security checks")]
    [InlineData("Finishing")]
    public async Task Cancel_at_any_stage_leaves_no_profile(string stage)
    {
        PutDemo();
        var seen = false;
        var job = await Run(await Inspect(), onLine: (j, line) => { if (line.StartsWith(stage)) { seen = true; j.Cancel(); } });
        seen.Should().BeTrue();
        job.State.Should().Be(JobState.Cancelled);
        CloudProfileStore.List(_case).Should().BeEmpty();
        Directory.Exists(Path.Combine(_case, "Prod")).Should().BeFalse();
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_before_it_starts_frees_the_name()
    {
        Put("vpc.json", Vpc);
        var q = new JobQueue(new FakeLocator(null), 1, TimeSpan.FromMinutes(1));
        var gate = new TaskCompletionSource();
        q.Enqueue(new JobSpec("t", "", Array.Empty<string>(), _case, "wait", "X", InProcess: (_, _) => gate.Task), _case);
        var preview = await Inspect();
        var first = q.Enqueue(CloudImport.CreateJob(preview, "Prod", _case), _case);
        var second = q.Enqueue(CloudImport.CreateJob(preview, "Prod", _case), _case);
        first.Cancel();
        await first.Recorded.WaitAsync(TimeSpan.FromSeconds(30));
        Directory.Exists(Path.Combine(_case, "Prod")).Should().BeFalse();
        gate.SetResult();
        await second.Recorded.WaitAsync(TimeSpan.FromSeconds(30));
        CloudProfileStore.List(_case).Select(p => p.Name).Should().Equal("Prod 2");
    }

    [Fact]
    public async Task A_failure_or_a_crash_halfway_is_not_a_finished_profile()
    {
        PutDemo();
        var preview = await Inspect();
        File.Delete(Path.Combine(_src, preview.Files[^1].RelPath));
        (await Run(preview)).State.Should().Be(JobState.Failed);
        Directory.Exists(Path.Combine(_case, "Prod")).Should().BeFalse();

        // what a killed app leaves: tables, but no profile.json (or a cut-off one)
        Directory.CreateDirectory(Cloud("Crashed"));
        File.WriteAllText(Path.Combine(Cloud("Crashed"), "Resources.csv"), "Name\r\n");
        CloudProfileStore.List(_case).Should().BeEmpty();
        File.WriteAllText(Path.Combine(Cloud("Crashed"), "profile.json"), "{\"name\":");
        CloudProfileStore.List(_case).Should().BeEmpty();
        await FluentActions.Awaiting(() => CloudProfileStore.LoadAsync(Path.Combine(_case, "Crashed"), default)).Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task A_broken_log_keeps_what_came_before_and_says_why()
    {
        Put("b.json", Bucket);
        Put("cut.json", Log(Event("1"), Event("2"), Event("3"))[..^40]);
        Put("good.json", Log(Event("4")));
        var lines = new List<string>();
        (await Run(await Inspect(), onLine: (_, l) => lines.Add(l))).State.Should().Be(JobState.Succeeded);
        var p = await Load();
        p.Info.Events.Should().Be(3);
        p.Info.Skipped.Should().ContainSingle(s => s.Path == "cut.json" && s.Reason.Contains("cut off"));
        lines.Should().Contain(l => l.Contains("cut.json") && l.Contains("cut off"));
    }

    [Theory]
    [InlineData("""{"a":1,"a":2}""")]
    [InlineData("""{"bucketName":"\ud800"}""")]
    public async Task An_event_with_damaged_json_does_not_stop_the_import(string request)
    {
        Put("bad.json", Log(Event("1"), Event("2", request: request)));
        Put("good.json", Log(Event("3")));
        Put("badconfig.json", $$"""{"Vpcs":[{"VpcId":"vpc-2","X":{{request}}}]}""");
        Put("vpc.json", Vpc);
        var p = await Import();
        p.Info.Events.Should().Be(2);
        p.Info.Skipped.Select(s => s.Path).Should().BeEquivalentTo("bad.json", "badconfig.json");
        p.Snapshot.Resources.Should().Contain(r => r.NativeId == "vpc-1");
    }

    [Fact]
    public async Task Overlapping_exports_count_each_event_and_check_once()
    {
        Put("a.json", Log(Event("1"), Event("2"), Event(null)));
        Put("b.json", Log(Event("2"), Event("3"), Event(null)));
        var checks = File.ReadAllText(Path.Combine(CloudTestData.Synthetic, "prowler", "checks.ocsf.json"));
        Put("c1.json", checks);
        Put("c2.json", checks);
        var p = await Import();
        p.Info.Events.Should().Be(5, "events without an ID can't be compared, so all are kept");
        p.Info.Checks.Should().Be(3);
    }

    [Fact]
    public async Task Each_resource_gets_its_newest_200_events_and_the_real_total()
    {
        Put("f.json", """{"Functions":[{"FunctionName":"f","FunctionArn":"arn:aws:lambda:us-east-1:111122223333:function:f"}]}""");
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Put("log.json", Log(Enumerable.Range(0, 450).Select(i => Event("e" + i, t.AddMinutes(i * 7 % 450).ToString("yyyy-MM-ddTHH:mm:ssZ"), """{"functionName":"f"}""")).ToArray()));
        var p = await Import();
        var a = p.Activity["arn:aws:lambda:us-east-1:111122223333:function:f"];
        a.Total.Should().Be(450);
        a.Newest.Select(e => e.Time!.Value.UtcDateTime).Should().Equal(Enumerable.Range(250, 200).Reverse().Select(i => t.AddMinutes(i)));
    }

    [Fact]
    public async Task Large_and_awkward_values_survive()
    {
        var text = "a,\"b\"\r\nc \u00e9 =1+1 " + new string('x', 5_000_000);
        Put("vpc.json", new JsonObject { ["Vpcs"] = new JsonArray(new JsonObject { ["VpcId"] = "vpc-1", ["Tags"] = new JsonArray(new JsonObject { ["Key"] = "Name", ["Value"] = " a,\"b\"\r\nc|d" }), ["Note"] = text }) }.ToJsonString());
        var before = await Inspect();
        var p = await Import();
        p.Snapshot.Resources.Select(Text).Should().Equal(before.Snapshot.Resources.Select(Text));
    }

    [Fact]
    public async Task Hidden_values_can_be_read_again_from_raw_until_raw_changes()
    {
        PutDemo();
        Put("lambda.json", """{"Functions":[{"FunctionName":"f","FunctionArn":"arn:aws:lambda:us-east-1:653711331788:function:f","Environment":{"Variables":{"DB":"S3CRET"}}}]}""");
        var p = await Import();
        foreach (var r in p.Snapshot.Resources.Where(r => r.RawFiles.Count > 0))
        {
            var full = await CloudProfileStore.ReadUnredactedAsync(p.Info, r, default);
            full.Should().NotBeNull(r.Id);
            ((JsonObject)CloudSecrets.Redact(full!)).ToJsonString().Should().Be(r.Json.ToJsonString());
        }
        var f = p.Snapshot.Resources.Single(r => r.Name == "f");
        f.Json.ToJsonString().Should().NotContain("S3CRET");
        (await CloudProfileStore.ReadUnredactedAsync(p.Info, f, default))!.ToJsonString().Should().Contain("S3CRET");
        (await CloudProfileStore.ReadUnredactedAsync(p.Info, f with { RawFiles = new[] { @"..\Resources.csv" } }, default)).Should().BeNull();

        var raw = Path.Combine(Cloud(), "raw", "lambda.json");
        File.AppendAllText(raw, " ");
        (await CloudProfileStore.ReadUnredactedAsync(p.Info, f, default)).Should().BeNull();
        File.Delete(raw);
        (await CloudProfileStore.ReadUnredactedAsync(p.Info, f, default)).Should().BeNull();
    }

    [Fact]
    public async Task The_manifest_does_not_make_a_host_or_list_raw()
    {
        CaseInventoryTests.BuildCase(_case);
        PutDemo();
        await Import();
        var index = CaseIndex.Load(_case);
        index.Hosts.Should().Equal("WS01");
        index.CloudProfiles.Should().Equal("Prod");
        var job = index.Manifests.Single().Manifest.Jobs.Single();
        job.OutputFiles.Select(f => Path.GetFileName(f.Path)).Should().BeEquivalentTo("Resources.csv", "Relations.csv", "Activity.csv", "SecurityChecks.csv", "profile.json");
        index.Describe(Path.Combine(Cloud(), "Activity.csv")).Host.Should().BeNull();
    }

    [Fact]
    public async Task Nothing_is_written_outside_the_profile()
    {
        Put("vpc.json", Vpc);
        File.WriteAllText(Path.Combine(_root, "evil.json"), Vpc);
        var preview = await Inspect() with { Files = new[] { new CloudFile(@"..\evil.json", CloudFileKind.Config) } };
        (await Run(preview)).State.Should().Be(JobState.Failed);
        CloudProfileStore.List(_case).Should().BeEmpty();
        Directory.EnumerateFiles(_case, "evil.json", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Fact]
    public async Task Long_paths_are_shortened_and_can_still_be_found()
    {
        var rel = Path.Combine(new string('a', 90), new string('b', 90), "vpc.json");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_src, rel))!);
        Put(rel, Vpc);
        var p = await Import();
        var f = p.Info.Files.Single();
        f.Path.Should().Be(rel);
        Path.Combine(Cloud(), "raw", f.StoredAs!).Length.Should().BeLessThan(250);
        (await CloudProfileStore.ReadUnredactedAsync(p.Info, p.Snapshot.Resources.Single(r => r.Type == "VPC"), default)).Should().NotBeNull();
    }

    [Fact]
    public async Task An_archive_is_unpacked_and_the_copy_is_removed_afterwards()
    {
        var zip = Path.Combine(_root, "export.zip");
        new ZipTestWriter().Add("us-east-1/vpc.json", Vpc).Add("notes.txt", "x").Save(zip);
        var p = await CloudImport.InspectSourceAsync(zip, _case, _ => throw new InvalidOperationException("no password needed"), null, default);
        p.AccountNeeded.Should().BeTrue();
        p.Skipped.Select(s => s.Path).Should().Equal("notes.txt");
        Directory.EnumerateFiles(_case, "vpc.json", SearchOption.AllDirectories).Should().ContainSingle().Which.Should().Match(f => CloudPaths.IsRaw(_case, f));

        p = await CloudImport.WithAccountAsync(p, Account, default);
        p.AccountNeeded.Should().BeFalse();
        (await Run(p)).State.Should().Be(JobState.Succeeded);
        var loaded = await Load();
        loaded.Info.SourcePath.Should().Be(zip);
        loaded.Info.Files.Select(f => f.Path).Should().Equal(@"us-east-1\vpc.json");
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse();

        p = await CloudImport.InspectSourceAsync(zip, _case, _ => throw new InvalidOperationException(), null, default);
        CloudImport.Discard(p);
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse();
    }

    [Fact]
    public async Task A_folder_source_is_never_deleted()
    {
        Put("vpc.json", Vpc);
        var p = await CloudImport.InspectSourceAsync(_src, _case, _ => throw new InvalidOperationException(), null, default);
        CloudImport.Discard(p);
        File.Exists(Path.Combine(_src, "vpc.json")).Should().BeTrue();
    }

    [Fact]
    public async Task A_cancelled_password_leaves_nothing_behind()
    {
        var zip = Path.Combine(_root, "locked.zip");
        new ZipTestWriter().Add("vpc.json", Vpc, e => e.ZipCryptoPassword = "Zq7!planted").Save(zip);
        var asked = 0;
        await FluentActions.Awaiting(() => CloudImport.InspectSourceAsync(zip, _case, _ => { asked++; return Task.FromResult<string?>(null); }, null, default)).Should().ThrowAsync<OperationCanceledException>();
        asked.Should().Be(1);
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse();
    }

    [Fact]
    public async Task Two_imports_at_once_do_not_disturb_each_other_or_other_jobs()
    {
        PutDemo();
        var tool = Directory.CreateDirectory(Path.Combine(_case, ".ezstaging", "mft-1234")).FullName;   // an ingest tool before its first output
        var big = await Inspect();
        var small = big with { };
        using var copying = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var first = Task.Run(() => Run(big, "Big", (_, line) => { if (line.StartsWith("Copying")) { copying.Set(); go.Wait(TimeSpan.FromSeconds(30)); } }));
        copying.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        (await Run(small, "Small")).State.Should().Be(JobState.Succeeded);
        go.Set();
        var job = await first;
        job.State.Should().Be(JobState.Succeeded, job.StatusReason);
        CloudProfileStore.List(_case).Select(p => p.Name).Should().BeEquivalentTo("Big", "Small");
        Directory.Exists(tool).Should().BeTrue();
        Directory.GetDirectories(Path.Combine(_case, ".ezstaging")).Should().Equal(tool);
    }

    [Fact]
    public async Task Two_archive_previews_at_once_do_not_disturb_each_other()
    {
        var locked = Path.Combine(_root, "locked.zip");
        new ZipTestWriter().Add("vpc.json", Vpc, e => e.ZipCryptoPassword = "Zq7!planted").Save(locked);
        var open = Path.Combine(_root, "open.zip");
        new ZipTestWriter().Add("vpc.json", Vpc).Save(open);
        var password = new TaskCompletionSource<string?>();
        var asked = new TaskCompletionSource();
        var first = CloudImport.InspectSourceAsync(locked, _case, _ => { asked.TrySetResult(); return password.Task; }, null, default);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var waiting = Directory.GetDirectories(Path.Combine(_case, ".ezstaging", "Cloud", "raw")).Single();
        CloudImport.Discard(await CloudImport.InspectSourceAsync(open, _case, _ => throw new InvalidOperationException(), null, default));
        Directory.Exists(waiting).Should().BeTrue();
        password.SetResult("Zq7!planted");
        var p = await first;
        p.Files.Should().ContainSingle();
        CloudImport.Discard(p);
        Directory.Exists(Path.Combine(_case, ".ezstaging")).Should().BeFalse();
    }

    [Theory]
    [InlineData("Resources.csv")]
    [InlineData("Relations.csv")]
    [InlineData("Activity.csv")]
    [InlineData("SecurityChecks.csv")]
    public async Task A_missing_table_is_an_error_that_names_it(string file)
    {
        PutDemo();
        await Import();
        File.Move(Path.Combine(Cloud(), file), Path.Combine(Cloud(), "renamed.csv"));
        (await FluentActions.Awaiting(() => Load()).Should().ThrowAsync<InvalidDataException>()).WithMessage($"*{file}*");
    }

    [Fact]
    public async Task Access_key_and_reason_have_their_own_columns()
    {
        PutDemo();
        await Import();
        File.ReadLines(Path.Combine(Cloud(), "Activity.csv")).First().Split(',').Should().Contain("Access key");
        File.ReadLines(Path.Combine(Cloud(), "SecurityChecks.csv")).First().Split(',').Should().Contain("Reason");
    }

    [Fact]
    public async Task Unreadable_lookup_entries_are_counted_as_skipped()
    {
        Put("b.json", Bucket);
        var good = JsonValue.Create(Event("1")).ToJsonString();
        Put("l.json", $$"""{"Events":[{"EventId":"1","CloudTrailEvent":{{good}}},{"EventId":"2","CloudTrailEvent":"{cut"},{"EventId":"3","CloudTrailEvent":"{\"a\":1,\"a\":2}"},{"EventId":"4"}]}""");
        var p = await Import();
        p.Info.Events.Should().Be(1);
        p.Info.Skipped.Should().ContainSingle(s => s.Path == "l.json").Which.Reason.Should().StartWith("3 ");
    }

    [Fact]
    public async Task A_quiet_region_does_not_claim_zero_resources()
    {
        Put("quiet.json", """{"Events":[]}""");
        Put("log.json", Log(Event("1")));
        var p = await Import();
        (p.Info.ResourcesIncluded, p.Info.ActivityIncluded, p.Info.Events).Should().Be((false, true, 1));
    }

    [Fact]
    public async Task A_1_5_0_profile_opens_as_before()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "Old", "Cloud")).FullName;
        File.WriteAllText(Path.Combine(dir, "profile.json"), """
            {"provider":"AWS","sourceKind":"import","sourcePath":"x","accounts":["111122223333"],"startedUtc":"2026-01-01T00:00:00+00:00",
             "finishedUtc":"2026-01-01T00:01:00+00:00","resourcesIncluded":true,"activityIncluded":false,"checksIncluded":false,
             "resources":0,"relations":0,"events":0,"checks":0,"skipped":[],"files":[]}
            """);
        File.WriteAllText(Path.Combine(dir, "Resources.csv"), "Name,Type,Service,Located in,Region,Account,Created UTC,Native ID,ARN,Details,Provider,Resource ID,Parent ID,Facts,Raw files,JSON\r\n");
        File.WriteAllText(Path.Combine(dir, "Relations.csv"), "From,Relation,To,Reverse,From ID,To ID\r\n");

        var info = (await Load("Old")).Info;

        (info.ResourcesState.State, info.ActivityState.State, info.ChecksState.State)
            .Should().Be((CloudPartState.Done, CloudPartState.NotIncluded, CloudPartState.NotIncluded));
        (info.Failure, info.ScanIdentity, info.NotRead, info.ActivityFrom).Should().Be((null, null, null, null));
    }

    [Fact]
    public async Task A_profile_json_that_another_program_has_open_for_a_moment_is_still_replaced()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "Held", "Cloud")).FullName;
        var info = new CloudProfileInfo
        {
            Provider = "AWS", SourceKind = "scan", SourcePath = "", Accounts = new[] { Account }, StartedUtc = DateTimeOffset.UtcNow, FinishedUtc = DateTimeOffset.UtcNow,
            ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
            Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(),
        };
        CloudProfileWriter.Info(dir, info);
        // as a virus scanner holds it: nobody may delete or replace it meanwhile
        var held = new FileStream(Path.Combine(dir, "profile.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () => { await Task.Delay(200); held.Dispose(); });

        CloudProfileWriter.Info(dir, info with { Resources = 7 });

        await release;
        CloudProfileStore.List(_case).Single(p => p.Dir.EndsWith("Held")).Resources.Should().Be(7);
    }

    [Fact]
    public async Task While_profile_json_is_held_it_can_be_read()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "Held", "Cloud")).FullName;
        CloudProfileWriter.Info(dir, Empty);
        using var held = new FileStream(Path.Combine(dir, "profile.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var writing = Task.Run(() => CloudProfileWriter.Info(dir, Empty with { Resources = 7 }));
        await Task.Delay(300);

        var read = Task.Run(() => CloudProfileStore.List(_case));

        (await Task.WhenAny(read, Task.Delay(2000))).Should().BeSameAs(read, "a reader does not wait for the writer");
        writing.IsCompleted.Should().BeFalse();
        held.Dispose();
        await writing;
        CloudProfileStore.List(_case).Single().Resources.Should().Be(7);
    }

    [Fact]
    public void An_error_that_cannot_pass_is_not_waited_for()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "Gone", "Cloud")).FullName;
        CloudProfileWriter.Info(dir, Empty);
        int tries = 0;
        void Fail(string folder, Exception ex) => FluentActions.Invoking(() => HeldFile.Use(folder, () => { tries++; throw ex; })).Should().Throw<Exception>().Which.Should().BeSameAs(ex);
        Fail(dir, new IOException("The disk is full.", unchecked((int)0x80070070)));
        Fail(dir, new DirectoryNotFoundException());
        Fail(Path.Combine(dir, "deleted"), new UnauthorizedAccessException());
        tries.Should().Be(3);
    }

    private static readonly CloudProfileInfo Empty = new()
    {
        Provider = "AWS", SourceKind = "scan", SourcePath = "", Accounts = new[] { Account }, StartedUtc = DateTimeOffset.UtcNow, FinishedUtc = DateTimeOffset.UtcNow,
        ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
        Skipped = Array.Empty<SkippedFile>(), Files = Array.Empty<CloudRawFile>(),
    };

    [Fact]
    public async Task A_profile_json_being_replaced_is_always_read_whole()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_case, "Scan", "Cloud")).FullName;
        var info = new CloudProfileInfo
        {
            Provider = "AWS", SourceKind = "scan", SourcePath = "", Accounts = new[] { Account }, StartedUtc = DateTimeOffset.UtcNow, FinishedUtc = DateTimeOffset.UtcNow,
            ResourcesIncluded = false, ActivityIncluded = false, ChecksIncluded = false, Resources = 0, Relations = 0, Events = 0, Checks = 0,
            Skipped = Array.Empty<SkippedFile>(), Files = Enumerable.Range(0, 200).Select(i => new CloudRawFile("f" + i, new string('a', 64))).ToList(),
            ResourcesPart = new CloudPart(CloudPartState.Running),
        };
        CloudProfileWriter.Info(dir, info);
        var writing = Task.Run(() => { for (var i = 0; i < 300; i++) CloudProfileWriter.Info(dir, info with { Resources = i }); });

        var reads = 0;
        while (!writing.IsCompleted || reads == 0)
        {
            CloudProfileStore.List(_case).Should().ContainSingle().Which.Files.Should().HaveCount(200);
            reads++;
        }
        await writing;

        File.ReadAllText(Path.Combine(dir, "profile.json")).Should().Contain("\"Running\"");
        Directory.GetFiles(dir).Should().ContainSingle("the temporary file is moved away");
    }
}

/// <summary>Which events of a log are the scan's own.</summary>
public sealed class CloudScanIdentityTests
{
    private static async Task<bool> IsMine(string userIdentity, string identity)
    {
        var json = $$"""{"Records":[{"eventVersion":"1","eventName":"DescribeInstances","recipientAccountId":"111122223333","userIdentity":{{userIdentity}}}]}""";
        await using var s = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        var events = new List<CloudEvent>();
        await foreach (var e in EzForensics.Core.Cloud.Aws.CloudTrailReader.ReadAsync(s, "x", new EzForensics.Core.Cloud.Aws.AwsLinker(CloudSnapshot.Empty), default)) events.Add(e);
        return EzForensics.Core.Cloud.Aws.CloudTrailReader.IsBy(events.Single(), identity);
    }

    [Theory]
    [InlineData("EC2 instance", "eu-west-1", "eu-west-1")]
    [InlineData("S3 bucket", "eu-west-1", null)]   // its calls can be logged elsewhere
    [InlineData("IAM role", CloudResource.GlobalRegion, null)]
    [InlineData("EC2 instance", CloudResource.UnknownRegion, null)]
    public void Only_a_resource_of_one_region_has_all_its_events_there(string type, string region, string? log) =>
        EzForensics.Core.Cloud.Aws.CloudTrailReader.LogRegion(new CloudResource { Provider = "AWS", Account = "1", Service = "", Type = type, Region = region, NativeId = "x", Name = "x" }).Should().Be(log);

    [Theory]
    // an IAM user, with a path
    [InlineData("""{"type":"IAMUser","arn":"arn:aws:iam::111122223333:user/ir/scan","userName":"scan"}""", "arn:aws:iam::111122223333:user/ir/scan", true)]
    [InlineData("""{"type":"IAMUser","arn":"arn:aws:iam::111122223333:user/other","userName":"other"}""", "arn:aws:iam::111122223333:user/scan", false)]
    [InlineData("""{"type":"IAMUser","arn":"arn:aws:iam::111122223333:user/scan","userName":"scan"}""", "arn:aws:iam::999999999999:user/scan", false)]
    // an assumed role: the session counts
    [InlineData("""{"type":"AssumedRole","arn":"arn:aws:sts::111122223333:assumed-role/Audit/me","sessionContext":{"sessionIssuer":{"userName":"Audit"}}}""",
        "arn:aws:sts::111122223333:assumed-role/Audit/me", true)]
    [InlineData("""{"type":"AssumedRole","arn":"arn:aws:sts::111122223333:assumed-role/Audit/other"}""", "arn:aws:sts::111122223333:assumed-role/Audit/me", false)]
    [InlineData("""{"type":"Root","arn":"arn:aws:iam::111122223333:root"}""", "arn:aws:iam::111122223333:root", true)]
    public async Task The_actor_is_compared_with_the_scan_identity(string userIdentity, string identity, bool mine) => (await IsMine(userIdentity, identity)).Should().Be(mine);

    [Theory]
    [InlineData("DescribeInstances", true)]
    [InlineData("GetBucketPolicy", true)]
    [InlineData("StopInstances", false)]
    // reads, but of a secret or for new access: no scan does that
    [InlineData("GetSecretValue", false)]
    [InlineData("GetSessionToken", false)]
    [InlineData("GetFederationToken", false)]
    [InlineData("GetParameter", false)]
    public void Only_what_a_scan_can_do_can_get_its_label(string name, bool can) =>
        EzForensics.Core.Cloud.Aws.CloudTrailReader.OnlyReads(new CloudEvent("1", null, name, "", "", "", "", "", "", "", "", Array.Empty<string>(), "")).Should().Be(can);
}
