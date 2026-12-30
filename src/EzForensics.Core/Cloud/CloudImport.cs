using EzForensics.Core.Cloud.Aws;

namespace EzForensics.Core.Cloud;

public enum CloudFileKind { Config, Log, Checks }
public sealed record CloudFile(string RelPath, CloudFileKind Kind);
public sealed record SkippedFile(string Path, string Reason);

/// <summary>What was found in a folder, before anything is written.</summary>
public sealed record CloudImportPreview(string Folder, CloudSnapshot Snapshot, IReadOnlyList<CloudFile> Files, IReadOnlyList<SkippedFile> Skipped, bool AccountNeeded)
{
    public IReadOnlyList<string> Accounts => Snapshot.Resources.Select(r => r.Account).Distinct().ToList();
    public int LogFiles => Files.Count(f => f.Kind == CloudFileKind.Log);
    public int CheckFiles => Files.Count(f => f.Kind == CloudFileKind.Checks);
    /// <summary>What the user chose: the folder, or the archive that was unpacked into it.</summary>
    public string Source { get; init; } = Folder;
    /// <summary>Holds the unpacked archive until <see cref="CloudImport.Discard"/>; null for a folder.</summary>
    internal string? TempFolder { get; init; }
    internal IReadOnlyList<SkippedFile> ArchiveNotes { get; init; } = Array.Empty<SkippedFile>();
}

/// <summary>Reads cloud files into a profile. Files are recognised by content, never by name.</summary>
public static partial class CloudImport
{
    /// <param name="sourceName">The name a file had before it was stored under a shorter one; the name says what is in some files.</param>
    public static Task<CloudImportPreview> InspectAsync(string folder, string? accountId, CancellationToken ct, long maxTotalConfig = CloudFiles.MaxTotalConfigBytes,
        Func<string, string>? sourceName = null) => Task.Run(async () =>
    {
        var root = Path.GetFullPath(folder);
        var files = new List<CloudFile>();
        var skipped = new List<SkippedFile>();
        var docs = new List<AwsDocument>();
        long total = 0;
        foreach (var path in Walk(root, skipped))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(root, path);
            if (sourceName != null) rel = sourceName(rel);
            try
            {
                var (keys, itemKeys) = await CloudFiles.PeekAsync(path, ct).ConfigureAwait(false);
                if (CloudTrailReader.IsLog(keys, itemKeys)) files.Add(new CloudFile(rel, CloudFileKind.Log));
                else if (OcsfChecks.IsResults(keys, itemKeys)) files.Add(new CloudFile(rel, CloudFileKind.Checks));
                else if (new FileInfo(path).Length > CloudFiles.MaxConfigBytes) skipped.Add(new SkippedFile(rel, "Too large for a configuration file."));
                else
                {
                    // decided now, so that files that are not used do not add up in memory
                    var (json, bytes) = await CloudFiles.ReadObjectAsync(path, ct).ConfigureAwait(false);
                    string? reason = null;
                    if (json != null && CloudTrailReader.IsEmptyLog(json)) files.Add(new CloudFile(rel, CloudFileKind.Log));
                    else if (json == null || !AwsConfigParser.Recognises(new AwsDocument(rel, json), out reason)) skipped.Add(new SkippedFile(rel, reason ?? NotKnown));
                    else if (total + bytes > maxTotalConfig) skipped.Add(new SkippedFile(rel, $"Not imported: the configuration files are larger than {maxTotalConfig >> 20:N0} MB together. Import this part as another profile."));
                    else { total += bytes; docs.Add(new AwsDocument(rel, json)); }
                }
            }
            catch (InvalidDataException ex) { skipped.Add(new SkippedFile(rel, ex.Message)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped.Add(new SkippedFile(rel, "The file can't be opened.")); }
        }
        var parsed = AwsConfigParser.Parse(docs, accountId);
        skipped.AddRange(parsed.Unused.Select(u => new SkippedFile(u, NotKnown)));
        skipped.AddRange(parsed.Skipped);
        var unused = parsed.Unused.ToHashSet();
        files.AddRange(docs.Where(d => !unused.Contains(d.RelPath)).Select(d => new CloudFile(d.RelPath, CloudFileKind.Config)));
        return new CloudImportPreview(root, parsed.Snapshot, files, skipped, parsed.AccountNeeded);
    }, ct);

    private const string NotKnown = "Not a cloud file this version can read.";

    /// <summary>Every file below the folder. Links are listed as skipped and not followed.</summary>
    private static IEnumerable<string> Walk(string root, List<SkippedFile> skipped)
    {
        var stack = new Stack<string>(new[] { root });
        while (stack.TryPop(out var dir))
        {
            List<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped.Add(new SkippedFile(Path.GetRelativePath(root, dir), "The folder can't be opened.")); continue; }
            foreach (var e in entries)
            {
                if (e.LinkTarget != null) skipped.Add(new SkippedFile(Path.GetRelativePath(root, e.FullName), "A link to another place. Not followed."));
                else if (e is DirectoryInfo) stack.Push(e.FullName);
                else yield return e.FullName;
            }
        }
    }
}
