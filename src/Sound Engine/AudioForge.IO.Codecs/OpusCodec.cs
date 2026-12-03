using AudioForge.Core;
using System.Threading;
using System.Threading.Tasks;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Codec implementation for reading Opus audio files (.opus, .ogg with
/// Opus). Decoding is performed through ffmpeg (libopus) - no managed
/// Opus decoder exists.
/// </summary>
public class OpusCodec : AudioCodecBase
{
    /// <summary>Gets the name of this codec ("Opus").</summary>
    public override string Name => "Opus";

    /// <summary>Gets the file extensions supported by this codec.</summary>
    public override string[] SupportedExtensions => new[] { ".opus" };

    /// <summary>Gets whether this codec can read audio files.</summary>
    public override bool CanRead => true;

    /// <summary>Gets whether this codec can write audio files.</summary>
    public override bool CanWrite => false;
    public override string DecoderBackend => "ffmpeg (libopus)";
    public override bool IsVerifiedDecoder => false;

    /// <summary>Reads an Opus audio file via ffmpeg.</summary>
    public override Task<AudioStream?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        // ffmpeg spawns synchronously; decode is pull-based so this returns fast.
        try
        {
            return Task.FromResult<AudioStream?>(FfmpegFileDecoder.Decode(path));
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult<AudioStream?>(null);
        }
    }
}
