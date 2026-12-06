using System;
using System.Collections.Concurrent;
using System.Threading;

namespace AppAudioClipper.Core.Audio;

public class AudioChunk
{
    public float[] Samples { get; set; } = Array.Empty<float>();
    public int Count { get; set; }
    public int Channels { get; set; } = 2;
    public int SampleRate { get; set; } = 48000;
}

/// <summary>
/// Single-producer/single-consumer audio hand-off built from two lock-free ConcurrentQueues
/// (a work queue and a free-list of reusable chunks) so the real-time producer rarely allocates.
/// Counts are tracked with interlocked counters because ConcurrentQueue.Count is expensive.
/// </summary>
public class LockFreeAudioQueue : IDisposable
{
    private readonly ConcurrentQueue<AudioChunk> _queue = new();
    private readonly ConcurrentQueue<AudioChunk> _free = new();
    private readonly ManualResetEventSlim _dataSignal = new(false);
    private readonly int _maxCapacity;
    private int _count;
    private int _freeCount;
    private long _dropped;

    public LockFreeAudioQueue(int maxCapacity = 200)
    {
        _maxCapacity = maxCapacity;
    }

    /// <summary>Number of chunks discarded because the consumer fell behind.</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public AudioChunk RentChunk(int requiredSize, int channels, int sampleRate)
    {
        if (_free.TryDequeue(out var chunk))
        {
            Interlocked.Decrement(ref _freeCount);
            if (chunk.Samples.Length < requiredSize)
            {
                chunk.Samples = new float[requiredSize];
            }
            chunk.Count = requiredSize;
            chunk.Channels = channels;
            chunk.SampleRate = sampleRate;
            return chunk;
        }

        return new AudioChunk
        {
            Samples = new float[requiredSize],
            Count = requiredSize,
            Channels = channels,
            SampleRate = sampleRate
        };
    }

    public void Enqueue(AudioChunk chunk)
    {
        if (Volatile.Read(ref _count) >= _maxCapacity && _queue.TryDequeue(out var dropped))
        {
            // Consumer is falling behind: drop the oldest chunk, but make it visible to callers
            Interlocked.Decrement(ref _count);
            Interlocked.Increment(ref _dropped);
            ReturnChunk(dropped);
        }

        _queue.Enqueue(chunk);
        Interlocked.Increment(ref _count);
        _dataSignal.Set();
    }

    public bool TryDequeue(out AudioChunk? chunk)
    {
        if (_queue.TryDequeue(out chunk))
        {
            Interlocked.Decrement(ref _count);
            return true;
        }

        _dataSignal.Reset();
        // Re-check to close the race with an Enqueue that happened between the failed dequeue and Reset
        if (_queue.TryDequeue(out chunk))
        {
            Interlocked.Decrement(ref _count);
            return true;
        }
        return false;
    }

    /// <summary>Blocks until a chunk is enqueued, <see cref="Wake"/> is called, or the timeout elapses.</summary>
    public void WaitForData(int timeoutMs)
    {
        try { _dataSignal.Wait(timeoutMs); } catch (ObjectDisposedException) { }
    }

    /// <summary>Releases a waiting consumer (used on shutdown).</summary>
    public void Wake()
    {
        try { _dataSignal.Set(); } catch (ObjectDisposedException) { }
    }

    public void ReturnChunk(AudioChunk chunk)
    {
        if (Volatile.Read(ref _freeCount) < _maxCapacity)
        {
            _free.Enqueue(chunk);
            Interlocked.Increment(ref _freeCount);
        }
    }

    public void Clear()
    {
        while (TryDequeue(out var chunk))
        {
            if (chunk != null) ReturnChunk(chunk);
        }
    }

    public int Count => Volatile.Read(ref _count);

    public void Dispose()
    {
        _dataSignal.Dispose();
    }
}
