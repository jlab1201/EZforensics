using System.Collections.Concurrent;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

public static partial class CloudScan
{
    private const int CallsAtOnce = 8;

    /// <summary>Reads what is in the account. What was read is written also when it is stopped or the access expires.</summary>
    private static async Task ReadResourcesAsync(Run run, JobPostProcessContext job, CancellationToken ct)
    {
        try
        {
            run.Update(i => i with { ResourcesPart = new(CloudPartState.Running) });
            var reader = new ResourceReader(run, run.Cli(job));
            var end = new CloudPart(CloudPartState.Done);
            try
            {
                await reader.ReadAsync(ct).ConfigureAwait(false);
                await run.OverAsync(run.Cli(job), ct).ConfigureAwait(false);   // only for the account: everything is read
            }
            catch (Exception) when (run.OtherAccount is { } other)
            {
                // it can have been the other account's for a while already; what the access check read is not
                run.Discard(f => Path.GetFileNameWithoutExtension(f) is var name && name != FileName(AwsCollection.Identity) && name != FileName(AwsCollection.Regions));
                throw new InvalidOperationException(other);
            }
            catch (Exception) when (reader.AccessOver is { } reason) { run.AccessOver = reason; end = new(CloudPartState.Failed, reason); }
            catch (Exception) when (ct.IsCancellationRequested) { end = new(CloudPartState.Stopped, JobOutcomeClassifier.CancelledReason); }
            catch (Exception ex) { end = new(CloudPartState.Failed, run.Access.Scrub(ex.Message)); }

            job.Log("Writing resources...");
            var found = await run.InspectAsync(CancellationToken.None).ConfigureAwait(false);
            var snapshot = run.Snapshot = reader.WithFacts(found.Snapshot);
            var notRead = reader.NotRead().Concat(found.Skipped.Select(s => new CloudNotRead(s.Path, CloudResource.GlobalRegion, s.Reason, false))).ToList();
            bool nothing = end.State == CloudPartState.Done && !reader.ReadAnything;
            if (nothing) end = new(CloudPartState.Failed, "Nothing could be read. " + notRead[0].Reason);
            else await run.WriteTablesAsync(dir => { CloudProfileWriter.Resources(dir, snapshot); return Task.CompletedTask; }).ConfigureAwait(false);
            run.Update(i => i with
            {
                ResourcesPart = end, ResourcesIncluded = !nothing, Resources = snapshot.Resources.Count, Relations = snapshot.Relations.Count,
                Files = run.Files, Skipped = i.Skipped.Concat(found.Skipped).ToList(), NotRead = (i.NotRead ?? Array.Empty<CloudNotRead>()).Concat(notRead).ToList(),
            });
            foreach (var s in found.Skipped) job.Log($"{s.Path}: {s.Reason}");

            if (end.State == CloudPartState.Stopped) throw new OperationCanceledException(ct);
            if (end.State == CloudPartState.Failed) throw new InvalidOperationException(end.Reason);
            job.Summary = $"{snapshot.Resources.Count:N0} resources" + (notRead.Count > 0 ? $". Not read: {notRead.Count:N0}" : "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && run.Info.ResourcesPart is { State: CloudPartState.Running })
        {
            run.Update(i => i with { ResourcesPart = new(CloudPartState.Failed, run.Access.Scrub(ex.Message)), Files = run.Files });
            throw;
        }
        finally
        {
            if (ct.IsCancellationRequested) run.StopNext(JobOutcomeClassifier.CancelledReason);
            else run.QueueNext();
        }
    }

    private sealed class ResourceReader(Run run, AwsCli cli)
    {
        private sealed record Missed(AwsCall? Call, string Region, string? Resource, AwsAnswer Answer);
        private readonly ConcurrentQueue<Missed> _missed = new();
        /// <summary>Regions that do not accept an access that works elsewhere, as opt-in regions do with some session tokens.</summary>
        private readonly ConcurrentDictionary<string, AwsAnswer> _closed = new();

        /// <summary>Why the scan had to stop: AWS does not accept the access any more.</summary>
        public string? AccessOver { get; private set; }
        /// <summary>AWS answered something about what is in the account. The summary is only numbers.</summary>
        public bool ReadAnything { get; private set; }

        private readonly ConcurrentQueue<((string Type, string Id) Resource, AwsCall Call, AwsOutcome Outcome)> _asked = new();
        private static (string, string) Key(CloudResource r) => (r.Type, r.Arn ?? r.NativeId);

        /// <summary>
        /// The resources with what was asked about each and not answered, so that "none" and "not allowed to read" differ. An import can't
        /// know this: its files don't say why an answer is missing.
        /// </summary>
        public CloudSnapshot WithFacts(CloudSnapshot s)
        {
            var asked = _asked.ToLookup(a => a.Resource);
            return s with
            {
                Resources = s.Resources.Select(r =>
                {
                    var mine = asked[Key(r)].ToList();
                    if (mine.Count == 0) return r;
                    var facts = mine.Where(a => a.Outcome == AwsOutcome.None && a.Call.NoneCodes != null).Select(a => new CloudFact(char.ToUpperInvariant(a.Call.What[0]) + a.Call.What[1..], "None")).ToList();
                    void Add(string label, Func<AwsOutcome, bool> which)
                    {
                        var what = mine.Where(a => which(a.Outcome)).Select(a => a.Call.What).ToList();
                        if (what.Count > 0) facts.Add(new CloudFact(label, string.Join(", ", what)));
                    }
                    Add("Not allowed to read", o => o == AwsOutcome.Denied);
                    Add("Could not read", o => o is AwsOutcome.Failed or AwsOutcome.Expired);
                    return r with { Facts = r.Facts.Concat(facts).ToList() };
                }).ToList(),
            };
        }

        public async Task ReadAsync(CancellationToken ct)
        {
            var calls = AwsCollection.Resources.Where(c => c.Scope == AwsScope.Global).Select(c => (Call: c, Region: (string?)null))
                .Concat(run.Regions.SelectMany(r => AwsCollection.Resources.Where(c => c.Scope == AwsScope.Region).Select(c => (Call: c, Region: (string?)r))));
            var options = new ParallelOptions { MaxDegreeOfParallelism = CallsAtOnce, CancellationToken = ct };
            await Parallel.ForEachAsync(calls, options, async (x, stop) =>
            {
                if (x.Region != null && _closed.ContainsKey(x.Region)) return;
                await ReadAsync(x.Call, x.Region, null, Path.Combine(x.Region ?? AwsCli.HomeRegion, FileName(x.Call) + ".json"), stop).ConfigureAwait(false);
            }).ConfigureAwait(false);

            // the parser says what was found: a trail that every region lists is one resource here
            var found = (await run.InspectAsync(ct).ConfigureAwait(false)).Snapshot.Resources;
            var each = AwsCollection.Resources.Where(c => c.Scope == AwsScope.PerResource).ToLookup(c => c.ForType!);
            await Parallel.ForEachAsync(found.Where(r => each.Contains(r.Type)), options, async (r, stop) =>
            {
                bool bucket = r.Type == "S3 bucket";
                // names of the others are used again in other regions; a bucket or user is known by its name alone
                var id = bucket || r.Service == CloudServices.Iam ? r.NativeId : r.Arn ?? r.NativeId;
                var region = AwsConfigParser.IsRegion(r.Region) ? r.Region : null;
                var folder = bucket ? AwsCli.HomeRegion : region ?? AwsCli.HomeRegion;
                if (bucket) region = null;
                foreach (var call in each[r.Type])
                {
                    var (answer, file) = await ReadAsync(call, region, r, Path.Combine(folder, DetailFile(call, id)), stop, call.IdOption + "=" + id).ConfigureAwait(false);
                    // most bucket commands must be sent to the bucket's own region
                    if (call.Command == "get-bucket-location" && answer.Outcome == AwsOutcome.Ok) region = await LocationAsync(file, stop).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }

        /// <summary>
        /// One file per resource: the folder says what it is, the file name whose it is. A user's access keys are resources of their own, so
        /// their folder must not look like that to the parser, which would make them a part of the user.
        /// </summary>
        private static string DetailFile(AwsCall call, string id)
        {
            var name = Uri.EscapeDataString(id);
            // the parser takes one .json off
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) name += ".json";
            return Path.Combine(call.Command == "list-access-keys" ? "iam-access-keys" : FileName(call), name);
        }

        private static async Task<string?> LocationAsync(string file, CancellationToken ct)
        {
            try { return AwsConfigParser.BucketRegion(AwsJson.Text((await CloudFiles.ReadObjectAsync(file, ct).ConfigureAwait(false)).Root, "LocationConstraint")); }
            catch (InvalidDataException) { return null; }   // listed as skipped when raw is read
        }

        private async Task<(AwsAnswer Answer, string File)> ReadAsync(AwsCall call, string? region, CloudResource? resource, string name, CancellationToken ct, params string[] extra)
        {
            var (answer, file) = await run.ReadAsync(cli, call, region, extra, name, ct).ConfigureAwait(false);
            if (resource != null) _asked.Enqueue((Key(resource), call, answer.Outcome));
            if (answer.Outcome is AwsOutcome.Ok or AwsOutcome.None)
            {
                if (call.Command != "get-account-summary") ReadAnything = true;
                return (answer, file);
            }
            if (answer.Outcome == AwsOutcome.Expired)
            {
                if ((AwsCli.IsOver(answer) ? run.Ended(answer) : await run.OverAsync(cli, ct).ConfigureAwait(false)) is { } over)
                {
                    AccessOver = over;
                    throw new InvalidOperationException(AccessOver);
                }
                if (call.Scope == AwsScope.Region)
                {
                    if (_closed.TryAdd(region!, answer)) _missed.Enqueue(new Missed(null, region!, null, answer));
                    return (answer, file);
                }
            }
            _missed.Enqueue(new Missed(call, region ?? CloudResource.GlobalRegion, resource?.Name, answer));
            return (answer, file);
        }

        /// <summary>One entry per command and region: the same answer for many resources names a few of them.</summary>
        public IReadOnlyList<CloudNotRead> NotRead() => _missed.GroupBy(m => (m.Call, m.Region, m.Answer.Outcome, m.Answer.Code)).Select(g =>
        {
            var names = g.Select(m => m.Resource).OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList();
            var what = g.Key.Call == null ? "This region" : CommandName(g.Key.Call)
                + (names.Count == 0 ? "" : ": " + string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3:N0} more" : ""));
            return new CloudNotRead(what, g.Key.Region, g.First().Answer.Message ?? "", g.Key.Outcome == AwsOutcome.Denied);
        }).OrderBy(n => n.Region, StringComparer.Ordinal).ThenBy(n => n.What, StringComparer.Ordinal).ToList();
    }
}
