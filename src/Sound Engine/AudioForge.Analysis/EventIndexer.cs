using System;
using System.Collections.Generic;
using AudioForge.DSP.Analysis;

namespace AudioForge.Analysis;

/// <summary>
/// Acoustic event indexing for no-transcript search: scans programme audio
/// and produces a timestamped JSON index of salient events — transients
/// (impacts, clicks, slams), tonal segments (sirens, alarms, hum), and
/// speech-activity regions. Deterministic DSP only; the index lets analysts
/// jump to candidate events in hours of material without listening
/// end-to-end. This is the groundwork for phonetic/acoustic search.
/// </summary>
public static class EventIndexer
{
    /// <summary>One indexed event or region.</summary>
    public sealed class EventEntry
    {
        public required double TimeSeconds { get; init; }
        public required string Type { get; init; }   // transient | tonal | speech | silence
        public double? FrequencyHz { get; init; }
        public double? PeakDbfs { get; init; }
        public double? DurationSeconds { get; init; }
        public double Score { get; init; }
    }

    /// <summary>The complete event index for a file.</summary>
    public sealed class EventIndex
    {
        public required double DurationSeconds { get; init; }
        public int SampleRate { get; init; }
        public int Channels { get; init; }
        public int FrameCount { get; set; }
        public List<EventEntry> Events { get; set; } = new();
        public Dictionary<string, int> CountsByType { get; set; } = new();
    }

