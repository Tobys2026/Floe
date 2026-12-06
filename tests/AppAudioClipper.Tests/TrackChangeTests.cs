using System.IO;
using AppAudioClipper.Core.Audio;
using AppAudioClipper.Core.Models;

namespace AppAudioClipper.Tests;

public class TrackChangeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aac_test_" + Guid.NewGuid().ToString("N"));
    private readonly AudioDspProcessor _dsp;
    private readonly List<CapturedClip> _clips = new();

    public TrackChangeTests()
    {
        _dsp = new AudioDspProcessor(_dir);
        _dsp.ClipCreated += (_, c) => _clips.Add(c);
    }

    // 10 ms chunks of 48 kHz stereo
    private void Feed(double seconds, float level)
    {
        var chunk = new float[480 * 2];
        Array.Fill(chunk, level);
        for (int i = 0; i < (int)(seconds * 100); i++)
            _dsp.ProcessChunk(chunk, 0, chunk.Length, 48000, 2);
    }

    [Fact]
    public void GaplessTrackChange_SplitsClipAndNamesEachOne()
    {
        _dsp.NotifyTrackChanged("Artist A - Song A");
        Feed(1, 0f);                                   // silence first, so the song starts cleanly
        Feed(4, 0.3f);
        _dsp.NotifyTrackChanged("Artist B - Song B");  // no silence between songs
        Feed(4, 0.3f);
        Feed(11, 0f);                                  // long silence ends the last song
        _dsp.FlushAndStop();

        Assert.Equal(2, _clips.Count);
        Assert.Equal("Artist A - Song A", _clips[0].EffectiveName);
        Assert.Equal("Artist B - Song B", _clips[1].EffectiveName);
        Assert.False(_clips[0].IsPartial);
        Assert.InRange(_clips[0].DurationMs, 4100, 4300); // 200 ms pre-roll + 4 s
    }

    [Fact]
    public void LateMetadata_ShortlyAfterClipStart_RelabelsInsteadOfSplitting()
    {
        _dsp.NotifyTrackChanged("Old - Old Song");
        Feed(1, 0f);
        Feed(0.5, 0.3f);
        _dsp.NotifyTrackChanged("New - New Song"); // arrived 0.5 s late
        Feed(4, 0.3f);
        Feed(11, 0f);
        _dsp.FlushAndStop();

        Assert.Single(_clips);
        Assert.Equal("New - New Song", _clips[0].EffectiveName);
    }

    [Fact]
    public void TrackInfoGoingAway_DoesNotSplit_AndStopsLabellingNewClips()
    {
        _dsp.NotifyTrackChanged("Band - Song");
        Feed(1, 0f);
        Feed(3, 0.3f);
        _dsp.NotifyTrackChanged(null);   // app closed its media session mid-clip
        Feed(1, 0.3f);
        Feed(3, 0f);                     // back to normal 2 s silence splitting
        Feed(2, 0.3f);
        Feed(3, 0f);
        _dsp.FlushAndStop();

        Assert.Equal(2, _clips.Count);
        Assert.Equal("Band - Song", _clips[0].EffectiveName);
        Assert.InRange(_clips[0].DurationMs, 4100, 4500); // not cut when the info disappeared
        Assert.Equal("Clip_002", _clips[1].EffectiveName); // stale song name not reused
    }

    [Fact]
    public void NoTrackInfo_KeepsDefaultClipName()
    {
        Feed(1, 0f);
        Feed(2, 0.3f);
        Feed(3, 0f);
        _dsp.FlushAndStop();

        Assert.Equal("Clip_001", Assert.Single(_clips).EffectiveName);
    }

    [Fact]
    public void WhileTrackKnown_ShortQuietPassageDoesNotSplitTheSong()
    {
        _dsp.NotifyTrackChanged("Band - Long Song");
        Feed(1, 0f);
        Feed(3, 0.3f);
        Feed(4, 0f);      // 4 s of quiet: would split with plain silence detection (2 s)
        Feed(3, 0.3f);
        Feed(11, 0f);
        _dsp.FlushAndStop();

        Assert.Single(_clips);
        Assert.Equal("Band - Long Song", _clips[0].EffectiveName);
    }

    [Fact]
    public void JoiningMidSong_MarksFirstClipPartial()
    {
        _dsp.NotifyTrackChanged("Band - Song");
        Feed(3, 0.3f);    // audio already playing when the session starts
        Feed(11, 0f);
        _dsp.FlushAndStop();

        var clip = Assert.Single(_clips);
        Assert.True(clip.IsPartial);
        Assert.Equal("Band - Song (partial)", clip.EffectiveName);
    }

    [Fact]
    public void StoppingMidSong_MarksClipPartial()
    {
        _dsp.NotifyTrackChanged("Band - Song");
        Feed(1, 0f);
        Feed(3, 0.3f);
        _dsp.FlushAndStop(); // still playing

        Assert.True(Assert.Single(_clips).IsPartial);
    }

    [Fact]
    public void ShortBlip_IsDiscarded_AndDoesNotConsumeAClipNumber()
    {
        Feed(1, 0f);
        Feed(0.01, 0.3f);   // 10 ms click
        Feed(3, 0f);
        Feed(1, 0.3f);      // real sound
        Feed(3, 0f);
        _dsp.FlushAndStop();

        var clip = Assert.Single(_clips);
        Assert.Equal("Clip_001", clip.EffectiveName);
    }

    [Fact]
    public void SilenceTimer_UsesActualSilenceLength_WhenSettingLoweredMidSilence()
    {
        Feed(1, 0f);
        Feed(2, 0.3f);
        _dsp.MaxSilenceDurationMs = 5000;
        Feed(1.5, 0f);
        _dsp.MaxSilenceDurationMs = 500;  // user drags the slider down; elapsed silence already exceeds it
        Feed(0.1, 0f);
        _dsp.FlushAndStop();

        var clip = Assert.Single(_clips);
        Assert.InRange(clip.DurationMs, 2300, 2700); // 0.2 pre-roll + 2 s audio + 0.2 s kept tail
    }

    [Fact]
    public void OversizedClip_IsSplitBeforeWavSizeLimit()
    {
        _dsp.MaxClipBytes = 48000 * 2 * 2 * 2; // 2 seconds
        Feed(1, 0f);
        Feed(5, 0.3f);
        Feed(3, 0f);
        _dsp.FlushAndStop();

        Assert.True(_clips.Count >= 2);
    }

    public void Dispose()
    {
        _dsp.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
