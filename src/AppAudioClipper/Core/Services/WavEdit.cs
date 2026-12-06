using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using AppAudioClipper.Core.Audio;

namespace AppAudioClipper.Core.Services;

/// <summary>
/// Cuts and joins the PCM WAV files this app records (44-byte header). Sources are never modified, so every
/// edit can be undone by going back to them.
/// </summary>
public static class WavEdit
{
    public readonly record struct Format(int Channels, int SampleRate, int Bits, long DataBytes)
    {
        public int BlockAlign => Channels * Bits / 8;
        public long Frames => DataBytes / BlockAlign;
    }

    private const int HeaderSize = WavFileWriter.HeaderSize;
    private const long MaxDataBytes = 0xF0000000L;

    public static Format ReadFormat(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ReadFormat(fs, path);
    }

    /// <summary>Reads the header from an open file and leaves the stream at the first sample.</summary>
    internal static Format ReadFormat(FileStream fs, string path)
    {
        var header = new byte[HeaderSize];
        fs.ReadExactly(header);
        int channels = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22));
        int rate = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24));
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34));
        if (header[0] != 'R' || header[8] != 'W' || channels <= 0 || rate <= 0 || (bits != 16 && bits != 24))
        {
            throw new InvalidDataException($"Not a recording made by Floe: {Path.GetFileName(path)}");
        }
        int blockAlign = channels * bits / 8;
        return new Format(channels, rate, bits, (fs.Length - HeaderSize) / blockAlign * blockAlign);
    }

    /// <summary>A free "raw_clip_0003-01.wav" style path next to <paramref name="source"/>. The suffix is added to
    /// the source's whole name, so recovery (which sorts by name) keeps pieces of pieces in their order.</summary>
    public static string NextEditPath(string source)
    {
        string dir = Path.GetDirectoryName(source)!;
        string stem = Path.GetFileNameWithoutExtension(source);
        for (int n = 1; ; n++)
        {
            string path = Path.Combine(dir, $"{stem}-{n:D2}.wav");
            if (!File.Exists(path)) return path;
        }
    }

    /// <summary>Copies the audio between two positions (milliseconds) into a new file.</summary>
    public static void Extract(string source, string destination, long fromMs, long toMs)
    {
        var f = ReadFormat(source);
        long from = Math.Clamp(fromMs * f.SampleRate / 1000, 0, f.Frames);
        long to = Math.Clamp(toMs * f.SampleRate / 1000, from, f.Frames);
        if (to <= from) throw new InvalidOperationException("There is no audio in that range.");

        using var output = Create(destination, f, (to - from) * f.BlockAlign);
        CopyData(source, output, from * f.BlockAlign, (to - from) * f.BlockAlign);
    }

    public static void Concat(IReadOnlyList<string> sources, string destination)
    {
        var first = ReadFormat(sources[0]);
        long total = 0;
        foreach (var source in sources)
        {
            var f = ReadFormat(source);
            if (f.Channels != first.Channels || f.SampleRate != first.SampleRate || f.Bits != first.Bits)
            {
                throw new InvalidOperationException("These clips have different audio formats and can't be merged.");
            }
            total += f.DataBytes;
        }
        if (total > MaxDataBytes) throw new InvalidOperationException("The merged clip would be larger than a WAV file can hold (4 GB).");

        using var output = Create(destination, first, total);
        foreach (var source in sources) CopyData(source, output, 0, ReadFormat(source).DataBytes);
    }

    /// <summary>Writes a 16-bit copy of a 24-bit recording (rounded, clipped).</summary>
    public static void ConvertTo16Bit(string source, string destination)
    {
        var f = ReadFormat(source);
        if (f.Bits == 16)
        {
            File.Copy(source, destination, overwrite: false);
            return;
        }

        using var output = Create(destination, f with { Bits = 16 }, f.DataBytes / 3 * 2);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        input.Seek(HeaderSize, SeekOrigin.Begin);
        var read = new byte[3 * 16384];
        var write = new byte[2 * 16384];
        for (long remaining = f.DataBytes; remaining > 0;)
        {
            int n = (int)Math.Min(read.Length, remaining);
            input.ReadExactly(read, 0, n);
            remaining -= n;
            for (int i = 0, o = 0; i < n; i += 3, o += 2)
            {
                int sample = (read[i] | read[i + 1] << 8 | (sbyte)read[i + 2] << 16);
                short s = (short)Math.Min(short.MaxValue, (sample + 128) >> 8);
                BinaryPrimitives.WriteInt16LittleEndian(write.AsSpan(o), s);
            }
            output.Write(write, 0, n / 3 * 2);
        }
    }

    private static FileStream Create(string path, Format f, long dataBytes)
    {
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        output.Write(WavFileWriter.BuildHeader(f.SampleRate, f.Channels, f.Bits, (uint)dataBytes));
        return output;
    }

    private static void CopyData(string source, Stream output, long offset, long length)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        input.Seek(HeaderSize + offset, SeekOrigin.Begin);
        var buffer = new byte[1 << 16];
        while (length > 0)
        {
            int n = (int)Math.Min(buffer.Length, length);
            input.ReadExactly(buffer, 0, n);
            output.Write(buffer, 0, n);
            length -= n;
        }
    }
}
