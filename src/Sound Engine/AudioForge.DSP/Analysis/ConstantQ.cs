using System;

namespace AudioForge.DSP.Analysis
{
    /// <summary>
    /// Constant-Q transform magnitude analysis. Unlike a fixed-window STFT,
    /// each analysis filter has bandwidth proportional to its centre
    /// frequency (constant Q = f/Δf), giving fine low-frequency resolution
    /// and coarse high-frequency resolution — matching how tonal
    /// interference (hum, whistles, engine notes) actually appears.
    /// </summary>
    /// <remarks>
    /// Offline analysis only: each CQT bin is evaluated with a
    /// Blackman-windowed Goertzel-style projection whose window length is
    /// Q·sr/f. Cost is O(bins × window) per frame — intended for forensic
    /// inspection of segments, not real-time streams.
    /// </remarks>
    public static class ConstantQ
    {
        /// <summary>One CQT magnitude measurement.</summary>
        public readonly struct Bin
        {
            public readonly double FrequencyHz;
            public readonly double MagnitudeDb;
            public Bin(double freq, double magDb) { FrequencyHz = freq; MagnitudeDb = magDb; }
        }

        /// <summary>
        /// Computes the CQT magnitude spectrum of a mono segment.
        /// </summary>
        /// <param name="samples">Mono PCM.</param>
        /// <param name="sampleRate">Sample rate Hz.</param>
        /// <param name="fMin">Lowest CQT frequency (Hz).</param>
        /// <param name="fMax">Highest CQT frequency (Hz).</param>
        /// <param name="binsPerOctave">Frequency resolution (default 24 ≈
        /// semitone spacing; 12 = chromatic, 36 = finer).</param>
        /// <param name="q">Quality factor; higher = narrower filters
        /// (default 12 — ~1/12-octave equivalent selectivity).</param>
        /// <returns>Bins ordered by ascending frequency.</returns>
        public static Bin[] Analyze(
            ReadOnlySpan<float> samples, int sampleRate,
            double fMin = 20.0, double fMax = 20000.0,
            int binsPerOctave = 24, double q = 12.0)
        {
            if (samples.Length < 256) throw new ArgumentException("Segment too short for CQT.", nameof(samples));
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (fMin <= 0 || fMax <= fMin) throw new ArgumentOutOfRangeException(nameof(fMax));

            int nBins = (int)Math.Ceiling(Math.Log(fMax / fMin, 2.0) * binsPerOctave) + 1;
            var result = new Bin[nBins];
            double step = Math.Pow(2.0, 1.0 / binsPerOctave);

            // Blackman window table for the longest window (lowest freq).
            int maxWin = Math.Min(samples.Length,
                (int)Math.Ceiling(q * sampleRate / fMin));
            var window = new float[maxWin];
            for (int i = 0; i < maxWin; i++)
            {
                double x = 2.0 * Math.PI * i / (maxWin - 1);
                window[i] = (float)(0.42 - 0.5 * Math.Cos(x) + 0.08 * Math.Cos(2 * x));
            }
            // Window prefix sums for per-bin normalisation (win <= maxWin
            // always holds since f >= fMin).
            var wPrefix = new double[maxWin + 1];
            for (int i = 0; i < maxWin; i++) wPrefix[i + 1] = wPrefix[i] + window[i];

            for (int k = 0; k < nBins; k++)
            {
                double f = fMin * Math.Pow(step, k);
                if (f > sampleRate / 2.0) { result[k] = new Bin(f, double.NegativeInfinity); continue; }

                int win = Math.Min(samples.Length, Math.Max(32, (int)Math.Ceiling(q * sampleRate / f)));
                // Goertzel projection at f over the windowed segment.
                double w = 2.0 * Math.PI * f / sampleRate;
                double cw = 2.0 * Math.Cos(w);
                double s0 = 0, s1 = 0, s2 = 0;
                double wsum = wPrefix[win];
                for (int i = 0; i < win; i++)
                {
                    double x = samples[i] * window[i];
                    s0 = x + cw * s1 - s2;
                    s2 = s1; s1 = s0;
                }
                double power = s1 * s1 + s2 * s2 - cw * s1 * s2;
                double mag = Math.Sqrt(Math.Max(0, power)) / Math.Max(wsum, 1e-9);
                result[k] = new Bin(f, 20.0 * Math.Log10(Math.Max(mag, 1e-12)));
            }
            return result;
        }

        /// <summary>
        /// Returns the strongest CQT peaks above a noise-relative threshold —
        /// the forensic "what tones are present" view.
        /// </summary>
        public static Bin[] Peaks(ReadOnlySpan<float> samples, int sampleRate,
            double thresholdDbAboveMedian = 12.0,
            double fMin = 20.0, double fMax = 20000.0,
            int binsPerOctave = 24, double q = 12.0)
        {
            var all = Analyze(samples, sampleRate, fMin, fMax, binsPerOctave, q);
            var mags = new double[all.Length];
            for (int i = 0; i < all.Length; i++) mags[i] = all[i].MagnitudeDb;
            Array.Sort(mags);
            double median = mags[mags.Length / 2];
            var peaks = new System.Collections.Generic.List<Bin>();
            for (int i = 1; i < all.Length - 1; i++)
            {
                if (all[i].MagnitudeDb > median + thresholdDbAboveMedian
                    && all[i].MagnitudeDb >= all[i - 1].MagnitudeDb
                    && all[i].MagnitudeDb >= all[i + 1].MagnitudeDb)
                    peaks.Add(all[i]);
            }
            peaks.Sort((a, b) => b.MagnitudeDb.CompareTo(a.MagnitudeDb));
            return peaks.ToArray();
        }
    }
}
