using AudioForge.IO;
using System.Diagnostics;
using System.Text;

namespace AudioForge.Streaming;

/// <summary>
/// Live-stream decoder backed by an external ffmpeg process. Spawns
/// <c>ffmpeg -i url -f f32le -acodec pcm_f32le pipe:1</c> and exposes the
/// PCM stdout as a pull-based <see cref="AudioStream"/>. Handles every
/// format ffmpeg supports - AAC/HE-AAC (AAC+), Opus, Ogg, MP3, HLS -
/// including ICY/Shoutcast metadata natively.
///
/// ffmpeg is located via <c>FFMPEG_PATH</c> env var, then
/// <c>ffmpeg.exe</c> next to the entry assembly, then PATH.
/// </summary>
public static class FfmpegStream
{
    /// <summary>Locates ffmpeg; returns null when unavailable.</summary>
    public static string? FindFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("FFMPEG_PATH");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;

        var baseDir = AppContext.BaseDirectory;
        foreach (var rel in new[]
        {
            Path.Combine("ffmpeg", "ffmpeg.exe"),
            Path.Combine("native", "win-x64", "ffmpeg.exe"),
            "ffmpeg.exe",
        })
        {
            var p = Path.Combine(baseDir, rel);
            if (File.Exists(p)) return p;
        }

        // PATH lookup.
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
    /// Opens a URL through ffmpeg and returns decoded stereo 48 kHz float PCM.
    /// The engine's resampler handles device-rate conversion downstream.
    /// </summary>
    public static async Task<AudioStream> OpenAsync(string url, CancellationToken ct = default)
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
        // Reconnect flags keep live streams alive through brief dropouts.
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostats");
        psi.ArgumentList.Add("-nostdin");
        // Reconnect flags are HTTP-protocol options - only valid for
        // http(s) inputs; file/local inputs reject them.
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("-reconnect");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_streamed");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-reconnect_delay_max");
            psi.ArgumentList.Add("5");
        }
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(url);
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

        // Drain stderr so the pipe never blocks ffmpeg.
        var stderr = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
        proc.BeginErrorReadLine();

        var stdout = proc.StandardOutput.BaseStream;
        // Wait for the first PCM bytes (or failure) so dead streams surface
        // as errors instead of hanging the consumer. Reconnect flags mean a
        // live-but-stalled stream keeps the process alive - the timeout
        // covers that too.
        byte[]? prefix = null;
        try
        {
            var probe = new byte[64 * 1024];
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            int first;
            try
            {
                first = await stdout.ReadAsync(probe.AsMemory(0, probe.Length), cts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                first = -1;
            }
            if (first <= 0 || proc.HasExited)
            {
                proc.WaitForExit(2000);
                var err = stderr.ToString();
                proc.Dispose();
                throw new InvalidOperationException(
                    $"ffmpeg produced no audio for stream: {Truncate(err, 400)}");
            }
            prefix = probe[..first];
        }
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            throw;
        }

        var decoder = new FfmpegPcmReader(proc, stdout, stderr, prefix);
        return AudioStream.CreateStreaming(
            48000, 2, -1,
            decoder.ReadFrames,
            seek: null,
            decoder.Dispose);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>Pulls interleaved f32le PCM from ffmpeg stdout.</summary>
    private sealed class FfmpegPcmReader : IDisposable
    {
        private const int Channels = 2;
        private readonly Process _proc;
        private readonly Stream _stdout;
        private readonly StringBuilder _stderr;
        private readonly byte[] _byteBuf = new byte[256 * 1024];
        private float[]? _pcm;
        private int _pcmPos;
        private int _pcmSamples;
        private bool _eof;
        private bool _disposed;
        private readonly Queue<byte[]> _prefixChunks = new();
        private int _prefixPos;

        public FfmpegPcmReader(Process proc, Stream stdout, StringBuilder stderr, byte[]? prefix = null)
        {
            _proc = proc; _stdout = stdout; _stderr = stderr;
            if (prefix is { Length: > 0 }) _prefixChunks.Enqueue(prefix);
        }

        public int ReadFrames(float[] dest, int count)
        {
            if (_disposed) return 0;
            int maxSamples = Math.Min(count * Channels, dest.Length / Channels * Channels);
            if (maxSamples <= 0) return 0;

            int written = 0;
            while (written < maxSamples)
            {
                if (_pcmPos >= _pcmSamples)
                {
                    if (!FillPcm()) break;
                }
                int take = Math.Min(_pcmSamples - _pcmPos, maxSamples - written);
                take -= take % Channels;
                if (take <= 0) break;
                Array.Copy(_pcm!, _pcmPos, dest, written, take);
                _pcmPos += take;
                written += take;
            }
            return written / Channels;
        }

        /// <summary>Reads raw PCM bytes from stdout into _pcm.</summary>
        private bool FillPcm()
        {
            if (_eof) return false;
            try
            {
                int got;
                if (_prefixChunks.Count > 0)
                {
                    var chunk = _prefixChunks.Peek();
                    got = Math.Min(chunk.Length - _prefixPos, _byteBuf.Length);
                    Array.Copy(chunk, _prefixPos, _byteBuf, 0, got);
                    _prefixPos += got;
                    if (_prefixPos >= chunk.Length) { _prefixChunks.Dequeue(); _prefixPos = 0; }
                }
                else
                {
                    got = _stdout.Read(_byteBuf, 0, _byteBuf.Length);
                }
                if (got <= 0)
                {
                    _eof = true;
                    return false;
                }
                int floats = got / 4;
                if (_pcm == null || _pcm.Length < floats)
                    _pcm = new float[floats];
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
            try { _proc.StandardInput.Close(); } catch { }
            try { _proc.WaitForExit(2000); } catch { }
            _proc.Dispose();
        }
    }
}
