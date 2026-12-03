using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AudioForge.Analysis;

/// <summary>
/// One sample of the extracted ENF (mains hum) trace.
/// </summary>
/// <param name="TimeSeconds">Time relative to the start of the analysed buffer.</param>
/// <param name="FrequencyHz">Instantaneous ENF frequency (e.g. 50.02 Hz).</param>
/// <param name="PhaseRad">Unwrapped instantaneous phase at this point.</param>
/// <param name="Amplitude">Smoothed envelope amplitude of the hum component.</param>
public sealed record EnfTracePoint(double TimeSeconds, double FrequencyHz, double PhaseRad, double Amplitude);

/// <summary>Result of an ENF extraction / grid-match analysis.</summary>
public sealed class EnfReport
{
    /// <summary>The grid frequency the signal was heterodyned against (50 or 60 Hz).</summary>
    public double GridHz { get; init; }

    /// <summary>Decimated ENF trace (~10 points/second).</summary>
    public List<EnfTracePoint> Trace { get; } = new();

    /// <summary>Mean instantaneous frequency over locked regions, Hz.</summary>
    public double MeanFrequencyHz { get; internal set; }

    /// <summary>Standard deviation of instantaneous frequency, Hz.</summary>
    public double FrequencyStdHz { get; internal set; }

    /// <summary>Mean hum envelope amplitude (linear).</summary>
    public double MeanAmplitude { get; internal set; }

    /// <summary>Fraction of trace points with a confident phase lock (0..1).</summary>
    public double LockConfidence { get; internal set; }

    /// <summary>0..1 overall confidence that a usable ENF signal exists.</summary>
    public double Confidence { get; internal set; }

    /// <summary>Indices into <see cref="Trace"/> where a phase/frequency discontinuity suggests an edit.</summary>
    public List<int> SpliceSuspects { get; } = new();

    /// <summary>True when the ENF signal is too weak or unstable to be forensically useful.</summary>
    public bool InsufficientSignal => Confidence < 0.3 || Trace.Count < 10;
}

/// <summary>A candidate wall-clock match for an ENF trace.</summary>
/// <param name="UtcTime">Estimated UTC time of the recording start.</param>
/// <param name="OffsetSeconds">Residual time offset after alignment.</param>
/// <param name="Correlation">Normalised correlation between trace and grid reference (-1..1).</param>
public sealed record EnfMatch(DateTimeOffset UtcTime, double OffsetSeconds, double Correlation);

/// <summary>
/// Pluggable source of historical grid frequency data. Implementations map an
/// ENF frequency-deviation trace to absolute UTC time (e.g. from national grid
/// archives such as UK National Grid frequency records or EGI data).
/// </summary>
public interface IGridReference
{
    /// <summary>
    /// Attempts to match the trace's frequency-deviation profile against the
    /// reference data, allowing arbitrary start-time offsets.
    /// </summary>
    /// <param name="report">Extracted ENF report.</param>
    /// <param name="earliest">Earliest plausible UTC time (inclusive).</param>
    /// <param name="latest">Latest plausible UTC time (inclusive).</param>
    /// <param name="match">Best match found, if any.</param>
    /// <returns>True when a statistically meaningful match was found.</returns>
    bool TryMatch(EnfReport report, DateTimeOffset earliest, DateTimeOffset latest, out EnfMatch? match);
}

/// <summary>
/// Extracts the electric-network-frequency (ENF) component of a recording and
/// tracks its instantaneous frequency and phase over time. The ENF fundamental
/// wanders by only ~±0.1 Hz, but its long-term fluctuation pattern is unique to
/// a given grid and time window, making it a forensic timestamping tool: edits
/// appear as phase discontinuities, and the trace can be matched against
/// historical grid-frequency archives.
/// </summary>
/// <remarks>
/// Method: the mono signal is heterodyned against the nominal grid frequency
/// (50 or 60 Hz), the complex baseband is low-passed (~8 Hz), and the
/// instantaneous frequency is recovered from the baseband phase derivative.
/// Deterministic and robust to speech/programme material because the ±8 Hz
/// capture window around the grid frequency rejects almost everything else.
/// </remarks>
public static class EnfAnalyzer
{
    /// <summary>Trace decimation rate in points per second.</summary>
    private const double TraceRateHz = 10.0;

    /// <summary>Baseband low-pass cutoff — must exceed max ENF deviation (~±0.5 Hz) with margin.</summary>
    private const double BasebandCutoffHz = 8.0;

    /// <summary>Skip this much audio at each edge to avoid filter start-up transients.</summary>
    private const double EdgeSkipSeconds = 0.5;

    /// <summary>Phase jump (radians between decimated points) that flags a possible splice.</summary>
    private const double SplicePhaseJumpRad = 1.5;

