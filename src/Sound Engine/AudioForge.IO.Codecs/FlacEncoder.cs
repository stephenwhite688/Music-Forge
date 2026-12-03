using System;
using System.IO;
using System.Runtime.InteropServices;
using AudioForge.IO.Codecs.Native;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Managed wrapper around the native libFLAC stream encoder.
/// Accepts interleaved float PCM (-1..1), quantizes to the configured bit
/// depth (with optional TPDF dither), and writes a standard FLAC stream to
/// any seekable <see cref="Stream"/>.
/// </summary>
public sealed class FlacEncoder : IDisposable
{
    private readonly Stream _output;
    private readonly int _channels;
    private readonly int _bitsPerSample;
    private readonly double _scale;
    private readonly LibFlac.WriteCallback _writeCb;
    private readonly LibFlac.SeekCallback _seekCb;
    private readonly LibFlac.TellCallback _tellCb;
    private readonly LibFlac.MetadataCallback _metaCb;
    private readonly GCHandle _ctxHandle;
    private readonly object _gate = new();
    private IntPtr _encoder;
    private bool _disposed;
    private bool _finished;
    private string? _lastError;
    private readonly Random _ditherRng = new();

    /// <summary>Dither applied when quantizing float→int. Default Tpdf.</summary>
    public DitherMode Dither { get; set; } = DitherMode.Tpdf;

    /// <summary>Gets the encoder state string after a failure, if any.</summary>
    public string? LastError => _lastError;

    /// <summary>
    /// Creates an encoder writing to <paramref name="output"/>.
    /// </summary>
    /// <param name="output">Seekable destination stream (FileStream, MemoryStream).</param>
    /// <param name="sampleRate">Sample rate in Hz.</param>
    /// <param name="channels">Channel count.</param>
    /// <param name="bitsPerSample">FLAC bit depth: 16, 24 or 32.</param>
    /// <param name="compressionLevel">libFLAC level 0..8 (default 5).</param>
    /// <param name="verify">Decoder-verify each frame while encoding (default true).</param>
    /// <param name="totalSamplesEstimate">Total frames, or 0 if unknown.</param>
    public FlacEncoder(Stream output, int sampleRate, int channels,
        int bitsPerSample = 24, int compressionLevel = 5, bool verify = true,
        ulong totalSamplesEstimate = 0)
    {
        _output = output ?? throw new ArgumentNullException(nameof(output));
        if (!_output.CanWrite) throw new ArgumentException("Stream must be writable.", nameof(output));
        if (!_output.CanSeek) throw new ArgumentException("FLAC encoding requires a seekable stream.", nameof(output));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (bitsPerSample is not (16 or 24 or 32))
            throw new ArgumentException("FLAC bit depth must be 16, 24 or 32.", nameof(bitsPerSample));

        _channels = channels;
        _bitsPerSample = bitsPerSample;
        _scale = bitsPerSample == 16 ? 32768.0
               : bitsPerSample == 24 ? 8388608.0
               : 2147483648.0;

        _encoder = LibFlac.FLAC__stream_encoder_new();
        if (_encoder == IntPtr.Zero)
            throw new InvalidOperationException("libFLAC: FLAC__stream_encoder_new failed.");

        var ctx = new EncoderContext(this);
        _ctxHandle = GCHandle.Alloc(ctx);

        // Keep delegates rooted for the encoder's lifetime.
        _writeCb = OnWrite;
        _seekCb = OnSeek;
        _tellCb = OnTell;
        _metaCb = OnMetadata;

        // Pin to a single worker thread: the vendored Windows build's
        // threading path is untested here and single-thread is fine for
        // forensic (offline) workloads.
        LibFlac.FLAC__stream_encoder_set_num_threads(_encoder, 1);
        LibFlac.FLAC__stream_encoder_set_blocksize(_encoder, 4096);

        bool ok =
            LibFlac.FLAC__stream_encoder_set_channels(_encoder, (uint)channels) &&
            LibFlac.FLAC__stream_encoder_set_bits_per_sample(_encoder, (uint)bitsPerSample) &&
            LibFlac.FLAC__stream_encoder_set_sample_rate(_encoder, (uint)sampleRate) &&
            LibFlac.FLAC__stream_encoder_set_total_samples_estimate(_encoder, totalSamplesEstimate) &&
            LibFlac.FLAC__stream_encoder_set_compression_level(_encoder, (uint)Math.Clamp(compressionLevel, 0, 8)) &&
            LibFlac.FLAC__stream_encoder_set_verify(_encoder, verify);

        if (!ok)
        {
            CleanupNative();
            throw new InvalidOperationException("libFLAC: failed to configure encoder parameters.");
        }

        var status = LibFlac.FLAC__stream_encoder_init_stream(
            _encoder, _writeCb, _seekCb, _tellCb, _metaCb, GCHandle.ToIntPtr(_ctxHandle));
        if (status != LibFlac.InitStatus.Ok)
        {
            var err = StateString();
            CleanupNative();
            throw new InvalidOperationException($"libFLAC init_stream failed: {status} ({err})");
        }
    }

