using NUnit.Framework;

namespace ManagedPipeWire.Tests;

[TestFixture]
public sealed class AudioRingBufferTests
{
    [Test]
    public void ReadAndWritePreserveFrameOrderAcrossWraparound()
    {
        var ring = new AudioRingBuffer(3, 2);
        Assert.That(ring.Capacity, Is.EqualTo(3));
        Assert.That(ring.Write([1, -1, 2, -2, 3, -3, 4, -4]), Is.EqualTo(3));
        Assert.That(ring.Free, Is.Zero);
        Assert.That(ring.Write([9, -9]), Is.Zero);

        float[] first = new float[4];
        Assert.That(ring.Read(first), Is.EqualTo(2));
        Assert.That(first, Is.EqualTo(new float[] { 1, -1, 2, -2 }));
        Assert.That(ring.Write([4, -4, 5, -5]), Is.EqualTo(2));

        float[] next = new float[8];
        Assert.That(ring.Read(next), Is.EqualTo(3));
        Assert.That(next, Is.EqualTo(new float[] { 3, -3, 4, -4, 5, -5, 0, 0 }));
        Assert.That(ring.Available, Is.Zero);
        Assert.That(ring.Read(next), Is.Zero);
    }

    [Test]
    public void DiscardDropsOldFramesAndPreservesFramesWrittenAfterward()
    {
        var ring = new AudioRingBuffer(4, 2);
        ring.Write([1, -1, 2, -2]);
        ring.DiscardAll();
        Assert.That(ring.Available, Is.Zero);
        Assert.That(ring.WaitForDiscard(TimeSpan.Zero), Is.False);

        ring.Write([3, -3]);
        float[] output = new float[4];
        Assert.That(ring.Read(output), Is.EqualTo(1));
        Assert.That(output, Is.EqualTo(new float[] { 3, -3, 0, 0 }));
        Assert.That(ring.WaitForDiscard(TimeSpan.Zero), Is.True);
    }
}
