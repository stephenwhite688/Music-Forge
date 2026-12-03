using System;
using System.Runtime.InteropServices;

namespace AudioForge.IO.Codecs.Native;

/// <summary>
/// P/Invoke bindings for libFLAC 1.5.x stream encoder (C API).
/// The native library (libFLAC.dll, BSD-licensed, xiph.org) is vendored
/// under native/win-x64 and copied to the output directory.
/// </summary>
internal static class LibFlac
{
    private const string Lib = "libFLAC";

    // Values per FLAC 1.5 stream_encoder.h FLAC__StreamEncoderInitStatus.
    internal enum InitStatus
    {
        Ok = 0,
        EncoderError = 1,
        UnsupportedContainer = 2,
        InvalidCallbacks = 3,
        InvalidNumberOfChannels = 4,
        InvalidBitsPerSample = 5,
        InvalidSampleRate = 6,
        InvalidBlockSize = 7,
        InvalidMaxLpcOrder = 8,
        InvalidQlpCoeffPrecision = 9,
        BlockSizeTooSmallForLpcOrder = 10,
        NotStreamable = 11,
        InvalidMetadata = 12,
        AlreadyInitialized = 13,
    }

    internal enum WriteStatus
    {
        Continue = 0,
        Abort = 1,
    }

    // FLAC__StreamEncoderSeekStatus - NOT a boolean! 0=OK,1=ERROR,2=UNSUPPORTED
    internal enum SeekStatus
    {
        Ok = 0,
        Error = 1,
        Unsupported = 2,
    }

    // FLAC__StreamEncoderTellStatus - NOT a boolean! 0=OK,1=ERROR,2=UNSUPPORTED
    internal enum TellStatus
    {
        Ok = 0,
        Error = 1,
        Unsupported = 2,
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate WriteStatus WriteCallback(
        IntPtr encoder, IntPtr buffer, UIntPtr bytes,
        uint samples, uint currentFrame, IntPtr clientData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate SeekStatus SeekCallback(
        IntPtr encoder, ulong absoluteByteOffset, IntPtr clientData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate TellStatus TellCallback(
        IntPtr encoder, out ulong absoluteByteOffset, IntPtr clientData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void MetadataCallback(
        IntPtr encoder, IntPtr metadata, IntPtr clientData);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr FLAC__stream_encoder_new();

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void FLAC__stream_encoder_delete(IntPtr encoder);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_channels(IntPtr encoder, uint channels);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_bits_per_sample(IntPtr encoder, uint bps);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_sample_rate(IntPtr encoder, uint sampleRate);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_total_samples_estimate(IntPtr encoder, ulong totalSamples);

    /// <summary>Compression level 0 (fastest) .. 8 (best).</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_compression_level(IntPtr encoder, uint level);

    /// <summary>Worker threads for encoding (1 = single-threaded).</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern uint FLAC__stream_encoder_set_num_threads(IntPtr encoder, uint numThreads);

    /// <summary>Sets the block size in samples per channel (16..65535).</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_blocksize(IntPtr encoder, uint blocksize);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_set_verify(IntPtr encoder, bool verify);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern InitStatus FLAC__stream_encoder_init_stream(
        IntPtr encoder,
        WriteCallback writeCallback,
        SeekCallback? seekCallback,
        TellCallback? tellCallback,
        MetadataCallback? metadataCallback,
        IntPtr clientData);

    /// <summary>Encodes interleaved 32-bit integer PCM.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern unsafe bool FLAC__stream_encoder_process_interleaved(
        IntPtr encoder, int* buffer, uint samples);

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FLAC__stream_encoder_finish(IntPtr encoder);

    /// <summary>Human-readable encoder state for error reporting.</summary>
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr FLAC__stream_encoder_get_resolved_state_string(IntPtr encoder);
}
