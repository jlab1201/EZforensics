using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EzForensics.Core.Cloud;

/// <summary>
/// Reads untrusted JSON files with limits: gzip that expands without end, very deep nesting and very large single values end with an
/// <see cref="InvalidDataException"/> whose message is shown to the user.
/// </summary>
public static class CloudFiles
{
    public const long MaxConfigBytes = 100L << 20;
    /// <summary>For all configuration files of one import together: they are in memory at the same time.</summary>
    public const long MaxTotalConfigBytes = 250L << 20;
    private const int MaxItemBytes = 16 << 20, MaxDepth = 64;

    /// <summary>Opens a file, unpacking gzip by its content.</summary>
    public static Stream Open(string path)
    {
        var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, useAsync: true);
        try
        {
            Span<byte> magic = stackalloc byte[2];
            bool gz = f.Read(magic) == 2 && magic[0] == 0x1F && magic[1] == 0x8B;
            f.Position = 0;
            return gz ? new BoundedStream(new GZipStream(f, CompressionMode.Decompress), Math.Max(256L << 20, f.Length * 200)) : f;
        }
        catch { f.Dispose(); throw; }
    }

    /// <summary>The whole file as one object, null when the JSON is something else; and its size, unpacked.</summary>
    public static async Task<(JsonObject? Root, long Bytes)> ReadObjectAsync(string path, CancellationToken ct)
    {
        await using var s = Open(path);
        await using var limited = new BoundedStream(s, MaxConfigBytes);
        try { return (Checked(await JsonNode.ParseAsync(limited, null, new JsonDocumentOptions { MaxDepth = MaxDepth }, ct).ConfigureAwait(false)) as JsonObject, limited.Position); }
        catch (JsonException ex) { throw Explain(ex); }
    }

    /// <summary>
    /// JsonNode reports a repeated key or a broken character only when that value is first read, with an exception no reader expects.
    /// Reading everything here once turns it into a damaged file.
    /// </summary>
    internal static JsonNode? Checked(JsonNode? node)
    {
        try { Visit(node); return node; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { throw new InvalidDataException("The file is not valid JSON.", ex); }

        static void Visit(JsonNode? n)
        {
            if (n is JsonObject o) foreach (var (_, v) in o) Visit(v);
            else if (n is JsonArray a) foreach (var x in a) Visit(x);
            else if (n is JsonValue v) v.TryGetValue<string>(out _);
        }
    }

    /// <summary>The first property names of the file, and of the first object in its first list, without reading it all.</summary>
    public static async Task<(IReadOnlyList<string> Keys, IReadOnlyList<string> FirstItemKeys)> PeekAsync(string path, CancellationToken ct)
    {
        await using var s = Open(path);
        var buf = new byte[1 << 20];
        int len = await s.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (len == 0) throw new InvalidDataException("The file is empty.");
        return Peek(buf.AsSpan(0, len), len < buf.Length);
    }

    private static (IReadOnlyList<string>, IReadOnlyList<string>) Peek(ReadOnlySpan<byte> data, bool final)
    {
        List<string> keys = new(), first = new();
        var r = new Utf8JsonReader(SkipBom(data), final, new JsonReaderState(new JsonReaderOptions { MaxDepth = MaxDepth }));
        try
        {
            // depth of the first object that is an item of a list (root list: 1, a list under a root key: 2)
            int item = -1;
            bool done = false;
            while (r.Read())
            {
                if (r.TokenType == JsonTokenType.StartArray && r.CurrentDepth <= 1 && !done && item < 0) item = r.CurrentDepth + 1;
                else if (r.TokenType == JsonTokenType.EndObject && r.CurrentDepth == item) { done = true; item = -1; }
                else if (r.TokenType == JsonTokenType.EndArray && r.CurrentDepth == item - 1) item = -1;
                else if (r.TokenType == JsonTokenType.PropertyName)
                {
                    if (item > 0 && r.CurrentDepth == item + 1) first.Add(r.GetString()!);
                    else if (r.CurrentDepth == 1) keys.Add(r.GetString()!);
                }
            }
        }
        catch (InvalidOperationException ex) { throw new InvalidDataException("The file is not valid JSON.", ex); }
        catch (JsonException ex) { if (keys.Count == 0 && first.Count == 0 || ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase)) throw Explain(ex); }
        return (keys, first);
    }

    private static ReadOnlySpan<byte> SkipBom(ReadOnlySpan<byte> s) => s.StartsWith("\uFEFF"u8) ? s[3..] : s;

    /// <summary>
    /// Streams the objects of the file's list: the root list, or the list under one of <paramref name="listKeys"/>. Items read before a damaged
    /// part are returned before the exception.
    /// </summary>
    public static async IAsyncEnumerable<JsonObject> ReadItemsAsync(Stream s, IReadOnlyList<string> listKeys, [EnumeratorCancellation] CancellationToken ct)
    {
        var buf = ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            int len = 0, pos = 0;
            bool eof = false, bom = true;
            var scan = new ItemScanner(listKeys);
            while (true)
            {
                if (bom && (len >= 3 || eof)) { if (buf.AsSpan(0, len).StartsWith("\uFEFF"u8)) pos = 3; bom = false; }
                while (!bom)
                {
                    var item = scan.Next(buf.AsSpan(pos, len - pos), eof, out int used, out bool more);
                    pos += used;
                    if (item != null) { yield return item; continue; }
                    if (scan.Done) yield break;
                    if (more) break;
                }
                if (eof) throw new InvalidDataException("The file is cut off.");
                ct.ThrowIfCancellationRequested();
                if (pos > 0) { Buffer.BlockCopy(buf, pos, buf, 0, len - pos); len -= pos; pos = 0; }
                if (len == buf.Length)
                {
                    if (buf.Length >= MaxItemBytes) throw new InvalidDataException("One entry in the file is too large.");
                    var bigger = ArrayPool<byte>.Shared.Rent(buf.Length * 2);
                    Buffer.BlockCopy(buf, 0, bigger, 0, len);
                    ArrayPool<byte>.Shared.Return(buf);
                    buf = bigger;
                }
                int n = await s.ReadAsync(buf.AsMemory(len), ct).ConfigureAwait(false);
                if (n == 0) eof = true;
                len += n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }

    /// <summary>Resumable position in the token stream: finds the list, then hands out one whole object at a time.</summary>
    private sealed class ItemScanner
    {
        private readonly IReadOnlyList<string> _keys;
        private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = MaxDepth });
        private bool _inList, _keySeen;
        private int _listDepth;
        public bool Done { get; private set; }

        public ItemScanner(IReadOnlyList<string> keys) => _keys = keys;

        public JsonObject? Next(ReadOnlySpan<byte> data, bool final, out int used, out bool more)
        {
            var r = new Utf8JsonReader(data, final, _state);
            used = 0;
            more = false;
            try
            {
                while (true)
                {
                    var before = r;
                    if (!r.Read()) { more = !final || !Done; Save(ref r, ref used); return null; }
                    if (!_inList)
                    {
                        if (r.TokenType == JsonTokenType.StartArray && (r.CurrentDepth == 0 || _keySeen)) { _inList = true; _listDepth = r.CurrentDepth; }
                        else if (r.TokenType == JsonTokenType.PropertyName) _keySeen = r.CurrentDepth == 1 && _keys.Contains(r.GetString()!);
                        else if (r.CurrentDepth == 0 && r.TokenType != JsonTokenType.StartObject) { Done = true; Save(ref r, ref used); return null; }
                        else _keySeen = false;
                        continue;
                    }
                    if (r.TokenType == JsonTokenType.EndArray && r.CurrentDepth == _listDepth) { Done = true; Save(ref r, ref used); return null; }
                    if (r.TokenType != JsonTokenType.StartObject || r.CurrentDepth != _listDepth + 1) continue;
                    var whole = r;
                    if (!whole.TrySkip()) { more = true; Save(ref before, ref used); return null; }
                    var node = (JsonObject)Checked(JsonNode.Parse(data[(int)r.TokenStartIndex..(int)whole.BytesConsumed], null, new JsonDocumentOptions { MaxDepth = MaxDepth }))!;
                    r = whole;
                    Save(ref r, ref used);
                    return node;
                }
            }
            catch (JsonException ex) { throw Explain(ex); }
            catch (InvalidOperationException ex) { throw new InvalidDataException("The file is not valid JSON.", ex); }
        }

        private void Save(ref Utf8JsonReader r, ref int used) { _state = r.CurrentState; used = (int)r.BytesConsumed; }
    }

    private static InvalidDataException Explain(JsonException ex) => new(
        ex.Message.Contains("depth", StringComparison.OrdinalIgnoreCase) ? "The JSON is nested too deeply."
        : ex.Message.Contains("end of data", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("isFinalBlock", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("incomplete", StringComparison.OrdinalIgnoreCase)
            ? "The file is cut off." : "The file is not valid JSON.", ex);

    /// <summary>Fails instead of delivering more than <paramref name="max"/> bytes.</summary>
    private sealed class BoundedStream(Stream inner, long max) : Stream
    {
        private long _read;
        private int Count(int n) => (_read += n) > max ? throw new InvalidDataException("The file is too large, or expands to far more than its size.") : n;
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
