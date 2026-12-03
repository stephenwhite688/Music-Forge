using AudioForge.Core;
using System.Threading;
using System.Threading.Tasks;

namespace AudioForge.IO.Codecs;

/// <summary>WavPack audio files (.wv) via ffmpeg.</summary>
public class WavPackCodec : FfmpegFileCodecBase
{
    public override string Name => "WavPack";
    public override string[] SupportedExtensions => new[] { ".wv" };
}

/// <summary>Musepack audio files (.mpc/.mp+/mpc8) via ffmpeg.</summary>
public class MusepackCodec : FfmpegFileCodecBase
{
    public override string Name => "Musepack";
    public override string[] SupportedExtensions => new[] { ".mpc", ".mp+", ".mpc8" };
}

/// <summary>TTA (True Audio) files (.tta) via ffmpeg.</summary>
public class TtaCodec : FfmpegFileCodecBase
{
    public override string Name => "TTA";
    public override string[] SupportedExtensions => new[] { ".tta" };
}

/// <summary>Monkey's Audio files (.ape/.mac) via ffmpeg.</summary>
public class ApeCodec : FfmpegFileCodecBase
{
    public override string Name => "APE";
    public override string[] SupportedExtensions => new[] { ".ape", ".mac" };
}

/// <summary>
/// Base for file codecs decoded through the bundled ffmpeg process.
/// Used for formats with no managed decoder (Opus, WavPack, Musepack,
/// TTA, APE). Decode is pull-based: ffmpeg emits interleaved stereo
/// 48 kHz float PCM on stdout.
/// </summary>
public abstract class FfmpegFileCodecBase : AudioCodecBase
{
    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override string DecoderBackend => "ffmpeg";
    public override bool IsVerifiedDecoder => false;

    public override Task<AudioStream?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        try { return Task.FromResult<AudioStream?>(FfmpegFileDecoder.Decode(path)); }
        catch (FileNotFoundException) { return Task.FromResult<AudioStream?>(null); }
    }
}
