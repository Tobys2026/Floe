using System.IO;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Models;
using AppAudioClipper.Core.Services;

namespace AppAudioClipper.Tests;

public class PolishTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aac_pol_" + Guid.NewGuid().ToString("N"));

    public PolishTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string WriteClip(string name, double seconds, int bits = 24, float level = 0.25f)
    {
        string path = Path.Combine(_dir, name);
        using var w = new WavFileWriter(path, 48000, 2, bits);
        var data = new float[(int)(48000 * seconds) * 2];
        Array.Fill(data, level);
        w.WriteSamples(data, 0, data.Length);
        return path;
    }

    [Theory]
    [InlineData(250, 12000)]
    [InlineData(1000, 48000)]
    [InlineData(8L * 60 * 60 * 1000, 48000)] // eight hours asleep
    [InlineData(long.MaxValue, 48000)]
    public void InjectedSilence_IsCapped(long idleMs, int expectedFrames)
        => Assert.Equal(expectedFrames, ProcessLoopbackCapture.SilenceFrames(idleMs, 48000));

    [Fact]
    public void BrowserHelpers_AreListedOnceUnderTheMainProcess()
    {
        var names = new Dictionary<uint, string> { [1] = "explorer.exe", [10] = "chrome.exe", [11] = "chrome.exe", [12] = "chrome.exe" };
        var parents = new Dictionary<uint, uint> { [10] = 1, [11] = 10, [12] = 11 };
        var found = new[]
        {
            new AudioProcessInfo { Pid = 10, ProcessName = "chrome.exe", WindowTitle = "My tab" },
            new AudioProcessInfo { Pid = 12, ProcessName = "chrome.exe", HasActiveAudio = true },
        };

        var app = Assert.Single(ProcessEnumerator.GroupUnderRoot(found, parents, pid => names[pid]));

        Assert.Equal(10u, app.Pid);
        Assert.True(app.HasActiveAudio);
        Assert.Equal("My tab", app.WindowTitle);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(24)]
    public void Edit_CutsAndRejoins_WithoutChangingAudio(int bits)
    {
        string source = WriteClip("raw_clip_0001.wav", 2, bits);
        string first = WavEdit.NextEditPath(source);
        WavEdit.Extract(source, first, 0, 500);
        string second = WavEdit.NextEditPath(source);
        WavEdit.Extract(source, second, 500, 2001);
        string joined = WavEdit.NextEditPath(source);
        WavEdit.Concat(new[] { first, second }, joined);

        Assert.Equal(24000, WavEdit.ReadFormat(first).Frames);
        Assert.Equal(72000, WavEdit.ReadFormat(second).Frames);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(joined));
        Assert.Equal(1, ClipRecovery.TryLoadClip(joined)!.Index);
    }

    [Fact]
    public void Edit_RejectsEmptyRange()
        => Assert.Throws<InvalidOperationException>(
            () => WavEdit.Extract(WriteClip("raw_clip_0001.wav", 1), Path.Combine(_dir, "x.wav"), 500, 500));

    [Theory]
    [InlineData(0.25f)]
    [InlineData(-0.25f)]
    [InlineData(1.0f)]
    [InlineData(-1.0f)]
    public void Export16Bit_ConvertsSamplesFaithfully(float level)
    {
        string source = WriteClip("raw_clip_0001.wav", 0.1, 24, level);
        string output = Path.Combine(_dir, "out.wav");

        WavEdit.ConvertTo16Bit(source, output);

        short sample = BitConverter.ToInt16(File.ReadAllBytes(output), 44);
        Assert.InRange(sample - level * 32767, -1.5, 1.5);
        Assert.Equal(4800, WavEdit.ReadFormat(output).Frames);
    }

    [Theory]
    [InlineData(ExportFormat.Wav16, ".wav", 16)]
    [InlineData(ExportFormat.Wav24, ".wav", 24)]
    [InlineData(ExportFormat.Flac, ".flac", 24)]
    [InlineData(ExportFormat.Mp3, ".mp3", 0)]
    public async Task Export_WritesEveryFormat(ExportFormat format, string extension, int expectedBits)
    {
        string source = WriteClip("raw_clip_0001.wav", 1);
        string outDir = Path.Combine(_dir, "out");
        var clip = new CapturedClip { TempFilePath = source, DefaultName = "Clip_001", CustomName = "Band - Song" };

        var result = BatchExporter.ExportClips(new[] { clip }, outDir, format);

        Assert.Empty(result.Errors);
        string path = Path.Combine(outDir, "Band - Song" + extension);

        // Read it back with Windows' decoder: right length, and the bit depth that was asked for
        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var profile = await Windows.Media.MediaProperties.MediaEncodingProfile.CreateFromFileAsync(file);
        var properties = await file.Properties.GetMusicPropertiesAsync();
        Assert.InRange(properties.Duration.TotalSeconds, 0.9, 1.2);
        Assert.Equal(48000u, profile.Audio.SampleRate);
        if (expectedBits > 0) Assert.Equal((uint)expectedBits, profile.Audio.BitsPerSample);
    }

    [Fact]
    public async Task Export_TagsArtistAndTitle()
    {
        string source = WriteClip("raw_clip_0001.wav", 1);
        var clip = new CapturedClip { TempFilePath = source, DefaultName = "Clip_001", CustomName = "Band - Song" };
        var path = BatchExporter.ExportClips(new[] { clip }, Path.Combine(_dir, "out"), ExportFormat.Mp3).ExportedFiles[0];

        var file = await Windows.Storage.StorageFile.GetFileFromPathAsync(path);
        var tags = await file.Properties.GetMusicPropertiesAsync();

        Assert.Equal("Song", tags.Title);
        Assert.Equal("Band", tags.Artist);
    }

    [Fact]
    public void Recovery_Reads24Bit_AndSkipsDeletedClips()
    {
        WriteClip("raw_clip_0001.wav", 1);
        string deleted = WriteClip("raw_clip_0002.wav", 1);
        File.WriteAllText(ClipRecovery.DeletedMarkerPath(deleted), "");

        var clip = Assert.Single(ClipRecovery.LoadClips(_dir));

        Assert.Equal(1000, clip.DurationMs);
        Assert.InRange(clip.PeakDb, -12.1f, -12.0f);
    }

    [Fact]
    public void Cleanup_NeverResurrectsALockedClip()
    {
        string locked = WriteClip("raw_clip_0001.wav", 1);
        WriteClip("raw_clip_0002.wav", 1);

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) // like a player
        {
            BatchExporter.CleanupSessionDirectory(_dir);
        }

        Assert.Empty(ClipRecovery.LoadClips(_dir, out bool hadErrors));
        Assert.False(hadErrors); // so the next launch removes the folder
        BatchExporter.CleanupSessionDirectory(_dir);
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void SplitNow_EndsTheClip_AndTheNextSoundStartsAnother()
    {
        using var dsp = new AudioDspProcessor(_dir) { BitsPerSample = 24 };
        var clips = new List<CapturedClip>();
        dsp.ClipCreated += (_, c) => clips.Add(c);
        var loud = new float[960];
        Array.Fill(loud, 0.5f);

        for (int i = 0; i < 100; i++) dsp.ProcessChunk(loud, 0, loud.Length, 48000, 2);
        dsp.SplitNow();
        for (int i = 0; i < 100; i++) dsp.ProcessChunk(loud, 0, loud.Length, 48000, 2);
        dsp.FlushAndStop();

        Assert.Equal(2, clips.Count);
        Assert.All(clips, c => Assert.InRange(c.DurationMs, 990, 1010));
        Assert.Equal(24, WavEdit.ReadFormat(clips[0].TempFilePath).Bits);
    }
}