    /// <summary>
    /// Analyses interleaved PCM for ENF. Tries both 50 Hz and 60 Hz grids when
    /// <paramref name="gridHzHint"/> is 0 and keeps whichever locks better.
    /// </summary>
    /// <param name="interleaved">Interleaved PCM samples.</param>
    /// <param name="channels">Channel count.</param>
    /// <param name="sampleRate">Sample rate in Hz.</param>
    /// <param name="gridHzHint">50, 60, or 0 for auto-detect.</param>
    public static EnfReport Analyze(ReadOnlySpan<float> interleaved, int channels, int sampleRate, int gridHzHint = 0)
    {
        if (interleaved.IsEmpty) throw new ArgumentException("Empty buffer.", nameof(interleaved));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (sampleRate < 9600) throw new ArgumentOutOfRangeException(nameof(sampleRate), "ENF analysis needs >= 9.6 kHz.");

        long frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (long i = 0; i < frames; i++)
        {
            double sum = 0;
            long o = i * channels;
            for (int c = 0; c < channels; c++) sum += interleaved[(int)(o + c)];
            mono[i] = (float)(sum / channels);
        }

        if (gridHzHint == 50 || gridHzHint == 60)
            return AnalyzeGrid(mono, sampleRate, gridHzHint);

        var r50 = AnalyzeGrid(mono, sampleRate, 50);
        var r60 = AnalyzeGrid(mono, sampleRate, 60);
        return r50.Confidence >= r60.Confidence ? r50 : r60;
    }

    private sealed class BiquadCoeffs { public double B0, B1, B2, A1, A2; }
    private sealed class BiquadState { public double X1, X2, Y1, Y2; }

    private static BiquadCoeffs RbjLowPass(int sampleRate, double cutoffHz)
    {
        // RBJ Audio EQ Cookbook — Butterworth Q = 1/√2, 2nd order.
        double w0 = 2.0 * Math.PI * cutoffHz / sampleRate;
        double cosw = Math.Cos(w0), sinw = Math.Sin(w0);
        double alpha = sinw / Math.Sqrt(2.0);
        double a0 = 1.0 + alpha;
        return new BiquadCoeffs
        {
            B0 = ((1 - cosw) / 2) / a0,
            B1 = (1 - cosw) / a0,
            B2 = ((1 - cosw) / 2) / a0,
            A1 = (-2 * cosw) / a0,
            A2 = (1 - alpha) / a0,
        };
    }

    private static double StepBiquad(BiquadCoeffs c, ref BiquadState s, double x)
    {
        double y = c.B0 * x + c.B1 * s.X1 + c.B2 * s.X2 - c.A1 * s.Y1 - c.A2 * s.Y2;
        s.X2 = s.X1; s.X1 = x; s.Y2 = s.Y1; s.Y1 = y;
        return y;
    }

