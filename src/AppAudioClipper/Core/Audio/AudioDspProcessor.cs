using System;
using System.IO;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.Core.Audio;

public enum DspState
{
    Idle,
    Recording,
    SilenceWatch
}

public class DspStateEventArgs : EventArgs
{
    public DspState State { get; }
    public int ClipIndex { get; }
    public float SilenceElapsedSeconds { get; }
    /// <summary>Silence length that will end the current clip (longer while a track name is known). 0 if unknown.</summary>
    public float MaxSilenceSeconds { get; }

    public DspStateEventArgs(DspState state, int clipIndex, float silenceElapsedSeconds, float maxSilenceSeconds = 0)
    {
        State = state;
        ClipIndex = clipIndex;
        SilenceElapsedSeconds = silenceElapsedSeconds;
        MaxSilenceSeconds = maxSilenceSeconds;
    }
}

public class MeterEventArgs : EventArgs
{
    public float Dbfs { get; }
    public float PeakDb { get; }
    public float DbfsLeft { get; }
    public float DbfsRight { get; }
    public float PeakDbLeft { get; }
    public float PeakDbRight { get; }
    /// <summary>How much audio these levels cover.</summary>
    public int DurationMs { get; init; }

    public MeterEventArgs(float dbfs, float peakDb, float dbfsLeft = -96.0f, float dbfsRight = -96.0f, float peakDbLeft = -96.0f, float peakDbRight = -96.0f)
    {
        Dbfs = dbfs;
        PeakDb = peakDb;
        DbfsLeft = dbfsLeft;
        DbfsRight = dbfsRight;
        PeakDbLeft = peakDbLeft;
        PeakDbRight = peakDbRight;
    }
}

public class AudioDspProcessor : IDisposable
{
    private readonly string _sessionTempDir;
    private readonly int _sampleRate;
    private readonly int _channels;
    private PreRollRingBuffer _preRollBuffer;
    private int _preRollDurationMs = 200;
    private WavFileWriter? _activeWriter;
    private int _clipCounter;
    private DspState _state = DspState.Idle;
    private long _silenceElapsedMs;
    private long _loudMs;              // time the current clip actually spent above the threshold
    private long _msProcessed;         // total audio time seen by this processor
    private bool _activeStartedPartial;
    private string? _currentTrackName;
    private string? _activeClipTrackName;
    private bool _faulted;             // a write failed (e.g. disk full): stop writing, keep what we have
    private readonly object _lock = new();

    public float SilenceThresholdDb { get; set; } = -45.0f;
    public int MaxSilenceDurationMs { get; set; } = 2000;
    public int TailKeepDurationMs { get; set; } = 200;
    public int MinClipDurationMs { get; set; } = 300;

    /// <summary>
    /// While a track name is known, songs are separated by track changes, so plain silence must last this long
    /// (or the normal silence setting, if larger) before it ends a clip. Stops quiet passages and short pauses
    /// from chopping a song in two.
    /// </summary>
    public int TrackModeMaxSilenceMs { get; set; } = 10000;

    /// <summary>
    /// If the track changes this soon after a clip started, the clip is re-labelled instead of split:
    /// the song metadata simply arrived late, so the clip already contains the new song.
    /// </summary>
    public int TrackChangeGuardMs { get; set; } = 1500;

    /// <summary>A clip is force-split before its WAV data reaches this size (RIFF sizes are 32-bit).</summary>
    public long MaxClipBytes { get; set; } = 0xF0000000L;

    public int PreRollDurationMs
    {
        get => _preRollDurationMs;
        set
        {
            lock (_lock)
            {
                _preRollDurationMs = value;
                _preRollBuffer = new PreRollRingBuffer(_sampleRate, _channels, value);
            }
        }
    }

    /// <summary>Bit depth of the clip files (16 or 24).</summary>
    public int BitsPerSample { get; set; } = 16;

    /// <summary>When true, only level metering runs (no clip detection or WAV writing).</summary>
    public bool MeterOnly { get; set; }

    public DspState State => _state;
    public int CurrentClipIndex => _clipCounter;

    public int EffectiveMaxSilenceMs =>
        string.IsNullOrEmpty(_currentTrackName)
            ? MaxSilenceDurationMs
            : Math.Max(MaxSilenceDurationMs, TrackModeMaxSilenceMs);

