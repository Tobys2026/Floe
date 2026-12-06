using System;
using System.IO;
using System.Threading;

namespace AppAudioClipper.Core.Services;

/// <summary>Reads a clip's WAV into min/max/RMS slices for drawing a detailed waveform.</summary>
public static class WavPeaks
{
    /// <summary>One time slice over all channels, in full-scale units (-1..1).</summary>
    public readonly record struct Slice(float Min, float Max, float Rms);

    public sealed record Waveform(WavEdit.Format Format, Slice[] Slices)
    {
        /// <summary>Largest absolute sample in the file, 0..1.</summary>
        public float Peak
        {
            get
            {
                float peak = 0;
                foreach (var s in Slices) peak = Math.Max(peak, Math.Max(s.Max, -s.Min));
                return peak;
            }
        }
    }

    /// <summary>
    /// Streams the file into at most <paramref name="slices"/> equal slices (fewer if it has fewer frames).
    /// The file is closed on return, and can be deleted even while this is reading it.
    /// </summary>
    public static Waveform Read(string path, int slices, CancellationToken cancel = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var f = WavEdit.ReadFormat(fs, path);

        int count = (int)Math.Min(slices, f.Frames);
        var result = new Slice[count];
        int bytesPerSample = f.Bits / 8;
        var buffer = new byte[Math.Max(1, (1 << 16) / f.BlockAlign) * f.BlockAlign];
        int filled = 0, offset = 0;
        long frame = 0;

        cancel.ThrowIfCancellationRequested();
        for (int i = 0; i < count; i++)
        {
            long end = (i + 1) * f.Frames / count;
            float min = float.MaxValue, max = float.MinValue;
            double squares = 0;
            long samples = (end - frame) * f.Channels;

            for (; frame < end; frame++)
            {
                if (offset == filled)
                {
                    cancel.ThrowIfCancellationRequested();
                    filled = (int)Math.Min(buffer.Length, (f.Frames - frame) * f.BlockAlign);
                    fs.ReadExactly(buffer, 0, filled);
                    offset = 0;
                }

                for (int c = 0; c < f.Channels; c++, offset += bytesPerSample)
                {
                    float v = bytesPerSample == 2
                        ? (short)(buffer[offset] | buffer[offset + 1] << 8) / 32768f
                        : (buffer[offset] | buffer[offset + 1] << 8 | (sbyte)buffer[offset + 2] << 16) / 8388608f;
                    if (v < min) min = v;
                    if (v > max) max = v;
                    squares += (double)v * v;
                }
            }

            result[i] = new Slice(min, max, (float)Math.Sqrt(squares / samples));
        }

        return new Waveform(f, result);
    }
}
