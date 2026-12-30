using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace EzForensics.Core.Cloud;

/// <summary>A file in <c>raw</c>. <paramref name="StoredAs"/> is its name there when <paramref name="Path"/> (as in the source) was too long; null = the same.</summary>
public sealed record CloudRawFile(string Path, string Sha256, string? StoredAs = null);

/// <summary>Where one part of a scan is. An imported part is Done or NotIncluded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CloudPartState>))]
public enum CloudPartState { NotIncluded, Waiting, Running, Done, Stopped, Failed }

/// <param name="Reason">Why it was stopped or failed. Written to profile.json: it must hold no secret.</param>
public sealed record CloudPart(CloudPartState State, string? Reason = null);

[JsonConverter(typeof(JsonStringEnumConverter<CloudPartKind>))]
public enum CloudPartKind { Resources, Activity, Checks }

/// <summary>Something a scan could not read. <paramref name="Denied"/>: the access does not allow it.</summary>
public sealed record CloudNotRead(string What, string Region, string Reason, bool Denied, CloudPartKind Part = CloudPartKind.Resources);

/// <summary>A region whose activity log was not read to the end. <paramref name="From"/>: it was read from then on; null = not at all.</summary>
public sealed record CloudActivityGap(string Region, DateTimeOffset? From);

/// <summary>profile.json. A part that was not in the source has Included = false: show "Not included", never its count.</summary>
public sealed record CloudProfileInfo
{
    /// <summary><c>&lt;case&gt;\&lt;Profile&gt;</c>.</summary>
    [JsonIgnore] public string Dir { get; init; } = "";
    /// <summary>The folder name, so a profile renamed in Analyze shows its new name.</summary>
    [JsonIgnore] public string Name => Path.GetFileName(Dir);
    public required string Provider { get; init; }
    /// <summary>"import" or "scan".</summary>
    public required string SourceKind { get; init; }
    public required string SourcePath { get; init; }
    public required IReadOnlyList<string> Accounts { get; init; }
    public required DateTimeOffset StartedUtc { get; init; }
    public required DateTimeOffset FinishedUtc { get; init; }
    public required bool ResourcesIncluded { get; init; }
    public required bool ActivityIncluded { get; init; }
    public required bool ChecksIncluded { get; init; }
    public required int Resources { get; init; }
    public required int Relations { get; init; }
    public required long Events { get; init; }
    /// <summary>Failed checks.</summary>
    public required int Checks { get; init; }
    public required IReadOnlyList<SkippedFile> Skipped { get; init; }
    public required IReadOnlyList<CloudRawFile> Files { get; init; }

    // Only a scan writes these. Its parts fill in one by one: the Included flags above say whose tables are there to read.
    public CloudPart? ResourcesPart { get; init; }
    public CloudPart? ActivityPart { get; init; }
    public CloudPart? ChecksPart { get; init; }
    /// <summary>Why the access did not work: nothing was read.</summary>
    public string? Failure { get; init; }
    /// <summary>The ARN the scan ran as, to tell its own events from others.</summary>
    public string? ScanIdentity { get; init; }
    public IReadOnlyList<CloudNotRead>? NotRead { get; init; }
    /// <summary>The period the activity log covers in every region, except those <see cref="ActivityGaps"/> says were not read at all.</summary>
    public DateTimeOffset? ActivityFrom { get; init; }
    public DateTimeOffset? ActivityTo { get; init; }
    public IReadOnlyList<CloudActivityGap>? ActivityGaps { get; init; }

    /// <summary>Some of this part could not be read, also when the part itself is Done.</summary>
    public bool IsIncomplete(CloudPartKind part) => NotRead?.Any(n => n.Part == part) == true;

    [JsonIgnore] public CloudPart ResourcesState => ResourcesPart ?? Imported(ResourcesIncluded);
    [JsonIgnore] public CloudPart ActivityState => ActivityPart ?? Imported(ActivityIncluded);
    [JsonIgnore] public CloudPart ChecksState => ChecksPart ?? Imported(ChecksIncluded);
    private static CloudPart Imported(bool included) => new(included ? CloudPartState.Done : CloudPartState.NotIncluded);
}

