using System.IO;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Services;
using AppAudioClipper.ViewModels;

namespace AppAudioClipper.Tests;

public class ReviewFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aac_rev_" + Guid.NewGuid().ToString("N"));

    public ReviewFixTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string WriteClip()
    {
        string path = Path.Combine(_dir, "raw_clip_0001.wav");
        using var w = new WavFileWriter(path, 1000, 1, 24);
        w.WriteSamples(new float[1000], 0, 1000);
        return path;
    }

    private string Cut(string source, long from, long to)
    {
        string path = WavEdit.NextEditPath(source);
        WavEdit.Extract(source, path, from, to);
        return path;
    }

    private static void Delete(string path) => File.WriteAllText(ClipRecovery.DeletedMarkerPath(path), "");

    [Fact]
    public void Recovery_KeepsOrder_WhenAnEarlierPieceIsSplitAgain()
    {
        string source = WriteClip();
        string first = Cut(source, 0, 600), second = Cut(source, 600, 1000);
        string a = Cut(first, 0, 100), b = Cut(first, 100, 600);
        Delete(source);
        Delete(first);

        Assert.Equal(new[] { a, b, second }, ClipRecovery.LoadClips(_dir).Select(c => c.TempFilePath));
    }

    [Fact]
    public void Rename_SurvivesACrash()
    {
        var clip = new CapturedClipViewModel(ClipRecovery.TryLoadClip(WriteClip())!);

        clip.CustomName = "My take";

        Assert.Equal("My take", Assert.Single(ClipRecovery.LoadClips(_dir)).CustomName);
    }

    [Theory]
    [InlineData(0.995, 7_200_000, 7_164_000)] // 36 s before the end of a two-hour clip
    [InlineData(1.0, 7_200_000, 0)]
    [InlineData(0.5, 1000, 500)]
    public void Playback_StartsAtThePlayhead_UnlessItIsAtTheEnd(double cursor, long duration, double expected)
        => Assert.Equal(expected, CapturedClipViewModel.PlayStartMs(cursor, duration), 3);
}
