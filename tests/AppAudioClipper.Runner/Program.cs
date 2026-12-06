using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Models;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper.Runner;

class Program
{
    static int _passed = 0;
    static int _failed = 0;

    [STAThread]
    static int Main()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("=================================================");
        Console.WriteLine("    AppAudioClipper Automated Verification Suite ");
        Console.WriteLine("=================================================");
        Console.ResetColor();

        TestWpfInstantiation();
        TestSignalMath();
        TestPreRollRingBuffer();
        TestWavWriterAndTruncation();
        TestDspStateMachineAndSplitting();
        TestShortClipDiscard();
        TestBatchExporterAndSanitization();
        TestPreRollDoesNotDuplicateTrigger();
        TestLiveProcessLoopbackCapture();

        Console.WriteLine();
        Console.WriteLine("=================================================");
        if (_failed == 0)
        {
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"ALL TESTS PASSED: {_passed} passed, 0 failed.");
        }
        else
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"TESTS FAILED: {_passed} passed, {_failed} failed.");
        }
        Console.ResetColor();
        Console.WriteLine("=================================================");

        return _failed == 0 ? 0 : 1;
    }

    static void Assert(bool condition, string testName, string details = "")
    {
        if (condition)
        {
            _passed++;
            Console.ForegroundColor = ConsoleColor.Green;
            Console.Write("  [PASS] ");
            Console.ResetColor();
            Console.WriteLine(testName);
        }
        else
        {
            _failed++;
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Write("  [FAIL] ");
            Console.ResetColor();
            Console.WriteLine($"{testName} - {details}");
        }
    }

    static void TestWpfInstantiation()
    {
        Console.WriteLine("\n[0] Testing ProcessEnumerator and WPF App...");
        try
        {
            Console.WriteLine("Enumerating processes...");
            var procs = ProcessEnumerator.EnumerateProcesses();
            Console.WriteLine($"Found {procs.Count} processes.");

            Console.WriteLine("Instantiating App...");
            var app = new App();
            Console.WriteLine("Calling app.InitializeComponent()...");
            app.InitializeComponent();
            Console.WriteLine("app.InitializeComponent() passed.");

            Console.WriteLine("Instantiating MainWindow...");
            var window = new MainWindow();
            // The runner must never scan (or delete) recoverable sessions
            typeof(MainWindow).GetField("_recoveryChecked",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(window, true);
            Console.WriteLine("Calling window.Show()...");
            window.Show();
            Assert(window.IsVisible, "Main window shows");
            TestReviewWorkflow((ViewModels.MainViewModel)window.DataContext);
            new AboutWindow().Close();
            window.Close();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"WPF/MainWindow FAILED: {ex.GetType().Name}: {ex.Message}");
            if (ex.InnerException != null)
            {
                Console.WriteLine($"INNER: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
            }
            Console.WriteLine(ex.StackTrace);
            Console.ResetColor();
            Assert(false, "WPF window and review workflow", ex.Message);
        }
    }

    static void TestReviewWorkflow(ViewModels.MainViewModel vm)
    {
        string dir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_Review");
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        try
        {
            var add = typeof(ViewModels.MainViewModel).GetMethod("AddClipViewModel",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            for (int i = 1; i <= 2; i++)
            {
                string path = Path.Combine(dir, $"raw_clip_{i:D4}.wav");
                using (var w = new WavFileWriter(path, 48000, 2, 24))
                {
                    w.WriteSamples(Enumerable.Repeat(0.25f, 96000).ToArray(), 0, 96000);
                }
                add.Invoke(vm, new object[] { ClipRecovery.TryLoadClip(path)! });
            }
            vm.ClipCount = vm.Clips.Count;

            vm.DeselectAll();
            Assert(vm.UnexportedCount == 2, "Unticked clips still count as unexported");
            vm.SelectAll();

            vm.IsSessionActive = true;
            vm.ShowReview();
            Assert(vm.IsSessionActive && !vm.IsReviewing, "Review tab never ends a recording");
            vm.IsSessionActive = false;

            vm.IsReviewing = true;
            string first = vm.Clips[0].TempFilePath;
            vm.Clips[0].Delete();
            Assert(vm.Clips.Count == 1 && File.Exists(first), "Delete keeps the audio for undo");
            vm.Undo();
            Assert(vm.Clips.Count == 2 && vm.Clips[0].TempFilePath == first, "Undo restores the deleted clip in place");

            vm.PrefixText = "VO";
            string before = vm.Clips[1].CustomName;
            vm.ApplyPrefix();
            vm.Undo();
            Assert(vm.Clips[1].CustomName == before, "Undo restores names after a bulk rename");

            vm.Clips[0].CursorFraction = 0.5;
            vm.Clips[0].Edit(ViewModels.ClipEdit.Split);
            Assert(vm.Clips.Count == 3 && vm.Clips[0].DurationMs == 500, "Split at playhead makes two clips");
            vm.Clips[0].Edit(ViewModels.ClipEdit.MergeWithNext);
            Assert(vm.Clips.Count == 2 && vm.Clips[0].DurationMs == 1000, "Merge joins them again");
            vm.Clips[0].CursorFraction = 0.25;
            vm.Clips[0].Edit(ViewModels.ClipEdit.TrimStart);
            Assert(vm.Clips[0].DurationMs == 750, "Trim start removes audio before the playhead");
            vm.Undo();
            vm.Undo();
            vm.Undo();
            Assert(vm.Clips.Count == 2 && vm.Clips[0].TempFilePath == first, "Undo walks back through every edit");
            Assert(ClipRecovery.LoadClips(dir).Count == 2, "Crash recovery sees only the clips still in the list");

            vm.Clips[0].TrimToRange(250, 750);
            Assert(vm.Clips.Count == 2 && vm.Clips[0].DurationMs == 500, "Range trim cuts both ends");
            vm.Undo();
            Assert(vm.Clips[0].TempFilePath == first && !vm.CanUndo, "Range trim is a single undo step");
            vm.Clips[0].TrimToRange(0, vm.Clips[0].DurationMs + 1);
            Assert(vm.Clips[0].TempFilePath == first && !vm.CanUndo, "Range trim of the whole clip does nothing");

            TestSelection(vm);
        }
        finally
        {
            foreach (var clip in vm.Clips) clip.Release();
            vm.Clips.Clear();
            vm.ClipCount = 0;
            vm.IsReviewing = false;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>The editor follows SelectedClip, so it must never be left on a clip that isn't in the list.</summary>
    static void TestSelection(ViewModels.MainViewModel vm)
    {
        bool Selected(ViewModels.CapturedClipViewModel clip) =>
            vm.SelectedClip == clip && clip.IsSelected && vm.Clips.Count(c => c.IsSelected) == 1;

        vm.IsReviewing = false;
        vm.SelectedClip = null;
        vm.IsReviewing = true;
        var a = vm.Clips[0];
        var b = vm.Clips[1];
        Assert(Selected(a), "Opening Review selects the first clip");

        a.IsPlaying = true;
        vm.SelectedClip = b;
        Assert(!a.IsPlaying && Selected(b), "Selecting another clip stops the old one");
        b.IsPlaying = true;
        vm.ReturnToDashboard();
        Assert(!b.IsPlaying, "Leaving Review stops playback");
        vm.ShowReview();

        vm.SelectedClip = a;
        a.Delete();
        Assert(Selected(b), "Deleting the selected clip selects its neighbour");
        vm.Undo();
        Assert(Selected(a), "Undoing a delete selects the restored clip");
        b.Delete();
        Assert(Selected(a), "Deleting another clip keeps the selection");
        vm.Undo();

        vm.SelectedClip = a;
        a.CursorFraction = 0.5;
        a.Edit(ViewModels.ClipEdit.Split);
        var piece = vm.Clips[0];
        Assert(piece != a && Selected(piece), "Split selects the first new piece");
        piece.Edit(ViewModels.ClipEdit.MergeWithNext);
        var merged = vm.Clips[0];
        Assert(merged != piece && Selected(merged), "Merge selects the merged clip");
        vm.Undo();
        Assert(Selected(piece), "Undoing a merge selects the first restored piece");
        vm.Undo();
        Assert(Selected(a), "Undoing a split selects the original");
        a.TrimToRange(250, 750);
        Assert(vm.Clips[0] != a && Selected(vm.Clips[0]), "Trim selects the trimmed clip");
        vm.Undo();
        Assert(Selected(a), "Undoing a trim selects the original");

        b.Delete();
        a.Delete();
        Assert(vm.SelectedClip == null, "Deleting every clip clears the selection");
        Assert(!vm.HasTickedClips && vm.ExportButtonText == "Export clips", "Export button is off with nothing to export");
        vm.Undo();
        vm.Undo();
        Assert(vm.SelectedClip != null && vm.Clips.Contains(vm.SelectedClip), "Undo after that selects a listed clip");
        Assert(vm.ExportButtonText == "Export 2 clips", "Export button counts ticked clips", vm.ExportButtonText);
        vm.Clips[0].SelectedForExport = false;
        Assert(vm.ExportButtonText == "Export 1 clip", "Export button follows the ticks", vm.ExportButtonText);
        vm.Clips[0].SelectedForExport = true;

        var (threshold, gap, songs) = (vm.SilenceThresholdDb, vm.MaxSilenceDurationSeconds, vm.UseTrackDetection);
        vm.ApplyPreset("Voice");
        Assert(vm.IsVoicePreset && !vm.IsMusicPreset, "Voice preset shows as active");
        vm.ApplyPreset("Music");
        Assert(vm.IsMusicPreset && !vm.IsVoicePreset, "Music preset shows as active");
        vm.SilenceThresholdDb -= 3;
        Assert(!vm.IsMusicPreset && !vm.IsVoicePreset, "A hand-changed value leaves no preset active");
        (vm.SilenceThresholdDb, vm.MaxSilenceDurationSeconds, vm.UseTrackDetection) = (threshold, gap, songs);
    }

    static void TestSignalMath()
    {
        Console.WriteLine("\n[1] Testing Signal Math (RMS & dBFS)...");

        // Silence test
        float[] silence = new float[1024];
        var silenceLevels = AudioDspProcessor.CalculateLevels(silence, 0, silence.Length);
        Assert(silenceLevels.Rms == 0f, "Silence RMS is 0");
        Assert(silenceLevels.Dbfs <= -90.0f, "Silence dBFS is below -90 dBFS", $"Actual: {silenceLevels.Dbfs}");

        // Full scale sine wave (peak = 1.0, theoretical RMS = 1/sqrt(2) ≈ 0.7071 => -3.01 dBFS)
        float[] sine = new float[4800];
        for (int i = 0; i < sine.Length; i++)
        {
            sine[i] = MathF.Sin(2 * MathF.PI * 440 * i / 48000.0f);
        }
        var sineLevels = AudioDspProcessor.CalculateLevels(sine, 0, sine.Length);
        Assert(Math.Abs(sineLevels.Dbfs - (-3.01f)) < 0.2f, "Full-scale 440Hz Sine dBFS ≈ -3.01 dBFS", $"Actual: {sineLevels.Dbfs:F2}");
        Assert(Math.Abs(sineLevels.PeakDb - 0.0f) < 0.1f, "Full-scale Sine Peak ≈ 0.0 dBFS", $"Actual: {sineLevels.PeakDb:F2}");

        // Half scale sine wave (amplitude 0.5, theoretical dBFS ≈ -9.03 dBFS)
        float[] halfSine = sine.Select(s => s * 0.5f).ToArray();
        var halfLevels = AudioDspProcessor.CalculateLevels(halfSine, 0, halfSine.Length);
        Assert(Math.Abs(halfLevels.Dbfs - (-9.03f)) < 0.2f, "Half-scale Sine dBFS ≈ -9.03 dBFS", $"Actual: {halfLevels.Dbfs:F2}");
    }

    static void TestPreRollRingBuffer()
    {
        Console.WriteLine("\n[2] Testing PreRollRingBuffer...");

        // Sample rate 1000, 1 channel, 100ms duration => 100 samples capacity
        var ring = new PreRollRingBuffer(1000, 1, 100);
        Assert(ring.Capacity == 100, "Ring buffer capacity is 100 samples");

        // Push 50 samples
        float[] first50 = Enumerable.Range(0, 50).Select(i => (float)i).ToArray();
        ring.Push(first50, 0, 50);
        Assert(ring.Count == 50, "Ring buffer count is 50 after pushing 50 samples");

        // Push another 70 samples (total 120, capacity 100) -> should keep newest 100 samples (from 20 to 119)
        float[] next70 = Enumerable.Range(50, 70).Select(i => (float)i).ToArray();
        ring.Push(next70, 0, 70);
        Assert(ring.Count == 100, "Ring buffer count is clamped to capacity (100)");

        var flushed = ring.Flush();
        Assert(flushed.Length == 100, "Flushed sample count is 100");
        Assert(flushed[0] == 20.0f, "Oldest retained sample is 20.0f", $"Actual: {flushed[0]}");
        Assert(flushed[99] == 119.0f, "Newest sample is 119.0f", $"Actual: {flushed[99]}");
        Assert(ring.Count == 0, "Ring buffer count is 0 after flush");
    }

    static void TestWavWriterAndTruncation()
    {
        Console.WriteLine("\n[3] Testing WavFileWriter & RIFF Header Truncation...");

        string testWav = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test", "test_clip.wav");
        if (File.Exists(testWav)) File.Delete(testWav);

        int sampleRate = 48000;
        int channels = 2;
        int oneSecondSamples = sampleRate * channels; // 96,000 samples

        using (var writer = new WavFileWriter(testWav, sampleRate, channels))
        {
            float[] oneSec = new float[oneSecondSamples];
            for (int i = 0; i < oneSec.Length; i++)
            {
                oneSec[i] = 0.5f;
            }
            // Write 3 seconds total
            writer.WriteSamples(oneSec, 0, oneSec.Length);
            writer.WriteSamples(oneSec, 0, oneSec.Length);
            writer.WriteSamples(oneSec, 0, oneSec.Length);

            Assert(writer.TotalSamplesWritten == oneSecondSamples * 3, "Total samples written is 3 seconds");

            // Truncate 1 second (1800ms tail silence simulation)
            writer.TruncateTail(oneSecondSamples);
            Assert(writer.TotalSamplesWritten == oneSecondSamples * 2, "Total samples after truncation is 2 seconds");
            Assert(writer.DurationMs == 2000, "Duration after truncation is 2000ms");

            var peaks = writer.GenerateWaveformPeaks(64);
            Assert(peaks.Length == 64, "Generated 64 waveform peak points");
            Assert(peaks[0] > 0.95f, "Waveform is normalised so the loudest slice reaches full height");
        }

        // Verify RIFF header on disk
        using (var fs = new FileStream(testWav, FileMode.Open, FileAccess.Read))
        using (var br = new BinaryReader(fs))
        {
            string riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            uint chunkSize = br.ReadUInt32();
            string wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            string fmt = Encoding.ASCII.GetString(br.ReadBytes(4));
            uint subchunk1Size = br.ReadUInt32();
            ushort audioFormat = br.ReadUInt16();
            ushort numChannels = br.ReadUInt16();
            uint sampleRateRead = br.ReadUInt32();
            uint byteRate = br.ReadUInt32();
            ushort blockAlign = br.ReadUInt16();
            ushort bitsPerSample = br.ReadUInt16();
            string data = Encoding.ASCII.GetString(br.ReadBytes(4));
            uint subchunk2Size = br.ReadUInt32();

            Assert(riff == "RIFF", "Header RIFF signature valid");
            Assert(wave == "WAVE", "Header WAVE format valid");
            Assert(fmt == "fmt ", "Header fmt subchunk valid");
            Assert(audioFormat == 1, "Header audio format is PCM (1)");
            Assert(numChannels == 2, "Header channel count is 2");
            Assert(sampleRateRead == 48000, "Header sample rate is 48000");
            Assert(bitsPerSample == 16, "Header bits per sample is 16");
            Assert(data == "data", "Header data subchunk valid");

            long expectedDataBytes = oneSecondSamples * 2 * 2; // 2 seconds * 2 bytes/sample
            Assert(subchunk2Size == expectedDataBytes, "Subchunk2Size matches truncated 2-second data size", $"Expected {expectedDataBytes}, Actual {subchunk2Size}");
            Assert(chunkSize == 36 + expectedDataBytes, "ChunkSize matches 36 + data size");
            Assert(fs.Length == 44 + expectedDataBytes, "Physical file length matches exactly 44 + data size");
        }

        File.Delete(testWav);
    }

    static void TestDspStateMachineAndSplitting()
    {
        Console.WriteLine("\n[4] Testing DSP State Machine & Silence Splitting...");

        string sessionDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_Session");
        if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, true);

        int sampleRate = 48000;
        int channels = 2;
        var processor = new AudioDspProcessor(sessionDir, sampleRate, channels)
        {
            SilenceThresholdDb = -45.0f,
            MaxSilenceDurationMs = 2000,
            PreRollDurationMs = 200,
            TailKeepDurationMs = 200,
            MinClipDurationMs = 300
        };

        var createdClips = new List<CapturedClip>();
        processor.ClipCreated += (s, clip) => createdClips.Add(clip);

        int chunkFrames = 960; // 20ms chunk at 48kHz
        int chunkSize = chunkFrames * channels;
        float[] loudChunk = new float[chunkSize];
        for (int i = 0; i < chunkSize; i++) loudChunk[i] = 0.5f; // ~ -6 dBFS

        float[] quietChunk = new float[chunkSize]; // silence (-96 dBFS)

        // Feed 10 quiet chunks (200ms) in IDLE
        for (int i = 0; i < 10; i++)
        {
            processor.ProcessChunk(quietChunk, 0, chunkSize, sampleRate, channels);
        }
        Assert(processor.State == DspState.Idle, "Processor remains in IDLE during silence");
        Assert(createdClips.Count == 0, "No clips created while idle");

        // Feed 50 loud chunks (1000ms = 1.0 second of audio)
        for (int i = 0; i < 50; i++)
        {
            processor.ProcessChunk(loudChunk, 0, chunkSize, sampleRate, channels);
        }
        Assert(processor.State == DspState.Recording, "Processor transitions to RECORDING on audio");

        // Feed 1 quiet chunk -> should transition to SILENCE_WATCH
        processor.ProcessChunk(quietChunk, 0, chunkSize, sampleRate, channels);
        Assert(processor.State == DspState.SilenceWatch, "Processor transitions to SILENCE_WATCH on silence");

        // Feed 99 more quiet chunks (total 100 chunks = 2000ms of silence)
        for (int i = 0; i < 99; i++)
        {
            processor.ProcessChunk(quietChunk, 0, chunkSize, sampleRate, channels);
        }

        // At 2000ms, it should split, trim 1800ms tail, finalize clip, and return to IDLE!
        Assert(processor.State == DspState.Idle, "Processor returns to IDLE after 2000ms silence gap");
        Assert(createdClips.Count == 1, "Exactly 1 clip created upon silence gap");

        var clip1 = createdClips[0];
        Assert(File.Exists(clip1.TempFilePath), "Temporary WAV file exists on disk");
        // Audio was: 200ms pre-roll + 1000ms audio + 200ms tail kept = ~1400ms duration
        Assert(Math.Abs(clip1.DurationMs - 1400) <= 60, "Clip duration is ~1400ms (pre-roll + audio + tail kept)", $"Actual: {clip1.DurationMs}ms");

        processor.Dispose();
        Directory.Delete(sessionDir, true);
    }

    static void TestShortClipDiscard()
    {
        Console.WriteLine("\n[5] Testing Discarding Micro-clicks (< 300ms)...");

        string sessionDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_Short");
        if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, true);

        var processor = new AudioDspProcessor(sessionDir, 48000, 2)
        {
            SilenceThresholdDb = -45.0f,
            MaxSilenceDurationMs = 500,
            PreRollDurationMs = 50,
            TailKeepDurationMs = 50,
            MinClipDurationMs = 300
        };

        var createdClips = new List<CapturedClip>();
        processor.ClipCreated += (s, clip) => createdClips.Add(clip);

        int chunkSize = 480 * 2; // 10ms chunk
        float[] loudChunk = new float[chunkSize];
        for (int i = 0; i < chunkSize; i++) loudChunk[i] = 0.5f;

        float[] quietChunk = new float[chunkSize];

        // Trigger with only 20ms of audio
        processor.ProcessChunk(loudChunk, 0, chunkSize, 48000, 2);
        processor.ProcessChunk(loudChunk, 0, chunkSize, 48000, 2);

        // Feed 500ms silence to trigger split
        for (int i = 0; i < 50; i++)
        {
            processor.ProcessChunk(quietChunk, 0, chunkSize, 48000, 2);
        }

        Assert(createdClips.Count == 0, "Micro-click (< 300ms) was discarded as expected");

        processor.Dispose();
        Directory.Delete(sessionDir, true);
    }

    static void TestBatchExporterAndSanitization()
    {
        Console.WriteLine("\n[6] Testing Batch Exporter & Sanitization...");

        // Name sanitization
        string dirty = " My:Awesome<Clip>\"Test\"/Slash\\Back|Pipe?Star*123.wav ";
        string clean = BatchExporter.SanitizeFileName(dirty, "Fallback");
        Assert(clean == "MyAwesomeClipTestSlashBackPipeStar123", "SanitizeFileName stripped all illegal characters", $"Clean: '{clean}'");

        string empty = "   ";
        string cleanFallback = BatchExporter.SanitizeFileName(empty, "Clip_001");
        Assert(cleanFallback == "Clip_001", "Blank name falls back to default name");

        // Export with collision resolution
        string tempDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_ExportSrc");
        string exportDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_ExportDest");
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        if (Directory.Exists(exportDir)) Directory.Delete(exportDir, true);
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(exportDir);

        string file1 = Path.Combine(tempDir, "clip1.wav");
        string file2 = Path.Combine(tempDir, "clip2.wav");
        string file3 = Path.Combine(tempDir, "clip3.wav");
        File.WriteAllText(file1, "sample wav data 1");
        File.WriteAllText(file2, "sample wav data 2");
        File.WriteAllText(file3, "sample wav data 3");

        var clips = new List<CapturedClip>
        {
            new() { TempFilePath = file1, CustomName = "LaserShot", DefaultName = "Clip_001", SelectedForExport = true },
            new() { TempFilePath = file2, CustomName = "LaserShot", DefaultName = "Clip_002", SelectedForExport = true }, // Duplicate name!
            new() { TempFilePath = file3, CustomName = "LaserShot", DefaultName = "Clip_003", SelectedForExport = true }, // Duplicate name!
        };

        var result = BatchExporter.ExportClips(clips, exportDir);
        Assert(result.ExportedCount == 3, "Exported 3 clips");
        Assert(File.Exists(Path.Combine(exportDir, "LaserShot.wav")), "First duplicate exported as LaserShot.wav");
        Assert(File.Exists(Path.Combine(exportDir, "LaserShot_1.wav")), "Second duplicate exported as LaserShot_1.wav");
        Assert(File.Exists(Path.Combine(exportDir, "LaserShot_2.wav")), "Third duplicate exported as LaserShot_2.wav");

        Directory.Delete(tempDir, true);
        Directory.Delete(exportDir, true);
    }

    static void TestPreRollDoesNotDuplicateTrigger()
    {
        Console.WriteLine("\n[7] Testing Pre-Roll Does Not Duplicate The Triggering Chunk...");

        string sessionDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_PreRoll");
        if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, true);

        var processor = new AudioDspProcessor(sessionDir, 48000, 2)
        {
            SilenceThresholdDb = -45.0f,
            MaxSilenceDurationMs = 500,
            TailKeepDurationMs = 500, // keep everything so the file holds exactly what was fed
            MinClipDurationMs = 0
        };

        var createdClips = new List<CapturedClip>();
        processor.ClipCreated += (s, clip) => createdClips.Add(clip);

        int chunkSize = 480 * 2; // 10ms
        float[] quietChunk = new float[chunkSize];
        float[] loudChunk = new float[chunkSize];
        for (int i = 0; i < chunkSize; i++) loudChunk[i] = 0.5f;

        for (int i = 0; i < 5; i++) processor.ProcessChunk(quietChunk, 0, chunkSize, 48000, 2);   // 50ms pre-roll
        for (int i = 0; i < 10; i++) processor.ProcessChunk(loudChunk, 0, chunkSize, 48000, 2);   // 100ms audio
        for (int i = 0; i < 50; i++) processor.ProcessChunk(quietChunk, 0, chunkSize, 48000, 2);  // 500ms silence

        Assert(createdClips.Count == 1, "One clip created");
        if (createdClips.Count == 1)
        {
            byte[] wav = File.ReadAllBytes(createdClips[0].TempFilePath);
            int loudSamples = 0;
            for (int i = 44; i + 1 < wav.Length; i += 2)
            {
                if (BitConverter.ToInt16(wav, i) > 8000) loudSamples++;
            }
            Assert(loudSamples == 10 * chunkSize, "Loud audio written exactly once (no duplicated trigger chunk)",
                $"Expected {10 * chunkSize} loud samples, found {loudSamples}");
        }

        processor.Dispose();
        Directory.Delete(sessionDir, true);
    }

    static void TestLiveProcessLoopbackCapture()
    {
        Console.WriteLine("\n[8] Testing Live WASAPI Process Loopback Capture (smoke test)...");

        string sessionDir = Path.Combine(Path.GetTempPath(), "AppAudioClipper_Test_Live");
        var processor = new AudioDspProcessor(sessionDir) { MeterOnly = true };
        int meterCallbacks = 0;
        processor.MeterUpdated += (s, e) => Interlocked.Increment(ref meterCallbacks);

        // Capturing our own process tree is always valid; the engine delivers (silent) packets regardless
        var capture = new ProcessLoopbackCapture((uint)Environment.ProcessId, processor);
        try
        {
            capture.StartAsync().GetAwaiter().GetResult();
            Assert(capture.IsRunning, "Process loopback capture started");
            Thread.Sleep(500);
            Assert(meterCallbacks > 0, "Audio packets flowed from WASAPI to the DSP", $"Meter callbacks: {meterCallbacks}");
        }
        catch (Exception ex)
        {
            Assert(false, "Process loopback capture started", ex.Message);
        }
        finally
        {
            capture.Dispose();
            if (Directory.Exists(sessionDir)) Directory.Delete(sessionDir, true);
        }
    }
}
