using System;
using System.Collections.Generic;
using AudioForge.DSP.Analysis;

namespace AudioForge.Analysis;

/// <summary>
/// One suspected edit point found by <see cref="SpliceDetector"/>.
/// </summary>
/// <param name="FrameIndex">Frame index of the window boundary (in input frames).</param>
/// <param name="TimeSeconds">Time of the suspected edit.</param>
/// <param name="Score">Robust z-score of the spectral discontinuity (higher = more suspicious).</param>
/// <param name="NoiseFloorDeltaDb">Change in low-band (≤500 Hz) energy across the boundary, dB.</param>
/// <param name="SpectralDelta">L2 distance between the two windows' log band energies.</param>
public sealed record EditCandidate(
    long FrameIndex,
    double TimeSeconds,
    double Score,
    double NoiseFloorDeltaDb,
    double SpectralDelta);

/// <summary>Result of a splice/edit scan.</summary>
public sealed class SpliceReport
{
    /// <summary>Suspected edit points, highest score first.</summary>
    public List<EditCandidate> Candidates { get; } = new();

    /// <summary>Windows analysed.</summary>
    public int WindowsAnalyzed { get; set; }

    /// <summary>Window size in frames.</summary>
    public int WindowFrames { get; set; }

    /// <summary>Window hop in frames.</summary>
    public int HopFrames { get; set; }

    /// <summary>True when no significant discontinuities were found.</summary>
    public bool Clean => Candidates.Count == 0;
}

/// <summary>
/// Micro-edit / splice detection via sliding-window spectral-signature
/// continuity. Audio is framed into overlapping windows; each window's
/// log band-energy spectrum (8 log-spaced bands) plus broadband RMS forms a
/// feature vector. Adjacent-window distances are scored against the robust
/// (median/MAD) distribution of all distances — a splice produces an abrupt,
/// simultaneous jump in noise floor and spectrum that natural programme
/// material does not.
///
/// Deterministic, CPU-only, no ML. Sensitivity is window-scale (~40 ms at
/// default settings); it catches cut/paste edits, overdubs and noise-floor
/// changes, not necessarily single-sample splices.
/// </summary>
public sealed class SpliceDetector
{
    /// <summary>Number of log-spaced analysis bands.</summary>
    private const int BandCount = 8;

    /// <summary>Lower edge of band 0 (Hz) — the "noise floor" band.</summary>
    private const double BandLowHz = 80.0;

    /// <summary>Window size: 2048 samples ≈ 42.7 ms @48 kHz.</summary>
    private const int WindowSize = 2048;

    /// <summary>Hop: 1/4 window ≈ 10.7 ms @48 kHz.</summary>
    private const int Hop = WindowSize / 4;

    /// <summary>Minimum separation between reported candidates (frames).</summary>
    private const int MinCandidateSeparation = 4800; // 100 ms @48k

    /// <summary>Robust z threshold for reporting a discontinuity.</summary>
    private const double ScoreThreshold = 6.0;

    /// <summary>
    /// Analyses interleaved PCM for edit discontinuities.
    /// Channels are averaged to mono for the spectral signature (a splice
    /// typically affects the whole mix); the noise-floor metric uses the
    /// same mono sum.
    /// </summary>
    public SpliceReport Analyze(ReadOnlySpan<float> interleaved, int channels, int sampleRate)
    {
        if (interleaved.IsEmpty || channels <= 0 || sampleRate <= 0)
            return new SpliceReport();

        int frames = interleaved.Length / channels;
        if (frames < WindowSize * 2)
            return new SpliceReport();

        // Mono downmix
        var mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int off = f * channels;
            for (int c = 0; c < channels; c++) sum += interleaved[off + c];
            mono[f] = sum / channels;
        }

        // Band edges: log-spaced BandLowHz..Nyquist
        double nyquist = sampleRate / 2.0;
        var edges = new double[BandCount + 1];
        for (int b = 0; b <= BandCount; b++)
            edges[b] = BandLowHz * Math.Pow(nyquist / BandLowHz, (double)b / BandCount);

        // Per-window feature vectors: [logRms, logE0..logE7]
        int windowCount = (frames - WindowSize) / Hop + 1;
        var feats = new double[windowCount][];
        var real = new float[WindowSize];
        var imag = new float[WindowSize];
        var window = new float[WindowSize];

