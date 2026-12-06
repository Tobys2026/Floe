using System;

namespace AppAudioClipper.Core.Audio;

/// <summary>
/// Pre-roll ring buffer storing the last N milliseconds of audio frames (e.g. 200ms)
/// to ensure the initial transient attack of a sound clip is never clipped.
/// </summary>
public class PreRollRingBuffer
{
    private readonly float[] _buffer;
    private int _head; // Index of the next write position
    private int _count; // Number of valid samples currently buffered

    public int Capacity { get; }

    public PreRollRingBuffer(int sampleRate, int channels, int durationMs = 200)
    {
        Capacity = (int)((long)sampleRate * channels * durationMs / 1000L);
        _buffer = new float[Math.Max(Capacity, 1)];
        _head = 0;
        _count = 0;
    }

    public void Push(float[] samples, int offset, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _buffer[_head] = samples[offset + i];
            _head = (_head + 1) % _buffer.Length;
            if (_count < _buffer.Length)
            {
                _count++;
            }
        }
    }

    public float[] Flush()
    {
        if (_count == 0)
        {
            return Array.Empty<float>();
        }

        var result = new float[_count];
        int start = (_head - _count + _buffer.Length) % _buffer.Length;

        for (int i = 0; i < _count; i++)
        {
            result[i] = _buffer[(start + i) % _buffer.Length];
        }

        _count = 0;
        return result;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }

    public int Count => _count;
}
