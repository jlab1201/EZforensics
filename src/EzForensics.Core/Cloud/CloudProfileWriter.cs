using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EzForensics.Core.Cloud.Aws;

namespace EzForensics.Core.Cloud;

/// <summary>
/// Writes a profile's tables and profile.json, for an import and for a scan. A table is written once, into a folder that does not have it yet.
/// Raw files are (path as profile.json names it, full path).
/// </summary>
public static class CloudProfileWriter
{
    /// <summary>Resources.csv and Relations.csv.</summary>
    public static void Resources(string dir, CloudSnapshot s)
    {
        var where = CloudHierarchy.LocatedIn(s);
        var names = s.Resources.ToDictionary(r => r.Id, r => r.Name);
        using (var w = CloudTables.Create(dir, CloudPaths.Resources))
        {
            foreach (var r in s.Resources) CloudTables.Write(w, r, where[r.Id]);
            w.Commit();
        }
        using (var w = CloudTables.Create(dir, CloudPaths.Relations))
        {
            foreach (var r in s.Relations) CloudTables.Write(w, r, id => names.GetValueOrDefault(id, id));
            w.Commit();
        }
    }

    /// <summary>Activity.csv from log files. An event in two of them is written once. Returns the number of rows.</summary>
    /// <param name="account">Called with the account of each event.</param>
    public static async Task<long> Activity(string dir, IEnumerable<(string Path, string Full)> files, ICloudLinker linker, Func<string, string> name,
        Action<string> account, List<SkippedFile> skipped, Action<string> log, CancellationToken ct)
    {
        using var w = CloudTables.Create(dir, CloudPaths.Activity);
        var seen = new HashSet<UInt128>();
        await ReadEachAsync(files, (s, f, unreadable) => CloudTrailReader.ReadAsync(s, f, linker, ct, unreadable), e =>
        {
            if (e.EventId.Length > 0 && !seen.Add(IdHash(e.EventId))) return;
            CloudTables.Write(w, e, name);
            account(e.Account);
            if (w.Rows % 100_000 == 0) log($"{w.Rows:N0} events so far...");
        }, skipped, log, ct).ConfigureAwait(false);
        w.Commit();
        return w.Rows;
    }

    /// <summary>SecurityChecks.csv from Prowler results. Returns the number of failed checks.</summary>
    public static async Task<int> Checks(string dir, IEnumerable<(string Path, string Full)> files, ICloudLinker linker,
        Action<string> account, List<SkippedFile> skipped, Action<string> log, CancellationToken ct)
    {
        using var w = CloudTables.Create(dir, CloudPaths.Checks);
        var seen = new HashSet<CloudCheck>();
        await ReadEachAsync(files, (s, f, _) => OcsfChecks.ReadAsync(s, f, linker, ct), c =>
        {
            if (!seen.Add(c with { RawFile = "" })) return;
            CloudTables.Write(w, c);
            account(c.Account);
        }, skipped, log, ct).ConfigureAwait(false);
        w.Commit();
        return seen.Count;
    }

    /// <summary>
    /// Writes profile.json into the profile's Cloud folder, replacing it in one step so that a reader never sees half a file. Two writers of
    /// one profile must not run at once: the caller holds the lock.
    /// </summary>
    public static void Info(string cloudDir, CloudProfileInfo info)
    {
        var temp = System.IO.Path.Combine(cloudDir, CloudPaths.ProfileFile + ".tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(info, CloudProfileStore.Json), new UTF8Encoding(false));
        var file = System.IO.Path.Combine(cloudDir, CloudPaths.ProfileFile);
        HeldFile.Use(cloudDir, () =>
        {
            lock (CloudProfileStore.FileLock)
            {
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
        });
    }

    /// <summary>A file that breaks partway keeps what came before it.</summary>
    private static async Task ReadEachAsync<T>(IEnumerable<(string Path, string Full)> files, Func<Stream, string, Action, IAsyncEnumerable<T>> read, Action<T> each,
        List<SkippedFile> skipped, Action<string> log, CancellationToken ct)
    {
        foreach (var (path, full) in files)
        {
            ct.ThrowIfCancellationRequested();
            int unreadable = 0;
            try
            {
                await using var s = CloudFiles.Open(full);
                await foreach (var x in read(s, path, () => unreadable++).ConfigureAwait(false)) each(x);
            }
            catch (InvalidDataException ex)
            {
                skipped.Add(new SkippedFile(path, ex.Message + " What came before the damaged part was imported."));
                log($"{path}: {ex.Message} What came before the damaged part was imported.");
            }
            if (unreadable > 0) skipped.Add(new SkippedFile(path, $"{unreadable:N0} {(unreadable == 1 ? "entry" : "entries")} could not be read as an event. The rest was imported."));
        }
    }

    /// <summary>16 bytes per event instead of its whole ID: a log can hold hundreds of millions.</summary>
    private static UInt128 IdHash(string id) => BinaryPrimitives.ReadUInt128LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
}
