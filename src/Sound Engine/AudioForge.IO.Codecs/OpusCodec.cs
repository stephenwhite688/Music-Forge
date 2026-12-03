using AudioForge.Core;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Codec implementation for reading Opus audio files (.opus).
/// Decoding is performed through ffmpeg (libopus) - no managed
/// Opus decoder exists.
/// </summary>
public class OpusCodec : FfmpegFileCodecBase
{
    /// <summary>Gets the name of this codec ("Opus").</summary>
    public override string Name => "Opus";

    /// <summary>Gets the file extensions supported by this codec.</summary>
    public override string[] SupportedExtensions => new[] { ".opus" };
}
