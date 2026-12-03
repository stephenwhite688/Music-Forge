using System.Buffers;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace AudioForge.Streaming;

/// <summary>
/// Opens an internet-radio HTTP stream with ICY/Shoutcast support.
/// Sends <c>Icy-MetaData: 1</c>, parses the station headers
/// (<c>icy-name</c>, <c>icy-genre</c>, <c>icy-metaint</c>,
/// <c>content-type</c>), and returns the response body wrapped in a
/// metadata-stripping stream when the station sends in-stream metadata.
/// </summary>
public static class IcyStream
{
    private static readonly HttpClient Http = new()
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    static IcyStream()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("AudioForge/1.0");
        Http.DefaultRequestHeaders.Accept.ParseAdd("audio/*,application/*,*/*;q=0.1");
    }

    /// <summary>ICY/Shoutcast metadata announced by the station.</summary>
    public sealed class StationInfo
    {
        public string Name { get; init; } = "";
        public string Genre { get; init; } = "";
        public string? Url { get; init; }
        public string ContentType { get; init; } = "";
        /// <summary>Bytes of audio between metadata blocks (0 = none).</summary>
        public int MetadataInterval { get; init; }
        /// <summary>True when the station identified itself via ICY headers.</summary>
        public bool IsIcy { get; init; }
    }

    /// <summary>
    /// One ICY in-stream metadata block parsed into key/value fields.
    /// Stations send <c>StreamTitle='...';StreamUrl='...';</c> plus any
    /// extra keys they like (genre, news tickers, request lines, etc.).
    /// </summary>
    public sealed class StreamMetadata
    {
        private readonly Dictionary<string, string> _fields;

        public StreamMetadata(IDictionary<string, string> fields) =>
            _fields = new Dictionary<string, string>(fields, StringComparer.OrdinalIgnoreCase);

        /// <summary>All fields carried by the block.</summary>
        public IReadOnlyDictionary<string, string> Fields => _fields;

        /// <summary>Current song/show title (<c>StreamTitle</c>), if sent.</summary>
        public string? Title =>
            _fields.TryGetValue("StreamTitle", out var v) && v.Length > 0 ? v : null;

        /// <summary>Link the station attached to this block (<c>StreamUrl</c>), if sent.</summary>
        public string? Url =>
            _fields.TryGetValue("StreamUrl", out var v) && v.Length > 0 ? v : null;

        /// <summary>Looks up a field by name (case-insensitive).</summary>
        public string? this[string key] =>
            _fields.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
    }

    public sealed class OpenedStream : IDisposable
    {
        public required Stream Data { get; init; }
        public required StationInfo Info { get; init; }
        public required HttpResponseMessage Response { get; init; }

        /// <summary>
        /// Raised on the reader's thread each time an ICY metadata block
        /// arrives. Only fires when the station sends <c>icy-metaint</c>.
        /// </summary>
        public event EventHandler<StreamMetadata>? MetadataReceived;

        internal void RaiseMetadata(StreamMetadata metadata) =>
            MetadataReceived?.Invoke(this, metadata);

        public void Dispose()
        {
            Data.Dispose();
            Response.Dispose();
        }
    }

    /// <summary>
    /// Connects to a radio stream URL. The returned stream yields only
    /// audio payload bytes - ICY metadata blocks are stripped.
    /// </summary>
    public static async Task<OpenedStream> OpenAsync(string url, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Icy-MetaData", "1");

        var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Radio stream returned {(int)response.StatusCode} for {url}");

        var headers = response.Headers;
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";

        var info = new StationInfo
        {
            Name = GetHeader(headers, "icy-name"),
            Genre = GetHeader(headers, "icy-genre"),
            Url = GetHeader(headers, "icy-url"),
            ContentType = contentType,
            MetadataInterval = int.TryParse(GetHeader(headers, "icy-metaint"), out var mi) ? mi : 0,
            IsIcy = headers.Contains("icy-name") || headers.Contains("icy-genre") || headers.Contains("icy-metaint"),
        };

        Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (info.MetadataInterval > 0)
        {
            var meta = new IcyMetadataStream(body, info.MetadataInterval);
            var opened = new OpenedStream { Data = meta, Info = info, Response = response };
            meta.MetadataReceived += m => opened.RaiseMetadata(m);
            return opened;
        }
        return new OpenedStream { Data = body, Info = info, Response = response };
    }

    private static string GetHeader(HttpResponseHeaders headers, string name)
    {
        // ICY headers arrive as non-standard response headers.
        foreach (var h in headers)
            if (h.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                return string.Join(",", h.Value);
        return "";
    }
}

/// <summary>
/// Read-only stream wrapper that removes ICY/Shoutcast in-stream metadata.
/// Layout: <c>metaint</c> audio bytes, then 1 length byte (in 16-byte
/// units) + that many metadata bytes, repeating.
/// </summary>
internal sealed class IcyMetadataStream : Stream
{
    private const int MaxMetadataBytes = 64 * 1024;

