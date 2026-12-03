using AudioForge.IO;
using System.Diagnostics;
using System.Text;

namespace AudioForge.IO.Codecs;

/// <summary>
/// File decode through an external ffmpeg process - used for formats with
/// no managed decoder (Opus, DSD). Spawns
/// <c>ffmpeg -i file -f f32le -acodec pcm_f32le pipe:1</c> and exposes the
/// PCM stdout as a pull-based <see cref="AudioStream"/>.
///
/// ffmpeg is located via <c>FFMPEG_PATH</c> env var, then
/// <c>ffmpeg.exe</c> / <c>ffmpeg\ffmpeg.exe</c> next to the entry assembly,
/// then PATH.
/// </summary>
internal static class FfmpegFileDecoder
{
    public static string? FindFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        var baseDir = AppContext.BaseDirectory;
        foreach (var rel in new[] { Path.Combine("ffmpeg", "ffmpeg.exe"), "ffmpeg.exe" })
        {
            var p = Path.Combine(baseDir, rel);
            if (File.Exists(p)) return p;
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var p = Path.Combine(dir.Trim(), "ffmpeg.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>
    /// Decodes an audio file to interleaved stereo 48 kHz float PCM.
    /// Throws <see cref="FileNotFoundException"/> when ffmpeg is absent.
    /// </summary>
    public static AudioStream Decode(string path)
    {
        var ffmpeg = FindFfmpeg()
            ?? throw new FileNotFoundException(
                "ffmpeg.exe not found. Set FFMPEG_PATH or place ffmpeg.exe next to the application.");

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(path);
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("f32le");
        psi.ArgumentList.Add("-acodec");
        psi.ArgumentList.Add("pcm_f32le");
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add("48000");
        psi.ArgumentList.Add("pipe:1");

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start ffmpeg process.");

        var stderr = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
        proc.BeginErrorReadLine();

        var reader = new PcmReader(proc, proc.StandardOutput.BaseStream, stderr);
        return AudioStream.CreateStreaming(
            48000, 2, -1,
            reader.ReadFrames,
            seek: null,
            reader.Dispose);
    }

    private sealed class PcmReader : IDisposable
    {
        private const int Channels = 2;
        private readonly Process _proc;
        private readonly Stream _stdout;
        private readonly byte[] _byteBuf = new byte[256 * 1024];
        private float[]? _pcm;
        private int _pcmPos;
        private int _pcmSamples;
        private bool _eof;
        private bool _disposed;

        public PcmReader(Process proc, Stream stdout, StringBuilder stderr)
        {
            _proc = proc; _stdout = stdout;
        }

        public int ReadFrames(float[] dest, int count)
        {
            if (_disposed) return 0;
            int maxSamples = Math.Min(count * Channels, dest.Length / Channels * Channels);
            if (maxSamples <= 0) return 0;
            int written = 0;
            while (written < maxSamples)
            {
                if (_pcmPos >= _pcmSamples && !Fill()) break;
                int take = Math.Min(_pcmSamples - _pcmPos, maxSamples - written);
                take -= take % Channels;
                if (take <= 0) break;
                Array.Copy(_pcm!, _pcmPos, dest, written, take);
                _pcmPos += take;
                written += take;
            }
            return written / Channels;
        }

        private bool Fill()
        {
            if (_eof) return false;
            try
            {
                int got = _stdout.Read(_byteBuf, 0, _byteBuf.Length);
                if (got <= 0) { _eof = true; return false; }
                int floats = got / 4;
                if (_pcm == null || _pcm.Length < floats) _pcm = new float[floats];
                for (int i = 0; i < floats; i++)
                    _pcm[i] = BitConverter.ToSingle(_byteBuf, i * 4);
                _pcmPos = 0;
                _pcmSamples = floats;
                return true;
            }
            catch { _eof = true; return false; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            try { _stdout.Dispose(); } catch { }
            try { _proc.WaitForExit(2000); } catch { }
            _proc.Dispose();
        }
    }
}
