using System.IO;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Models;
using AppAudioClipper.Core.Services;
using AppAudioClipper.ViewModels;

namespace AppAudioClipper.Tests;

public class ClipEditorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aac_edit_" + Guid.NewGuid().ToString("N"));

    public ClipEditorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>Mono, 1000 frames per second: one frame per millisecond.</summary>
    private string Write(int bits, params float[] samples)
    {
        string path = Path.Combine(_dir, "raw_clip_0001.wav");
        using var w = new WavFileWriter(path, 1000, 1, bits);
        w.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    private static float[] Levels(params float[] levels)
        => levels.SelectMany(level => Enumerable.Repeat(level, 250)).ToArray();

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    public void Peaks_KeepSignAndPosition(int bits)
    {
        var expected = new[] { 0.5f, -0.75f, 0f, 0.25f };

        var wave = WavPeaks.Read(Write(bits, Levels(expected)), 4);

        Assert.Equal(bits, wave.Format.Bits);
        Assert.Equal(4, wave.Slices.Length);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal(expected[i], wave.Slices[i].Min, 3);
            Assert.Equal(expected[i], wave.Slices[i].Max, 3);
            Assert.Equal(Math.Abs(expected[i]), wave.Slices[i].Rms, 3);
        }
        Assert.Equal(0.75f, wave.Peak, 3);
    }

    [Fact]
    public void Peaks_CoverEveryFrame_AcrossReadBuffers()
    {
        var samples = new float[100_003]; // several 64 KB reads, not divisible by the slice count
        samples[^1] = -1f;

        var wave = WavPeaks.Read(Write(24, samples), 4000);

        Assert.Equal(4000, wave.Slices.Length);
        Assert.Equal(-1f, wave.Slices[^1].Min, 3);
        Assert.Equal(1f, wave.Peak, 3);
    }

    [Fact]
    public void Peaks_ShortClipGivesOneSlicePerFrame_AndEmptyGivesNone()
    {
        Assert.Equal(3, WavPeaks.Read(Write(16, 0.1f, 0.2f, 0.3f), 4000).Slices.Length);
        Assert.Empty(WavPeaks.Read(Write(16), 4000).Slices);
    }

    [Fact]
    public void Peaks_CanBeCancelled_AndLeaveTheFileDeletable()
    {
        string path = Write(24, Levels(0.5f));

        Assert.Throws<OperationCanceledException>(() => WavPeaks.Read(path, 100, new CancellationToken(true)));
        WavPeaks.Read(path, 100);
        File.Delete(path);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void RangeTrim_RequestsOneEdit_ThatKeepsExactlyThatRange()
    {
        string source = Write(24, Levels(0.1f, 0.2f, 0.3f, 0.4f));
        var clip = new CapturedClipViewModel(new CapturedClip { TempFilePath = source, DurationMs = 1000 });
        var requested = new List<ClipEdit>();
        clip.EditRequested += (_, edit) => requested.Add(edit);

        clip.TrimToRange(250, 750);
        string output = Path.Combine(_dir, "range.wav");
        WavEdit.Extract(source, output, clip.TrimRange.FromMs, clip.TrimRange.ToMs);

        Assert.Equal(new[] { ClipEdit.TrimToRange }, requested);
        var wave = WavPeaks.Read(output, 2);
        Assert.Equal(500, wave.Format.Frames);
        Assert.Equal(0.2f, wave.Slices[0].Max, 3);
        Assert.Equal(0.3f, wave.Slices[1].Min, 3);
    }
}