    /// <summary>
    /// Analyses interleaved PCM. Frames at ~21 ms hop; all thresholds are
    /// adaptive (relative to the file's own statistics) so the index works
    /// across recording levels without per-file tuning.
    /// </summary>
    public static EventIndex Analyze(float[] interleaved, int channels, int sampleRate)
    {
        if (interleaved is null) throw new ArgumentNullException(nameof(interleaved));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        long totalFrames = interleaved.Length / channels;
        double duration = (double)totalFrames / sampleRate;
        var index = new EventIndex
        {
            DurationSeconds = duration,
            SampleRate = sampleRate,
            Channels = channels,
        };
        if (totalFrames < sampleRate) return index; // <1 s: nothing to index

        // ---- Framing ----
        int nfft = 2048;
        int hop = Math.Max(128, sampleRate / 48); // ~21 ms @48k
        int frameSize = nfft;
        var window = WindowFunctions.GenerateProfile(WindowType.Hann, frameSize);
        var re = new float[nfft];
        var im = new float[nfft];
        var prevMag = new float[nfft / 2 + 1];
        bool havePrev = false;

        // Per-frame feature arrays (bounded: ~46 fps × hours is fine).
        var rmsDb = new List<double>();
        var flux = new List<double>();
        var domFreq = new List<double>();
        var peakiness = new List<double>();
        var times = new List<double>();

        // Mono scratch.
        var mono = new float[frameSize];

        for (long start = 0; start + frameSize <= totalFrames; start += hop)
        {
            double e = 0;
            for (int i = 0; i < frameSize; i++)
            {
                double s = 0;
                long off = (start + i) * channels;
                for (int c = 0; c < channels; c++) s += interleaved[off + c];
                mono[i] = (float)(s / channels) * window[i];
                e += mono[i] * mono[i];
            }
            double rms = Math.Sqrt(e / frameSize);
            double db = 20 * Math.Log10(Math.Max(rms, 1e-12));

            Array.Clear(re); Array.Clear(im);
            Array.Copy(mono, re, frameSize);
            FFT.Compute(re, im);

            // Magnitude spectrum + spectral flux + dominant partial.
            double fl = 0, bandPow = 0;
            int domBin = 0;
            double domMag = 0;
            for (int b = 1; b <= nfft / 2; b++)
            {
                double m = Math.Sqrt((double)re[b] * re[b] + (double)im[b] * im[b]);
                if (havePrev)
                {
                    double d = m - prevMag[b];
                    if (d > 0) fl += d * d;
                }
                prevMag[b] = (float)m;
                double f = b * (double)sampleRate / nfft;
                if (f >= 80 && f <= 8000)
                {
                    bandPow += m * m;
                    if (m > domMag) { domMag = m; domBin = b; }
                }
            }
            havePrev = true;
            // Peakiness: energy in ±2 bins around dominant vs whole band.
            double pk = 0;
            if (domBin > 0 && bandPow > 1e-12)
            {
                for (int b = Math.Max(1, domBin - 2); b <= Math.Min(nfft / 2, domBin + 2); b++)
                    pk += prevMag[b] * prevMag[b];
                pk /= bandPow;
            }

            times.Add((double)start / sampleRate);
            rmsDb.Add(db);
            flux.Add(fl);
            domFreq.Add(domBin * (double)sampleRate / nfft);
            peakiness.Add(pk);
        }

        index.FrameCount = times.Count;
        if (times.Count < 10) return index;

        // ---- Adaptive thresholds from the file's own statistics ----
        var sortedRms = rmsDb.OrderBy(x => x).ToArray();
        double noiseFloor = sortedRms[(int)(sortedRms.Length * 0.10)];
        double speechFloor = sortedRms[(int)(sortedRms.Length * 0.60)];
        var sortedFlux = flux.OrderBy(x => x).ToArray();
        double fluxMed = sortedFlux[sortedFlux.Length / 2];
        double fluxP99 = sortedFlux[(int)(sortedFlux.Length * 0.99)];
        double transientThr = Math.Max(fluxMed * 6, fluxP99 * 0.5);

        // ---- Pass 2: classify frames & emit events ----
        const double minSepSec = 0.12;
        double lastTransient = -10;
        var tonalRunStart = -1.0;
        double tonalRunFreq = 0;
        var speechRunStart = -1.0;

        for (int i = 0; i < times.Count; i++)
        {
            double t = times[i];
            bool silent = rmsDb[i] < noiseFloor + 3;
            bool active = rmsDb[i] > speechFloor - 6;
            bool tonal = peakiness[i] > 0.35 && domFreq[i] > 0;
            bool transient = flux[i] > transientThr && t - lastTransient > minSepSec;

            if (transient && active)
            {
                index.Events.Add(new EventEntry
                {
                    TimeSeconds = Math.Round(t, 3),
                    Type = "transient",
                    PeakDbfs = Math.Round(rmsDb[i], 1),
                    Score = Math.Round(Math.Min(1, flux[i] / Math.Max(fluxP99, 1e-9)), 2),
                });
                lastTransient = t;
            }

            if (tonal && active && !transient)
            {
                if (tonalRunStart < 0) { tonalRunStart = t; tonalRunFreq = domFreq[i]; }
                else if (Math.Abs(domFreq[i] - tonalRunFreq) / Math.Max(tonalRunFreq, 1) > 0.15)
                {
                    // Frequency jumped — close the run.
                    EmitTonal(index, tonalRunStart, t, tonalRunFreq);
                    tonalRunStart = t; tonalRunFreq = domFreq[i];
                }
            }
            else if (tonalRunStart >= 0)
            {
                EmitTonal(index, tonalRunStart, t, tonalRunFreq);
                tonalRunStart = -1;
            }

            if (active && !tonal && !transient)
            {
                if (speechRunStart < 0) speechRunStart = t;
            }
            else if (speechRunStart >= 0)
            {
                double dur = t - speechRunStart;
                if (dur > 0.4)
                    index.Events.Add(new EventEntry
                    {
                        TimeSeconds = Math.Round(speechRunStart, 3),
                        Type = "speech",
                        DurationSeconds = Math.Round(dur, 2),
                        Score = 0.5,
                    });
                speechRunStart = -1;
            }
            if (silent && speechRunStart < 0 && tonalRunStart < 0)
            {
                // Silence regions shorter than 0.5 s are not worth indexing.
            }
        }
        if (tonalRunStart >= 0) EmitTonal(index, tonalRunStart, times[^1], tonalRunFreq);
        if (speechRunStart >= 0)
        {
            double dur = times[^1] - speechRunStart;
            if (dur > 0.4)
                index.Events.Add(new EventEntry
                {
                    TimeSeconds = Math.Round(speechRunStart, 3),
                    Type = "speech",
                    DurationSeconds = Math.Round(dur, 2),
                    Score = 0.5,
                });
        }

        // Long silence regions (>2 s) as context events.
        int runStart = -1;
        for (int i = 0; i < times.Count; i++)
        {
            bool silent = rmsDb[i] < noiseFloor + 3;
            if (silent && runStart < 0) runStart = i;
            if ((!silent || i == times.Count - 1) && runStart >= 0)
            {
                double dur = times[i] - times[runStart];
                if (dur > 2.0)
                    index.Events.Add(new EventEntry
                    {
                        TimeSeconds = Math.Round(times[runStart], 3),
                        Type = "silence",
                        DurationSeconds = Math.Round(dur, 2),
                        Score = 0.2,
                    });
                runStart = -1;
            }
        }

        foreach (var e in index.Events)
            index.CountsByType[e.Type] = index.CountsByType.GetValueOrDefault(e.Type) + 1;
        index.Events.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        return index;
    }