        // Hann window
        for (int i = 0; i < WindowSize; i++)
        {
            double t = Math.PI * i / (WindowSize - 1);
            window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * t));
        }

        for (int w = 0; w < windowCount; w++)
        {
            int start = w * Hop;
            double sumSq = 0;
            for (int i = 0; i < WindowSize; i++)
            {
                float x = mono[start + i] * window[i];
                real[i] = x;
                imag[i] = 0f;
                sumSq += (double)x * x;
            }

            FFT.Compute(real, imag);

            var f = new double[BandCount + 1];
            f[0] = Math.Log10(Math.Sqrt(sumSq / WindowSize) + 1e-12);

            // Band energies from power spectrum (bins 1..N/2)
            int half = WindowSize / 2;
            double binHz = (double)sampleRate / WindowSize;
            for (int b = 0; b < BandCount; b++)
            {
                int loBin = Math.Max(1, (int)Math.Ceiling(edges[b] / binHz));
                int hiBin = Math.Min(half, (int)Math.Floor(edges[b + 1] / binHz));
                double e = 0;
                for (int k = loBin; k <= hiBin; k++)
                    e += (double)real[k] * real[k] + (double)imag[k] * imag[k];
                f[b + 1] = Math.Log10(e / Math.Max(1, hiBin - loBin + 1) + 1e-12);
            }
            feats[w] = f;
        }

        // Adjacent-window distances per feature dim
        int diffs = windowCount - 1;
        var dist = new double[diffs, BandCount + 1];
        var totalDist = new double[diffs];
        for (int d = 0; d < diffs; d++)
        {
            for (int k = 0; k <= BandCount; k++)
            {
                dist[d, k] = Math.Abs(feats[d + 1][k] - feats[d][k]);
                totalDist[d] += dist[d, k] * dist[d, k];
            }
        }

        // Robust stats of totalDist (median + MAD)
        var sorted = (double[])totalDist.Clone();
        Array.Sort(sorted);
        double median = sorted[sorted.Length / 2];
        var absDev = new double[diffs];
        for (int i = 0; i < diffs; i++) absDev[i] = Math.Abs(totalDist[i] - median);
        Array.Sort(absDev);
        double mad = absDev[absDev.Length / 2];
        double sigma = 1.4826 * mad;
        if (sigma < 1e-9) sigma = 1e-9;

        // Candidates: local maxima above threshold, min separation enforced
        var report = new SpliceReport
        {
            WindowsAnalyzed = windowCount,
            WindowFrames = WindowSize,
            HopFrames = Hop,
        };

        // Collect scored diffs then non-max suppress
        var scored = new List<(int Index, double Score)>();
        for (int d = 1; d < diffs - 1; d++)
        {
            double z = (totalDist[d] - median) / sigma;
            if (z >= ScoreThreshold &&
                totalDist[d] >= totalDist[d - 1] && totalDist[d] >= totalDist[d + 1])
                scored.Add((d, z));
        }
        scored.Sort((a, b) => b.Score.CompareTo(a.Score));

        var taken = new List<int>();
        foreach (var (idx, z) in scored)
        {
            bool tooClose = false;
            foreach (var t in taken)
                if (Math.Abs(t - idx) * Hop < MinCandidateSeparation) { tooClose = true; break; }
            if (tooClose) continue;
            taken.Add(idx);

            // Noise-floor delta: band 0 energy change in dB (log10 diff *10)
            double nfDeltaDb = (feats[idx + 1][1] - feats[idx][1]) * 10.0;
            double spectralDelta = 0;
            for (int k = 1; k <= BandCount; k++)
            {
                double dd = feats[idx + 1][k] - feats[idx][k];
                spectralDelta += dd * dd;
            }
            spectralDelta = Math.Sqrt(spectralDelta);

            long frameIndex = (long)(idx + 1) * Hop;
            report.Candidates.Add(new EditCandidate(
                frameIndex,
                (double)frameIndex / sampleRate,
                z, nfDeltaDb, spectralDelta));
        }

        report.Candidates.Sort((a, b) => a.FrameIndex.CompareTo(b.FrameIndex));
        return report;
    }
}
