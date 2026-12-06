using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.Core.Services;

/// <summary>
/// Finds recordings left behind in the temp folder by a crash or forced close, so they can be offered back
/// to the user instead of being lost.
/// </summary>
public static class ClipRecovery
{
    private const int HeaderSize = 44;

    public static string TempRoot => Path.Combine(Path.GetTempPath(), "AppAudioClipper");

    /// <summary>Marker written next to a raw clip once it has been exported, so a crash doesn't offer it again.</summary>
    public static string ExportedMarkerPath(string rawClipPath) => Path.ChangeExtension(rawClipPath, ".exported");

    /// <summary>Marker for a clip the user deleted or edited away. The audio stays until the session is
    /// discarded so the change can be undone.</summary>
    public static string DeletedMarkerPath(string rawClipPath) => Path.ChangeExtension(rawClipPath, ".deleted");

    public static List<string> FindOrphanedSessionDirs(string? currentSessionDir)
    {
        var result = new List<string>();
        try
        {
            if (!Directory.Exists(TempRoot)) return result;

            foreach (var dir in Directory.GetDirectories(TempRoot, "session_*"))
            {
                if (!string.Equals(dir, currentSessionDir, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(dir);
                }
            }
        }
        catch { }

        return result;
    }

    public static void DeleteOrphanedMonitorDirs()
    {
        try
        {
            if (!Directory.Exists(TempRoot)) return;
            foreach (var dir in Directory.GetDirectories(TempRoot, "monitor_*"))
            {
                BatchExporter.CleanupSessionDirectory(dir);
            }
        }
        catch { }
    }

    public static List<CapturedClip> LoadClips(string sessionDir) => LoadClips(sessionDir, out _);

    /// <summary>
    /// Loads every recoverable, not-yet-exported clip in <paramref name="sessionDir"/>.
    /// <paramref name="hadErrors"/> is true if some file could not be read (locked, I/O error...): such a
    /// folder must not be deleted just because nothing loaded from it.
    /// </summary>
    public static List<CapturedClip> LoadClips(string sessionDir, out bool hadErrors)
    {
        hadErrors = false;
        var clips = new List<CapturedClip>();
        try
        {
            var files = Directory.GetFiles(sessionDir, "raw_clip_*.wav");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                if (File.Exists(ExportedMarkerPath(file))) continue; // already safe in the export folder
                if (File.Exists(DeletedMarkerPath(file))) continue;

                try
                {
                    var clip = TryLoadClip(file);
                    if (clip != null) clips.Add(clip);
                }
                catch
                {
                    hadErrors = true;
                }
            }
        }
        catch
        {
            hadErrors = true;
        }

        return clips;
    }

    /// <summary>
    /// Returns null for files that hold no usable audio (empty, not a 16/24-bit PCM WAV). Throws on I/O errors.
    /// Streams the file, so multi-gigabyte clips neither fail nor need to fit in memory.
    /// </summary>
    public static CapturedClip? TryLoadClip(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        if (fs.Length <= HeaderSize) return null;

        var header = new byte[HeaderSize];
        fs.ReadExactly(header, 0, HeaderSize);
        if (header[0] != 'R' || header[1] != 'I' || header[2] != 'F' || header[3] != 'F' ||
            header[8] != 'W' || header[9] != 'A' || header[10] != 'V' || header[11] != 'E')
        {
            return null;
        }

        int channels = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(22));
        int sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(24));
        int bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(34));
        if (channels <= 0 || sampleRate <= 0 || (bitsPerSample != 16 && bitsPerSample != 24)) return null;
        int bytesPerSample = bitsPerSample / 8;

        // A crash leaves the header unpatched (data length 0): trust the real file length instead
        long blockAlign = (long)bytesPerSample * channels;
        long maxData = (uint.MaxValue - 36L) / blockAlign * blockAlign;
        long dataBytes = Math.Min((fs.Length - HeaderSize) / blockAlign * blockAlign, maxData);
        if (dataBytes <= 0) return null;
        long totalSamples = dataBytes / bytesPerSample;

        PatchHeader(fs, (uint)dataBytes);

        // One RMS bucket per ~10 ms, then 64 loudest-bucket values (same approach as WavFileWriter)
        int bucketSamples = Math.Max(1, sampleRate * channels / 100);
        var buckets = new List<float>((int)Math.Min(totalSamples / bucketSamples + 1, 1_000_000));
        double sumSq = 0;
        int fill = 0;
        float peak = 0;

        fs.Seek(HeaderSize, SeekOrigin.Begin);
        var buffer = new byte[(1 << 16) / bytesPerSample * bytesPerSample]; // samples never straddle reads
        long remaining = dataBytes;
        while (remaining > 0)
        {
            int n = (int)Math.Min(buffer.Length, remaining);
            fs.ReadExactly(buffer, 0, n);
            remaining -= n;

            for (int i = 0; i < n; i += bytesPerSample)
            {
                float f = bytesPerSample == 2
                    ? BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i)) / 32768f
                    : (buffer[i] | buffer[i + 1] << 8 | (sbyte)buffer[i + 2] << 16) / 8388608f;
                float a = Math.Abs(f);
                if (a > peak) peak = a;
                sumSq += f * f;
                if (++fill >= bucketSamples)
                {
                    buckets.Add((float)Math.Sqrt(sumSq / bucketSamples));
                    sumSq = 0;
                    fill = 0;
                }
            }
        }

        var waveform = new float[64];
        if (buckets.Count > 0)
        {
            double step = (double)buckets.Count / waveform.Length;
            float max = 0;
            for (int i = 0; i < waveform.Length; i++)
            {
                int start = Math.Min(buckets.Count - 1, (int)(i * step));
                int end = Math.Min(buckets.Count, Math.Max(start + 1, (int)((i + 1) * step)));
                float v = 0;
                for (int j = start; j < end; j++) v = Math.Max(v, buckets[j]);
                waveform[i] = v;
                max = Math.Max(max, v);
            }
            if (max > 1e-6f)
            {
                for (int i = 0; i < waveform.Length; i++) waveform[i] /= max;
            }
        }

        string fileName = Path.GetFileNameWithoutExtension(path);
        // "raw_clip_0003" or an edited "raw_clip_0003-01-02"
        string number = fileName.Length > "raw_clip_".Length ? fileName["raw_clip_".Length..].Split('-')[0] : "";
        int index = int.TryParse(number, out int num) ? num : 0;
        string defaultName = $"Clip_{index:D3}";

        string name = defaultName;
        string sidecar = Path.ChangeExtension(path, ".name");
        if (File.Exists(sidecar))
        {
            string saved = File.ReadAllText(sidecar).Trim();
            if (saved.Length > 0) name = saved;
        }

        return new CapturedClip
        {
            Id = Guid.NewGuid(),
            Index = index,
            TempFilePath = path,
            DefaultName = defaultName,
            CustomName = name,
            DurationMs = totalSamples / channels * 1000L / sampleRate,
            PeakDb = peak > 1e-5f ? 20f * MathF.Log10(peak) : -96f,
            WaveformPeaks = waveform,
            SelectedForExport = true
        };
    }

    private static void PatchHeader(FileStream fs, uint dataBytes)
    {
        Span<byte> buf = stackalloc byte[4];

        fs.Seek(4, SeekOrigin.Begin);
        BinaryPrimitives.WriteUInt32LittleEndian(buf, 36 + dataBytes);
        fs.Write(buf);

        fs.Seek(40, SeekOrigin.Begin);
        BinaryPrimitives.WriteUInt32LittleEndian(buf, dataBytes);
        fs.Write(buf);
        fs.Flush();
    }
}
