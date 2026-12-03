using System.Runtime.InteropServices;
using System.Text;

namespace AudioForge.IO.Codecs;

/// <summary>
/// P/Invoke bindings for libfaad2 (FAAD2 - Freeware Advanced Audio Decoder,
/// GPL-2.0, Nero AG). Provides in-process AAC decode including HE-AAC
/// (SBR) and HE-AACv2 (Parametric Stereo) - the formats Media Foundation
/// cannot decode.
/// </summary>
internal static class LibFaad
{
    public const string Dll = "libfaad-2";

    public const int FaadFmtFloat = 4;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct FrameInfo
    {
        public uint BytesConsumed;
        public uint Samples;
        public byte Channels;
        public byte Error;
        public uint SampleRate;
        public byte Sbr;
        public byte ObjectType;
        public byte HeaderType;
        public byte NumFrontChannels;
        public byte NumSideChannels;
        public byte NumBackChannels;
        public byte NumLfeChannels;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 64)]
        public byte[] ChannelPosition;
        public byte Ps;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    public struct Configuration
    {
        public byte DefObjectType;
        public uint DefSampleRate;
        public byte OutputFormat;
        public byte DownMatrix;
        public byte UseOldADTSFormat;
        public byte DontUpSampleImplicitSBR;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NeAACDecOpen();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void NeAACDecClose(IntPtr hDecoder);

    /// <summary>Initializes from an ADTS/ADIF header buffer. Returns frame length or -1.</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int NeAACDecInit(IntPtr hDecoder, byte[] buffer, uint bufferSize,
        out uint samplerate, out byte channels);

    /// <summary>Decodes one frame. Returns pointer to PCM (format per configuration).</summary>
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NeAACDecDecode(IntPtr hDecoder, ref FrameInfo hInfo,
        byte[] buffer, uint bufferSize);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NeAACDecGetCurrentConfiguration(IntPtr hDecoder);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte NeAACDecSetConfiguration(IntPtr hDecoder, ref Configuration config);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr NeAACDecGetErrorMessage(byte errcode);

    public static string ErrorString(byte err) =>
        err == 0 ? "OK" : Marshal.PtrToStringAnsi(NeAACDecGetErrorMessage(err)) ?? $"error {err}";
}