    private static void EmitTonal(EventIndex index, double start, double end, double freq)
    {
        double dur = end - start;
        if (dur < 0.25) return; // ignore blips
        index.Events.Add(new EventEntry
        {
            TimeSeconds = Math.Round(start, 3),
            Type = "tonal",
            FrequencyHz = Math.Round(freq, 1),
            DurationSeconds = Math.Round(dur, 2),
            Score = Math.Round(Math.Min(1, dur / 5.0), 2),
        });
    }

    /// <summary>
    /// Query the index: filter events by type, time window, and optional
    /// frequency band. Returns matches sorted by time. This is the search
    /// primitive for no-transcript acoustic exploration ("all transients
    /// between 10–20 s", "tonal events near 50 Hz").
    /// </summary>
    public static IReadOnlyList<EventEntry> Query(
        EventIndex index,
        string? type = null,
        double? minTime = null,
        double? maxTime = null,
        double? minFreqHz = null,
        double? maxFreqHz = null,
        double minScore = 0)
    {
        ArgumentNullException.ThrowIfNull(index);
        var q = index.Events.AsEnumerable();
        if (type is not null) q = q.Where(e => string.Equals(e.Type, type, StringComparison.OrdinalIgnoreCase));
        if (minTime is { } t0) q = q.Where(e => e.TimeSeconds >= t0);
        if (maxTime is { } t1) q = q.Where(e => e.TimeSeconds <= t1);
        if (minFreqHz is { } f0) q = q.Where(e => e.FrequencyHz is null || e.FrequencyHz >= f0);
        if (maxFreqHz is { } f1) q = q.Where(e => e.FrequencyHz is null || e.FrequencyHz <= f1);
        if (minScore > 0) q = q.Where(e => e.Score >= minScore);
        return q.OrderBy(e => e.TimeSeconds).ToList();
    }

    /// <summary>
    /// Export the index as CSV — one row per event — for spreadsheet review
    /// or import into case-management systems.
    /// </summary>
    public static string ToCsv(EventIndex index)
    {
        ArgumentNullException.ThrowIfNull(index);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("time_s,type,frequency_hz,duration_s,peak_dbfs,score");
        foreach (var e in index.Events.OrderBy(e => e.TimeSeconds))
        {
            sb.Append(e.TimeSeconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(e.Type).Append(',')
              .Append(e.FrequencyHz?.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) ?? "")
              .Append(',')
              .Append(e.DurationSeconds?.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) ?? "")
              .Append(',')
              .Append(e.PeakDbfs?.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) ?? "")
              .Append(',')
              .Append(e.Score.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))
              .AppendLine();
        }
        return sb.ToString();
    }
}
