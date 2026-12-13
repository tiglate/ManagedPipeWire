using NUnit.Framework;

namespace ManagedPipeWire.Tests;

[TestFixture]
public sealed class DecodePipelineTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const uint SampleRate = 48000;

    [Test]
    public void EndMarkerBelongsToTheSamplesRenderedBeforeTheNextSeek()
    {
        var source = new TestSource();
        using var pipeline = new DecodePipeline(source, SampleRate, 0);
        pipeline.WaitUntilReady(Timeout, default);

        float[] output = new float[8];
        object? oldEnd = pipeline.Render(output);
        Assert.That(output, Is.EqualTo(new float[] { 0.5f, -0.5f, 0.5f, -0.5f, 0, 0, 0, 0 }));
        Assert.That(oldEnd, Is.Not.Null);
        Assert.That(pipeline.IsFinished(oldEnd), Is.True);

        pipeline.Seek(TimeSpan.Zero);
        Assert.That(pipeline.IsFinished(oldEnd), Is.False);
        object? newEnd = null;
        Assert.That(SpinWait.SpinUntil(() => (newEnd = pipeline.Render(output)) is not null, Timeout), Is.True);
        Assert.That(newEnd, Is.Not.SameAs(oldEnd));
        Assert.That(pipeline.IsFinished(newEnd), Is.True);
    }

    [Test]
    public async Task InitialSeekAndDisposalAreHandledByThePipeline()
    {
        var source = new TestSource();
        using (var pipeline = new DecodePipeline(source, SampleRate, 1))
        {
            pipeline.WaitUntilReady(Timeout, default);
            Assert.That(source.LastSeek, Is.EqualTo(1));
            Assert.That(pipeline.Render(new float[2]), Is.Not.Null);
            Assert.That(pipeline.Position, Is.EqualTo(TimeSpan.FromSeconds(2.0 / SampleRate)));
        }
        await source.Disposed.Task.WaitAsync(Timeout);
    }

    [Test]
    public void InvalidSourceFrameCountFaultsTheStartupWait()
    {
        using var pipeline = new DecodePipeline(new TestSource(invalid: true), SampleRate, 0);
        var error = Assert.Throws<InvalidDataException>(() => pipeline.WaitUntilReady(Timeout, default));
        Assert.That(error!.InnerException!.Message, Does.Contain("invalid frame count"));
    }

    [Test]
    public void RenderingAnExhaustedPipelineDoesNotAllocate()
    {
        using var pipeline = new DecodePipeline(new TestSource(), SampleRate, 0);
        pipeline.WaitUntilReady(Timeout, default);
        float[] output = new float[8];
        object? expected = pipeline.Render(output);
        Assert.That(expected, Is.Not.Null);
        for (int i = 0; i < 100; i++) pipeline.Render(output);

        long before = GC.GetAllocatedBytesForCurrentThread();
        object? end = null;
        for (int i = 0; i < 100; i++) end = pipeline.Render(output);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
        Assert.That(end, Is.SameAs(expected));
    }

    [TestCase(5.39, 258720)]
    [TestCase(-1, 0)]
    public void FrameAtUsesTicksAndClampsNegativePositions(double seconds, long expected)
    {
        Assert.That(DecodePipeline.FrameAt(TimeSpan.FromSeconds(seconds), SampleRate), Is.EqualTo(expected));
    }

    private sealed class TestSource(bool invalid = false) : IPcmSource
    {
        private long position;
        public long LastSeek { get; private set; } = -1;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Read(Span<float> destination, int frames)
        {
            if (invalid) return frames + 1;
            int count = (int)Math.Max(0, 2 - position);
            for (int i = 0; i < count; i++)
            {
                destination[2 * i] = 0.5f;
                destination[2 * i + 1] = -0.5f;
            }
            position += count;
            return count;
        }

        public bool Seek(long frame)
        {
            LastSeek = position = frame;
            return true;
        }

        public void Dispose() => Disposed.TrySetResult();
    }
}
