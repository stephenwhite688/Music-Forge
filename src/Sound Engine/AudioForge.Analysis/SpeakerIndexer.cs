using System;
using System.Collections.Generic;
using System.Linq;
using AudioForge.DSP.Analysis;

namespace AudioForge.Analysis;

/// <summary>
/// Deterministic speaker discrimination — a "voiceprint-lite" index, not a
/// learned embedding. Each speech segment is reduced to a compact feature
/// vector (pitch statistics, spectral envelope shape, voicing ratio) that
/// captures the stable, speaker-dependent parts of the voice while being
/// robust to channel and level differences.
/// </summary>
/// <remarks>
/// This is intentionally honest about its limits: it is a coarse
/// same/different-speaker screen for triage ("does this 3 s enrolment clip
/// match that voice elsewhere in the recording?"), not a forensic voice
/// identification. Real speaker embeddings (ECAPA-TDNN etc.) remain the
/// upgrade path; the index format leaves room for them.
/// </remarks>
public static class SpeakerIndexer
{
    /// <summary>Feature vector for one speech segment.</summary>
    public sealed class Voiceprint
    {
        public required double StartSeconds { get; init; }
        public required double DurationSeconds { get; init; }
        /// <summary>Median f₀ over voiced frames (0 if unvoiced).</summary>
        public double MedianPitchHz { get; init; }
        /// <summary>Pitch coefficient of variation — low = monotone talker.</summary>
        public double PitchCv { get; init; }
        /// <summary>Fraction of frames with a confident pitch track.</summary>
        public double VoicedFraction { get; init; }
        /// <summary>Spectral centroid (Hz) — brightness of the voice.</summary>
        public double SpectralCentroidHz { get; init; }
        /// <summary>Energy ratio 300–3400 Hz vs total — telephone-band fraction.</summary>
        public double TelephoneBandFraction { get; init; }
        /// <summary>Mean spectral flatness — breathiness/whisper measure.</summary>
        public double SpectralFlatness { get; init; }

        /// <summary>Z-score-normalised feature vector for distance comparisons.</summary>
        public double[] ToVector() => new[]
        {
            MedianPitchHz / 200.0,          // scale ~200 Hz typical speech
            PitchCv * 4.0,
            VoicedFraction,
            SpectralCentroidHz / 3000.0,
            TelephoneBandFraction,
            SpectralFlatness * 2.0,
        };
    }

    /// <summary>One indexed speech segment.</summary>
    public sealed class SpeakerSegment
    {
        public required Voiceprint Print { get; init; }
        public int SegmentIndex { get; init; }
    }

    /// <summary>
    /// Indexes voiced/speech regions of a recording into voiceprints.
    /// Uses <see cref="EventIndexer"/> to find speech regions, then computes
    /// features per region.
    /// </summary>
    public static List<SpeakerSegment> Index(float[] interleaved, int channels, int sampleRate)
    {
        if (interleaved is null) throw new ArgumentNullException(nameof(interleaved));
        var events = EventIndexer.Analyze(interleaved, channels, sampleRate);
        var segments = new List<SpeakerSegment>();
        int idx = 0;
        foreach (var e in events.Events.Where(e => e.Type == "speech"))
        {
            double start = e.TimeSeconds;
            double dur = e.DurationSeconds ?? 0.5;
            if (dur < 0.5) continue; // too short for stable features
            var print = ComputePrint(interleaved, channels, sampleRate, start, dur);
            segments.Add(new SpeakerSegment { Print = print, SegmentIndex = idx++ });
        }
        return segments;
    }

    /// <summary>
    /// Computes a voiceprint for an arbitrary time range — the enrolment
    /// path: analyst marks ~3 s of a target voice, this produces the
    /// reference vector for <see cref="Match"/>.
    /// </summary>
    public static Voiceprint ComputePrint(
        float[] interleaved, int channels, int sampleRate, double startSeconds, double durationSeconds)
    {
        long totalFrames = interleaved.Length / channels;
        long startFrame = (long)(startSeconds * sampleRate);
        long endFrame = Math.Min(totalFrames, startFrame + (long)(durationSeconds * sampleRate));
        if (endFrame - startFrame < sampleRate / 4)
            throw new ArgumentException("Segment too short for voiceprint (<0.25 s).");

        int len = (int)(endFrame - startFrame);
        var mono = new float[len];
        for (int i = 0; i < len; i++)
        {
            double s = 0;
            long off = (startFrame + i) * channels;
            for (int c = 0; c < channels; c++) s += interleaved[(int)off + c];
            mono[i] = (float)(s / channels);
        }
        return ComputeMonoPrint(mono, sampleRate, startSeconds, durationSeconds);
    }

