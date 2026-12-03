using AudioForge.Core;
using AudioForge.IO;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AudioForge.IO.Codecs;

/// <summary>
/// Codec implementation for reading MP3 (MPEG-1/2 Audio Layer III) files (.mp3).
/// Decoding is performed by NLayer (pure managed); Media Foundation is the
/// fallback for files NLayer cannot parse.
/// </summary>
public class Mp3Codec : AudioCodecBase
{
    /// <summary>
    /// Gets the name of this codec ("MP3").
    /// </summary>
    public override string Name => "MP3";

    /// <summary>
    /// Gets the file extensions supported by this codec (".mp3").
    /// </summary>
    public override string[] SupportedExtensions => new[] { ".mp3" };

    /// <summary>
    /// Gets whether this codec can write audio files. MP3 encoding is via
    /// LAME (libmp3lame, LGPL) through NAudio.Lame.
    /// </summary>
    public override bool CanWrite => true;
    public override string DecoderBackend => "NLayer (managed)";
    public override bool IsVerifiedDecoder => true;

    /// <summary>
    /// Writes an audio stream as MP3 via LAME (default 128kbps ABR).
    /// </summary>
    public override Task WriteAsync(string path, AudioStream stream, CancellationToken cancellationToken = default)
    {
        if (!IsSupportedExtension(Path.GetExtension(path)))
            throw new NotSupportedException($"MP3 codec can only write .mp3 files, got '{path}'.");
        return LameMp3Encoder.EncodeAsync(path, stream, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Reads an MP3 audio file asynchronously and returns its stream.
    /// </summary>
    /// <param name="path">Path to the MP3 audio file.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The decoded audio stream.</returns>
    public override async Task<AudioStream?> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Task.Run(() => NLayerDecoder.Decode(path, cancellationToken), cancellationToken);
        }
        catch
        {
            // NLayer can't parse every real-world file (broken VBR headers,
            // exotic MPEG variants) - fall back to the OS decoder.
            return await Task.Run(() => MediaFoundationDecoder.Decode(path, cancellationToken), cancellationToken);
        }
    }
}
