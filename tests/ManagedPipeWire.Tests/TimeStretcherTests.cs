using NUnit.Framework;

namespace ManagedPipeWire.Tests;

[TestFixture]
public sealed class TimeStretcherTests
{
    [TestCase(0.5)]
    [TestCase(1.5)]
    [TestCase(4)]
    public void FlushingProducesTheRequestedDurationWithTheOriginalPitch(double rate)
    {
        const int frames = 16384;
        const double period = 64;
        var stretcher = new TimeStretcher { Rate = rate };
        float[] input = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            input[2 * i] = (float)Math.Sin(2 * Math.PI * i / period);
            input[2 * i + 1] = -input[2 * i];
        }
        stretcher.Push(input, frames);
        stretcher.Flush();
        stretcher.Flush();

        float[] output = new float[2048 * 2];
        var leftChannel = new List<float>();
        int read;
        while ((read = stretcher.Pull(output)) > 0)
        {
            for (int i = 0; i < read; i++)
                leftChannel.Add(output[2 * i]);
        }
        Assert.That(leftChannel, Has.Count.EqualTo((int)Math.Ceiling(frames / rate)));
        int middle = leftChannel.Count / 2;
        int zeroCrossings = Enumerable.Range(middle, 1024).Count(i => leftChannel[i - 1] <= 0 && leftChannel[i] > 0);
        Assert.That(zeroCrossings, Is.EqualTo(1024 / period).Within(1));

        stretcher.Reset();
        Assert.That(stretcher.Pull(output), Is.Zero);
    }
}