    /// <summary>Core feature extraction on a mono segment.</summary>
    public static Voiceprint ComputeMonoPrint(float[] mono, int sampleRate, double startSeconds, double durationSeconds)
    {
        // ---- Pitch track ----
        var pitch = PitchTracker.Analyze(mono, 1, sampleRate,
            frameMs: 46, hopMs: 23, minFreq: 60, maxFreq: 500);
        var voiced = pitch.Frames.Where(f => f.Confidence >= 0.5 && f.FrequencyHz > 0).ToArray();
        double medianPitch = voiced.Length > 0 ? voiced.OrderBy(f => f.FrequencyHz).ElementAt(voiced.Length / 2).FrequencyHz : 0;
        double pitchCv = voiced.Length > 1
            ? voiced.Select(f => f.FrequencyHz).StandardDeviation() / Math.Max(medianPitch, 1)
            : 0;
        double voicedFrac = pitch.Frames.Length > 0 ? (double)voiced.Length / pitch.Frames.Length : 0;

        // ---- Spectral features over the whole segment (one long FFT) ----
        int nfft = 1;
        while (nfft < Math.Min(mono.Length, sampleRate * 2)) nfft <<= 1; // up to 2 s window
        var re = new float[nfft];
        var im = new float[nfft];
        Array.Copy(mono, re, Math.Min(mono.Length, nfft));
        // Blackman-ish window to reduce edge effects.
        for (int i = 0; i < nfft; i++)
        {
            double x = 2.0 * Math.PI * i / (nfft - 1);
            re[i] *= (float)(0.42 - 0.5 * Math.Cos(x) + 0.08 * Math.Cos(2 * x));
        }
        FFT.Compute(re, im);

        double centroidNum = 0, centroidDen = 0, telBand = 0, totalPow = 0;
        int half = nfft / 2;
        var mags = new double[half + 1];
        for (int b = 0; b <= half; b++)
        {
            double m = Math.Sqrt((double)re[b] * re[b] + (double)im[b] * im[b]);
            mags[b] = m;
            double f = b * (double)sampleRate / nfft;
            double p = m * m;
            centroidNum += f * p;
            centroidDen += p;
            totalPow += p;
            if (f >= 300 && f <= 3400) telBand += p;
        }
        // Spectral flatness: geometric mean / arithmetic mean of magnitudes.
        double logSum = 0;
        int cnt = 0;
        for (int b = 1; b <= half; b++)
        {
            if (mags[b] > 1e-9) { logSum += Math.Log(mags[b]); cnt++; }
        }
        double geoMean = cnt > 0 ? Math.Exp(logSum / cnt) : 0;
        double arithMean = cnt > 0 ? mags.Skip(1).Take(half).Average() : 0;
        double flatness = arithMean > 0 ? geoMean / arithMean : 0;

        return new Voiceprint
        {
            StartSeconds = startSeconds,
            DurationSeconds = durationSeconds,
            MedianPitchHz = medianPitch,
            PitchCv = pitchCv,
            VoicedFraction = voicedFrac,
            SpectralCentroidHz = centroidDen > 0 ? centroidNum / centroidDen : 0,
            TelephoneBandFraction = totalPow > 0 ? telBand / totalPow : 0,
            SpectralFlatness = Math.Min(1, flatness),
        };
    }

    /// <summary>
    /// Euclidean distance between two voiceprints' feature vectors —
    /// lower means more similar. ~0.3 is "plausibly same talker" territory
    /// on this feature set (empirical, not calibrated).
    /// </summary>
    public static double Distance(Voiceprint a, Voiceprint b)
    {
        var va = a.ToVector();
        var vb = b.ToVector();
        double sum = 0;
        for (int i = 0; i < va.Length; i++) sum += (va[i] - vb[i]) * (va[i] - vb[i]);
        return Math.Sqrt(sum);
    }

    /// <summary>
    /// A cluster of segments believed to share a speaker.
    /// </summary>
    public sealed class SpeakerCluster
    {
        public required int Id { get; init; }
        public required List<SpeakerSegment> Members { get; init; }
        /// <summary>Medoid voiceprint (member with min total distance).</summary>
        public required Voiceprint Centroid { get; init; }
        public double TotalDurationSeconds => Members.Sum(m => m.Print.DurationSeconds);
    }

    /// <summary>
    /// Agglomerative clustering of indexed segments by voiceprint distance —
    /// estimates "how many distinct voices" without any ML model. Threshold
    /// ~0.35 is conservative (under-merges rather than false-merges).
    /// </summary>
    public static List<SpeakerCluster> Cluster(
        IReadOnlyList<SpeakerSegment> index, double threshold = 0.35)
    {
        var clusters = new List<List<SpeakerSegment>>();
        foreach (var seg in index.OrderBy(s => s.Print.StartSeconds))
        {
            // Join the nearest cluster whose centroid is within threshold.
            int best = -1; double bestD = threshold;
            for (int i = 0; i < clusters.Count; i++)
            {
                var cent = CentroidOf(clusters[i]);
                double d = Distance(cent, seg.Print);
                if (d < bestD) { bestD = d; best = i; }
            }
            if (best >= 0) clusters[best].Add(seg);
            else clusters.Add(new List<SpeakerSegment> { seg });
        }
        return clusters.Select((members, i) => new SpeakerCluster
        {
            Id = i,
            Members = members,
            Centroid = CentroidOf(members),
        }).ToList();
    }

    private static Voiceprint CentroidOf(List<SpeakerSegment> members)
    {
        // Medoid: member minimising total distance to the others.
        Voiceprint? best = null; double bestSum = double.MaxValue;
        foreach (var m in members)
        {
            double sum = members.Where(o => o != m).Sum(o => Distance(m.Print, o.Print));
            if (sum < bestSum) { bestSum = sum; best = m.Print; }
        }
        return best!;
    }

    /// <summary>
    /// Ranks indexed segments by similarity to an enrolment voiceprint —
    /// the "find where else this voice speaks" query.
    /// </summary>
    public static List<(SpeakerSegment Segment, double Distance)> Match(
        Voiceprint enrolment, IReadOnlyList<SpeakerSegment> index, double maxDistance = 0.5)
    {
        return index
            .Select(s => (Segment: s, Dist: Distance(enrolment, s.Print)))
            .Where(x => x.Dist <= maxDistance)
            .OrderBy(x => x.Dist)
            .Select(x => (x.Segment, x.Dist))
            .ToList();
    }
}

internal static class StatsExt
{
    public static double StandardDeviation(this IEnumerable<double> values)
    {
        var arr = values.ToArray();
        if (arr.Length < 2) return 0;
        double mean = arr.Average();
        return Math.Sqrt(arr.Sum(v => (v - mean) * (v - mean)) / (arr.Length - 1));
    }
}
