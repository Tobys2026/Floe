using AppAudioClipper.Core.Audio;

namespace AppAudioClipper.Tests;

public class LevelHistoryTests
{
    private static (LevelSlice[] Slices, LevelSnapshot Snap) Read(LevelHistory h)
    {
        var buffer = new LevelSlice[LevelHistory.Capacity];
        var snap = h.CopyTo(buffer);
        return (buffer[..snap.Count], snap);
    }

    private static int[] Clips(LevelHistory h) => Read(h).Slices.Select(s => s.Clip).ToArray();

    [Fact]
    public void ShortCalls_ShareASlice_KeepingTheLoudest()
    {
        var h = new LevelHistory();
        foreach (float db in new[] { -50f, -10f, -40f, -50f, -50f, -30f }) h.Add(db, 10, false);

        var slices = Read(h).Slices;
        Assert.Equal(new[] { -10f, -30f }, slices.Select(s => s.Db));
    }

    [Fact]
    public void LongCall_FillsEverySliceItSpans()
    {
        var h = new LevelHistory();
        h.Add(-96, 1000, false);
        Assert.Equal(1000 / LevelHistory.SliceMs, h.Count);
    }

    [Fact]
    public void History_IsBounded_AndKeepsTheNewest()
    {
        var h = new LevelHistory();
        for (int i = 0; i < 70; i++) h.Add(i < 69 ? -50 : -5, 1000, false);

        var (slices, snap) = Read(h);
        Assert.Equal(LevelHistory.Capacity, slices.Length);
        Assert.Equal(70 * 20 - LevelHistory.Capacity, snap.FirstIndex);
        Assert.Equal(-5, slices[^1].Db);

        var small = new LevelSlice[3];
        Assert.Equal(new LevelSnapshot(3, 70 * 20 - 3, 0), h.CopyTo(small));
    }

    [Fact]
    public void ClipsAreNumbered_FromInClipTransitions()
    {
        var h = new LevelHistory();
        h.Add(-60, 50, false);
        h.Add(-10, 100, true);
        h.Add(-60, 50, false);
        h.Add(-10, 50, true);

        Assert.Equal(new[] { 0, 1, 1, 0, 2 }, Clips(h));
        Assert.Equal(2, h.ClipCount);
        Assert.Equal(2, Read(h).Snap.OpenClip);
    }

    [Fact]
    public void Cut_StartsANewClip_WithoutASilentGap()
    {
        var h = new LevelHistory();
        h.Add(-10, 50, true);
        h.Cut();
        h.Cut();
        Assert.Equal(0, Read(h).Snap.OpenClip);
        h.Add(-10, 50, true);

        Assert.Equal(new[] { 1, 2 }, Clips(h));
    }

    [Fact]
    public void GapShorterThanASlice_StillSeparatesClips()
    {
        var h = new LevelHistory();
        h.Add(-10, 50, true);
        h.Add(-10, 10, false);
        h.Add(-10, 40, true);

        Assert.Equal(new[] { 1, 2 }, Clips(h));
    }

    [Fact]
    public void DiscardClip_UnmarksIt_AndReusesTheNumber()
    {
        var h = new LevelHistory();
        h.Add(-10, 50, true);
        h.Add(-60, 50, false);
        h.Add(-10, 50, true);
        h.DiscardClip();
        h.Add(-60, 50, false);
        h.Add(-10, 50, true);

        Assert.Equal(new[] { 1, 0, 0, 0, 2 }, Clips(h));
    }

    [Fact]
    public void Clear_ResetsEverything_AndBumpsVersion()
    {
        var h = new LevelHistory();
        h.Add(-10, 200, true);
        long before = h.Version;
        h.Clear();

        Assert.Equal(0, h.Count);
        Assert.Equal(0, h.ClipCount);
        Assert.True(h.Version > before);
        h.Add(-10, 50, true);
        Assert.Equal(new[] { 1 }, Clips(h));
    }

    [Fact]
    public void Follow_KeepsTheSameClipCountAsTheProcessor_AcrossEveryKindOfSplit()
    {
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aac_follow_" + Guid.NewGuid().ToString("N"));
        try
        {
            var h = new LevelHistory();
            var dsp = new AudioDspProcessor(dir) { MaxSilenceDurationMs = 500 };
            int created = 0;
            dsp.ClipCreated += (_, _) => created++;
            var detach = h.Follow(dsp);

            var loud = Enumerable.Repeat(0.5f, 960).ToArray(); // 10 ms
            var quiet = new float[960];
            void Feed(float[] chunk, int ms)
            {
                for (int t = 0; t < ms; t += 10) dsp.ProcessChunk(chunk, 0, chunk.Length, 48000, 2);
            }
            void Same(int expected) => Assert.Equal((expected, expected), (created, h.ClipCount));

            Feed(loud, 1000); Feed(quiet, 700);             // silence split
            Same(1);
            Feed(loud, 50); Feed(quiet, 700);               // blip, thrown away
            Same(1);
            Feed(loud, 1000); dsp.SplitNow();               // split by hand while sound goes on
            Same(2);
            dsp.NotifyTrackChanged("one");
            Feed(loud, 2000); dsp.NotifyTrackChanged("two"); // split by a track change
            Same(3);
            Feed(loud, 100); dsp.SplitNow();                // too short to keep
            Same(3);
            dsp.NotifyTrackChanged(null);
            Feed(quiet, 100); Feed(loud, 50);
            Feed(quiet, 20); dsp.FlushAndStop();            // stop with a blip in progress
            Same(3);

            detach();
            Feed(loud, 1000);
            Assert.Equal(3, h.ClipCount);
            dsp.Dispose();
        }
        finally
        {
            try { System.IO.Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void Add_DoesNotAllocate()
    {
        var h = new LevelHistory();
        h.Add(-10, 10, true);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++) h.Add(-20, 10, i % 700 < 500);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