    public event EventHandler<MeterEventArgs>? MeterUpdated;
    public event EventHandler<DspStateEventArgs>? StateChanged;
    public event EventHandler<CapturedClip>? ClipCreated;

    public AudioDspProcessor(string sessionTempDir, int sampleRate = 48000, int channels = 2)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        _sessionTempDir = sessionTempDir;
        if (!Directory.Exists(_sessionTempDir))
        {
            Directory.CreateDirectory(_sessionTempDir);
        }

        _preRollBuffer = new PreRollRingBuffer(sampleRate, channels, _preRollDurationMs);
    }

    /// <summary>
    /// Tells the processor which track is playing. A change while a clip is open ends that clip
    /// immediately (so gapless songs still split); the next clip is labelled with the new name.
    /// Passing null means "track info went away": nothing is split, but later clips are no longer
    /// labelled with the stale name and normal silence splitting applies again.
    /// </summary>
    public void NotifyTrackChanged(string? trackName)
    {
        lock (_lock)
        {
            if (trackName == _currentTrackName) return;
            _currentTrackName = trackName;

            if (trackName == null || MeterOnly || _faulted || _activeWriter == null) return;

            if (_activeWriter.DurationMs < TrackChangeGuardMs)
            {
                _activeClipTrackName = trackName;
                return;
            }

            int trimMs = _state == DspState.SilenceWatch
                ? (int)Math.Max(0, _silenceElapsedMs - TailKeepDurationMs)
                : 0;
            FinalizeActiveClip(_sampleRate, _channels, trimMs, partialEnd: false);
            _state = DspState.Idle;
            RaiseState();
        }
    }

    /// <summary>Ends the current clip right away; the next sound starts a new one.</summary>
    public void SplitNow()
    {
        lock (_lock)
        {
            if (_faulted || _activeWriter == null) return;

            int trimMs = _state == DspState.SilenceWatch
                ? (int)Math.Max(0, _silenceElapsedMs - TailKeepDurationMs)
                : 0;
            FinalizeActiveClip(_sampleRate, _channels, trimMs, partialEnd: false);
            _state = DspState.Idle;
            RaiseState();
        }
    }

    public static (float Rms, float Dbfs, float PeakDb) CalculateLevels(float[] samples, int offset, int count)
    {
        if (count <= 0) return (0f, -96.0f, -96.0f);

        double sumSquares = 0;
        float peak = 0f;

        for (int i = 0; i < count; i++)
        {
            float s = samples[offset + i];
            float abs = Math.Abs(s);
            if (abs > peak) peak = abs;
            sumSquares += s * s;
        }

        float rms = (float)Math.Sqrt(sumSquares / count);
        float dbfs = 20.0f * MathF.Log10(Math.Max(rms, 1e-9f));
        float peakDb = 20.0f * MathF.Log10(Math.Max(peak, 1e-9f));

        return (rms, Math.Clamp(dbfs, -96.0f, 0.0f), Math.Clamp(peakDb, -96.0f, 0.0f));
    }

    private void RaiseState(float silenceSeconds = 0)
    {
        StateChanged?.Invoke(this, new DspStateEventArgs(_state, _clipCounter, silenceSeconds, EffectiveMaxSilenceMs / 1000.0f));
    }

    public void ProcessChunk(float[] samples, int offset, int count, int sampleRate, int channels)
    {
        if (count <= 0) return;

        float dbfsCombined, peakCombined, dbfsL, dbfsR, peakDbL, peakDbR;

        if (channels >= 2)
        {
            double sumSquaresL = 0, sumSquaresR = 0;
            float peakL = 0, peakR = 0;
            for (int i = 0; i + 1 < count; i += channels)
            {
                float sl = samples[offset + i];
                float sr = samples[offset + i + 1];
                float absL = Math.Abs(sl);
                float absR = Math.Abs(sr);
                if (absL > peakL) peakL = absL;
                if (absR > peakR) peakR = absR;
                sumSquaresL += sl * sl;
                sumSquaresR += sr * sr;
            }

            int f = Math.Max(1, count / channels);
            float rmsL = (float)Math.Sqrt(sumSquaresL / f);
            float rmsR = (float)Math.Sqrt(sumSquaresR / f);
            dbfsL = Math.Clamp(20.0f * MathF.Log10(Math.Max(rmsL, 1e-9f)), -96.0f, 0.0f);
            dbfsR = Math.Clamp(20.0f * MathF.Log10(Math.Max(rmsR, 1e-9f)), -96.0f, 0.0f);
            peakDbL = Math.Clamp(20.0f * MathF.Log10(Math.Max(peakL, 1e-9f)), -96.0f, 0.0f);
            peakDbR = Math.Clamp(20.0f * MathF.Log10(Math.Max(peakR, 1e-9f)), -96.0f, 0.0f);

            float rmsCombined = MathF.Sqrt((float)((sumSquaresL + sumSquaresR) / count));
            dbfsCombined = Math.Clamp(20.0f * MathF.Log10(Math.Max(rmsCombined, 1e-9f)), -96.0f, 0.0f);
            peakCombined = Math.Max(peakDbL, peakDbR);
        }
        else
        {
            var levels = CalculateLevels(samples, offset, count);
            dbfsCombined = levels.Dbfs;
            peakCombined = levels.PeakDb;
            dbfsL = dbfsCombined;
            dbfsR = dbfsCombined;
            peakDbL = peakCombined;
            peakDbR = peakCombined;
        }

        MeterUpdated?.Invoke(this, new MeterEventArgs(dbfsCombined, peakCombined, dbfsL, dbfsR, peakDbL, peakDbR)
        {
            DurationMs = (int)((long)(count / channels) * 1000L / sampleRate)
        });

        if (MeterOnly) return;

        int frames = count / channels;
        int chunkDurationMs = (int)((long)frames * 1000L / sampleRate);
        if (chunkDurationMs <= 0) chunkDurationMs = 1;

        lock (_lock)
        {
            if (_faulted) return;

            try
            {
                RunStateMachine(samples, offset, count, sampleRate, channels, dbfsCombined, chunkDurationMs);
            }
            catch (IOException)
            {
                // Most likely the disk is full. Save the audio recorded so far as a clip (patching the header
                // only overwrites bytes already on disk), then stop processing and let the caller report it.
                _faulted = true;
                try
                {
                    FinalizeActiveClip(sampleRate, channels, 0, partialEnd: true);
                }
                catch
                {
                    try { _activeWriter?.Dispose(); } catch { }
                    _activeWriter = null; // file stays in the session folder for crash recovery
                }
                _state = DspState.Idle;
                RaiseState();
                throw;
            }
        }
    }

    private void RunStateMachine(float[] samples, int offset, int count, int sampleRate, int channels,
        float dbfsCombined, int chunkDurationMs)
    {
        bool loud = dbfsCombined >= SilenceThresholdDb;

        switch (_state)
        {
            case DspState.Idle:
                if (loud)
                {
                    // Pre-roll holds only the audio *before* this chunk; StartNewClip writes this chunk itself
                    StartNewClip(samples, offset, count, sampleRate, channels, chunkDurationMs);
                }
                else
                {
                    _preRollBuffer.Push(samples, offset, count);
                }
                break;

            case DspState.Recording:
                _activeWriter?.WriteSamples(samples, offset, count);
                if (loud)
                {
                    _loudMs += chunkDurationMs;
                }
                else
                {
                    _silenceElapsedMs = chunkDurationMs;
                    _state = DspState.SilenceWatch;
                    RaiseState(_silenceElapsedMs / 1000.0f);
                }
                break;

            case DspState.SilenceWatch:
                _activeWriter?.WriteSamples(samples, offset, count);
                if (loud)
                {
                    // Audio resumed
                    _loudMs += chunkDurationMs;
                    _silenceElapsedMs = 0;
                    _state = DspState.Recording;
                    RaiseState();
                }
                else
                {
                    _silenceElapsedMs += chunkDurationMs;
                    RaiseState(_silenceElapsedMs / 1000.0f);

                    if (_silenceElapsedMs >= EffectiveMaxSilenceMs)
                    {
                        // Finalize clip, keeping only a short natural tail of the silence
                        int trimMs = (int)Math.Max(0, _silenceElapsedMs - TailKeepDurationMs);
                        FinalizeActiveClip(sampleRate, channels, trimMs, partialEnd: false);
                        _state = DspState.Idle;
                        RaiseState();
                    }
                }
                break;
        }

        _msProcessed += chunkDurationMs;

        // WAV headers hold 32-bit sizes, so never let one file grow past the limit
        if (_activeWriter != null && _activeWriter.DataBytes >= MaxClipBytes)
        {
            FinalizeActiveClip(sampleRate, channels, 0, partialEnd: false);
            _state = DspState.Idle;
            RaiseState();
        }
    }

    private void StartNewClip(float[] triggeringSamples, int offset, int count, int sampleRate, int channels, int chunkDurationMs)
    {
        _clipCounter++;
        string clipFileName = $"raw_clip_{_clipCounter:D4}.wav";
        string clipPath = Path.Combine(_sessionTempDir, clipFileName);

        _activeWriter = new WavFileWriter(clipPath, sampleRate, channels, BitsPerSample);
        _activeClipTrackName = _currentTrackName;
        _loudMs = chunkDurationMs;
        // Sound already playing the moment the processor started means we joined mid-track
        _activeStartedPartial = _msProcessed <= 50;

        // 1. Flush pre-roll buffer
        var preRoll = _preRollBuffer.Flush();
        if (preRoll.Length > 0)
        {
            _activeWriter.WriteSamples(preRoll, 0, preRoll.Length);
        }

        // 2. Write triggering chunk
        _activeWriter.WriteSamples(triggeringSamples, offset, count);

        _state = DspState.Recording;
        _silenceElapsedMs = 0;
        RaiseState();
    }

    private void FinalizeActiveClip(int sampleRate, int channels, int trimMs, bool partialEnd)
    {
        if (_activeWriter == null) return;

        int samplesToTrim = (int)((long)sampleRate * channels * trimMs / 1000L);
        _activeWriter.TruncateTail(samplesToTrim);

        long durationMs = _activeWriter.DurationMs;
        float peakDb = _activeWriter.PeakDb;
        float[] waveform = _activeWriter.GenerateWaveformPeaks(64);
        string filePath = _activeWriter.FilePath;
        int clipIndex = _clipCounter;
        long loudMs = _loudMs;
        bool partial = _activeStartedPartial || partialEnd;
        string? trackName = _activeClipTrackName;

        _activeWriter.Close();
        _activeWriter = null;
        _preRollBuffer.Clear();

        // The file includes pre-roll and tail padding, so judge "is this a real clip" by how long the signal
        // was actually above the threshold, not by file length (otherwise a 10 ms click becomes a 410 ms clip).
        if (durationMs < MinClipDurationMs || loudMs < MinClipDurationMs)
        {
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
            }
            catch { }

            // Reuse the number so discarded blips don't leave gaps in clip numbering
            if (clipIndex == _clipCounter) _clipCounter--;
            return;
        }

        string defaultName = $"Clip_{clipIndex:D3}";
        string name = defaultName;
        if (!string.IsNullOrWhiteSpace(trackName))
        {
            name = partial ? $"{trackName} (partial)" : trackName;
        }

        var clip = new CapturedClip
        {
            Id = Guid.NewGuid(),
            Index = clipIndex,
            TempFilePath = filePath,
            DefaultName = defaultName,
            CustomName = name,
            TrackName = trackName,
            IsPartial = partial,
            DurationMs = durationMs,
            PeakDb = peakDb,
            WaveformPeaks = waveform,
            SelectedForExport = true
        };

        // Sidecar lets a crashed session be recovered with its names intact
        try { File.WriteAllText(Path.ChangeExtension(filePath, ".name"), name); } catch { }

        ClipCreated?.Invoke(this, clip);
    }

    public void FlushAndStop(int sampleRate = 48000, int channels = 2)
    {
        lock (_lock)
        {
            try
            {
                if (_activeWriter != null)
                {
                    int trimMs = 0;
                    if (_state == DspState.SilenceWatch && _silenceElapsedMs > TailKeepDurationMs)
                    {
                        trimMs = (int)(_silenceElapsedMs - TailKeepDurationMs);
                    }

                    // Stopping while sound is still playing cuts the track short
                    FinalizeActiveClip(sampleRate, channels, trimMs, partialEnd: _state == DspState.Recording);
                }
            }
            finally
            {
                if (_activeWriter != null)
                {
                    try { _activeWriter.Dispose(); } catch { }
                    _activeWriter = null;
                }
                _preRollBuffer.Clear();
                _state = DspState.Idle;
                RaiseState();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _activeWriter?.Close(); } catch { }
            _activeWriter = null;
        }
    }
}
