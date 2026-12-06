using System;

namespace AppAudioClipper.Core.Audio;

/// <summary>One time slice of history. <see cref="Clip"/> is the 1-based clip number, or 0 between clips.</summary>
public readonly record struct LevelSlice(float Db, int Clip);

/// <summary>What <see cref="LevelHistory.CopyTo"/> copied.</summary>
/// <param name="Count">Slices written to the destination, oldest first.</param>
/// <param name="FirstIndex">Position of the first copied slice, counted since the last Clear.</param>
/// <param name="OpenClip">Number of the clip still being recorded, or 0.</param>
public readonly record struct LevelSnapshot(int Count, long FirstIndex, int OpenClip);

/// <summary>
/// The last minute of levels in fixed time slices, with clip boundaries and numbers derived from the
/// in-clip flag. Written by the audio thread, read by the UI; all members are thread-safe and nothing
/// is allocated after construction.
/// </summary>
public sealed class LevelHistory
{
    public const int SliceMs = 50;
    public const int Capacity = 60_000 / SliceMs;
    private const float FloorDb = -96f;

    private readonly LevelSlice[] _slices = new LevelSlice[Capacity];
    private readonly object _lock = new();
    private long _total;       // slices started since Clear; the newest one may still be filling
    private int _fillMs;       // audio time in the newest slice
    private int _clipCount;
    private bool _open;
    private long _version;

    /// <summary>Changes whenever the contents do, so a view can skip needless redraws.</summary>
    public long Version { get { lock (_lock) return _version; } }

    public int Count { get { lock (_lock) return (int)Math.Min(_total, Capacity); } }

    /// <summary>Clips started since the last Clear (also the number of the latest one).</summary>
    public int ClipCount { get { lock (_lock) return _clipCount; } }

    /// <summary>
    /// Feeds this history from a processor, on its own threads, so clip numbers match the clips it creates.
    /// Run the returned action to detach, after the processor's final flush (which can still discard a clip).
    /// </summary>
    public Action Follow(AudioDspProcessor dsp)
    {
        // Meter events are raised outside the processor's lock; without this, a split from another thread
        // could land between reading the state and storing it, and open a clip that doesn't exist
        var gate = new object();
        void OnMeter(object? sender, MeterEventArgs e)
        {
            lock (gate) Add(e.Dbfs, e.DurationMs, dsp.State != DspState.Idle);
        }
        void OnState(object? sender, DspStateEventArgs e)
        {
            if (e.State != DspState.Idle) return;
            lock (gate)
            {
                // The processor takes its number back when it throws a clip away
                if (dsp.CurrentClipIndex < ClipCount) DiscardClip();
                else Cut();
            }
        }

        dsp.MeterUpdated += OnMeter;
        dsp.StateChanged += OnState;
        return () =>
        {
            dsp.MeterUpdated -= OnMeter;
            dsp.StateChanged -= OnState;
        };
    }

    public void Add(float rmsDbfs, int durationMs, bool inClip)
    {
        if (float.IsNaN(rmsDbfs)) rmsDbfs = FloorDb;

        lock (_lock)
        {
            if (inClip && !_open) _clipCount++;
            _open = inClip;
            int clip = inClip ? _clipCount : 0;

            int remaining = Math.Min(durationMs, Capacity * SliceMs);
            while (remaining > 0)
            {
                if (_total == 0 || _fillMs == SliceMs)
                {
                    _slices[_total % Capacity] = new LevelSlice(FloorDb, 0);
                    _total++;
                    _fillMs = 0;
                }

                int take = Math.Min(SliceMs - _fillMs, remaining);
                ref LevelSlice slice = ref _slices[(_total - 1) % Capacity];
                // A slice shared by two states keeps the loudest level and the newest clip number
                slice = new LevelSlice(Math.Max(slice.Db, rmsDbfs), clip > 0 ? clip : slice.Clip);
                _fillMs += take;
                remaining -= take;
            }
            _version++;
        }
    }

    /// <summary>Ends the current clip: the next in-clip audio gets a new number. Safe to call when none is open.</summary>
    public void Cut()
    {
        lock (_lock)
        {
            _open = false;
            _version++;
        }
    }

    /// <summary>The latest clip was thrown away (too short): unmarks it and reuses its number.</summary>
    public void DiscardClip()
    {
        lock (_lock)
        {
            if (_clipCount == 0) return;
            for (int i = 0; i < _slices.Length; i++)
            {
                if (_slices[i].Clip == _clipCount) _slices[i] = _slices[i] with { Clip = 0 };
            }
            _clipCount--;
            _open = false;
            _version++;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_slices);
            _total = 0;
            _fillMs = 0;
            _clipCount = 0;
            _open = false;
            _version++;
        }
    }

    /// <summary>Copies the newest slices that fit into <paramref name="destination"/>, oldest first.</summary>
    public LevelSnapshot CopyTo(Span<LevelSlice> destination)
    {
        lock (_lock)
        {
            int count = (int)Math.Min(Math.Min(_total, Capacity), destination.Length);
            long first = _total - count;
            for (int i = 0; i < count; i++) destination[i] = _slices[(first + i) % Capacity];
            return new LevelSnapshot(count, first, _open ? _clipCount : 0);
        }
    }
}
