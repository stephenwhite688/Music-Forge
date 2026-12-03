using System;
using System.Collections.Generic;
using AudioForge.DSP.Analysis;

namespace AudioForge.Analysis;

/// <summary>
/// Heuristic synthetic/deepfake speech screening. Analyses temporal and
/// spectral micro-structure that neural vocoders and voice-cloning systems
/// struggle to reproduce faithfully:
/// <list type="bullet">
/// <item><b>Phase coherence</b> — real vocal-fold partials advance phase
/// linearly frame-to-frame; vocoder output has random/incoherent phase.</item>
/// <item><b>Harmonic peakiness stability</b> — synthetic voices often have
/// unnaturally constant harmonic-to-noise structure.</item>
/// <item><b>Digital-silence pauses</b> — TTS/cloned audio frequently contains
/// exact-zero gaps where real recordings have room noise.</item>
/// <item><b>High-band spectral flatness</b> — over-smooth (no aspiration
/// noise) or harshly flat synthetic top end.</item>
/// </list>
/// The output is a <b>screening score for analyst review</b>, not proof —
/// label findings as candidates, never as determinations.
/// </summary>
public static class SyntheticSpeechAnalyzer
{
    public sealed class Report
    {
        public int FramesAnalyzed { get; init; }
        public int VoicedFrames { get; init; }
        public double VoicedPercent { get; init; }

        /// <summary>Mean |coherence| of harmonic partial phase advance, 0..1.
        /// High = natural-phase-like; low = vocoder-like.</summary>
        public double PhaseCoherence { get; init; }

        /// <summary>Mean harmonic peakiness (harmonic energy / band energy)
        /// over voiced frames, 0..1.</summary>
        public double PeakinessMean { get; init; }

        /// <summary>Std-dev of peakiness — natural speech varies; synthetic
        /// voices are often suspiciously constant.</summary>
        public double PeakinessStd { get; init; }

        /// <summary>Mean spectral flatness (geometric/arithmetic mean
        /// magnitude) in the 4–8 kHz band over active frames.</summary>
        public double HighBandFlatnessMean { get; init; }

        /// <summary>Fraction of frames with RMS below −80 dBFS — exact
        /// digital silence is rare in real recordings.</summary>
        public double DigitalSilenceFraction { get; init; }

        /// <summary>Heuristic 0..1 synthetic-likelihood score.</summary>
        public double SyntheticScore { get; init; }

        /// <summary>Human-readable reasons contributing to the score.</summary>
        public List<string> Flags { get; init; } = new();

        public bool InsufficientSignal { get; init; }
    }