/// <summary>An import that is not a finished profile. Its <c>raw</c> folder can hold passwords from the account.</summary>
public sealed record CloudUnfinished(string Dir, DateTimeOffset StartedUtc, string Reason);

/// <summary>What the log says about one resource: how many events, and the newest of them (newest first).</summary>
public sealed record CloudActivity(long Total, IReadOnlyList<CloudEvent> Newest);

/// <summary>A check and its 0-based row in SecurityChecks.csv.</summary>
public sealed record CloudCheckRow(long Row, CloudCheck Check);

/// <param name="ResourceRows"><see cref="CloudResource.Id"/> to its 0-based row in Resources.csv.</param>
/// <param name="Activity">By <see cref="CloudResource.Id"/>; a resource without events is not in it.</param>
public sealed record CloudProfile(CloudProfileInfo Info, CloudSnapshot Snapshot, IReadOnlyDictionary<string, long> ResourceRows,
    IReadOnlyDictionary<string, CloudActivity> Activity, IReadOnlyList<CloudCheckRow> Checks);

/// <summary>Reads the cloud profiles of a case. <see cref="CloudProfileWriter"/> writes them; a scan replaces profile.json while it runs.</summary>
public static class CloudProfileStore
{
    public const int MaxEventsPerResource = 200;

    /// <summary>Held while profile.json is read or replaced: Windows does not let a file be moved over one that is open.</summary>
    internal static readonly object FileLock = new();

    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, Encoder = CloudTables.Json.Encoder };

    /// <summary>The finished profiles, newest first. A folder without a readable profile.json (still running, or the app was closed) is not one.</summary>
    public static IReadOnlyList<CloudProfileInfo> List(string caseDir) => Case.CaseIndex.Load(caseDir).CloudProfiles
        .Select(name => ReadInfo(Path.Combine(caseDir, name))).OfType<CloudProfileInfo>().OrderByDescending(p => p.StartedUtc).ToList();

    /// <summary>Imports that did not finish (the app was closed): a profile folder with <c>raw</c> in it but no readable profile.json. Also the running ones.</summary>
    public static IReadOnlyList<CloudUnfinished> Unfinished(string caseDir) => Case.CaseIndex.Load(caseDir).CloudProfiles
        .Select(name => Path.GetFullPath(Path.Combine(caseDir, name))).Where(dir => Directory.Exists(Path.Combine(dir, CloudPaths.Category, CloudPaths.RawFolder)) && ReadInfo(dir) == null)
        .Select(dir => new CloudUnfinished(dir, Directory.GetCreationTimeUtc(dir),
            File.Exists(Path.Combine(dir, CloudPaths.Category, CloudPaths.ProfileFile)) ? "Its profile.json can't be read." : "The import did not finish.")).ToList();

    private static CloudProfileInfo? ReadInfo(string profileDir)
    {
        try
        {
            string text;
            lock (FileLock) text = File.ReadAllText(Path.Combine(profileDir, CloudPaths.Category, CloudPaths.ProfileFile));
            var info = JsonSerializer.Deserialize<CloudProfileInfo>(text, Json);
            return info == null ? null : info with { Dir = Path.GetFullPath(profileDir) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <param name="profileDir"><see cref="CloudProfileInfo.Dir"/>.</param>
    public static Task<CloudProfile> LoadAsync(string profileDir, CancellationToken ct) => Task.Run(() =>
    {
        var info = ReadInfo(profileDir) ?? throw new InvalidDataException("This profile did not finish.");
        var dir = Path.Combine(profileDir, CloudPaths.Category);
        var resources = new List<CloudResource>();
        var rows = new Dictionary<string, long>();
        if (info.ResourcesIncluded) CloudTables.Read(dir, CloudPaths.Resources, c => { var r = CloudTables.Resource(c); rows[r.Id] = resources.Count; resources.Add(r); }, ct);
        var relations = new List<CloudRelation>();
        if (info.ResourcesIncluded) CloudTables.Read(dir, CloudPaths.Relations, c => relations.Add(CloudTables.Relation(c)), ct);
        var checks = info.ChecksIncluded ? ReadChecks(dir, ct) : new();
        return new CloudProfile(info, new CloudSnapshot(resources, relations), rows, info.ActivityIncluded ? ReadActivity(dir, ct) : new(), checks);
    }, ct);

    /// <summary>One part on its own, for a profile that is open when a scan finishes it.</summary>
    public static Task<IReadOnlyDictionary<string, CloudActivity>> LoadActivityAsync(string profileDir, CancellationToken ct) =>
        Task.Run<IReadOnlyDictionary<string, CloudActivity>>(() => ReadActivity(Path.Combine(profileDir, CloudPaths.Category), ct), ct);

    public static Task<IReadOnlyList<CloudCheckRow>> LoadChecksAsync(string profileDir, CancellationToken ct) =>
        Task.Run<IReadOnlyList<CloudCheckRow>>(() => ReadChecks(Path.Combine(profileDir, CloudPaths.Category), ct), ct);

    private static List<CloudCheckRow> ReadChecks(string dir, CancellationToken ct)
    {
        var checks = new List<CloudCheckRow>();
        CloudTables.Read(dir, CloudPaths.Checks, c => checks.Add(new CloudCheckRow(checks.Count, CloudTables.Check(c))), ct);
        return checks;
    }

    /// <summary>Streams the log and keeps only the newest events of each resource: the file can be larger than memory.</summary>
    private static Dictionary<string, CloudActivity> ReadActivity(string dir, CancellationToken ct)
    {
        var all = new Dictionary<string, (long Total, PriorityQueue<CloudEvent, DateTimeOffset> Newest)>();
        CloudTables.Read(dir, CloudPaths.Activity, c =>
        {
            var ids = CloudTables.EventResources(c);
            if (ids.Count == 0) return;
            var e = CloudTables.Event(c, ids);
            foreach (var id in ids)
            {
                var (total, newest) = all.TryGetValue(id, out var a) ? a : (0, new PriorityQueue<CloudEvent, DateTimeOffset>());
                newest.Enqueue(e, e.Time ?? DateTimeOffset.MinValue);
                if (newest.Count > MaxEventsPerResource) newest.Dequeue();
                all[id] = (total + 1, newest);
            }
        }, ct);
        return all.ToDictionary(a => a.Key, a => new CloudActivity(a.Value.Total, a.Value.Newest.UnorderedItems.OrderByDescending(x => x.Priority).Select(x => x.Element).ToList()));
    }

    /// <summary>
    /// The JSON of one resource with its hidden values, read again from <c>raw</c>. Null when a file is missing or is not the one that was
    /// imported. Only for showing on a click: never store, log or hand on the result.
    /// </summary>
    public static Task<JsonObject?> ReadUnredactedAsync(CloudProfileInfo profile, CloudResource resource, CancellationToken ct) => Task.Run(async () =>
    {
        var raw = Path.Combine(profile.Dir, CloudPaths.Category, CloudPaths.RawFolder);
        var files = new List<(string RelPath, string Full)>();
        foreach (var rel in resource.RawFiles)
        {
            if (profile.Files.FirstOrDefault(f => f.Path == rel) is not { } file || Inside(raw, file.StoredAs ?? file.Path) is not { } full) return null;
            try
            {
                await using var s = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant() != file.Sha256) return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            files.Add((rel, full));
        }
        return await CloudImport.ReadUnredactedAsync(files, resource, ct).ConfigureAwait(false);
    }, ct);

    /// <summary>The full path of a file below <paramref name="dir"/>; null when it would be somewhere else.</summary>
    internal static string? Inside(string dir, string rel)
    {
        var full = Path.GetFullPath(Path.Combine(dir, rel));
        return full.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
    }
}
