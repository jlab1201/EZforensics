using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using EzForensics.Core.Platforms;
using Sylvan.Data.Csv;

namespace EzForensics.Core.Cloud;

/// <summary>
/// The columns of a profile's CSV files, written and read in one place. What a person reads comes first; the columns after it are what is
/// needed to load the same data again.
/// </summary>
internal static class CloudTables
{
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss.FFFFFFF";
    /// <summary>Not allowed in Windows file names, so a list of files can be split again.</summary>
    private const char FileSeparator = '|';

    /// <summary>One level more than any file may have: per-resource answers are nested into the resource.</summary>
    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, MaxDepth = 128 };
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 128 };

    private static readonly string[] ResourceColumns =
    {
        "Name", "Type", "Service", "Located in", "Region", "Account", "Created UTC", "Native ID", "ARN", "Details",
        "Provider", "Resource ID", "Parent ID", "Facts", "Raw files", "JSON",
    };
    private static readonly string[] RelationColumns = { "From", "Relation", "To", "Reverse", "From ID", "To ID" };
    private static readonly string[] EventColumns =
    {
        "Time UTC", "Event", "Source", "Actor", "Access key", "Source IP", "User agent", "Account", "Region", "Error", "Resources", "Request", "Event ID", "Resource IDs", "Raw file",
    };
    private static readonly string[] CheckColumns =
    {
        "Severity", "Check", "Resource", "Resource type", "Account", "Region", "Reason", "Meaning", "Fix", "Check ID", "Resource ID", "Raw file",
    };

    public static ArtifactCsvWriter Create(string dir, string file) => new(Path.Combine(dir, file), Columns(file));

    private static string[] Columns(string file) => file switch
    {
        CloudPaths.Resources => ResourceColumns,
        CloudPaths.Relations => RelationColumns,
        CloudPaths.Activity => EventColumns,
        CloudPaths.Checks => CheckColumns,
        _ => throw new ArgumentException(file, nameof(file)),
    };

    public static void Write(ArtifactCsvWriter w, CloudResource r, string locatedIn) => w.WriteRow(
        r.Name, r.Type, r.Service, locatedIn, r.Region, r.Account, Time(r.Created), r.NativeId, r.Arn, string.Join("; ", r.Facts.Select(f => f.Label + ": " + f.Value)),
        r.Provider, r.Id, r.ParentId, JsonSerializer.Serialize(r.Facts, Json), string.Join(FileSeparator, r.RawFiles), r.Json.ToJsonString(Json));

    public static void Write(ArtifactCsvWriter w, CloudRelation r, Func<string, string> name) =>
        w.WriteRow(name(r.FromId), r.Kind, name(r.ToId), r.Reverse, r.FromId, r.ToId);

    public static void Write(ArtifactCsvWriter w, CloudEvent e, Func<string, string> name) => w.WriteRow(
        Time(e.Time), e.Name, e.Source, e.Actor, e.AccessKey, e.SourceIp, e.UserAgent, e.Account, e.Region, e.Error, string.Join("; ", e.ResourceIds.Select(name)), e.Request, e.EventId,
        e.ResourceIds.Count == 0 ? "" : JsonSerializer.Serialize(e.ResourceIds, Json), e.RawFile);

    public static void Write(ArtifactCsvWriter w, CloudCheck c) => w.WriteRow(
        c.Severity, c.Title, c.ResourceName, c.ResourceType, c.Account, c.Region, c.Reason, c.Meaning, c.Fix, c.CheckId, c.ResourceId, c.RawFile);

    public static CloudResource Resource(Func<string, string> cell) => new()
    {
        Name = cell("Name"), Type = cell("Type"), Service = cell("Service"), Region = cell("Region"), Account = cell("Account"), Created = Time(cell("Created UTC")),
        NativeId = cell("Native ID"), Arn = NullIfEmpty(cell("ARN")), Provider = cell("Provider"), ParentId = NullIfEmpty(cell("Parent ID")),
        Facts = JsonSerializer.Deserialize<List<CloudFact>>(cell("Facts"), Json)!, RawFiles = cell("Raw files").Split(FileSeparator, StringSplitOptions.RemoveEmptyEntries),
        Json = (JsonObject)JsonNode.Parse(cell("JSON"), null, ParseOptions)!,
    };

    public static CloudRelation Relation(Func<string, string> cell) => new(cell("From ID"), cell("To ID"), cell("Relation"), cell("Reverse"));

    public static IReadOnlyList<string> EventResources(Func<string, string> cell) =>
        cell("Resource IDs") is { Length: > 0 } ids ? JsonSerializer.Deserialize<List<string>>(ids, Json)! : Array.Empty<string>();

    public static CloudEvent Event(Func<string, string> cell, IReadOnlyList<string> resources) => new(
        cell("Event ID"), Time(cell("Time UTC")), cell("Event"), cell("Source"), cell("Actor"), cell("Source IP"), cell("User agent"),
        cell("Account"), cell("Region"), cell("Error"), cell("Request"), resources, cell("Raw file"), cell("Access key"));

    public static CloudCheck Check(Func<string, string> cell) => new(
        cell("Check ID"), cell("Severity"), cell("Check"), cell("Meaning"), cell("Fix"), cell("Account"), cell("Region"),
        cell("Resource ID"), cell("Resource"), cell("Resource type"), cell("Raw file"), cell("Reason"));

    /// <summary>Calls <paramref name="row"/> with a cell reader for each data row, in file order.</summary>
    /// <exception cref="InvalidDataException">The file is not there or has other columns: an empty result would say that nothing was found.</exception>
    public static void Read(string dir, string file, Action<Func<string, string>> row, CancellationToken ct)
    {
        var path = Path.Combine(dir, file);
        if (!File.Exists(path)) throw new InvalidDataException($"{file} is missing from the profile's Cloud folder. It was renamed, moved or deleted.");
        using var text = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false));
        using var r = CsvDataReader.Create(text, new CsvDataReaderOptions { HasHeaders = true, Delimiter = ',', BufferSize = 1 << 16, MaxBufferSize = 1 << 28 });
        var found = Enumerable.Range(0, r.FieldCount).Select(r.GetName).ToHashSet();
        if (Columns(file).FirstOrDefault(c => !found.Contains(c)) is { } missing) throw new InvalidDataException($"{file} has no column \"{missing}\". Import the files again.");
        string Cell(string name) => r.GetString(r.GetOrdinal(name));
        while (r.Read())
        {
            ct.ThrowIfCancellationRequested();
            row(Cell);
        }
    }

    private static string Time(DateTimeOffset? t) => t?.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture) ?? "";
    private static DateTimeOffset? Time(string s) =>
        DateTimeOffset.TryParseExact(s, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) ? t : null;
    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}