    private readonly Stream _inner;
    private readonly int _metaInt;
    private readonly byte[] _metaBuf = new byte[MaxMetadataBytes];
    private int _metaBufLen;
    private int _audioRemaining;
    private int _metaRemaining = -1; // -1 = not currently skipping
    private bool _disposed;

    /// <summary>Fires with each complete metadata block (reader's thread).</summary>
    internal event Action<IcyStream.StreamMetadata>? MetadataReceived;

    public IcyMetadataStream(Stream inner, int metaInt)
    {
        _inner = inner;
        _metaInt = metaInt;
        _audioRemaining = metaInt;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>
    /// Consumes one metadata block, parses it and raises
    /// <see cref="MetadataReceived"/>. Returns false on stream EOF.
    /// </summary>
    private bool SkipMetadata()
    {
        while (true)
        {
            if (_metaRemaining < 0)
            {
                int b = _inner.ReadByte();
                if (b < 0) return false; // stream ended inside metadata
                _metaRemaining = b * 16;
                _metaBufLen = 0;
                if (_metaRemaining == 0) { _metaRemaining = -1; return true; }
            }
            var scratch = new byte[Math.Min(_metaRemaining, 8192)];
            int got = _inner.Read(scratch, 0, scratch.Length);
            if (got <= 0) { _metaRemaining = -1; return false; }
            int keep = Math.Min(got, _metaBuf.Length - _metaBufLen);
            if (keep > 0)
            {
                Buffer.BlockCopy(scratch, 0, _metaBuf, _metaBufLen, keep);
                _metaBufLen += keep;
            }
            _metaRemaining -= got;
            if (_metaRemaining <= 0)
            {
                _metaRemaining = -1;
                FireMetadata();
                return true;
            }
        }
    }

    /// <summary>Parses the buffered block and notifies listeners. Never throws.</summary>
    private void FireMetadata()
    {
        var handler = MetadataReceived;
        if (handler is null || _metaBufLen == 0) return;
        try
        {
            handler(ParseBlock(_metaBuf.AsSpan(0, _metaBufLen)));
        }
        catch { /* metadata is cosmetic - never break the audio path */ }
    }

    /// <summary>
    /// Parses an ICY metadata block. Standard layout is
    /// <c>key='value';key='value';</c> but real-world stations vary -
    /// unquoted values, missing terminators and bare title text are
    /// tolerated. A block with no key=value pairs is treated as a bare
    /// <c>StreamTitle</c>.
    /// </summary>
    internal static IcyStream.StreamMetadata ParseBlock(ReadOnlySpan<byte> data)
    {
        string text = Encoding.UTF8.GetString(data).Trim().TrimEnd('\0').Trim();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (text.Length == 0) return new IcyStream.StreamMetadata(fields);

        int i = 0, n = text.Length;
        while (i < n)
        {
            int keyStart = i;
            while (i < n && text[i] != '=' && text[i] != ';') i++;
            if (i >= n || text[i] != '=')
            {
                while (i < n && text[i] != ';') i++;
                if (i < n) i++;
                continue;
            }
            string key = text[keyStart..i].Trim();
            i++; // consume '='
            string value;
            if (i < n && text[i] == '\'')
            {
                i++;
                var sb = new StringBuilder();
                while (i < n)
                {
                    char c = text[i];
                    if (c == '\\' && i + 1 < n) { sb.Append(text[i + 1]); i += 2; continue; }
                    if (c == '\'') { i++; break; }
                    sb.Append(c);
                    i++;
                }
                value = sb.ToString();
                while (i < n && text[i] != ';') i++; // skip stray chars to next pair
            }
            else
            {
                int vs = i;
                while (i < n && text[i] != ';') i++;
                value = text[vs..i].Trim().Trim('\'');
            }
            if (i < n && text[i] == ';') i++;
            if (key.Length > 0 && !fields.ContainsKey(key))
                fields[key] = value;
        }

        if (fields.Count == 0)
            fields["StreamTitle"] = text; // bare title, no key=value structure

        return new IcyStream.StreamMetadata(fields);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(IcyMetadataStream));
        int total = 0;
        while (total < count)
        {
            if (_audioRemaining <= 0)
            {
                if (!SkipMetadata()) break;
                _audioRemaining = _metaInt;
                continue;
            }

            int want = Math.Min(count - total, _audioRemaining);
            int got = _inner.Read(buffer, offset + total, want);
            if (got <= 0) break; // EOF
            total += got;
            _audioRemaining -= got;
        }
        return total;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        // Metadata skipping is rare and small; synchronous path is fine.
        return Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        byte[] tmp = buffer.Length <= 8192 ? ArrayPool<byte>.Shared.Rent(buffer.Length) : new byte[buffer.Length];
        try
        {
            int n = Read(tmp, 0, buffer.Length);
            tmp.AsSpan(0, n).CopyTo(buffer);
            return n;
        }
        finally { if (tmp.Length <= 8192) ArrayPool<byte>.Shared.Return(tmp); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
