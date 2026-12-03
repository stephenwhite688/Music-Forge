using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Forensic container inspection — reads the raw file structure (chunks,
/// atoms, metadata blocks, encoder tags) without decoding audio.
/// Answers the questions a forensic examiner asks first: what container
/// is this, what encoder wrote it, what metadata does it carry, and is
/// the source lossy?
/// </summary>
public static class FileForensics
{
    /// <summary>A single encoder/software string found in the container.</summary>
    public sealed record EncoderHint(string Source, string Value);

    /// <summary>A structural element found while walking the container.</summary>
    public sealed record ContainerElement(string Kind, string Id, long Offset, long Size);

    /// <summary>The forensic inspection result.</summary>
    public sealed class Report
    {
        /// <summary>Detected container format ("WAV", "MP3", "FLAC", ...).</summary>
        public string Format { get; set; } = "unknown";

        /// <summary>File size in bytes.</summary>
        public long FileSizeBytes { get; set; }

        /// <summary>Codec hint derived from container data (e.g. "PCM s16le", "MPEG-1 Layer III").</summary>
        public string? CodecHint { get; set; }

        /// <summary>Sample rate in Hz when cheaply parseable.</summary>
        public int? SampleRate { get; set; }

        /// <summary>Channel count when cheaply parseable.</summary>
        public int? Channels { get; set; }

        /// <summary>Bit depth when cheaply parseable.</summary>
        public int? BitDepth { get; set; }

        /// <summary>True when the container carries a lossy codec.</summary>
        public bool LossySource { get; set; }

        /// <summary>Encoder/software strings extracted from metadata.</summary>
        public List<EncoderHint> Encoders { get; } = new();

        /// <summary>Notable structural elements (chunks/atoms/blocks).</summary>
        public List<ContainerElement> Elements { get; } = new();

        /// <summary>Free-form forensic observations.</summary>
        public List<string> Observations { get; } = new();
    }

    /// <summary>
    /// Inspects an audio file's container structure.
    /// </summary>
    /// <param name="path">Path to the audio file.</param>
    /// <param name="maxElements">Cap on recorded structural elements.</param>
    public static Report Inspect(string path, int maxElements = 200)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("File not found.", path);

        // Read enough head bytes for magic + first structures.
        int headBytes = (int)Math.Min(info.Length, 1 << 20);
        var head = new byte[headBytes];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int read = 0;
            while (read < headBytes)
            {
                int n = fs.Read(head, read, headBytes - read);
                if (n <= 0) break;
                read += n;
            }
        }

        return InspectBytes(head, info.Length, path, maxElements);
    }

    /// <summary>Inspects from an in-memory head buffer (enables testing).</summary>
    public static Report InspectBytes(byte[] head, long fileSize, string? path = null, int maxElements = 200)
    {
        var builder = new ReportBuilder(fileSize, maxElements);

        if (head.Length >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
            && head[8] == 'W' && head[9] == 'A' && head[10] == 'V' && head[11] == 'E')
            InspectWave(head, builder);
        else if (head.Length >= 3 && head[0] == 'I' && head[1] == 'D' && head[2] == '3')
            InspectMp3(head, builder, fileSize, path);
        else if (head.Length >= 4 && head[0] == 'f' && head[1] == 'L' && head[2] == 'a' && head[3] == 'C')
            InspectFlac(head, builder);
        else if (head.Length >= 4 && head[0] == 'O' && head[1] == 'g' && head[2] == 'g' && head[3] == 'S')
            InspectOgg(head, builder);
        else if (head.Length >= 8 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p')
            InspectMp4(head, builder);
        else if (head.Length >= 12 && head[0] == 'F' && head[1] == 'O' && head[2] == 'R' && head[3] == 'M'
            && (MatchAscii(head, 8, "AIFF") || MatchAscii(head, 8, "AIFC")))
            InspectAiff(head, builder);
        else if (IsAacAdts(head))
            builder.Set("AAC", "AAC ADTS", lossy: true);
        else if (IsAsf(head))
            builder.Set("WMA/ASF", null, lossy: true);
        else
            builder.Observation("Unrecognised container — no known magic bytes.");

        return builder.Build();
    }

    // ---------- WAV / RIFF ----------

    private static void InspectWave(byte[] h, ReportBuilder b)
    {
        b.Set("WAV", null, lossy: false);
        // Walk RIFF chunks from offset 12.
        int pos = 12;
        bool haveFmt = false, haveData = false;
        while (pos + 8 <= h.Length)
        {
            string id = Encoding.ASCII.GetString(h, pos, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(pos + 4));
            long dataOff = pos + 8;
            b.Element("chunk", id, dataOff, size);

            if (id == "fmt " && size >= 16)
            {
                haveFmt = true;
                int doff = (int)dataOff;
                int formatTag = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(doff));
                int ch = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(doff + 2));
                int sr = (int)BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(doff + 4));
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(doff + 14));
                b.SetFormat(ch, sr, bits);
                b.SetCodecHint(formatTag switch
                {
                    1 => $"PCM integer {bits}-bit",
                    3 => "IEEE float32",
                    6 => "A-law",
                    7 => "mu-law",
                    _ => $"WAVE format tag {formatTag}",
                });
                if (formatTag is not (1 or 3)) b.Lossy();
            }
            else if (id == "data")
            {
                haveData = true;
            }
            else if (id == "LIST" && size >= 4 && MatchAscii(h, (int)dataOff, "INFO"))
            {
                // INFO sub-chunks: 4-char id + size + data
                int sub = (int)dataOff + 4;
                int end = (int)Math.Min((long)sub + size - 4, h.Length - 8);
                while (sub + 8 <= end)
                {
                    string sid = Encoding.ASCII.GetString(h, sub, 4);
                    uint ssize = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(sub + 4));
                    int sd = sub + 8;
                    if (sd + ssize <= h.Length)
                    {
                        string val = Encoding.ASCII.GetString(h, sd, (int)Math.Min(ssize, 256)).TrimEnd('\0', ' ');
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            b.Encoder("LIST-INFO/" + sid, val);
                            if (sid is "INAM" or "IART" or "ICMT" or "IPRD")
                                b.Element("info", sid, sd, ssize);
                        }
                    }
                    sub = sd + (int)ssize + (int)(ssize & 1);
                }
            }
            else if (id == "bext")
            {
                // Broadcast Extension: description[256], originator[32], ...
                if (dataOff + 288 <= h.Length)
                {
                    string originator = Encoding.ASCII.GetString(h, (int)dataOff + 256, 32).TrimEnd('\0', ' ');
                    if (!string.IsNullOrWhiteSpace(originator))
                        b.Encoder("bext/originator", originator);
                    string description = Encoding.ASCII.GetString(h, (int)dataOff, 256).TrimEnd('\0', ' ');
                    if (!string.IsNullOrWhiteSpace(description))
                        b.Element("bext-description", description[..Math.Min(64, description.Length)], dataOff, 256);
                }
            }
            else if (id == "PEAK")
            {
                b.Observation("Peak chunk present — file carries peak-normalisation metadata.");
            }

            // RIFF chunks are word-aligned
            long next = dataOff + size + (size & 1);
            if (next <= pos) break;
            pos = (int)next;
            if (pos >= h.Length - 8) break;
        }

        if (!haveFmt) b.Observation("No fmt chunk found in first 1 MB.");
        if (!haveData) b.Observation("No data chunk found in first 1 MB (may be a very long header).");
    }

    // ---------- MP3 ----------

    private static void InspectMp3(byte[] h, ReportBuilder b, long fileSize, string? path)
    {
        // ID3v2 tag at file start?
        int audioStart = 0;
        if (h.Length >= 10 && h[0] == 'I' && h[1] == 'D' && h[2] == '3')
        {
            int ver = h[3];
            bool unsync = (h[5] & 0x80) != 0;
            long tagSize = SyncSafeSize(h, 6);
            audioStart = 10 + (int)tagSize;
            b.Encoder("ID3v2", $"ID3v2.{ver} tag, {tagSize} bytes" + (unsync ? " (unsynchronisation)" : ""));
            b.Element("id3v2", "ID3", 0, 10 + tagSize);
        }

        b.Set("MP3", null, lossy: true);

        // Find first MPEG audio frame sync in the first 64 KB after tags.
        int scanEnd = Math.Min(h.Length, audioStart + (1 << 16));
        int framePos = -1;
        for (int i = Math.Max(audioStart, 0); i + 4 <= scanEnd; i++)
        {
            if (h[i] == 0xFF && (h[i + 1] & 0xE0) == 0xE0)
            {
                // Validate layer bits != 0
                if (((h[i + 1] >> 1) & 0x3) != 0) { framePos = i; break; }
            }
        }
        if (framePos < 0)
        {
            b.Observation("No MPEG frame sync found — may be ID3-only or corrupt.");
            return;
        }

        byte b1 = h[framePos + 1], b2 = h[framePos + 2], b3 = h[framePos + 3];
        int versionBits = (b1 >> 3) & 0x3;
        int layerBits = (b1 >> 1) & 0x3;
        int bitrateIdx = (b2 >> 4) & 0xF;
        int srIdx = (b2 >> 2) & 0x3;
        int padding = (b2 >> 1) & 1;

        string version = versionBits switch { 3 => "MPEG-1", 2 => "MPEG-2", 0 => "MPEG-2.5", _ => "?" };
        string layer = layerBits switch { 3 => "Layer III", 2 => "Layer II", 1 => "Layer I", _ => "?" };
        b.SetCodecHint($"{version} {layer}");
        b.Element("mpeg-frame", "audio", framePos, 0);

        int[] srTable = versionBits == 3 ? new[] { 44100, 48000, 32000 } : versionBits == 2 ? new[] { 22050, 24000, 16000 } : new[] { 11025, 12000, 8000 };
        if (srIdx < 3)
        {
            int sr = srTable[srIdx];
            if (versionBits == 0) sr /= 2;
            b.SetFormat(null, sr, null);
        }

        // Xing/Info/VBRI header lives inside the first frame.
        int frameEnd = Math.Min(h.Length, framePos + 4096);
        string headStr = Encoding.ASCII.GetString(h, framePos, frameEnd - framePos);
        foreach (var marker in new[] { "Xing", "Info", "VBRI", "LAME", "Lavf", "Lavc", "LAME3", "Fraunhofer", "MPEGaudio", "GOGO", "iTunes" })
        {
            int idx = headStr.IndexOf(marker, StringComparison.Ordinal);
            if (idx >= 0)
            {
                // Extract a printable run around the marker for encoder strings
                int runStart = idx;
                while (runStart > 0 && headStr[runStart - 1] >= 0x20 && headStr[runStart - 1] < 0x7F && idx - runStart < 48) runStart--;
                int runEnd = idx + marker.Length;
                while (runEnd < headStr.Length && headStr[runEnd] >= 0x20 && headStr[runEnd] < 0x7F && runEnd - idx < 64) runEnd++;
                string val = headStr[runStart..runEnd].Trim();
                b.Encoder("MP3-frame-marker", val);
                if (marker is "Xing" or "Info" or "VBRI")
                    b.Observation($"{marker} header present — VBR/CBR table inside first frame.");
            }
        }
    }

    private static int SyncSafeSize(byte[] h, int pos)
    {
        if (pos + 4 > h.Length) return 0;
        return (h[pos] & 0x7F) << 21 | (h[pos + 1] & 0x7F) << 14 | (h[pos + 2] & 0x7F) << 7 | (h[pos + 3] & 0x7F);
    }

    // ---------- FLAC ----------

    private static void InspectFlac(byte[] h, ReportBuilder b)
    {
        b.Set("FLAC", null, lossy: false);
        int pos = 4; // skip "fLaC"
        bool last = false;
        while (pos + 4 <= h.Length && !last)
        {
            int type = h[pos] & 0x7F;
            last = (h[pos] & 0x80) != 0;
            int len = (h[pos + 1] << 16) | (h[pos + 2] << 8) | h[pos + 3];
            int data = pos + 4;
            if (data + len > h.Length) len = h.Length - data;
            string typeName = type switch
            {
                0 => "STREAMINFO", 1 => "PADDING", 2 => "APPLICATION", 3 => "SEEKTABLE",
                4 => "VORBIS_COMMENT", 5 => "CUESHEET", 6 => "PICTURE", >= 7 and <= 126 => $"type-{type}",
                _ => $"reserved-{type}",
            };
            b.Element("metadata-block", typeName, data, len);

            if (type == 0 && len >= 34)
            {
                // STREAMINFO: min/max block (16b), min/max framesize (24b each),
                // then packed: 20b samplerate, 3b channels-1, 5b bps-1, 36b total samples
                var br = new BitReader(h, data + 10, 8);
                int sampleRate = br.Read(20);
                int channels = br.Read(3) + 1;
                int bps = br.Read(5) + 1;
                b.SetFormat(channels, sampleRate, bps);
                b.SetCodecHint($"FLAC, {bps}-bit");
            }
            else if (type == 4 && len >= 8)
            {
                // VORBIS_COMMENT: vendor_length u32le + vendor string
                int vlen = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(data));
                if (vlen > 0 && data + 4 + vlen <= h.Length)
                {
                    string vendor = Encoding.UTF8.GetString(h, data + 4, Math.Min(vlen, 256));
                    b.Encoder("FLAC-vorbis-vendor", vendor);
                }
            }
            pos = data + len;
        }
    }

    // ---------- OGG ----------

    private static void InspectOgg(byte[] h, ReportBuilder b)
    {
        b.Set("OGG", null, lossy: true);
        // Walk pages to find the first audio packet's vendor string.
        int pos = 0;
        int pages = 0;
        while (pos + 27 <= h.Length && pages < 8)
        {
            if (h[pos] != 'O' || h[pos + 1] != 'g' || h[pos + 2] != 'g' || h[pos + 3] != 'S') break;
            int segCount = h[pos + 26];
            int segTable = pos + 27;
            if (segTable + segCount > h.Length) break;
            int payload = segTable + segCount;
            int payloadLen = 0;
            for (int i = 0; i < segCount; i++) payloadLen += h[segTable + i];
            if (payload + payloadLen > h.Length) payloadLen = h.Length - payload;

            b.Element("ogg-page", $"seq={BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(pos + 18))}", pos, 27 + segCount + payloadLen);

            // Vorbis identification/header packets start with \x01vorbis / \x03vorbis / \x05vorbis
            if (payloadLen >= 7 && h[payload] == 0x01 && MatchAscii(h, payload + 1, "vorbis"))
            {
                b.SetCodecHint("Vorbis");
                // \x01vorbis + version(4) + channels(1) + rate(4) + ... + vendor_len(4) + vendor
                if (payloadLen >= 30)
                {
                    int channels = h[payload + 11];
                    int rate = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(payload + 12));
                    b.SetFormat(channels, rate, null);
                    int vlenPos = payload + 30; // after bitrate fields
                    if (vlenPos + 4 <= h.Length)
                    {
                        int vlen = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(vlenPos));
                        if (vlen > 0 && vlenPos + 4 + vlen <= h.Length)
                            b.Encoder("Vorbis-vendor", Encoding.UTF8.GetString(h, vlenPos + 4, Math.Min(vlen, 256)));
                    }
                }
            }
            else if (payloadLen >= 8 && h[payload] == 0x7F && MatchAscii(h, payload + 1, "FLAC"))
            {
                b.SetCodecHint("FLAC in Ogg");
                b.Lossless();
            }
            else if (payloadLen >= 8 && MatchAscii(h, payload, "OpusHead"))
            {
                b.SetCodecHint("Opus");
                if (payloadLen >= 19)
                    b.SetFormat(h[payload + 9], BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(payload + 12)), null);
            }

            pos = payload + payloadLen;
            pages++;
        }
        if (pages == 0) b.Observation("No complete Ogg pages in inspected region.");
    }

    // ---------- MP4 / M4A ----------

    private static void InspectMp4(byte[] h, ReportBuilder b)
    {
        b.Set("MP4/M4A", null, lossy: true);
        WalkBoxes(h, 0, h.Length, b, depth: 0);
    }

    private static void WalkBoxes(byte[] h, int start, int end, ReportBuilder b, int depth)
    {
        if (depth > 6) return;
        int pos = start;
        int guard = 0;
        while (pos + 8 <= end && guard++ < 200)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(pos));
            string type = Encoding.ASCII.GetString(h, pos + 4, 4);
            int headerSize = 8;
            long boxSize = size;
            if (size == 1 && pos + 16 <= end)
            {
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(pos + 8));
                headerSize = 16;
            }
            else if (size == 0) boxSize = end - pos;
            if (boxSize < headerSize || pos + boxSize > end + 8) break;

            int dataStart = pos + headerSize;
            b.Element(depth == 0 ? "atom" : $"atom(d{depth})", type, pos, boxSize);

            if (type == "ftyp" && dataStart + 8 <= end)
            {
                string major = Encoding.ASCII.GetString(h, dataStart, 4);
                b.Encoder("ftyp", $"major brand '{major}'");
                if (major.Contains("M4A", StringComparison.OrdinalIgnoreCase) ||
                    major.Contains("M4B", StringComparison.OrdinalIgnoreCase))
                    b.SetCodecHint("AAC (MP4)");
            }
            else if (type == "©too" || type == "encoder")
            {
                // ©too data box: version/flags(4) then UTF-8 string
                int s = dataStart + 8; // skip nested 'data' header approx
                if (dataStart + 16 <= end)
                {
                    // try reading as: size(4) 'data' ... then string
                    int strStart = -1;
                    for (int k = dataStart; k < Math.Min(dataStart + 32, end - 1); k++)
                        if (h[k] >= 0x20 && h[k] < 0x7F) { strStart = k; break; }
                    if (strStart >= 0)
                    {
                        int strEnd = strStart;
                        while (strEnd < end && h[strEnd] >= 0x20 && h[strEnd] < 0x7F) strEnd++;
                        string val = Encoding.UTF8.GetString(h, strStart, Math.Min(strEnd - strStart, 128));
                        if (val.Length >= 2) b.Encoder("MP4-encoder", val);
                    }
                }
            }
            else if (type is "moov" or "udta" or "meta" or "ilst" or "trak" or "mdia" or "minf" or "stbl")
            {
                int inner = dataStart;
                // 'meta' has a 4-byte version/flags before children
                if (type == "meta") inner += 4;
                WalkBoxes(h, inner, (int)Math.Min(pos + boxSize, end), b, depth + 1);
            }

            pos += (int)boxSize;
        }
    }

    // ---------- AIFF ----------

    private static void InspectAiff(byte[] h, ReportBuilder b)
    {
        b.Set("AIFF/AIFC", null, lossy: false);
        int pos = 12;
        while (pos + 8 <= h.Length)
        {
            string id = Encoding.ASCII.GetString(h, pos, 4);
            uint size = BinaryPrimitives.ReadUInt32BigEndian(h.AsSpan(pos + 4));
            int data = pos + 8;
            b.Element("chunk", id, data, size);
            if (id == "COMM" && size >= 18)
            {
                int channels = BinaryPrimitives.ReadInt16BigEndian(h.AsSpan(data));
                int bits = h[data + 6];
                // 80-bit extended sample rate — parse via Convert.ToDouble on bytes
                double sr = Read80BitExtended(h, data + 8);
                b.SetFormat(channels, (int)Math.Round(sr), bits);
                b.SetCodecHint($"PCM integer {bits}-bit (AIFF)");
            }
            else if (id == "NAME" && data < h.Length)
            {
                int n = Math.Min((int)size, 64);
                string name = Encoding.ASCII.GetString(h, data, n).TrimEnd('\0', ' ');
                if (!string.IsNullOrWhiteSpace(name)) b.Encoder("AIFF-NAME", name);
            }
            else if (id == "MARK" || id == "INST") { /* skip */ }
            pos = data + (int)size + (int)(size & 1);
        }
    }

    private static double Read80BitExtended(byte[] h, int pos)
    {
        // 80-bit IEEE extended: 1 sign, 15 exp (bias 16383), 1 integer bit + 63 fraction
        ulong hi = BinaryPrimitives.ReadUInt64BigEndian(h.AsSpan(pos));
        ushort lo = BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(pos + 8));
        int sign = (hi & 0x8000000000000000UL) != 0 ? -1 : 1;
        int exp = (int)((hi >> 48) & 0x7FFF) - 16383;
        ulong mantHi = hi & 0x0000FFFFFFFFFFFFUL;
        double mant = mantHi / 9223372036854775808.0 + lo / (65536.0 * 9223372036854775808.0);
        return sign * mant * Math.Pow(2, exp);
    }

    // ---------- Detection helpers ----------

    private static bool IsAacAdts(byte[] h)
        => h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xF6) == 0xF0;

    private static bool IsAsf(byte[] h)
    {
        // ASF header object GUID: 75 64 61 66 2E 91 CF 11 A5 D6 28 DB 04 C1 00 00
        byte[] guid = { 0x75, 0x64, 0x61, 0x66, 0x2E, 0x91, 0xCF, 0x11, 0xA5, 0xD6, 0x28, 0xDB, 0x04, 0xC1, 0x00, 0x00 };
        if (h.Length < 16) return false;
        for (int i = 0; i < 16; i++) if (h[i] != guid[i]) return false;
        return true;
    }

    private static bool MatchAscii(byte[] h, int pos, string s)
    {
        if (pos + s.Length > h.Length) return false;
        for (int i = 0; i < s.Length; i++)
            if (h[pos + i] != (byte)s[i]) return false;
        return true;
    }

    // ---------- Builder ----------

    private sealed class ReportBuilder
    {
        private readonly Report _r;
        private readonly int _maxElements;
        private int _elements;

        public ReportBuilder(long fileSize, int maxElements)
        {
            _r = new Report { FileSizeBytes = fileSize };
            _maxElements = maxElements;
        }

        public Report Report => _r;
        public void Set(string format, string? codecHint, bool lossy)
        {
            _r.Format = format;
            _r.CodecHint = codecHint;
            _r.LossySource = lossy;
        }

        public void SetFormat(int? channels, int? sampleRate, int? bitDepth)
        {
            _r.Channels = channels;
            _r.SampleRate = sampleRate;
            _r.BitDepth = bitDepth;
        }

        public void SetCodecHint(string hint) => _r.CodecHint = hint;
        public void Lossy() => _r.LossySource = true;
        public void Lossless() => _r.LossySource = false;

        public void Encoder(string source, string value)
        {
            if (_r.Encoders.All(e => e.Source != source || e.Value != value))
                _r.Encoders.Add(new EncoderHint(source, value));
        }

        public void Element(string kind, string id, long offset, long size)
        {
            if (_elements++ < _maxElements)
                _r.Elements.Add(new ContainerElement(kind, id, offset, size));
        }

        public void Observation(string text) => _r.Observations.Add(text);

        public Report Build() => _r;
    }

    /// <summary>MSB-first bit reader for packed fields (FLAC STREAMINFO).</summary>
    private sealed class BitReader
    {
        private readonly byte[] _h;
        private readonly int _start;
        private readonly int _bitLength;
        private int _bitPos;

        public BitReader(byte[] h, int start, int bitLength)
        {
            _h = h; _start = start; _bitLength = bitLength;
        }

        public int Read(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++)
            {
                int byteIdx = _start + (_bitPos >> 3);
                int bitIdx = 7 - (_bitPos & 7);
                if (byteIdx < _h.Length && ((_h[byteIdx] >> bitIdx) & 1) != 0)
                    value |= 1 << (count - 1 - i);
                _bitPos++;
                if (_bitPos >= _bitLength) break;
            }
            return value;
        }
    }
}
