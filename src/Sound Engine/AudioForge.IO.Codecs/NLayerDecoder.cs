using AudioForge.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Engine-native MP3 decoder backed by NLayer (pure managed MPEG-1/2/2.5
/// Layer III). File decode is direct; live-stream decode uses
/// <see cref="ChunkedMp3Decoder"/> which decodes bounded chunks at MP3
/// frame boundaries with bit-reservoir carry-over, so radio streams work
/// despite NLayer requiring a finite seekable input.
/// </summary>
public static class NLayerDecoder
{
    public static AudioStream Decode(string path, CancellationToken cancellationToken)
    {
        var reader = new NLayer.MpegFile(path);
        return Wrap(reader, reader.Length / Math.Max(1, reader.Channels));
    }

    /// <summary>
    /// Decodes MP3 audio from a (possibly non-seekable, unbounded) stream -
    /// used for live radio where compressed bytes arrive incrementally.
    /// </summary>
    public static AudioStream DecodeStream(Stream stream)
    {
        var decoder = new ChunkedMp3Decoder(stream);
        decoder.Prime();
        return AudioStream.CreateStreaming(
            decoder.SampleRate, decoder.Channels, -1,
            decoder.ReadFrames,
            seek: null,
            decoder.Dispose);
    }

    private static AudioStream Wrap(NLayer.MpegFile reader, long totalFrames)
    {
        int channels = reader.Channels;
        return AudioStream.CreateStreaming(
            reader.SampleRate, channels, totalFrames,
            (dest, count) => ReadFloats(reader, dest, count, channels),
            frame =>
            {
                try
                {
                    reader.Position = frame * channels;
                    return true;
                }
                catch { return false; }
            },
            reader.Dispose);
    }

    /// <summary>Pulls up to count frames of interleaved float32 from NLayer.</summary>
    private static int ReadFloats(NLayer.MpegFile reader, float[] dest, int count, int channels)
    {
        int maxSamples = count * channels;
        if (dest.Length < maxSamples) maxSamples = dest.Length / channels * channels;
        if (maxSamples <= 0) return 0;

        int got = reader.ReadSamples(dest, 0, maxSamples);
        if (got <= 0) return 0;
        return got / channels; // drop trailing partial frame
    }
}

/// <summary>One MPEG audio frame located in a byte buffer.</summary>
internal readonly struct Mp3Frame
{
    public readonly int Offset;
    public readonly int Length;
    public readonly int SamplesPerFrame; // per channel
    public Mp3Frame(int offset, int length, int samplesPerFrame)
    { Offset = offset; Length = length; SamplesPerFrame = samplesPerFrame; }
}

/// <summary>
/// Scans a buffer for MPEG Layer III frame boundaries. Understands
/// MPEG-1/2/2.5 headers sufficiently to compute frame lengths; skips
/// garbage between frames (ID3 tags, stream noise).
/// </summary>
internal static class Mp3FrameScanner
{
    // Bitrate tables in kbps. [0] = MPEG-1 L3, [1] = MPEG-2/2.5 L3.
    private static readonly int[][] Bitrates =
    {
        new[] { 0,32,40,48,56,64,80,96,112,128,160,192,224,256,320,0 },
        new[] { 0,8,16,24,32,40,48,56,64,80,96,112,128,144,160,0 },
    };
    private static readonly int[] SampleRatesMpeg1 = { 44100, 48000, 32000, 0 };
    private static readonly int[] SampleRatesMpeg2 = { 22050, 24000, 16000, 0 };
    private static readonly int[] SampleRatesMpeg25 = { 11025, 12000, 8000, 0 };

    /// <summary>
    /// Finds all complete frames in <paramref name="data"/>. Returns the
    /// frames and, via <paramref name="tailOffset"/>, the offset where the
    /// trailing incomplete data begins (-1 when the buffer ends exactly on
    /// a frame boundary or contains no frames).
    /// </summary>
    public static List<Mp3Frame> Scan(ReadOnlySpan<byte> data, out int tailOffset)
    {
        var frames = new List<Mp3Frame>();
        int i = 0;
        tailOffset = -1;

        while (i + 4 <= data.Length)
        {
            if (!TryParseHeader(data.Slice(i, 4), out var frameLen, out var samplesPerFrame))
            {
                i++;
                continue;
            }
            if (i + frameLen > data.Length)
            {
                tailOffset = i; // incomplete frame at tail
                break;
            }
            frames.Add(new Mp3Frame(i, frameLen, samplesPerFrame));
            i += frameLen;
        }
        if (tailOffset < 0 && frames.Count > 0)
            tailOffset = frames[^1].Offset + frames[^1].Length;
        return frames;
    }

    /// <summary>Parses a 4-byte MPEG header; returns frame length and PCM samples per channel.</summary>
    public static bool TryParseHeader(ReadOnlySpan<byte> h, out int frameLength, out int samplesPerFrame)
    {
        frameLength = 0; samplesPerFrame = 0;
        if (h.Length < 4) return false;
        if (h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;

        int versionBits = (h[1] >> 3) & 0x3;   // 3=MPEG1, 2=MPEG2, 0=MPEG2.5, 1=reserved
        int layerBits = (h[1] >> 1) & 0x3;     // 1=LayerIII
        int bitrateIndex = (h[2] >> 4) & 0xF;
        int sampleRateIndex = (h[2] >> 2) & 0x3;
        int padding = (h[2] >> 1) & 0x1;
        if (versionBits == 1 || layerBits != 1 || bitrateIndex == 0 || bitrateIndex == 15 || sampleRateIndex == 3)
            return false;

        bool mpeg1 = versionBits == 3;
        int[] rates = mpeg1 ? SampleRatesMpeg1 : versionBits == 2 ? SampleRatesMpeg2 : SampleRatesMpeg25;
        int sampleRate = rates[sampleRateIndex];
        int bitrate = Bitrates[mpeg1 ? 0 : 1][bitrateIndex] * 1000;

        int coef = mpeg1 ? 144 : 72; // MPEG1 L3: 144*br/sr; MPEG2/2.5 L3: 72*br/sr
        frameLength = coef * bitrate / sampleRate + padding;
        samplesPerFrame = mpeg1 ? 1152 : 576;
        return frameLength >= 4 && frameLength < 65536;
    }
}

/// <summary>
/// Incremental MP3 decoder for unbounded streams. Accumulates compressed
/// bytes in <see cref="_pending"/>; each round decodes all complete frames
/// plus a carry prefix of the previous round's last frames (bit reservoir),
/// drops the carry PCM, and emits the rest. The last
/// <see cref="CarryFrames"/> frames of each round become next round's
/// carry. Chunk target ~1 MB of new frame data keeps decode latency low.
/// </summary>
internal sealed class ChunkedMp3Decoder : IDisposable
{
    private const int ChunkTargetBytes = 1024 * 1024;
    private const int CarryFrames = 4;
    private const int MaxPendingBytes = 8 * 1024 * 1024;

    private readonly Stream _source;
    private readonly MemoryStream _pending = new();
    private readonly byte[] _readBuf = new byte[256 * 1024];
    private float[]? _pcm;
    private int _pcmPos;
    private int _pcmSamples;
    private byte[] _carry = Array.Empty<byte>();
    private int _carrySamples;
    private bool _sourceEof;
    private bool _disposed;
    private bool _formatKnown;

    public int SampleRate { get; private set; }
    public int Channels { get; private set; } = 2;

    public ChunkedMp3Decoder(Stream source) => _source = source;

    /// <summary>Decodes the first chunk so format is known.</summary>
    public void Prime() => EnsurePcm();

    /// <summary>Reads up to count frames of interleaved float32 into dest.</summary>
    public int ReadFrames(float[] dest, int count)
    {
        int channels = Channels;
        int maxSamples = Math.Min(count * channels, dest.Length / channels * channels);
        if (maxSamples <= 0) return 0;

        int written = 0;
        while (written < maxSamples)
        {
            if (_pcmPos >= _pcmSamples && !EnsurePcm()) break;
            int take = Math.Min(_pcmSamples - _pcmPos, maxSamples - written);
            take -= take % channels;
            if (take <= 0) break;
            Array.Copy(_pcm!, _pcmPos, dest, written, take);
            _pcmPos += take;
            written += take;
        }
        return written / channels;
    }

    /// <summary>Decodes the next chunk into _pcm; false on EOF.</summary>
    private bool EnsurePcm()
    {
        if (_disposed) return false;

        while (true)
        {
            byte[] pendingBytes = _pending.ToArray();
            var frames = Mp3FrameScanner.Scan(pendingBytes, out int tail);
            int completeBytes = frames.Count > 0 ? frames[^1].Offset + frames[^1].Length : 0;

            // Decode once we have ~4s of audio (150 frames ≈ 4s at 44.1kHz)
            // or a full 1MB chunk, whichever comes first - keeps live-stream
            // startup latency around a second or two.
            bool enough = frames.Count >= 150
                       || completeBytes >= ChunkTargetBytes
                       || (_sourceEof && frames.Count > 0);

            if (enough && frames.Count > 0)
            {
                // decodeUnit = carry + all complete frame bytes
                var unit = new byte[_carry.Length + completeBytes];
                Buffer.BlockCopy(_carry, 0, unit, 0, _carry.Length);
                Buffer.BlockCopy(pendingBytes, 0, unit, _carry.Length, completeBytes);

                var pcm = DecodeChunk(unit, out int totalSamples);
                if (pcm == null)
                {
                    // Corrupt chunk - drop the first frame and rescan.
                    int drop = frames[0].Length;
                    CompactPending(drop);
                    if (_pending.Length == 0 && _sourceEof) return false;
                    continue;
                }

                if (!_formatKnown)
                {
                    // Format comes from the MpegFile inside DecodeChunk via out params.
                    _formatKnown = true;
                }

                // Drop PCM belonging to carry frames.
                int dropSamples = Math.Min(_carrySamples, totalSamples);
                _pcm = pcm;
                _pcmPos = dropSamples;
                _pcmSamples = totalSamples;

                // Next carry = last CarryFrames of the unit's own frames
                // (i.e. last complete frames of pending, excluding partial tail).
                int carryFrameStart = frames.Count > CarryFrames
                    ? frames[frames.Count - CarryFrames].Offset
                    : frames[0].Offset;
                int carryLen = completeBytes - carryFrameStart;
                _carry = new byte[carryLen];
                Buffer.BlockCopy(pendingBytes, carryFrameStart, _carry, 0, carryLen);
                _carrySamples = 0;
                for (int f = Math.Max(0, frames.Count - CarryFrames); f < frames.Count; f++)
                    _carrySamples += frames[f].SamplesPerFrame * Channels;

                // Pending keeps only the unconsumed tail (partial frame / garbage).
                CompactPending(completeBytes);
                return _pcmSamples - _pcmPos > 0;
            }

            if (_sourceEof) return false;
            if (pendingBytes.Length > MaxPendingBytes)
            {
                // Pathological: no frame boundary found - drop oldest bytes.
                CompactPending(pendingBytes.Length / 2);
                continue;
            }

            int n = _source.Read(_readBuf, 0, _readBuf.Length);
            if (n <= 0) { _sourceEof = true; continue; }
            _pending.Write(_readBuf, 0, n);
        }
    }

    /// <summary>
    /// Decodes a chunk of MP3 frame bytes through NLayer. Returns interleaved
    /// float PCM for the whole unit (carry + new frames).
    /// </summary>
    private float[]? DecodeChunk(byte[] data, out int totalSamples)
    {
        totalSamples = 0;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var mf = new NLayer.MpegFile(ms);
            if (!_formatKnown || SampleRate == 0)
            {
                SampleRate = mf.SampleRate;
                Channels = mf.Channels;
            }
            int ch = mf.Channels;
            var all = new List<float>();
            var buf = new float[8192 * ch];
            int r;
            while ((r = mf.ReadSamples(buf, 0, buf.Length)) > 0)
            {
                for (int i = 0; i < r; i++) all.Add(buf[i]);
                if (all.Count > 128 * 1024 * 1024) break; // safety valve
            }
            if (all.Count == 0) return null;
            totalSamples = all.Count;
            return all.ToArray();
        }
        catch { return null; }
    }

    /// <summary>Drops the first <paramref name="bytes"/> of pending.</summary>
    private void CompactPending(int bytes)
    {
        var all = _pending.ToArray();
        if (bytes >= all.Length) { _pending.SetLength(0); return; }
        _pending.SetLength(0);
        _pending.Write(all, bytes, all.Length - bytes);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pending.Dispose();
        _source.Dispose();
    }
}
