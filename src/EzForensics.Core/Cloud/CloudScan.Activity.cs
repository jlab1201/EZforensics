using System.Globalization;
using EzForensics.Core.Cloud.Aws;
using EzForensics.Core.Execution;

namespace EzForensics.Core.Cloud;

public static partial class CloudScan
{
    private const int RegionsAtOnce = 4, EventsPerCall = 1000, ThrottledTries = 4, EmptyPagesInARow = 10;
    /// <summary>How long AWS keeps the event history.</summary>
    private const int HistoryDays = 90;

    private static string When(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    /// <summary>Reads the event history of every region. What was read is written also when it is stopped or the access expires.</summary>
    private static async Task ReadActivityAsync(Run run, JobPostProcessContext job, CancellationToken ct)
    {
        try
        {
            run.Update(i => i with { ActivityPart = new(CloudPartState.Running) });
            var reader = new ActivityReader(run, job);
            var end = new CloudPart(CloudPartState.Done);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, run.OtherAccountFound);
            try { await reader.ReadAsync(stop.Token).ConfigureAwait(false); }
            catch (Exception) when (run.OtherAccount is { } other)
            {
                // it can have been the other account's for a while already
                run.Discard(f => Path.GetFileName(Path.GetDirectoryName(f)) == FileName(AwsCollection.Events));
                throw new InvalidOperationException(other);
            }
            catch (Exception) when (reader.AccessOver is { } reason) { run.AccessOver = reason; end = new(CloudPartState.Stopped, reason); }
            catch (Exception) when (ct.IsCancellationRequested) { end = new(CloudPartState.Stopped, JobOutcomeClassifier.CancelledReason); }
            catch (Exception ex) { end = new(CloudPartState.Failed, run.Access.Scrub(ex.Message)); }

            var notRead = reader.NotRead();
            if (end.State == CloudPartState.Done && reader.NothingComplete)
                end = new(CloudPartState.Failed, "The activity log of no region could be read to its end. " + notRead[0].Reason);

            long events = 0;
            var skipped = new List<SkippedFile>();
            var files = reader.Pages();
            var (from, to) = reader.Period();
            bool any = reader.ReadAnything;
            if (any)
            {
                job.Log("Writing activity...");
                var names = run.Snapshot.Resources.ToDictionary(r => r.Id, r => r.Name);
                await run.WriteTablesAsync(async dir => events = await CloudProfileWriter.Activity(dir, files, new AwsLinker(run.Snapshot),
                    id => names.GetValueOrDefault(id, id), _ => { }, skipped, job.Log, CancellationToken.None).ConfigureAwait(false)).ConfigureAwait(false);
            }
            run.Update(i => i with
            {
                ActivityPart = end, ActivityIncluded = any, Events = events, ActivityFrom = from, ActivityTo = to, ActivityGaps = any ? reader.Gaps() : null,
                Files = run.Files, Skipped = i.Skipped.Concat(skipped).ToList(), NotRead = (i.NotRead ?? Array.Empty<CloudNotRead>()).Concat(notRead).ToList(),
            });

            if (reader.AccessOver != null) throw new InvalidOperationException(end.Reason);
            if (end.State == CloudPartState.Stopped) throw new OperationCanceledException(ct);
            if (end.State == CloudPartState.Failed) throw new InvalidOperationException(end.Reason);
            job.Summary = $"{events:N0} events" + (from is { } f && to is { } t ? $", {When(f)} to {When(t)}" : "") + (notRead.Count > 0 ? $". Not read: {notRead.Count:N0}" : "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && run.Info.ActivityPart is { State: CloudPartState.Running })
        {
            run.Update(i => i with { ActivityPart = new(CloudPartState.Failed, run.Access.Scrub(ex.Message)), Files = run.Files });
            throw;
        }
    }

    private sealed class ActivityReader(Run run, JobPostProcessContext job)
    {
        private sealed class Region(string name, DateTimeOffset end)
        {
            public string Name { get; } = name;
            /// <summary>Every event from here to the end of the period has been read.</summary>
            public DateTimeOffset Reached = end;
            public bool Done;
            public CloudNotRead? GaveUp;
            public readonly List<string> Pages = new();
        }

        private readonly AwsCli _cli = run.Cli(job);
        private readonly object _lock = new();
        private List<Region> _regions = new();
        private DateTimeOffset _from, _to;
        private long _events;

        /// <summary>Why the scan had to stop: AWS does not accept the access any more.</summary>
        public string? AccessOver { get; private set; }

        public async Task ReadAsync(CancellationToken ct)
        {
            // fixed now, so that the pages stay the same while they are read; whole seconds are what is sent
            _to = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            _from = DateTimeOffset.FromUnixTimeSeconds(run.Info.StartedUtc.AddDays(-HistoryDays).ToUnixTimeSeconds());
            StopWhenOver(await run.OverAsync(_cli, ct).ConfigureAwait(false));
            if (run.Regions.Count == 0)
            {
                var missed = await ReadRegionsAsync(run, _cli, "ec2-describe-regions-again", "", ct).ConfigureAwait(false);
                if (run.Regions.Count == 0) throw new InvalidOperationException("The list of regions could not be read. " + missed[0].Reason);
            }
            _regions = run.Regions.Select(r => new Region(r, _to)).ToList();
            var options = new ParallelOptions { MaxDegreeOfParallelism = RegionsAtOnce, CancellationToken = ct };
            await Parallel.ForEachAsync(_regions, options, async (region, stop) => await ReadAsync(region, stop).ConfigureAwait(false)).ConfigureAwait(false);
            await run.OverAsync(_cli, ct).ConfigureAwait(false);   // only for the account: everything is read
        }

        private void StopWhenOver(string? over)
        {
            if (over == null) return;
            AccessOver = over;
            throw new InvalidOperationException(over);
        }

        private async Task ReadAsync(Region region, CancellationToken ct)
        {
            var tokens = new HashSet<string>(StringComparer.Ordinal);
            string? token = null;
            int empty = 0;
            for (int page = 1; ; page++)
            {
                var file = run.Place(Path.Combine(region.Name, FileName(AwsCollection.Events), $"{page:D5}.json"))
                    ?? throw new IOException("The path of the case folder is too long.");
                var answer = await CallAsync(region.Name, token, file, ct).ConfigureAwait(false);
                if (answer.Outcome is not (AwsOutcome.Ok or AwsOutcome.None)) { GiveUp(region, answer.Message ?? "", answer.Outcome == AwsOutcome.Denied); return; }

                string? next = null;
                int count = 0;
                if (answer.Outcome == AwsOutcome.Ok)
                {
                    System.Text.Json.Nodes.JsonObject? root;
                    lock (_lock) region.Pages.Add(file);
                    try { root = (await CloudFiles.ReadObjectAsync(file, ct).ConfigureAwait(false)).Root; }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { GiveUp(region, ex.Message, false); return; }
                    if (AwsJson.Get(root, "Events") is not System.Text.Json.Nodes.JsonArray) { GiveUp(region, "The answer had no list of events.", false); return; }
                    DateTimeOffset? oldest = null;
                    foreach (var e in AwsJson.Items(root, "Events"))
                    {
                        count++;
                        if (AwsJson.Date(AwsJson.Text(e, "EventTime")) is { } at && !(oldest <= at)) oldest = at;
                    }
                    lock (_lock)
                    {
                        _events += count;
                        if (oldest < region.Reached) region.Reached = oldest < _from ? _from : oldest.Value;
                    }
                    next = AwsJson.Text(root, "NextToken");
                }
                if (next == null) lock (_lock) (region.Reached, region.Done) = (_from, true);
                Report(region);
                if (next == null) return;

                empty = count == 0 ? empty + 1 : 0;
                if (!tokens.Add(next)) { GiveUp(region, "AWS gave the same page again.", false); return; }
                if (empty == EmptyPagesInARow) { GiveUp(region, "AWS kept answering without events.", false); return; }
                token = next;
            }
        }

        /// <summary>One page. A call that AWS refuses as one too many is made again after a wait, a few times.</summary>
        private async Task<AwsAnswer> CallAsync(string region, string? token, string file, CancellationToken ct)
        {
            var extra = new List<string> { "--start-time", Time(_from), "--end-time", Time(_to), "--max-items", EventsPerCall.ToString(CultureInfo.InvariantCulture) };
            if (token != null) extra.Add("--starting-token=" + token);
            for (int tried = 1; ; tried++)
            {
                var answer = await run.StoreAsync(_cli, AwsCollection.Events, region, extra, file, true, ct).ConfigureAwait(false);
                if (AwsCli.IsThrottled(answer) && tried < ThrottledTries)
                {
                    await Task.Delay(run.ThrottleWait * tried, ct).ConfigureAwait(false);
                    continue;
                }
                if (answer.Outcome == AwsOutcome.Expired) StopWhenOver(AwsCli.IsOver(answer) ? run.Ended(answer) : await run.OverAsync(_cli, ct).ConfigureAwait(false));
                return answer;
            }
            static string Time(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        private void GiveUp(Region region, string reason, bool denied)
        {
            var what = CommandName(AwsCollection.Events) + (region.Reached < _to ? " before " + When(region.Reached) : "");
            lock (_lock) region.GaveUp = new CloudNotRead(what, region.Name, reason, denied, CloudPartKind.Activity);
            job.Log($"{region.Name}: not read. {reason}");
        }

        private void Report(Region region)
        {
            lock (_lock)
            {
                var line = $"{region.Name}: read back to {When(region.Reached)}";
                job.Log(line);
                job.Progress($"{line}. {_regions.Count(r => r.Done):N0} of {_regions.Count:N0} regions done, {_events:N0} events");
            }
        }

        public IReadOnlyList<CloudNotRead> NotRead() => _regions.Select(r => r.GaveUp).OfType<CloudNotRead>().ToList();

        /// <summary>Every region was given up.</summary>
        public bool NothingComplete => _regions.Count > 0 && _regions.All(r => r.GaveUp != null);

        /// <summary>The pages read, as the table's writer takes them.</summary>
        public IReadOnlyList<(string Path, string Full)> Pages() => _regions.SelectMany(r => r.Pages).Select(f => (run.SourceName(f), f)).ToList();

        /// <summary>A region answered, with events or without.</summary>
        public bool ReadAnything => _regions.Any(r => r.Done || r.Pages.Count > 0);

        /// <summary>What every region has reached, except those of which nothing was read: <see cref="Gaps"/> names them.</summary>
        public (DateTimeOffset? From, DateTimeOffset? To) Period()
        {
            var read = _regions.Where(r => r.Reached < _to).ToList();
            return read.Count == 0 ? (null, null) : (read.Max(r => r.Reached), _to);
        }

        /// <summary>The regions that were not read to the end, given up or stopped.</summary>
        public IReadOnlyList<CloudActivityGap> Gaps() => _regions.Where(r => !r.Done).Select(r => new CloudActivityGap(r.Name, r.Reached < _to ? r.Reached : null)).ToList();
    }
}
