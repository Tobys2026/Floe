using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AppAudioClipper.Core.Interop;

namespace AppAudioClipper.Core.Audio;

public class ProcessLoopbackCapture : IDisposable
{
    private readonly uint _targetPid;
    private readonly LockFreeAudioQueue _queue;
    private readonly AudioDspProcessor _dspProcessor;
    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private AutoResetEvent? _audioEvent;
    private Thread? _producerThread;
    private Thread? _consumerThread;
    private volatile bool _isRunning;
    private bool _stopped;
    private bool _isDisposed;
    private bool _starting;
    private Task? _startTask;
    private long _discontinuities;

    // Guards the start/stop/dispose hand-off: the window can close while activation is still in flight
    private readonly object _lifecycleLock = new();

    // Process loopback clients do not implement GetMixFormat (E_NOTIMPL), so we request a fixed
    // format (32-bit float stereo) and let the audio engine convert to it (AUTOCONVERTPCM).
    private const int CaptureSampleRate = 48000;
    private const int CaptureChannels = 2;
    private const int CaptureBitsPerSample = 32;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;

    // If Windows delivers no packets for this long, the app has gone quiet: feed the DSP real-time silence
    // so silence timers keep advancing instead of freezing.
    private const int IdleSilenceInjectionMs = 250;
    private const int MaxInjectedSilenceMs = 1000;

    private readonly int _sampleRate = CaptureSampleRate;
    private readonly int _channels = CaptureChannels;

    public int SampleRate => _sampleRate;
    public int Channels => _channels;
    public bool IsRunning => _isRunning;

    /// <summary>Audio glitches so far: driver-reported discontinuities plus chunks dropped by a slow consumer.</summary>
    public long DropoutCount => Interlocked.Read(ref _discontinuities) + _queue.DroppedCount;

    public event EventHandler<Exception>? CaptureError;

    /// <summary>Raised (from the audio thread) when new dropouts are detected.</summary>
    public event EventHandler? DropoutDetected;

    public ProcessLoopbackCapture(uint targetPid, AudioDspProcessor dspProcessor)
    {
        _targetPid = targetPid;
        _dspProcessor = dspProcessor;
        _queue = new LockFreeAudioQueue(500);
    }

    public Task StartAsync()
    {
        lock (_lifecycleLock)
        {
            if (_startTask != null) return _startTask;
            if (_stopped || _isDisposed) throw new ObjectDisposedException(nameof(ProcessLoopbackCapture));
            _starting = true;

            // The process loopback IAudioClient lives in the MTA and cannot be marshalled to an STA
            // (e.g. the WPF UI thread fails with E_NOINTERFACE), so all client calls stay on MTA threads.
            _startTask = Task.Run(StartGuardedAsync);
            return _startTask;
        }
    }

    private async Task StartGuardedAsync()
    {
        try
        {
            await StartCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            bool abandoned;
            lock (_lifecycleLock)
            {
                _starting = false;
                abandoned = _isDisposed;
            }

            // Dispose() ran while we were starting and left the native resources for us to release
            if (abandoned) ReleaseNativeResources();
        }
    }

    private async Task StartCoreAsync()
    {
        // 1. Activate WASAPI Process Loopback
        var loopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            TargetProcessId = _targetPid,
            ProcessLoopbackMode = PROCESS_LOOPBACK_MODE.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
        };

