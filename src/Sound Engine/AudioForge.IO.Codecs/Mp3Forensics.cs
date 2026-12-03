using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Structural forensics for MPEG-1/2 audio Layer III files (MP3).
/// Walks the frame stream deterministically: sync words, headers, bitrate
/// histogram, Xing/Info/VBRI tags, LAME encoder strings, ID3 presence.
///
/// Purpose: provenance and tamper evidence — which encoder produced the
/// file, whether it was re-encoded (bitrate-histogram anomalies, missing
/// expected tags), and container/stream consistency checks that survive
/// metadata stripping.
/// </summary>
public static class Mp3Forensics
{
    /// <summary>Per-frame record used internally.</summary>
    private readonly struct FrameInfo
    {
        public readonly long Offset;
        public readonly int BitrateKbps;
        public readonly int SampleRate;
        public readonly int SamplesPerFrame;
        public readonly int FrameBytes;
        public FrameInfo(long o, int br, int sr, int spf, int fb)
        { Offset = o; BitrateKbps = br; SampleRate = sr; SamplesPerFrame = spf; FrameBytes = fb; }
    }

    /// <summary>Analysis result.</summary>
    public sealed class Report
    {
        public bool LooksLikeMp3 { get; set; }
        public string? FailureReason { get; set; }
        public bool HasId3v2 { get; set; }
        public bool HasId3v1 { get; set; }
        public int FrameCount { get; set; }
        public double DurationSeconds { get; set; }
        public int MinBitrateKbps { get; set; }
        public int MaxBitrateKbps { get; set; }
        public double MeanBitrateKbps { get; set; }
        public bool IsVbr { get; set; }
        public int DistinctBitrates { get; set; }
        public bool HasXing { get; set; }
        public bool HasVbri { get; set; }
        public int? XingFrameCount { get; set; }
        public long? XingByteCount { get; set; }
        public string? LameVersion { get; set; }
        public string? EncoderString { get; set; }
        public List<string> Anomalies { get; } = new();
    }

    private static readonly int[] BitratesV1L3 = { 0,32,40,48,56,64,80,96,112,128,160,192,224,256,320,0 };
    private static readonly int[] BitratesV2L3 = { 0,8,16,24,32,40,48,56,64,80,96,112,128,144,160,0 };

    /// <summary>
    /// Analyses an MP3 file's frame structure. Returns a report; never throws
    /// on malformed input — anomalies are recorded instead.
    /// </summary>
    public static Report Analyze(string path)
    {
        var report = new Report();
        byte[] data;
        try { data = File.ReadAllBytes(path); }
        catch (Exception ex) { report.FailureReason = ex.Message; return report; }
        return AnalyzeBytes(data, report);
    }

    /// <summary>Analyses an in-memory MP3 buffer.</summary>
    public static Report AnalyzeBytes(byte[] data, Report? report = null)
    {
        report ??= new Report();
        if (data.Length < 4) { report.FailureReason = "file too small"; return report; }

        // ID3v2 header: "ID3" + ver(2) + flags(1) + size(4 syncsafe)
        int pos = 0;
        if (data.Length > 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            report.HasId3v2 = true;
            int size = SyncSafeSize(data, 6);
            pos = 10 + size;
        }
        // ID3v1 at end: "TAG" + 128 bytes
        if (data.Length > 128 && data[^3] == 'T' && data[^2] == 'A' && data[^1] == 'G')
            report.HasId3v1 = true;

        // Find first MPEG sync
        int firstSync = FindSync(data, pos, Math.Min(data.Length, pos + 65536));
        if (firstSync < 0) { report.FailureReason = "no MPEG audio sync found"; return report; }
        report.LooksLikeMp3 = true;

        var frames = new List<FrameInfo>();
        int scanPos = firstSync;
        int resyncs = 0;
        while (scanPos + 4 <= data.Length && frames.Count < 200000)
        {
            if (!TryParseHeader(data, scanPos, out var h))
            {
                int next = FindSync(data, scanPos + 1, Math.Min(data.Length, scanPos + 4096));
                if (next < 0 || resyncs++ > 64) break;
                scanPos = next;
                continue;
            }
            resyncs = 0;
            frames.Add(h);
            scanPos += h.FrameBytes;
        }

        if (frames.Count == 0) { report.FailureReason = "no valid MPEG frames"; return report; }

        report.FrameCount = frames.Count;
        double totalSamples = frames.Sum(f => (double)f.SamplesPerFrame);
        double meanSr = frames.Average(f => (double)f.SampleRate);
        report.DurationSeconds = meanSr > 0 ? totalSamples / meanSr : 0;

        var bitrates = frames.Select(f => f.BitrateKbps).Distinct().OrderBy(x => x).ToList();
        report.DistinctBitrates = bitrates.Count;
        report.MinBitrateKbps = bitrates[0];
        report.MaxBitrateKbps = bitrates[^1];
        report.MeanBitrateKbps = frames.Average(f => (double)f.BitrateKbps);
        // VBR: >2 distinct rates, or 2 rates with neither dominant (>98% one rate = CBR w/ padding quirk)
        if (bitrates.Count > 2) report.IsVbr = true;
        else if (bitrates.Count == 2)
        {
            var counts = frames.GroupBy(f => f.BitrateKbps).Select(g => g.Count()).OrderByDescending(x => x).ToList();
            report.IsVbr = counts[0] < frames.Count * 0.98;
        }

        // Xing/Info/VBRI detection on first frames
        foreach (var f in frames.Take(3))
        {
            ExtractTags(data, f, report);
            if (report.HasXing || report.HasVbri) break;
        }

        // Anomalies — indicators of splicing, re-encoding or stripped metadata
        if (report.HasXing && report.XingFrameCount is int xf && xf > 0 &&
            Math.Abs(xf - frames.Count) > Math.Max(2, frames.Count * 0.02))
            report.Anomalies.Add($"Xing declares {xf} frames but {frames.Count} found — possible splice or re-encode");
        if (report.HasXing && report.XingByteCount is long xb && xb > 0 &&
            Math.Abs(xb - data.Length) > Math.Max(4096, data.Length * 0.05))
            report.Anomalies.Add($"Xing declares {xb} bytes but file is {data.Length} — container/stream mismatch");
        if (!report.HasXing && !report.HasVbri && report.FrameCount > 100)
            report.Anomalies.Add("no Xing/Info/VBRI header — encoder wrote no VBR metadata (old encoder or stripped)");

        return report;
    }