    private static EnfReport AnalyzeGrid(float[] mono, int sampleRate, int gridHz)
    {
        double f0 = gridHz;
        int n = mono.Length;
        int skip = (int)(EdgeSkipSeconds * sampleRate);
        int usable = n - 2 * skip;
        var report = new EnfReport { GridHz = gridHz };
        if (usable < sampleRate) return report;

        var lp = RbjLowPass(sampleRate, BasebandCutoffHz);
        var stateI = new BiquadState();
        var stateQ = new BiquadState();

        int decim = Math.Max(1, (int)(sampleRate / TraceRateHz));
        int points = usable / decim;
        if (points < 10) return report;

        var freqBuf = new double[points];
        var phaseBuf = new double[points];
        var ampBuf = new double[points];
        var timeBuf = new double[points];

        // Heterodyne + baseband tracking. Phase advance per sample gives the
        // instantaneous frequency offset from f0.
        double prevPhase = 0;
        bool havePhase = false;
        int outIdx = 0;
        double blockFreqSum = 0, blockAmpSum = 0;
        int blockCount = 0;

        for (int i = skip; i < n - skip; i++)
        {
            double t = (double)i / sampleRate;
            double x = mono[i];
            double ang = -2.0 * Math.PI * f0 * t;
            double cosA = Math.Cos(ang), sinA = Math.Sin(ang);
            // x·e^{-jωt} = x·cos(ωt) − j·x·sin(ωt); with ang = −ωt, sin(ang) = −sin(ωt),
            // so Q = x·sin(ang) gives −x·sin(ωt).
            double iBB = StepBiquad(lp, ref stateI, x * cosA);
            double qBB = StepBiquad(lp, ref stateQ, x * sinA);

            double amp = Math.Sqrt(iBB * iBB + qBB * qBB);
            double ph = Math.Atan2(qBB, iBB);

            if (havePhase)
            {
                double dphi = ph - prevPhase;
                // Wrap to [-π, π].
                while (dphi > Math.PI) dphi -= 2 * Math.PI;
                while (dphi < -Math.PI) dphi += 2 * Math.PI;
                // Instantaneous offset frequency = dphi/dt / 2π.
                blockFreqSum += f0 + dphi * sampleRate / (2 * Math.PI);
                blockAmpSum += amp;
                blockCount++;
            }
            prevPhase = ph;
            havePhase = true;

            if ((i - skip) % decim == decim - 1 && outIdx < points)
            {
                double meanFreq = blockCount > 0 ? blockFreqSum / blockCount : f0;
                double meanAmp = blockCount > 0 ? blockAmpSum / blockCount : 0;
                // Accumulate unwrapped phase for splice detection.
                double instPh = outIdx == 0 ? 0 : phaseBuf[outIdx - 1] + (meanFreq - f0) * 2 * Math.PI / TraceRateHz;
                timeBuf[outIdx] = (double)(i + 1) / sampleRate;
                freqBuf[outIdx] = meanFreq;
                ampBuf[outIdx] = meanAmp;
                phaseBuf[outIdx] = instPh;
                outIdx++;
                blockFreqSum = 0; blockAmpSum = 0; blockCount = 0;
            }
        }

        if (outIdx < 10) return report;
        Array.Resize(ref timeBuf, outIdx); Array.Resize(ref freqBuf, outIdx);
        Array.Resize(ref phaseBuf, outIdx); Array.Resize(ref ampBuf, outIdx);

        // Lock threshold: amplitude must exceed a fraction of the peak block amplitude.
        double peakAmp = 0;
        foreach (var a in ampBuf) if (a > peakAmp) peakAmp = a;
        double ampThresh = peakAmp * 0.25;

        // Robust stats via median absolute deviation on frequency.
        var sorted = (double[])freqBuf.Clone();
        Array.Sort(sorted);
        double median = sorted[sorted.Length / 2];
        var devs = new double[outIdx];
        for (int i = 0; i < outIdx; i++) devs[i] = Math.Abs(freqBuf[i] - median);
        Array.Sort(devs);
        double mad = devs[devs.Length / 2];
        double sigma = Math.Max(1.4826 * mad, 0.005); // floor at 5 mHz

        double sumF = 0, sumF2 = 0, sumA = 0;
        int locked = 0;
        for (int i = 0; i < outIdx; i++)
        {
            bool isLocked = ampBuf[i] > ampThresh && Math.Abs(freqBuf[i] - median) < 6 * sigma;
            if (isLocked)
            {
                sumF += freqBuf[i]; sumF2 += freqBuf[i] * freqBuf[i]; sumA += ampBuf[i]; locked++;
            }
            report.Trace.Add(new EnfTracePoint(timeBuf[i], freqBuf[i], phaseBuf[i], ampBuf[i]));
        }

        if (locked >= 10)
        {
            double mean = sumF / locked;
            double variance = Math.Max(0, sumF2 / locked - mean * mean);
            report.MeanFrequencyHz = mean;
            report.FrequencyStdHz = Math.Sqrt(variance);
            report.MeanAmplitude = sumA / locked;
            report.LockConfidence = (double)locked / outIdx;

            // Confidence: locked fraction × amplitude significance × frequency stability.
            // A real ENF has std ~1–100 mHz; >500 mHz means we locked onto noise.
            double stability = report.FrequencyStdHz < 0.5 ? 1.0 : Math.Max(0, 1.0 - (report.FrequencyStdHz - 0.5) * 2);
            report.Confidence = Math.Clamp(report.LockConfidence * stability, 0, 1);
        }

        // Splice detection: abrupt phase jumps between adjacent trace points.
        // Expected phase advance per step ≈ (meanFreq - f0)·2π/TraceRate, small.
        double expectedStep = (report.MeanFrequencyHz - f0) * 2 * Math.PI / TraceRateHz;
        for (int i = 1; i < outIdx; i++)
        {
            double jump = Math.Abs(phaseBuf[i] - phaseBuf[i - 1] - expectedStep);
            if (jump > SplicePhaseJumpRad && ampBuf[i] > ampThresh && ampBuf[i - 1] > ampThresh)
                report.SpliceSuspects.Add(i);
        }

        return report;
    }
}

/// <summary>
/// <see cref="IGridReference"/> backed by a simple CSV of historical grid
/// frequency records: <c>unix_time_seconds,freq_hz</c> per line (header
/// optional). Matches by scanning start-time offsets and computing the
/// normalised correlation of frequency deviations.
/// </summary>
public sealed class GridReferenceCsv : IGridReference
{
    private readonly double[] _times;   // unix seconds
    private readonly double[] _freqs;   // Hz
    private readonly double _dt;        // median sample interval