        var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            ProcessLoopbackParams = loopbackParams
        };

        // The activation params must be passed wrapped in a PROPVARIANT of type VT_BLOB
        int paramsSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        IntPtr pParams = Marshal.AllocHGlobal(paramsSize);
        IntPtr pPropVariant = Marshal.AllocHGlobal(Marshal.SizeOf<PROPVARIANT>());
        try
        {
            Marshal.StructureToPtr(activationParams, pParams, false);

            var propVariant = new PROPVARIANT
            {
                vt = PROPVARIANT.VT_BLOB,
                cbSize = (uint)paramsSize,
                pBlobData = pParams
            };
            Marshal.StructureToPtr(propVariant, pPropVariant, false);

            var completionHandler = new ActivateCompletionHandler();
            NativeMethods.ActivateAudioInterfaceAsync(
                NativeMethods.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                ComGuids.IID_IAudioClient,
                pPropVariant,
                completionHandler);

            try
            {
                _audioClient = await completionHandler.Task
                    .WaitAsync(TimeSpan.FromSeconds(10))
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    "Windows did not respond to the audio capture request in time. The application may have exited or stopped using audio.");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pPropVariant);
            Marshal.FreeHGlobal(pParams);
        }

        // 2. Build the capture format (32-bit float stereo @ 48 kHz)
        var format = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_IEEE_FLOAT,
            nChannels = CaptureChannels,
            nSamplesPerSec = CaptureSampleRate,
            wBitsPerSample = CaptureBitsPerSample,
            nBlockAlign = CaptureChannels * CaptureBitsPerSample / 8,
            nAvgBytesPerSec = CaptureSampleRate * CaptureChannels * CaptureBitsPerSample / 8,
            cbSize = 0
        };

        // 3. Initialize AudioClient with loopback and event callback
        long bufferDurationHns = 10000000; // 1 second
        var sessionGuid = Guid.Empty;

        IntPtr pFormat = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEFORMATEX>());
        int hr;
        try
        {
            Marshal.StructureToPtr(format, pFormat, false);

            hr = _audioClient.Initialize(
                AUDCLNT_SHAREMODE.AUDCLNT_SHAREMODE_SHARED,
                AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_LOOPBACK |
                AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
                AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                AUDCLNT_STREAMFLAGS.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                bufferDurationHns,
                0,
                pFormat,
                ref sessionGuid);
        }
        finally
        {
            Marshal.FreeHGlobal(pFormat);
        }
        ThrowIfFailed(hr, "IAudioClient.Initialize");

        // 4. Create and set event handle
        _audioEvent = new AutoResetEvent(false);
        hr = _audioClient.SetEventHandle(_audioEvent.SafeWaitHandle.DangerousGetHandle());
        ThrowIfFailed(hr, "IAudioClient.SetEventHandle");

        // 5. Get capture client
        var iidCapture = ComGuids.IID_IAudioCaptureClient;
        hr = _audioClient.GetService(ref iidCapture, out object captureObj);
        ThrowIfFailed(hr, "IAudioClient.GetService(IAudioCaptureClient)");
        _captureClient = (IAudioCaptureClient)captureObj;

        lock (_lifecycleLock)
        {
            // Stop()/Dispose() may have been called while Windows was activating the client
            if (_stopped) throw new OperationCanceledException("Capture was stopped before it started.");

            // 6. Start audio stream
            hr = _audioClient.Start();
            ThrowIfFailed(hr, "IAudioClient.Start");

            _isRunning = true;

            // 7. Start Producer Thread (Real-Time Audio Loop)
            _producerThread = new Thread(ProducerLoop)
            {
                Name = "AppAudioClipper.Producer",
                Priority = ThreadPriority.Highest,
                IsBackground = true
            };
            _producerThread.Start();

            // 8. Start Consumer Thread (DSP & WAV Writer)
            _consumerThread = new Thread(ConsumerLoop)
            {
                Name = "AppAudioClipper.Consumer",
                Priority = ThreadPriority.AboveNormal,
                IsBackground = true
            };
            _consumerThread.Start();
        }
    }

    private void ProducerLoop()
    {
        if (_audioClient == null || _captureClient == null || _audioEvent == null) return;

        var sinceLastAudio = Stopwatch.StartNew();
        bool firstPacket = true;
        long lastReportedDropped = 0;

        try
        {
            while (_isRunning)
            {
                bool signaled = _audioEvent.WaitOne(50);
                if (!_isRunning) break;

                if (!signaled)
                {
                    InjectSilenceIfIdle(sinceLastAudio);
                    continue;
                }

                while (_isRunning)
                {
                    int hr = _captureClient.GetNextPacketSize(out uint packetSize);
                    ThrowIfFailed(hr, "IAudioCaptureClient.GetNextPacketSize");
                    if (packetSize == 0) break;

                    hr = _captureClient.GetBuffer(
                        out IntPtr pData,
                        out uint numFrames,
                        out AudioClientBufferFlags flags,
                        out _,
                        out _);

                    ThrowIfFailed(hr, "IAudioCaptureClient.GetBuffer");
                    if (hr != 0) break; // AUDCLNT_S_BUFFER_EMPTY

                    bool glitch = false;
                    try
                    {
                        // The very first packet routinely carries the discontinuity flag; don't report that as a glitch
                        if (!firstPacket && (flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                        {
                            Interlocked.Increment(ref _discontinuities);
                            glitch = true;
                        }
                        firstPacket = false;

                        int totalSamples = (int)(numFrames * _channels);
                        var chunk = _queue.RentChunk(totalSamples, _channels, _sampleRate);

                        if ((flags & AudioClientBufferFlags.Silent) != 0)
                        {
                            Array.Clear(chunk.Samples, 0, totalSamples);
                        }
                        else
                        {
                            ExtractFloatSamples(pData, chunk.Samples, totalSamples);
                        }

                        _queue.Enqueue(chunk);
                        sinceLastAudio.Restart();
                    }
                    finally
                    {
                        _captureClient.ReleaseBuffer(numFrames);
                    }

                    long dropped = _queue.DroppedCount;
                    if (dropped != lastReportedDropped)
                    {
                        lastReportedDropped = dropped;
                        glitch = true;
                    }
                    if (glitch) DropoutDetected?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch (Exception ex)
        {
            CaptureError?.Invoke(this, ex);
        }
        finally
        {
            // Stop the stream from this (MTA) thread; the client cannot be called from the UI thread.
            try
            {
                _audioClient.Stop();
            }
            catch { }
        }
    }

    /// <summary>
    /// Loopback streams can stop delivering packets entirely while the app is silent. Without data the DSP's
    /// chunk-based silence timer would freeze, so synthesise the elapsed time as silence.
    /// </summary>
    private void InjectSilenceIfIdle(Stopwatch sinceLastAudio)
    {
        long idleMs = sinceLastAudio.ElapsedMilliseconds;
        if (idleMs < IdleSilenceInjectionMs) return;

        int frames = SilenceFrames(idleMs, _sampleRate);
        int totalSamples = frames * _channels;
        var chunk = _queue.RentChunk(totalSamples, _channels, _sampleRate);
        Array.Clear(chunk.Samples, 0, totalSamples);
        _queue.Enqueue(chunk);
        sinceLastAudio.Restart();
    }

    // Capped: after sleep/resume the gap can be hours, which would be gigabytes (or overflow) in one buffer.
    public static int SilenceFrames(long idleMs, int sampleRate) =>
        (int)(Math.Min(idleMs, MaxInjectedSilenceMs) * sampleRate / 1000);

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr >= 0) return;
        var inner = Marshal.GetExceptionForHR(hr);
        throw new COMException($"{operation} failed (0x{hr:X8}): {inner?.Message}", hr);
    }

    private static unsafe void ExtractFloatSamples(IntPtr pData, float[] destination, int count)
    {
        new ReadOnlySpan<float>((void*)pData, count).CopyTo(destination);
    }

    private void ConsumerLoop()
    {
        bool dspFailed = false;
        while (_isRunning || _queue.Count > 0)
        {
            if (_queue.TryDequeue(out var chunk))
            {
                if (chunk != null)
                {
                    // After a failure (e.g. disk full) keep draining the queue but stop processing,
                    // so the error is reported once instead of once per 10 ms chunk.
                    if (!dspFailed)
                    {
                        try
                        {
                            _dspProcessor.ProcessChunk(chunk.Samples, 0, chunk.Count, chunk.SampleRate, chunk.Channels);
                        }
                        catch (Exception ex)
                        {
                            dspFailed = true;
                            CaptureError?.Invoke(this, ex);
                        }
                    }
                    _queue.ReturnChunk(chunk);
                }
            }
            else
            {
                _queue.WaitForData(20);
            }
        }
    }

    public void Stop()
    {
        bool wasRunning;
        lock (_lifecycleLock)
        {
            wasRunning = MarkStopped();
        }
        if (wasRunning) StopThreadsAndFlush();
    }

    /// <summary>Call while holding <see cref="_lifecycleLock"/>. Returns true if the capture threads were running.</summary>
    private bool MarkStopped()
    {
        if (_stopped) return false;
        _stopped = true;
        bool wasRunning = _isRunning;
        _isRunning = false;
        return wasRunning;
    }

    private void StopThreadsAndFlush()
    {
        // The producer thread stops the audio client on exit
        _audioEvent?.Set();
        _queue.Wake();
        _producerThread?.Join(2000);
        _consumerThread?.Join(3000);

        try
        {
            _dspProcessor.FlushAndStop(_sampleRate, _channels);
        }
        catch (Exception ex)
        {
            // e.g. the disk filled up; carry on so everything below still gets released
            App.Log($"Final clip flush failed: {ex}");
        }
    }

    public void Dispose()
    {
        bool wasRunning, startInFlight;
        lock (_lifecycleLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            wasRunning = MarkStopped();
            startInFlight = _starting;
        }

        if (wasRunning) StopThreadsAndFlush();

        // A start still in flight will see _stopped, bail out, and release the native resources itself
        if (!startInFlight) ReleaseNativeResources();

        _dspProcessor.Dispose();
    }

    private void ReleaseNativeResources()
    {
        // If a thread failed to exit in time, leak its resources rather than free them under its feet.
        bool producerGone = !(_producerThread?.IsAlive ?? false);
        bool consumerGone = !(_consumerThread?.IsAlive ?? false);

        try
        {
            if (producerGone)
            {
                _audioEvent?.Dispose();
                if (_captureClient != null) Marshal.ReleaseComObject(_captureClient);
                if (_audioClient != null) Marshal.ReleaseComObject(_audioClient);
                _captureClient = null;
                _audioClient = null;
            }
            if (consumerGone) _queue.Dispose();
        }
        catch { }
    }

    private class ActivateCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<IAudioClient> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<IAudioClient> Task => _tcs.Task;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out int hr, out object? punk);
                if (hr != 0 || punk == null)
                {
                    _tcs.TrySetException(Marshal.GetExceptionForHR(hr) ?? new InvalidOperationException($"Audio activation failed with code 0x{hr:X8}"));
                }
                else
                {
                    _tcs.TrySetResult((IAudioClient)punk);
                }
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
        }
    }
}
