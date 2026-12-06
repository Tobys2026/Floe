using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AppAudioClipper.Core.Audio;

/// <summary>
/// Writes standard 16- or 24-bit PCM RIFF WAV audio files with support for real-time streaming,
/// tail-silence truncation, dynamic RIFF header patching, and waveform extraction.
/// </summary>
public class WavFileWriter : IDisposable
{
    private readonly FileStream _stream;
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly int _bytesPerSample;

    public const int HeaderSize = 44;

    // Waveform data: one RMS value per ~10 ms bucket, independent of how big the written chunks are
    private readonly int _bucketSamples;
    private readonly List<float> _bucketRms = new(1024);
    private double _bucketSumSquares;
    private int _bucketFill;

    private byte[] _scratch = Array.Empty<byte>();
    private long _totalSamplesWritten;
    private float _maxPeakDb = -96.0f;
    private bool _isDisposed;

    public string FilePath { get; }
    public int SampleRate => _sampleRate;
    public int Channels => _channels;
    public long TotalSamplesWritten => _totalSamplesWritten;
    public long DataBytes => _totalSamplesWritten * _bytesPerSample;
    public long DurationMs => _sampleRate > 0 && _channels > 0
        ? (_totalSamplesWritten / _channels * 1000L) / _sampleRate
        : 0;
    public float PeakDb => _maxPeakDb;

    public WavFileWriter(string filePath, int sampleRate = 48000, int channels = 2, int bitsPerSample = 16)
    {
        _bytesPerSample = bitsPerSample == 24 ? 3 : 2;
        FilePath = filePath;
        _sampleRate = sampleRate;
        _channels = channels;
        _bucketSamples = Math.Max(1, sampleRate * channels / 100);

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Unbuffered: every chunk goes straight to disk, so a failed write (disk full) leaves no half-flushed
        // buffer behind and the header can still be patched, and a crash loses as little audio as possible.
        _stream = new FileStream(filePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);

        WriteRiffHeader(0);
    }

    public static byte[] BuildHeader(int sampleRate, int channels, int bitsPerSample, uint dataLength)
    {
        int blockAlign = channels * bitsPerSample / 8;
        var header = new byte[HeaderSize];
        using (var ms = new MemoryStream(header))
        using (var w = new BinaryWriter(ms, Encoding.ASCII))
        {
            // RIFF chunk descriptor
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + dataLength); // File size - 8
            w.Write(Encoding.ASCII.GetBytes("WAVE"));

            // "fmt " sub-chunk
            w.Write(Encoding.ASCII.GetBytes("fmt "));
            w.Write((uint)16); // Subchunk1Size for PCM
            w.Write((ushort)1); // AudioFormat: 1 = PCM
            w.Write((ushort)channels);
            w.Write((uint)sampleRate);
            w.Write((uint)(sampleRate * blockAlign)); // ByteRate
            w.Write((ushort)blockAlign);
            w.Write((ushort)bitsPerSample);

            // "data" sub-chunk
            w.Write(Encoding.ASCII.GetBytes("data"));
            w.Write(dataLength);
        }
        return header;
    }

    private void WriteRiffHeader(uint dataLength)
    {
        var header = BuildHeader(_sampleRate, _channels, _bytesPerSample * 8, dataLength);
        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(header, 0, header.Length);
        _stream.Seek(0, SeekOrigin.End);
    }

    public void WriteSamples(float[] samples, int offset, int count)
    {
        if (_isDisposed || count <= 0) return;

        int byteCount = count * _bytesPerSample;
        if (_scratch.Length < byteCount) _scratch = new byte[byteCount];

        float chunkMax = 0f;
        for (int i = 0; i < count; i++)
        {
            float f = samples[offset + i];
            if (!float.IsFinite(f)) f = 0f; // guard against NaN/Infinity from the driver
            f = Math.Clamp(f, -1.0f, 1.0f);

            float abs = Math.Abs(f);
            if (abs > chunkMax) chunkMax = abs;

            if (_bytesPerSample == 2)
            {
                short pcm = (short)MathF.Round(f * 32767f);
                _scratch[2 * i] = (byte)pcm;
                _scratch[2 * i + 1] = (byte)(pcm >> 8);
            }
            else
            {
                int pcm = (int)MathF.Round(f * 8388607f);
                _scratch[3 * i] = (byte)pcm;
                _scratch[3 * i + 1] = (byte)(pcm >> 8);
                _scratch[3 * i + 2] = (byte)(pcm >> 16);
            }

            _bucketSumSquares += (double)f * f;
            if (++_bucketFill >= _bucketSamples)
            {
                _bucketRms.Add((float)Math.Sqrt(_bucketSumSquares / _bucketSamples));
                _bucketSumSquares = 0;
                _bucketFill = 0;
            }
        }

        _stream.Write(_scratch, 0, byteCount);
        _totalSamplesWritten += count;

        float chunkDb = chunkMax > 1e-5f ? 20.0f * MathF.Log10(chunkMax) : -96.0f;
        if (chunkDb > _maxPeakDb)
        {
            _maxPeakDb = chunkDb;
        }
    }

    public void TruncateTail(int samplesToTrim)
    {
        if (_isDisposed || samplesToTrim <= 0) return;

        long targetSamples = Math.Max(0, _totalSamplesWritten - samplesToTrim);
        long newFileLength = HeaderSize + targetSamples * _bytesPerSample;

        _stream.SetLength(newFileLength);
        _totalSamplesWritten = targetSamples;

        // Buckets are a fixed number of samples each, so the cut point maps exactly
        int keep = (int)(targetSamples / _bucketSamples);
        if (keep < _bucketRms.Count)
        {
            _bucketRms.RemoveRange(keep, _bucketRms.Count - keep);
        }
        _bucketSumSquares = 0;
        _bucketFill = 0;
    }

    /// <summary>
    /// Returns <paramref name="points"/> values in [0,1] for drawing a mini waveform. Values are the loudest
    /// RMS in each time slice, scaled so the loudest slice is 1.0 (so dynamics stay visible on long clips).
    /// </summary>
    public float[] GenerateWaveformPeaks(int points = 64)
    {
        var result = new float[points];
        if (_bucketRms.Count == 0) return result;

        double step = (double)_bucketRms.Count / points;
        float globalMax = 0f;
        for (int i = 0; i < points; i++)
        {
            int start = Math.Min(_bucketRms.Count - 1, (int)(i * step));
            int end = Math.Min(_bucketRms.Count, Math.Max(start + 1, (int)((i + 1) * step)));

            float peak = 0f;
            for (int j = start; j < end; j++)
            {
                if (_bucketRms[j] > peak) peak = _bucketRms[j];
            }
            result[i] = peak;
            if (peak > globalMax) globalMax = peak;
        }

        if (globalMax > 1e-6f)
        {
            for (int i = 0; i < points; i++) result[i] = Math.Clamp(result[i] / globalMax, 0.0f, 1.0f);
        }

        return result;
    }

    public void Close()
    {
        if (_isDisposed) return;

        try
        {
            uint dataLength = (uint)Math.Min(DataBytes, uint.MaxValue - 36L);
            WriteRiffHeader(dataLength);
            _stream.Flush();
        }
        finally
        {
            _isDisposed = true;
            try { _stream.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        Close();
    }
}
