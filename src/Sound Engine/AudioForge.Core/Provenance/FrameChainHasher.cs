using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AudioForge.Core.Provenance;

/// <summary>
/// Tamper-evident frame hashing for audio ingestion (WASAPI capture, HLS
/// streams, file decode). The format declaration is hashed first, then
/// every processed block contributes a digest chained to the previous
/// head: <c>head[n] = SHA3-256(head[n-1] || blockDigest || frameCount)</c>.
/// Any dropped, inserted, reordered or modified frames breaks the chain.
///
/// Hash input is the raw IEEE-754 bytes of the float samples — bit-exact
/// for a given PCM stream on little-endian platforms.
/// </summary>
public sealed class FrameChainHasher : IDisposable
{
    /// <summary>Hash algorithm used for block and chain digests.</summary>
    public const string AlgorithmName = "SHA3-256";

    private const int DigestBytes = 32; // SHA3-256
    private readonly object _gate = new();
    private byte[] _head = new byte[DigestBytes];
    private long _framesHashed;
    private int _channels;
    private int _sampleRate;
    private bool _formatSet;
    private bool _disposed;

    /// <summary>Number of frames hashed so far.</summary>
    public long FramesHashed => _framesHashed;

    /// <summary>Sample rate declared via <see cref="SetFormat"/> (0 until then).</summary>
    public int SampleRate => _sampleRate;

    /// <summary>Channel count declared via <see cref="SetFormat"/> (0 until then).</summary>
    public int Channels => _channels;

    /// <summary>
    /// Current chain head — changes with every block. Identical input
    /// streams on identical engine builds produce identical heads.
    /// </summary>
    public string HeadHash
    {
        get { lock (_gate) return ToHex(_head); }
    }

    /// <summary>
    /// Declares the stream format. Must be called before the first
    /// <see cref="ProcessBlock"/>; the format is hashed into the chain so
    /// a format swap is detectable.
    /// </summary>
    public void SetFormat(int sampleRate, int channels)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_formatSet) throw new InvalidOperationException("Format already declared.");
            _sampleRate = sampleRate;
            _channels = channels;

            Span<byte> preimage = stackalloc byte[12];
            "AFCH"u8.CopyTo(preimage);
            BinaryPrimitives.WriteInt32LittleEndian(preimage[4..], sampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(preimage[8..], channels);
            _head = SHA3_256.HashData(preimage).ToArray();
            _formatSet = true;
        }
    }

    /// <summary>
    /// Hashes one block of interleaved float PCM and advances the chain.
    /// Buffer length must be a whole number of frames.
    /// </summary>
    /// <returns>The block digest (hex) for this block.</returns>
    public string ProcessBlock(ReadOnlySpan<float> interleaved)
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            if (!_formatSet)
                throw new InvalidOperationException("SetFormat must be called before ProcessBlock.");
            if (interleaved.Length % _channels != 0)
                throw new ArgumentException("Buffer length must be a multiple of the channel count.", nameof(interleaved));

            int frames = interleaved.Length / _channels;
            byte[] blockDigest = SHA3_256.HashData(MemoryMarshal.AsBytes(interleaved)).ToArray();

            Span<byte> chainInput = stackalloc byte[DigestBytes + DigestBytes + sizeof(long)];
            _head.CopyTo(chainInput);
            blockDigest.CopyTo(chainInput[DigestBytes..]);
            BinaryPrimitives.WriteInt64LittleEndian(chainInput[(DigestBytes * 2)..], frames);
            _head = SHA3_256.HashData(chainInput).ToArray();

            _framesHashed += frames;
            return ToHex(blockDigest);
        }
    }

    /// <summary>Convenience overload — hashes a whole buffer as one block.</summary>
    public string ProcessAll(ReadOnlySpan<float> interleaved) => ProcessBlock(interleaved);

    /// <summary>Finalises and returns the forensic summary for reports.</summary>
    public ProvenanceSummary Finish()
    {
        lock (_gate)
        {
            ThrowIfDisposed();
            return new ProvenanceSummary
            {
                Algorithm = AlgorithmName,
                SampleRate = _sampleRate,
                Channels = _channels,
                FramesHashed = _framesHashed,
                DurationSeconds = _sampleRate > 0 ? (double)_framesHashed / _sampleRate : 0,
                ChainHeadHash = ToHex(_head),
            };
        }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FrameChainHasher));
    }

    private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}

/// <summary>Forensic summary emitted by <see cref="FrameChainHasher.Finish"/>.</summary>
public sealed class ProvenanceSummary
{
    public required string Algorithm { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public long FramesHashed { get; init; }
    public double DurationSeconds { get; init; }
    public required string ChainHeadHash { get; init; }
}
