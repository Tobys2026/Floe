using System.IO;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Models;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper.Tests;

public class RobustnessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aac_rob_" + Guid.NewGuid().ToString("N"));

    public RobustnessTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Theory]
    [InlineData("CON", "_CON")]
    [InlineData("nul.wav", "_nul")]
    [InlineData("Song...", "Song")]
    [InlineData("AC/DC - Back In Black", "ACDC - Back In Black")]
    [InlineData(".wav", "Fallback")]
    [InlineData("  ", "Fallback")]
    public void SanitizeFileName_HandlesWindowsEdgeCases(string input, string expected)
        => Assert.Equal(expected, BatchExporter.SanitizeFileName(input, "Fallback"));

    [Fact]
    public void SanitizeFileName_CapsLength()
        => Assert.True(BatchExporter.SanitizeFileName(new string('a', 400), "x").Length <= 120);

    [Fact]
    public void Queue_CountsDroppedChunks_WhenConsumerFallsBehind()
    {
        var q = new LockFreeAudioQueue(3);
        for (int i = 0; i < 10; i++) q.Enqueue(q.RentChunk(4, 2, 48000));

        Assert.Equal(7, q.DroppedCount);
        Assert.Equal(3, q.Count);
        Assert.True(q.TryDequeue(out _));
        Assert.Equal(2, q.Count);
    }

    [Fact]
    public void WavWriter_SanitisesNaNAndInfinity()
    {
        string path = Path.Combine(_dir, "nan.wav");
        using (var w = new WavFileWriter(path, 48000, 2))
        {
            w.WriteSamples(new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.5f }, 0, 4);
        }

        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal(0, BitConverter.ToInt16(bytes, 44));          // NaN -> silence, not a full-scale click
        Assert.Equal(0, BitConverter.ToInt16(bytes, 46));          // +Inf -> silence
        Assert.Equal(0, BitConverter.ToInt16(bytes, 48));          // -Inf -> silence
        Assert.InRange((int)BitConverter.ToInt16(bytes, 50), 16383, 16385);   // ordinary samples are untouched
    }

    [Fact]
    public void Waveform_ShowsDynamics_OnLongClips()
    {
        string path = Path.Combine(_dir, "dyn.wav");
        using var w = new WavFileWriter(path, 48000, 2);
        var quiet = new float[96000]; Array.Fill(quiet, 0.05f);
        var loud = new float[96000]; Array.Fill(loud, 0.5f);
        w.WriteSamples(quiet, 0, quiet.Length);
        w.WriteSamples(loud, 0, loud.Length);

        var peaks = w.GenerateWaveformPeaks(64);
        Assert.True(peaks[5] < 0.2f);   // quiet half stays visibly small
        Assert.True(peaks[60] > 0.95f); // loud half reaches full height
    }

    [Fact]
    public void ClipRecovery_RebuildsClipFromUnpatchedHeader_AndReadsSidecarName()
    {
        // Simulate a crash: audio on disk, header still says "0 bytes", sidecar written at finalise time
        string path = Path.Combine(_dir, "raw_clip_0002.wav");
        using (var w = new WavFileWriter(path, 48000, 2))
        {
            var one = new float[96000]; Array.Fill(one, 0.3f);
            w.WriteSamples(one, 0, one.Length);
            w.WriteSamples(one, 0, one.Length); // 2 s; Close() never called before the "crash"
            File.WriteAllText(Path.ChangeExtension(path, ".name"), "Band - Song");
            // copy while still open to get the unpatched header
            File.Copy(path, Path.Combine(_dir, "copy.tmp"), true);
        }
        File.Delete(path);
        File.Move(Path.Combine(_dir, "copy.tmp"), path);

        var clips = ClipRecovery.LoadClips(_dir);

        var clip = Assert.Single(clips);
        Assert.Equal("Band - Song", clip.CustomName);
        Assert.InRange(clip.DurationMs, 1990, 2010);
        Assert.Equal(2, clip.Index);

        // The header was patched in place, so the file now reads as a normal WAV
        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal((uint)(bytes.Length - 44), BitConverter.ToUInt32(bytes, 40));
    }

    private string WriteClip(string name, double seconds)
    {
        string path = Path.Combine(_dir, name);
        using var w = new WavFileWriter(path, 48000, 2);
        var data = new float[(int)(96000 * seconds)];
        Array.Fill(data, 0.3f);
        w.WriteSamples(data, 0, data.Length);
        return path;
    }

    [Fact]
    public void ClipRecovery_SkipsClipsThatWereAlreadyExported()
    {
        WriteClip("raw_clip_0001.wav", 1);
        string exported = WriteClip("raw_clip_0002.wav", 1);
        string exportDir = Path.Combine(_dir, "out");

        var model = new CapturedClip { TempFilePath = exported, DefaultName = "Clip_002", CustomName = "Song" };
        Assert.Equal(1, BatchExporter.ExportClips(new[] { model }, exportDir).ExportedCount);

        var clips = ClipRecovery.LoadClips(_dir, out bool hadErrors);

        Assert.False(hadErrors);
        Assert.Equal(1, Assert.Single(clips).Index);
    }

    [Fact]
    public void ClipRecovery_ReportsUnreadableFiles_InsteadOfTreatingFolderAsEmpty()
    {
        string path = WriteClip("raw_clip_0001.wav", 1);

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) // e.g. still being written
        {
            var clips = ClipRecovery.LoadClips(_dir, out bool hadErrors);

            Assert.Empty(clips);
            Assert.True(hadErrors); // caller must not delete this folder
        }
    }

    [Fact]
    public void ClipRecovery_IgnoresEmptyFiles_WithoutReportingErrors()
    {
        using (new WavFileWriter(Path.Combine(_dir, "raw_clip_0001.wav"), 48000, 2)) { } // header only

        var clips = ClipRecovery.LoadClips(_dir, out bool hadErrors);

        Assert.Empty(clips);
        Assert.False(hadErrors); // safe to clean up
    }
}
