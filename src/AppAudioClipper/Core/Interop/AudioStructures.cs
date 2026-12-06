using System;
using System.Runtime.InteropServices;

namespace AppAudioClipper.Core.Interop;

public enum AUDIOCLIENT_ACTIVATION_TYPE
{
    AUDIOCLIENT_ACTIVATION_TYPE_DEFAULT = 0,
    AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1
}

public enum PROCESS_LOOPBACK_MODE
{
    PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0,
    PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1
}

[StructLayout(LayoutKind.Sequential)]
public struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
{
    public uint TargetProcessId;
    public PROCESS_LOOPBACK_MODE ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Sequential)]
public struct AUDIOCLIENT_ACTIVATION_PARAMS
{
    public AUDIOCLIENT_ACTIVATION_TYPE ActivationType;
    public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
}

[Flags]
public enum AUDCLNT_STREAMFLAGS : uint
{
    None = 0x00000000,
    AUDCLNT_STREAMFLAGS_CROSSPROCESS = 0x00010000,
    AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000,
    AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000,
    AUDCLNT_STREAMFLAGS_NOPERSIST = 0x00080000,
    AUDCLNT_STREAMFLAGS_RATEADJUST = 0x00100000,
    AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000,
    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000
}

public enum AUDCLNT_SHAREMODE
{
    AUDCLNT_SHAREMODE_SHARED = 0,
    AUDCLNT_SHAREMODE_EXCLUSIVE = 1
}

[Flags]
public enum AudioClientBufferFlags : uint
{
    None = 0,
    DataDiscontinuity = 0x1,
    Silent = 0x2,
    TimestampError = 0x4
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct WAVEFORMATEX
{
    public ushort wFormatTag;
    public ushort nChannels;
    public uint nSamplesPerSec;
    public uint nAvgBytesPerSec;
    public ushort nBlockAlign;
    public ushort wBitsPerSample;
    public ushort cbSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 2)]
public struct WAVEFORMATEXTENSIBLE
{
    public WAVEFORMATEX Format;
    public ushort wValidBitsPerSample;
    public uint dwChannelMask;
    public Guid SubFormat;
}

/// <summary>
/// PROPVARIANT laid out for the VT_BLOB case (BLOB = { ULONG cbSize; BYTE* pBlobData; }).
/// Sequential layout gives the correct native size/offsets on both x86 (16 bytes) and x64 (24 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PROPVARIANT
{
    public const ushort VT_BLOB = 65;

    public ushort vt;
    public ushort wReserved1;
    public ushort wReserved2;
    public ushort wReserved3;
    public uint cbSize;
    public IntPtr pBlobData;
}