    /// <summary>Encodes a block of interleaved float frames.</summary>
    public void WriteFrames(ReadOnlySpan<float> interleaved)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FlacEncoder));
        if (_finished) throw new InvalidOperationException("Encoder already finished.");
        if (interleaved.IsEmpty) return;
        if (interleaved.Length % _channels != 0)
            throw new ArgumentException("Buffer length must be a multiple of channel count.");

        int frames = interleaved.Length / _channels;
        var pcm = new int[interleaved.Length];
        for (int i = 0; i < interleaved.Length; i++)
            pcm[i] = Quantize(interleaved[i]);

        unsafe
        {
            fixed (int* p = pcm)
            {
                bool ok = LibFlac.FLAC__stream_encoder_process_interleaved(
                    _encoder, p, (uint)frames);
                if (!ok)
                {
                    _lastError = StateString();
                    throw new InvalidOperationException($"libFLAC process failed: {_lastError}");
                }
            }
        }
    }

    /// <summary>Flushes and finalises the FLAC stream.</summary>
    public void Finish()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(FlacEncoder));
        if (_finished) return;
        lock (_gate)
        {
            bool ok = LibFlac.FLAC__stream_encoder_finish(_encoder);
            if (!ok)
            {
                _lastError = StateString();
                throw new InvalidOperationException($"libFLAC finish failed: {_lastError}");
            }
            _finished = true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { if (!_finished && _encoder != IntPtr.Zero) LibFlac.FLAC__stream_encoder_finish(_encoder); }
            catch { /* best effort on dispose */ }
            CleanupNative();
        }
    }

    private void CleanupNative()
    {
        if (_encoder != IntPtr.Zero)
        {
            LibFlac.FLAC__stream_encoder_delete(_encoder);
            _encoder = IntPtr.Zero;
        }
        if (_ctxHandle.IsAllocated) _ctxHandle.Free();
    }

    private int Quantize(float sample)
    {
        double v = Math.Clamp(sample, -1.0, 1.0) * _scale;
        if (Dither == DitherMode.Tpdf)
            v += _ditherRng.NextDouble() + _ditherRng.NextDouble() - 1.0;
        // Scale is a power of two so rounding lands exactly on the grid.
        long q = (long)Math.Round(v, MidpointRounding.AwayFromZero);
        long max = _bitsPerSample == 32 ? int.MaxValue : (1L << (_bitsPerSample - 1)) - 1;
        long min = _bitsPerSample == 32 ? int.MinValue : -(1L << (_bitsPerSample - 1));
        return (int)Math.Clamp(q, min, max);
    }

    private string StateString()
    {
        if (_encoder == IntPtr.Zero) return "(encoder gone)";
        IntPtr p = LibFlac.FLAC__stream_encoder_get_resolved_state_string(_encoder);
        return p == IntPtr.Zero ? "(unknown)" : Marshal.PtrToStringUTF8(p) ?? "(unknown)";
    }

    // ---------------- native callbacks ----------------

    private sealed class EncoderContext
    {
        public FlacEncoder Encoder;
        public EncoderContext(FlacEncoder e) => Encoder = e;
    }

    private static LibFlac.WriteStatus OnWrite(
        IntPtr encoder, IntPtr buffer, UIntPtr bytes,
        uint samples, uint currentFrame, IntPtr clientData)
    {
        var ctx = (EncoderContext?)GCHandle.FromIntPtr(clientData).Target;
        if (ctx is null) { return LibFlac.WriteStatus.Abort; }
        try
        {
            int n = (int)bytes;
            var tmp = new byte[n];
            Marshal.Copy(buffer, tmp, 0, n);
            ctx.Encoder._output.Write(tmp, 0, n);
            return LibFlac.WriteStatus.Continue;
        }
        catch
        {
            ctx.Encoder._lastError = "stream write failed";
            return LibFlac.WriteStatus.Abort;
        }
    }

    private static LibFlac.SeekStatus OnSeek(IntPtr encoder, ulong absoluteByteOffset, IntPtr clientData)
    {
        var ctx = (EncoderContext?)GCHandle.FromIntPtr(clientData).Target;
        try
        {
            ctx!.Encoder._output.Seek((long)absoluteByteOffset, SeekOrigin.Begin);
            return LibFlac.SeekStatus.Ok;
        }
        catch
        {
            return LibFlac.SeekStatus.Error;
        }
    }

    private static LibFlac.TellStatus OnTell(IntPtr encoder, out ulong absoluteByteOffset, IntPtr clientData)
    {
        var ctx = (EncoderContext?)GCHandle.FromIntPtr(clientData).Target;
        try
        {
            absoluteByteOffset = (ulong)ctx!.Encoder._output.Position;
            return LibFlac.TellStatus.Ok;
        }
        catch
        {
            absoluteByteOffset = 0;
            return LibFlac.TellStatus.Error;
        }
    }

    private static void OnMetadata(IntPtr encoder, IntPtr metadata, IntPtr clientData)
    {
        // FLAC metadata callbacks are informational; nothing to do.
    }
}