    // ---------------- header parsing ----------------

    private static bool TryParseHeader(byte[] d, int pos, out FrameInfo info)
    {
        info = default;
        if (pos + 4 > d.Length) return false;
        if (d[pos] != 0xFF || (d[pos + 1] & 0xE0) != 0xE0) return false;

        int versionBits = (d[pos + 1] >> 3) & 0x3;   // 3=MPEG1, 2=MPEG2, 0=MPEG2.5
        int layerBits = (d[pos + 1] >> 1) & 0x3;     // 1=Layer III
        if (layerBits != 1) return false;
        int bitrateIndex = (d[pos + 2] >> 4) & 0xF;
        int srIndex = (d[pos + 2] >> 2) & 0x3;
        bool padding = (d[pos + 2] & 0x2) != 0;
        if (bitrateIndex == 0 || bitrateIndex == 15 || srIndex == 3) return false;

        int version = versionBits == 3 ? 1 : versionBits == 2 ? 2 : 25;
        var table = version == 1 ? BitratesV1L3 : BitratesV2L3;
        int bitrate = table[bitrateIndex] * 1000;
        int[] srTable = version == 1 ? new[] { 44100, 48000, 32000 }
                        : version == 2 ? new[] { 22050, 24000, 16000 }
                        : new[] { 11025, 12000, 8000 };
        int sampleRate = srTable[srIndex];

        int coeff = version == 1 ? 144 : 72;
        int frameBytes = (int)((coeff * bitrate) / sampleRate) + (padding ? 1 : 0);
        int samplesPerFrame = version == 1 ? 1152 : 576;
        if (frameBytes < 24) return false;

        info = new FrameInfo(pos, bitrate / 1000, sampleRate, samplesPerFrame, frameBytes);
        return true;
    }

    private static int FindSync(byte[] d, int from, int to)
    {
        for (int i = from; i + 1 < to && i + 1 < d.Length; i++)
            if (d[i] == 0xFF && (d[i + 1] & 0xE0) == 0xE0) return i;
        return -1;
    }

    private static int SyncSafeSize(byte[] d, int off)
    {
        if (off + 4 > d.Length) return 0;
        return ((d[off] & 0x7F) << 21) | ((d[off + 1] & 0x7F) << 14) |
               ((d[off + 2] & 0x7F) << 7) | (d[off + 3] & 0x7F);
    }

    // ---------------- tag extraction ----------------

    private static void ExtractTags(byte[] d, FrameInfo f, Report report)
    {
        int pos = (int)f.Offset;
        if (pos + 4 > d.Length) return;
        int versionBits = (d[pos + 1] >> 3) & 0x3;
        int channelMode = (d[pos + 3] >> 6) & 0x3;
        bool isMpeg1 = versionBits == 3;
        bool mono = channelMode == 3;
        int sideInfoSize = isMpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17);
        int tagOffset = pos + 4 + sideInfoSize;
        if (tagOffset + 12 > d.Length) return;

        var tag = Encoding.ASCII.GetString(d, tagOffset, 4);
        if (tag is "Xing" or "Info")
        {
            report.HasXing = true;
            int flags = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(tagOffset + 4, 4));
            int p = tagOffset + 8;
            if ((flags & 0x1) != 0 && p + 4 <= d.Length)
            { report.XingFrameCount = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4)); p += 4; }
            if ((flags & 0x2) != 0 && p + 4 <= d.Length)
            { report.XingByteCount = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4)); p += 4; }
            p += ((flags & 0x4) != 0 ? 100 : 0) + ((flags & 0x8) != 0 ? 4 : 0);

            // LAME tag: encoder version string lives in the LAME extension
            // shortly after the Xing fields.
            int scanEnd = Math.Min(d.Length, tagOffset + 256);
            for (int i = p; i + 4 < scanEnd; i++)
            {
                if (d[i] == 'L' && d[i + 1] == 'A' && d[i + 2] == 'M' && d[i + 3] == 'E')
                {
                    // LAME encoder string: 9 bytes at offset +0x24 from tag start
                    // in the standard layout; scan defensively for a printable
                    // version-looking string instead.
                    for (int j = i; j < Math.Min(i + 64, d.Length - 9); j++)
                    {
                        var s = Encoding.ASCII.GetString(d, j, 9);
                        if (s.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or ' ') &&
                            s.Any(char.IsDigit))
                        {
                            report.LameVersion = s.Trim();
                            report.EncoderString = $"LAME {s.Trim()}";
                            return;
                        }
                    }
                    break;
                }
                if (d[i] == 'T' && d[i + 1] == 'A' && d[i + 2] == 'G') break;
            }
        }
        else if (tag == "VBRI")
        {
            report.HasVbri = true;
        }
    }
}
