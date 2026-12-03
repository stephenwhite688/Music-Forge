using System.Buffers;
using System.Net.Http;
using System.Net.Http.Headers;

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

    public sealed class OpenedStream : IDisposable
    {
        public required Stream Data { get; init; }
        public required StationInfo Info { get; init; }
        public required HttpResponseMessage Response { get; init; }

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
            body = new IcyMetadataStream(body, info.MetadataInterval);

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
    private readonly Stream _inner;
    private readonly int _metaInt;
    private int _audioRemaining;
    private int _metaRemaining = -1; // -1 = not currently skipping
    private bool _disposed;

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

    /// <summary>Consumes metadata bytes until the next audio byte.</summary>
    private bool SkipMetadata()
    {
        while (true)
        {
            if (_metaRemaining < 0)
            {
                int b = _inner.ReadByte();
                if (b < 0) return false; // stream ended inside metadata
                _metaRemaining = b * 16;
                if (_metaRemaining == 0) { _metaRemaining = -1; return true; }
            }
            var scratch = new byte[Math.Min(_metaRemaining, 8192)];
            int got = _inner.Read(scratch, 0, scratch.Length);
            if (got <= 0) { _metaRemaining = -1; return false; }
            _metaRemaining -= got;
            if (_metaRemaining <= 0) { _metaRemaining = -1; return true; }
        }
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