    /// <summary>
    /// Analyses interleaved PCM. Runs at native rate; internally frames at
    /// ~46 ms / 23 ms hop aligned with <see cref="PitchTracker"/>.
    /// </summary>
    public static Report Analyze(float[] interleaved, int channels, int sampleRate)
    {
        if (interleaved is null) throw new ArgumentNullException(nameof(interleaved));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));

        var pitch = PitchTracker.Analyze(interleaved, channels, sampleRate);
        if (pitch.Frames.Length < 8)
            return new Report { InsufficientSignal = true };

        int frameSize = Math.Max(256, (int)(sampleRate * 0.046));
        int hop = Math.Max(64, (int)(sampleRate * 0.023));
        int nfft = 1;
        while (nfft < frameSize) nfft <<= 1;
        long totalFrames = interleaved.Length / channels;
        int numFrames = (int)Math.Min(pitch.Frames.Length,
            (totalFrames - frameSize) / hop + 1);
        if (numFrames < 8) return new Report { InsufficientSignal = true };

        var window = new float[frameSize];
        for (int i = 0; i < frameSize; i++)
            window[i] = 0.5f - 0.5f * MathF.Cos(2f * MathF.PI * i / (frameSize - 1));

        var re = new float[nfft];
        var im = new float[nfft];
        var mono = new float[frameSize];

        double sumPeak = 0, sumPeakSq = 0;
        int voicedCount = 0, peakCount = 0;
        double sumFlat = 0; int flatCount = 0;
        int silentCount = 0;
        double cohCos = 0, cohSin = 0; long cohCount = 0;

        // Previous voiced frame state for phase-coherence tracking.
        double prevF0 = 0;
        var prevPhase = new Dictionary<int, (double phase, double mag)>();
        bool havePrev = false;

        double binHz = (double)sampleRate / nfft;
        int hiLo = (int)Math.Ceiling(4000.0 / binHz);
        int hiHi = Math.Min(nfft / 2, (int)Math.Floor(Math.Min(8000.0, sampleRate / 2.0 - 100) / binHz));
        int bandLo = (int)Math.Ceiling(200.0 / binHz);
        int bandHi = Math.Min(nfft / 2, (int)Math.Floor(4000.0 / binHz));

        for (int m = 0; m < numFrames; m++)
        {
            var pf = pitch.Frames[m];
            long start = (long)m * hop;

            // Mix to mono + window.
            double rms = 0;
            for (int i = 0; i < frameSize; i++)
            {
                double s = 0;
                long off = (start + i) * channels;
                for (int c = 0; c < channels; c++) s += interleaved[off + c];
                mono[i] = (float)(s / channels) * window[i];
                rms += mono[i] * mono[i];
            }
            rms = Math.Sqrt(rms / frameSize);
            if (rms < 1e-4) { silentCount++; havePrev = false; prevPhase.Clear(); continue; }

            Array.Clear(re); Array.Clear(im);
            Array.Copy(mono, re, frameSize);
            FFT.Compute(re, im);

            // Magnitude spectrum (once).
            var mag = new float[nfft / 2 + 1];
            double maxMag = 0;
            for (int b = 0; b <= nfft / 2; b++)
            {
                mag[b] = MathF.Sqrt(re[b] * re[b] + im[b] * im[b]);
                if (mag[b] > maxMag) maxMag = mag[b];
            }

            // High-band spectral flatness (4–8 kHz).
            if (hiHi - hiLo >= 8)
            {
                double sum = 0, sumLn = 0;
                for (int b = hiLo; b <= hiHi; b++)
                {
                    double v = mag[b] + 1e-12;
                    sum += v; sumLn += Math.Log(v);
                }
                double am = sum / (hiHi - hiLo + 1);
                double gm = Math.Exp(sumLn / (hiHi - hiLo + 1));
                sumFlat += gm / Math.Max(am, 1e-12);
                flatCount++;
            }

            bool voiced = pf.FrequencyHz > 0 && pf.Confidence >= 0.5;
            if (!voiced) { havePrev = false; prevPhase.Clear(); continue; }
            voicedCount++;

            double f0 = pf.FrequencyHz;

            // Harmonic peakiness: local-max power at k·f0 over 200–4000 band.
            double bandPower = 0, peakPower = 0;
            for (int b = bandLo; b <= bandHi; b++) bandPower += mag[b] * mag[b];
            int kMax = Math.Min(20, (int)(4000.0 / f0));
            var curPhase = new Dictionary<int, (double phase, double mag)>();
            for (int k = 1; k <= kMax; k++)
            {
                double fk = k * f0;
                if (fk < 80 || fk > 3600) continue;
                int ideal = (int)Math.Round(fk / binHz);
                if (ideal < 2 || ideal >= nfft / 2 - 2) continue;
                // Local max within ±2 bins.
                int best = ideal;
                for (int b = ideal - 2; b <= ideal + 2; b++)
                    if (mag[b] > mag[best]) best = b;
                if (mag[best] < 0.01 * maxMag) continue;
                peakPower += mag[best] * mag[best];
                curPhase[k] = (Math.Atan2(im[best], re[best]), mag[best]);
            }
            if (bandPower > 1e-12)
            {
                double pk = peakPower / bandPower;
                sumPeak += pk; sumPeakSq += pk * pk; peakCount++;
            }

            // Phase coherence vs previous voiced frame (same partial index,
            // f0 within 5%).
            if (havePrev && Math.Abs(f0 - prevF0) / f0 < 0.05)
            {
                foreach (var (k, (phase, pmag)) in curPhase)
                {
                    if (!prevPhase.TryGetValue(k, out var prev)) continue;
                    if (prev.mag < 0.01 * maxMag) continue;
                    double fk = k * f0;
                    double expected = 2 * Math.PI * fk * hop / sampleRate;
                    double residual = WrapPi(phase - prev.phase - expected);
                    cohCos += Math.Cos(residual);
                    cohSin += Math.Sin(residual);
                    cohCount++;
                }
            }
            prevPhase = curPhase;
            prevF0 = f0;
            havePrev = true;
        }

        int analyzed = Math.Max(1, flatCount);
        double meanFlat = flatCount > 0 ? sumFlat / flatCount : 0;
        double meanPeak = peakCount > 0 ? sumPeak / peakCount : 0;
        double varPeak = peakCount > 1 ? sumPeakSq / peakCount - meanPeak * meanPeak : 0;
        double stdPeak = Math.Sqrt(Math.Max(0, varPeak));
        double coherence = cohCount > 0
            ? Math.Sqrt(cohCos * cohCos + cohSin * cohSin) / cohCount : 0;
        double silenceFrac = (double)silentCount / Math.Max(1, numFrames);

        var flags = new List<string>();
        double score = 0;

        if (cohCount >= 50 && coherence < 0.35)
        {
            score += 0.35;
            flags.Add($"incoherent harmonic phase (coherence {coherence:F2}) — vocoder-like");
        }
        else if (cohCount >= 50 && coherence < 0.6)
        {
            score += 0.15;
            flags.Add($"reduced phase coherence ({coherence:F2})");
        }
        if (peakCount >= 20 && stdPeak < 0.02 && meanPeak > 0.3)
        {
            score += 0.2;
            flags.Add($"unnaturally stable harmonic structure (peakiness σ={stdPeak:F3})");
        }
        if (silenceFrac > 0.25)
        {
            score += 0.2;
            flags.Add($"digital-silence gaps ({silenceFrac:P0} of frames below −80 dBFS)");
        }
        if (flatCount >= 20 && (meanFlat < 0.02 || meanFlat > 0.6))
        {
            score += 0.1;
            flags.Add(meanFlat < 0.02
                ? $"over-smooth high band (flatness {meanFlat:F3}) — no aspiration noise"
                : $"harshly flat high band (flatness {meanFlat:F3})");
        }

        return new Report
        {
            FramesAnalyzed = numFrames,
            VoicedFrames = voicedCount,
            VoicedPercent = 100.0 * voicedCount / numFrames,
            PhaseCoherence = Math.Round(coherence, 3),
            PeakinessMean = Math.Round(meanPeak, 3),
            PeakinessStd = Math.Round(stdPeak, 3),
            HighBandFlatnessMean = Math.Round(meanFlat, 4),
            DigitalSilenceFraction = Math.Round(silenceFrac, 3),
            SyntheticScore = Math.Round(Math.Min(1.0, score), 3),
            Flags = flags,
        };
    }

    private static double WrapPi(double a)
    {
        while (a > Math.PI) a -= 2 * Math.PI;
        while (a < -Math.PI) a += 2 * Math.PI;
        return a;
    }
}
