using AudioForge.IO;
using AudioForge.IO.Codecs;
using System.Buffers;

namespace AudioForge.Streaming;

/// <summary>
/// Internet-radio client that decodes through the engine's own codec
/// layer rather than Media Foundation. Opens the stream with ICY
/// metadata support, sniffs the payload format, and returns a pull-based
/// decoded <see cref="AudioStream"/> for <c>RealtimePlayer.PlayAudioStream</c>.
///
/// Supported payloads: MP3 (NLayer), AAC/ADTS incl. HE-AAC (FAAD2
/// in-process), Ogg/FLAC/other (ffmpeg backend, Media Foundation last resort).
/// </summary>
public static class RadioStream
{
    /// <summary>Result of opening a radio stream.</summary>
    public sealed class OpenedRadio : IDisposable
    {
        public required AudioStream Audio { get; init; }
        public required IcyStream.StationInfo Info { get; init; }
        public required IcyStream.OpenedStream Connection { get; init; }
        public required string CodecName { get; init; }

        /// <summary>
        /// Raised on the decoder's thread each time the station sends a new
        /// ICY metadata block (song title, stream URL, extra station fields).
        /// Only fires when the server provides <c>icy-metaint</c>.
        /// </summary>
        public event EventHandler<IcyStream.StreamMetadata>? MetadataChanged;

        internal void RaiseMetadata(IcyStream.StreamMetadata metadata) =>
            MetadataChanged?.Invoke(this, metadata);

        public void Dispose()
        {
            Audio.Dispose();
            Connection.Dispose();
        }
    }

    /// <summary>
    /// Connects to a radio URL and returns decoded PCM. Throws
    /// <see cref="NotSupportedException"/> when the payload format is not
    /// recognized.
    /// </summary>
    public static async Task<OpenedRadio> OpenAsync(string url, CancellationToken ct = default)
    {
        var conn = await IcyStream.OpenAsync(url, ct).ConfigureAwait(false);
        try
        {
            var peekable = new PeekableStream(conn.Data);
            var header = await peekable.FillAsync(4096, ct).ConfigureAwait(false);
            var codec = Sniff(header);

            AudioStream audio;
            string codecName;
            switch (codec)
            {
                case PayloadCodec.Mp3:
                    audio = NLayerDecoder.DecodeStream(peekable);
                    codecName = codec.ToString();
                    break;
                case PayloadCodec.AacAdts:
                    // In-process FAAD2 decode - AAC-LC, HE-AAC (AAC+) and
                    // HE-AACv2. Falls back to ffmpeg when the native lib is
                    // absent or rejects the stream.
                    try
                    {
                        audio = Faad2Decoder.DecodeStream(peekable);
                        codecName = "AacAdts+faad2";
                        break;
                    }
                    catch
                    {
                        (audio, codecName) = await OpenFallbackAsync().ConfigureAwait(false);
                        break;
                    }
                default:
                    (audio, codecName) = await OpenFallbackAsync().ConfigureAwait(false);
                    break;
            }

            var opened = new OpenedRadio
            {
                Audio = audio,
                Info = conn.Info,
                Connection = conn,
                CodecName = codecName,
            };
            conn.MetadataReceived += (_, m) => opened.RaiseMetadata(m);
            return opened;

            // ffmpeg backend (handles every container + ICY itself), with
            // Media Foundation as last resort when ffmpeg.exe is absent.
            async Task<(AudioStream Audio, string Name)> OpenFallbackAsync()
            {
                conn.Dispose();
                try
                {
                    var a = await FfmpegStream.OpenAsync(url, ct).ConfigureAwait(false);
                    return (a, $"{codec}+ffmpeg");
                }
                catch (FileNotFoundException)
                {
                    var conn2 = await IcyStream.OpenAsync(url, ct).ConfigureAwait(false);
                    try
                    {
                        var a = MediaFoundationDecoder.DecodeStream(conn2.Data);
                        conn = conn2;
                        return (a, codec.ToString());
                    }
                    catch
                    {
                        conn2.Dispose();
                        throw;
                    }
                }
            }
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private enum PayloadCodec { Unknown, Mp3, AacAdts, Ogg, Flac }

    /// <summary>
    /// Identifies the compressed format from the first payload bytes.
    /// Handles a leading ID3v2 tag (MP3 streams often start with one).
    /// </summary>
    private static PayloadCodec Sniff(ReadOnlySpan<byte> data)
    {
        int i = 0;

        // Skip ID3v2 tag if present.
        if (data.Length >= 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            int size = ((data[6] & 0x7F) << 21) | ((data[7] & 0x7F) << 14)
                     | ((data[8] & 0x7F) << 7) | (data[9] & 0x7F);
            i = 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0); // footer flag
            if (i >= data.Length) return PayloadCodec.Unknown;
        }

        if (data.Length - i < 4) return PayloadCodec.Unknown;
        var s = data.Slice(i);

        // ADTS AAC: 12-bit sync 0xFFF, layer bits == 0, profile + sampling present.
        if (s[0] == 0xFF && (s[1] & 0xF6) == 0xF0 && ((s[1] >> 1) & 0x3) == 0
            && (s[2] & 0xC0) != 0xC0)
            return PayloadCodec.AacAdts;

        // MP3 frame sync: 11-bit sync, non-zero layer, valid version.
        if (s[0] == 0xFF && (s[1] & 0xE0) == 0xE0
            && ((s[1] >> 1) & 0x3) != 0
            && ((s[1] >> 3) & 0x3) != 1)
            return PayloadCodec.Mp3;

        if (s[0] == 'O' && s[1] == 'g' && s[2] == 'g' && s[3] == 'S')
            return PayloadCodec.Ogg;
        if (s[0] == 'f' && s[1] == 'L' && s[2] == 'a' && s[3] == 'C')
            return PayloadCodec.Flac;

        return PayloadCodec.Unknown;
    }
}

/// <summary>
/// Read-only stream wrapper that buffers the first bytes so the codec
/// sniffer can inspect them; buffered bytes are replayed to the decoder.
/// </summary>
internal sealed class PeekableStream : Stream
{
    private readonly Stream _inner;
    private byte[] _buffer = Array.Empty<byte>();
    private int _pos;
    private int _length;
    private bool _filled;
    private bool _disposed;

    public PeekableStream(Stream inner) => _inner = inner;

    /// <summary>Reads up to <paramref name="count"/> bytes into the peek buffer.</summary>
    public async Task<byte[]> FillAsync(int count, CancellationToken ct)
    {
        if (_buffer.Length < count)
            _buffer = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = await _inner.ReadAsync(_buffer.AsMemory(got, count - got), ct).ConfigureAwait(false);
            if (n <= 0) break;
            got += n;
        }
        _length = got;
        _pos = 0;
        _filled = true;
        return _buffer.AsSpan(0, got).ToArray();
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

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PeekableStream));
        int total = 0;
        // Drain peek buffer first.
        if (_filled)
        {
            int avail = _length - _pos;
            int take = Math.Min(count, avail);
            if (take > 0)
            {
                Buffer.BlockCopy(_buffer, _pos, buffer, offset, take);
                _pos += take;
                total += take;
                offset += take;
                count -= take;
            }
            if (count <= 0) return total;
        }
        if (count > 0)
        {
            int got = _inner.Read(buffer, offset, count);
            if (got > 0) total += got;
        }
        return total;
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        // Synchronous path is fine - network reads dominate anyway.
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
