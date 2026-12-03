using AudioForge.IO;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AudioForge.IO.Codecs;

/// <summary>
/// In-process AAC decoder backed by FAAD2 (libfaad-2). Handles AAC-LC,
/// HE-AAC (SBR) and HE-AACv2 (Parametric Stereo) - the formats Windows
/// Media Foundation cannot decode. Input must be ADTS/ADIF framed AAC,
/// which is what internet radio and .aac/.adts files carry. MP4/M4A
/// containers are not handled here and still route to Media Foundation.
/// </summary>
public static class Faad2Decoder
{
    /// <summary>Raised when libfaad-2.dll cannot be loaded.</summary>
    public sealed class FaadUnavailableException : Exception
    {
        public FaadUnavailableException(Exception inner)
            : base("libfaad-2.dll not found. Place it next to the application.", inner) { }
    }

    /// <summary>
    /// Decodes an ADTS AAC file. Returns null when the file is not ADTS AAC
    /// or the decoder cannot initialize on it.
    /// </summary>
    public static AudioStream? DecodeFile(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            return Open(fs, ownsSource: true);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes ADTS AAC from a (possibly non-seekable, unbounded) stream -
    /// live radio. Takes ownership of <paramref name="source"/>.
    /// </summary>
    public static AudioStream DecodeStream(Stream source) => Open(source, ownsSource: true)
        ?? throw new InvalidDataException("Stream is not ADTS AAC or too short to initialize FAAD2.");

    private static AudioStream? Open(Stream source, bool ownsSource)
    {
        IntPtr handle;
        try { handle = LibFaad.NeAACDecOpen(); }
        catch (DllNotFoundException ex) { throw new FaadUnavailableException(ex); }
        catch (EntryPointNotFoundException ex) { throw new FaadUnavailableException(ex); }

        try
        {
            ConfigureFloat(handle);

            var pump = new FaadFramePump(handle, source);
            if (!pump.Prime())
            {
                LibFaad.NeAACDecClose(handle);
                if (ownsSource) source.Dispose();
                return null;
            }

            return AudioStream.CreateStreaming(
                pump.SampleRate, pump.Channels, -1,
                pump.ReadFrames,
                seek: null,
                pump.Dispose);
        }
        catch
        {
            LibFaad.NeAACDecClose(handle);
            throw;
        }
    }

    private static void ConfigureFloat(IntPtr handle)
    {
        IntPtr cfgPtr = LibFaad.NeAACDecGetCurrentConfiguration(handle);
        if (cfgPtr == IntPtr.Zero) return;
        var cfg = Marshal.PtrToStructure<LibFaad.Configuration>(cfgPtr);
        cfg.OutputFormat = LibFaad.FaadFmtFloat;
        LibFaad.NeAACDecSetConfiguration(handle, ref cfg);
    }

    /// <summary>
    /// Pulls ADTS bytes from the source, feeds one frame per FAAD2 decode
    /// call, and queues the float32 PCM it returns. Unconsumed trailing
    /// bytes stay buffered for the next round.
    /// </summary>
    private sealed class FaadFramePump : IDisposable
    {
        private const int WindowSize = 512 * 1024;
        private const int MaxStalls = 8192;

        private readonly IntPtr _handle;
        private readonly Stream _source;
        private readonly byte[] _window = new byte[WindowSize];
        private int _windowLen;
        private bool _eof;
        private bool _disposed;
        private int _stalls;

        private float[]? _pcm;
        private int _pcmPos;
        private int _pcmSamples;

        public int SampleRate { get; private set; }
        public int Channels { get; private set; } = 2;

        public FaadFramePump(IntPtr handle, Stream source)
        {
            _handle = handle;
            _source = source;
        }

        /// <summary>Initializes FAAD2 on the first ADTS frame; false on failure.</summary>
        public bool Prime()
        {
            // Fill until NeAACDecInit accepts the buffer or we hit the cap.
            while (_windowLen < 64 * 1024)
            {
                int n = _source.Read(_window, _windowLen, _window.Length - _windowLen);
                if (n <= 0) { _eof = true; break; }
                _windowLen += n;

                int sync = FindAdtsSync(_window, 0, _windowLen);
                if (sync > 0)
                {
                    // Skip leading junk (ID3v2 tags etc).
                    Buffer.BlockCopy(_window, sync, _window, 0, _windowLen - sync);
                    _windowLen -= sync;
                }

                if (LibFaad.NeAACDecInit(_handle, _window, (uint)_windowLen,
                        out uint rate, out byte ch) >= 0)
                {
                    SampleRate = (int)rate;
                    if (ch > 0) Channels = ch;
                    return true;
                }
            }
            return false;
        }

        /// <summary>Reads up to count frames of interleaved float32 into dest.</summary>
        public int ReadFrames(float[] dest, int count)
        {
            if (_disposed) return 0;
            int channels = Channels;
            int maxSamples = Math.Min(count * channels, dest.Length / channels * channels);
            if (maxSamples <= 0) return 0;

            int written = 0;
            while (written < maxSamples)
            {
                if (_pcmPos >= _pcmSamples && !DecodeNextFrame()) break;
                int take = Math.Min(_pcmSamples - _pcmPos, maxSamples - written);
                take -= take % channels;
                if (take <= 0) break;
                Array.Copy(_pcm!, _pcmPos, dest, written, take);
                _pcmPos += take;
                written += take;
            }
            return written / channels;
        }

        /// <summary>Decodes the next AAC frame into _pcm; false on EOF/error.</summary>
        private bool DecodeNextFrame()
        {
            while (!_disposed)
            {
                if (_windowLen == 0)
                {
                    if (_eof || !FillWindow()) return false;
                    continue;
                }

                var info = new LibFaad.FrameInfo { ChannelPosition = new byte[64] };
                IntPtr pcmPtr = LibFaad.NeAACDecDecode(_handle, ref info, _window, (uint)_windowLen);

                if (info.Error != 0)
                {
                    if (info.BytesConsumed > 0)
                    {
                        Consume((int)info.BytesConsumed);
                        _stalls = 0;
                        continue;
                    }
                    // No progress: pull more bytes, or resync by dropping one.
                    if (!_eof && FillWindow()) continue;
                    if (++_stalls > MaxStalls || _windowLen == 0) return false;
                    Consume(1);
                    continue;
                }
                _stalls = 0;

                if (pcmPtr == IntPtr.Zero || info.Samples == 0 || info.BytesConsumed == 0)
                {
                    if (info.BytesConsumed > 0) Consume((int)info.BytesConsumed);
                    else if (++_stalls > MaxStalls) return false;
                    continue;
                }

                int ch = info.Channels > 0 ? info.Channels : Channels;
                // info.Samples is the total interleaved sample count across
                // all channels; PCM is interleaved float32.
                int sampleCount = (int)info.Samples;
                if (_pcm == null || _pcm.Length < sampleCount)
                    _pcm = new float[sampleCount];
                Marshal.Copy(pcmPtr, _pcm, 0, sampleCount);
                _pcmPos = 0;
                _pcmSamples = sampleCount;

                Consume((int)info.BytesConsumed);
                return true;
            }
            return false;
        }

        private void Consume(int bytes)
        {
            if (bytes <= 0) return;
            if (bytes >= _windowLen) { _windowLen = 0; return; }
            Buffer.BlockCopy(_window, bytes, _window, 0, _windowLen - bytes);
            _windowLen -= bytes;
        }

        /// <summary>Compacts and pulls more bytes into the window.</summary>
        private bool FillWindow()
        {
            if (_windowLen == _window.Length) return false;
            int n = _source.Read(_window, _windowLen, _window.Length - _windowLen);
            if (n <= 0) { _eof = true; return false; }
            _windowLen += n;
            return true;
        }

        /// <summary>First ADTS sync offset in buf, or 0 when none/already at start.</summary>
        private static int FindAdtsSync(byte[] buf, int start, int len)
        {
            for (int i = start; i + 1 < len && i < start + 8192; i++)
            {
                if (buf[i] == 0xFF && (buf[i + 1] & 0xF6) == 0xF0)
                    return i == start ? 0 : i;
            }
            return -1;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            LibFaad.NeAACDecClose(_handle);
            _source.Dispose();
        }
    }
}
