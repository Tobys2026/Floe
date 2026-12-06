using AppAudioClipper.Core.Audio;

namespace AppAudioClipper.Tests;

public class AudioBufferTests
{
    [Fact]
    public void RingBuffer_KeepsOnlyNewestSamples_InOrder()
    {
        var rb = new PreRollRingBuffer(1000, 1, 4); // capacity 4
        rb.Push(new float[] { 1, 2, 3, 4, 5, 6 }, 0, 6);
        Assert.Equal(new float[] { 3, 4, 5, 6 }, rb.Flush());
        Assert.Equal(0, rb.Count);
    }

    [Fact]
    public void RingBuffer_FlushWhenEmpty_ReturnsEmpty()
        => Assert.Empty(new PreRollRingBuffer(48000, 2).Flush());

    [Fact]
    public void Queue_RentSetsMetadata()
    {
        var c = new LockFreeAudioQueue().RentChunk(10, 2, 44100);
        Assert.Equal(10, c.Count);
        Assert.Equal(2, c.Channels);
        Assert.Equal(44100, c.SampleRate);
    }
}