    private GridReferenceCsv(double[] times, double[] freqs)
    {
        _times = times; _freqs = freqs;
        _dt = times.Length > 1 ? times[1] - times[0] : 1.0;
    }

    /// <summary>Loads a CSV file. Throws on malformed input.</summary>
    public static GridReferenceCsv Load(string path)
    {
        var times = new List<double>();
        var freqs = new List<double>();
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 2) continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double t)) continue;
            if (!double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double f)) continue;
            times.Add(t); freqs.Add(f);
        }
        if (times.Count < 100) throw new InvalidDataException("Grid reference needs >= 100 samples.");
        return new GridReferenceCsv(times.ToArray(), freqs.ToArray());
    }

    /// <inheritdoc />
    public bool TryMatch(EnfReport report, DateTimeOffset earliest, DateTimeOffset latest, out EnfMatch? match)
    {
        match = null;
        if (report.InsufficientSignal || _times.Length == 0) return false;

        // Build trace deviation series at the reference sample rate by
        // resampling linearly. Compare frequency *deviations* from each
        // series' own mean — absolute calibration cancels.
        int m = report.Trace.Count;
        var traceDev = new double[m];
        double tMean = 0;
        foreach (var p in report.Trace) tMean += p.FrequencyHz;
        tMean /= m;
        for (int i = 0; i < m; i++) traceDev[i] = report.Trace[i].FrequencyHz - tMean;

        // Reference deviation series covering [earliest, latest].
        double eUnix = earliest.ToUnixTimeSeconds();
        double lUnix = latest.ToUnixTimeSeconds();
        int rCount = (int)((lUnix - eUnix) / _dt) + 1;
        if (rCount < m) return false;

        // Downsample reference to trace rate for speed: step through offsets.
        double traceDuration = report.Trace[^1].TimeSeconds - report.Trace[0].TimeSeconds;
        int refStep = Math.Max(1, (int)(_dt / (traceDuration / m)));
        var refFreqs = new List<double>(rCount / refStep + 2);
        var refTimes = new List<double>(refFreqs.Capacity);
        for (int i = 0; i < rCount; i += refStep)
        {
            double tu = eUnix + i * _dt;
            // Binary search not needed: linear index into sorted arrays.
            int idx = (int)((tu - _times[0]) / _dt);
            idx = Math.Clamp(idx, 0, _times.Length - 2);
            double frac = Math.Clamp((tu - _times[idx]) / _dt, 0, 1);
            refTimes.Add(tu);
            refFreqs.Add(_freqs[idx] + (_freqs[idx + 1] - _freqs[idx]) * frac);
        }
        if (refFreqs.Count < m) return false;

        double rMean = 0;
        foreach (var f in refFreqs) rMean += f;
        rMean /= refFreqs.Count;
        var refDev = new double[refFreqs.Count];
        for (int i = 0; i < refFreqs.Count; i++) refDev[i] = refFreqs[i] - rMean;

        // Slide the trace across the reference, computing correlation on
        // frequency deviations. Coarse step then refine around the best.
        double bestCorr = -2; int bestOff = -1;
        int maxOff = refDev.Length - m;
        for (int off = 0; off <= maxOff; off++)
        {
            double num = 0, ta = 0, ra = 0;
            for (int i = 0; i < m; i++)
            {
                double a = traceDev[i], b = refDev[off + i];
                num += a * b; ta += a * a; ra += b * b;
            }
            double denom = Math.Sqrt(ta * ra);
            if (denom < 1e-12) continue;
            double corr = num / denom;
            if (corr > bestCorr) { bestCorr = corr; bestOff = off; }
        }

        if (bestOff < 0 || bestCorr < 0.5) return false;

        // Refine ±refStep around best.
        int lo = Math.Max(0, bestOff - refStep), hi = Math.Min(maxOff, bestOff + refStep);
        for (int off = lo; off <= hi; off++)
        {
            double num = 0, ta = 0, ra = 0;
            for (int i = 0; i < m; i++)
            {
                double a = traceDev[i], b = refDev[off + i];
                num += a * b; ta += a * a; ra += b * b;
            }
            double denom = Math.Sqrt(ta * ra);
            if (denom < 1e-12) continue;
            double corr = num / denom;
            if (corr > bestCorr) { bestCorr = corr; bestOff = off; }
        }

        double matchUnix = refTimes[bestOff];
        match = new EnfMatch(
            DateTimeOffset.FromUnixTimeMilliseconds((long)(matchUnix * 1000)),
            0, bestCorr);
        return true;
    }
}
