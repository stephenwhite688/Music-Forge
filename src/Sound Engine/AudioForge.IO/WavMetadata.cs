using System;
using System.Collections.Generic;

namespace AudioForge.IO;

/// <summary>
/// Optional metadata written into a WAV file between the fmt and data chunks.
/// Supports the Broadcast Wave Format (BWF) bext chunk, LIST-INFO tags, and
/// arbitrary caller-supplied chunks for forensic payloads (e.g. a JSON/XML
/// evidence record).
/// </summary>
public sealed class WavMetadata
{
    /// <summary>BWF bext chunk content. Null to omit.</summary>
    public BextInfo? Bext { get; set; }

    /// <summary>
    /// LIST-INFO tags keyed by 4-character chunk id (INAM, IART, ICMT, ISFT,
    /// ICRD, ...). Values are ASCII. ISFT defaults to
    /// <see cref="Software"/> when not supplied.
    /// </summary>
    public Dictionary<string, string> InfoTags { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Software/originator string written to the ISFT INFO tag when the caller
    /// does not supply one explicitly. Defaults to "AudioForge SoundEngine".
    /// </summary>
    public string? Software { get; set; }

    /// <summary>
    /// Verbatim extra chunks written after LIST-INFO. Each entry is a
    /// (fourCC, payload bytes) pair; payload is padded to an even size.
    /// Use for forensic evidence payloads (e.g. "CFGR" graph JSON).
    /// </summary>
    public List<(string Id, byte[] Data)> ExtraChunks { get; } = new();
}

/// <summary>
/// Content of a Broadcast Wave Format (BWF) bext chunk.
/// See EBU Tech 3285.
/// </summary>
public sealed class BextInfo
{
    /// <summary>Free-text description (max 255 chars stored).</summary>
    public string? Description { get; set; }

    /// <summary>Originating organisation/person (max 31 chars).</summary>
    public string? Originator { get; set; }

    /// <summary>Originator reference (max 31 chars).</summary>
    public string? OriginatorReference { get; set; }

    /// <summary>Origination date (date component used).</summary>
    public DateTime OriginationDate { get; set; } = DateTime.Now;

    /// <summary>Origination time (time component used).</summary>
    public DateTime OriginationTime { get; set; } = DateTime.Now;

    /// <summary>
    /// Time reference: sample count since midnight of the origination date.
    /// Set by the caller; 0 when unknown.
    /// </summary>
    public long TimeReference { get; set; }

    /// <summary>
    /// 64-byte UMID (SMPTE UMID). Null writes 64 zero bytes.
    /// </summary>
    public byte[]? Umid { get; set; }

    /// <summary>
    /// Coding history — free-text record of processes applied to the audio
    /// (e.g. "A=PCM,F=48000,W=24,M=stereo,T=ClarityForge declip").
    /// </summary>
    public string? CodingHistory { get; set; }
}
