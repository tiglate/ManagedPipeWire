using ManagedPipeWire;
using NUnit.Framework;

namespace ManagedPipeWire.Tests;

/// <summary>
/// Checks that the PipeWire stream and playback engine actually connect to the running PipeWire
/// daemon and play audio frames through it.
/// </summary>
[TestFixture]
[Category("Hardware")]
[NonParallelizable]
public sealed class PipeWirePlaybackTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static PlaybackTrack ATrack(TimeSpan duration) =>
        new((rate, _) => ValueTask.FromResult<IPcmSource>(new TestTone(rate, duration)), duration);

    // Generate finite, seekable PCM at the actual output rate so the integration tests are portable.
    private sealed class TestTone(uint sampleRate, TimeSpan duration, Action? beforeFirstRead = null) : IPcmSource
    {
        private readonly long length = (long)(duration.TotalSeconds * sampleRate);
        private long position;
        private Action? firstRead = beforeFirstRead;
        public TaskCompletionSource<long> FirstSeek { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Read(Span<float> destination, int frames)
        {
            Action? beforeRead = firstRead;
            firstRead = null;
            beforeRead?.Invoke();
            int count = (int)Math.Min(frames, length - position);
            for (int i = 0; i < count; i++)
            {
                float sample = 0.05f * (float)Math.Sin(2 * Math.PI * 440 * (position + i) / sampleRate);
                destination[2 * i] = sample;
                destination[(2 * i) + 1] = sample;
            }
            position += count;
            return count;
        }

        public bool Seek(long frame)
        {
            if (frame < 0 || frame > length) return false;
            position = frame;
            FirstSeek.TrySetResult(frame);
            return true;
        }

        public void Dispose() => Disposed.TrySetResult();
    }

    private static void RequirePipeWire()
    {
        if (!PipeWireRuntime.IsAvailable(out string? problem))
        {
            Assert.Ignore(problem ?? "PipeWire is not available on this machine.");
        }
    }

    private static async Task<PlaybackSnapshot> WaitForPlaybackAsync(
        PipeWirePlaybackEngine engine, TimeSpan? minimumPosition, TimeSpan timeout)
    {
        var completion = new TaskCompletionSource<PlaybackSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

        void Observe(object? sender, PlaybackSnapshot snapshot)
        {
            if (snapshot.Status != PlaybackStatus.Playing || snapshot.Position >= minimumPosition)
                completion.TrySetResult(snapshot);
        }

        engine.StateChanged += Observe;
        try
        {
            Observe(engine, engine.Snapshot);
            return await completion.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            string expected = minimumPosition is { } position ? $"playback to reach {position}" : "playback to end";
            Assert.Fail($"Timed out waiting for {expected}. Last state: {engine.Snapshot}");
            throw;
        }
        finally
        {
            engine.StateChanged -= Observe;
        }
    }

    private static async Task AssertPlaybackAdvancesAsync(PipeWirePlaybackEngine engine, TimeSpan from)
    {
        // A positive margin distinguishes real progress from the position published by SeekAsync.
        TimeSpan minimumPosition = from + TimeSpan.FromMilliseconds(50);
        PlaybackSnapshot snapshot = await WaitForPlaybackAsync(engine, minimumPosition, TimeSpan.FromSeconds(5));
        Assert.That(snapshot.Status, Is.EqualTo(PlaybackStatus.Playing), snapshot.Error);
        Assert.That(snapshot.Position, Is.GreaterThanOrEqualTo(minimumPosition));
    }

    [Test]
    public async Task SeekWhilePlaying_RepeatedlyContinuesFromEachTarget()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.SetMutedAsync(true);
        await engine.LoadAsync(ATrack(TimeSpan.FromSeconds(12)));
        await engine.PlayAsync();
        await AssertPlaybackAdvancesAsync(engine, TimeSpan.Zero);
        foreach (int second in new[] { 2, 6, 3, 7, 4 })
        {
            TimeSpan target = TimeSpan.FromSeconds(second);
            await engine.SeekAsync(target);
            await AssertPlaybackAdvancesAsync(engine, target);
        }
    }

    [Test]
    public async Task ForwardSeek_ContinuesPlayingOnFirstAttempt()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.SetMutedAsync(true);
        await engine.LoadAsync(ATrack(TimeSpan.FromMinutes(10)));
        await engine.PlayAsync();
        await AssertPlaybackAdvancesAsync(engine, TimeSpan.Zero);
        foreach (int seconds in new[] { 101, 210, 180, 230, 140 })
        {
            TimeSpan target = TimeSpan.FromSeconds(seconds);
            await engine.SeekAsync(target);
            await AssertPlaybackAdvancesAsync(engine, target);
        }
    }

    [Test]
    public void RenderFailure_IsReportedWithoutEscapingTheNativeCallback()
    {
        RequirePipeWire();
        int callbacks = 0;
        using var stream = new PipeWireStream(_ =>
        {
            Interlocked.Increment(ref callbacks);
            throw new InvalidOperationException("render failed");
        });
        stream.WaitUntilReady(TimeSpan.FromSeconds(5));
        stream.Start();
        Assert.That(SpinWait.SpinUntil(() => stream.Failure is not null, TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(stream.Failure!.Message, Is.EqualTo("render failed"));
        Assert.That(stream.Ready, Is.False);
        Assert.That(() => stream.Start(), Throws.InvalidOperationException.With.InnerException.SameAs(stream.Failure));
        stream.Stop();
        Assert.That(callbacks, Is.EqualTo(1));
        Assert.That(stream.FramesWritten, Is.Zero);
    }

    [Test]
    public async Task SeekWhileOpeningIsAppliedToTheSourceThatArrives()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.SetMutedAsync(true);
        var opening = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var supply = new TaskCompletionSource<IPcmSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        await engine.LoadAsync(new PlaybackTrack((rate, _) =>
        {
            opening.SetResult(rate);
            return new ValueTask<IPcmSource>(supply.Task);
        }));
        Task start = engine.PlayAsync();
        uint sampleRate = await opening.Task.WaitAsync(Timeout);
        TimeSpan target = TimeSpan.FromSeconds(10);
        await engine.SeekAsync(target);
        var source = new TestTone(sampleRate, TimeSpan.FromSeconds(20));
        supply.SetResult(source);

        await start.WaitAsync(Timeout);
        Assert.That(await source.FirstSeek.Task.WaitAsync(Timeout), Is.EqualTo(10L * sampleRate));
        await AssertPlaybackAdvancesAsync(engine, target);
    }

    [Test]
    public async Task PauseWhileOpeningDisposesTheSupersededSourceAndPreservesTheSeek()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.SetMutedAsync(true);
        var opening = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var supply = new TaskCompletionSource<IPcmSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reopened = new TaskCompletionSource<TestTone>(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan duration = TimeSpan.FromSeconds(20);
        await engine.LoadAsync(new PlaybackTrack((rate, _) =>
        {
            if (opening.TrySetResult(rate)) return new ValueTask<IPcmSource>(supply.Task);
            var replacement = new TestTone(rate, duration);
            reopened.SetResult(replacement);
            return ValueTask.FromResult<IPcmSource>(replacement);
        }, duration));
        Task start = engine.PlayAsync();
        uint sampleRate = await opening.Task.WaitAsync(Timeout);
        TimeSpan target = TimeSpan.FromSeconds(10);
        await engine.SeekAsync(target);
        await engine.PauseAsync();

        var superseded = new TestTone(sampleRate, duration);
        supply.SetResult(superseded);
        await start.WaitAsync(Timeout);
        await superseded.Disposed.Task.WaitAsync(Timeout);
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Paused));
        Assert.That(engine.Snapshot.Position, Is.EqualTo(target));

        await engine.PlayAsync().WaitAsync(Timeout);
        TestTone source = await reopened.Task.WaitAsync(Timeout);
        Assert.That(await source.FirstSeek.Task.WaitAsync(Timeout), Is.EqualTo(10L * sampleRate));
        await AssertPlaybackAdvancesAsync(engine, target);
    }

    [Test]
    public async Task SeekAndSpeedChangeDuringPrebufferingApplyBeforeTheTrackPlays()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.SetMutedAsync(true);
        using var releaseRead = new ManualResetEventSlim();
        var reading = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        TestTone? source = null;
        await engine.LoadAsync(new PlaybackTrack((rate, _) => ValueTask.FromResult<IPcmSource>(
            source = new TestTone(rate, TimeSpan.FromSeconds(20), () =>
            {
                reading.SetResult(rate);
                if (!releaseRead.Wait(Timeout)) throw new TimeoutException("The test did not release the PCM producer.");
            }))));

        Task start = engine.PlayAsync();
        uint sampleRate = await reading.Task.WaitAsync(Timeout);
        TimeSpan target = TimeSpan.FromSeconds(5.39);
        await engine.SeekAsync(target);
        await engine.SetRateAsync(2);
        releaseRead.Set();

        await start.WaitAsync(Timeout);
        Assert.That(await source!.FirstSeek.Task.WaitAsync(Timeout), Is.EqualTo(DecodePipeline.FrameAt(target, sampleRate)));
        Assert.That(engine.Rate, Is.EqualTo(2));
        await AssertPlaybackAdvancesAsync(engine, target);
    }

    [Test]
    public async Task CanceledOpeningDisposesTheSourceAndPreservesTheNextStartPosition()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.SetMutedAsync(true);
        using var cancellation = new CancellationTokenSource();
        var opening = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var supply = new TaskCompletionSource<IPcmSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reopened = new TaskCompletionSource<TestTone>(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan duration = TimeSpan.FromSeconds(20);
        await engine.LoadAsync(new PlaybackTrack((rate, _) =>
        {
            if (opening.TrySetResult(rate)) return new ValueTask<IPcmSource>(supply.Task);
            var replacement = new TestTone(rate, duration);
            reopened.SetResult(replacement);
            return ValueTask.FromResult<IPcmSource>(replacement);
        }, duration));
        TimeSpan target = TimeSpan.FromSeconds(10);
        await engine.SeekAsync(target);
        Task start = engine.PlayAsync(cancellation.Token);
        uint sampleRate = await opening.Task.WaitAsync(Timeout);
        cancellation.Cancel();
        var canceledSource = new TestTone(sampleRate, duration);
        supply.SetResult(canceledSource);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await start.WaitAsync(Timeout));
        await canceledSource.Disposed.Task.WaitAsync(Timeout);
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
        Assert.That(engine.Snapshot.Position, Is.EqualTo(target));

        await engine.PlayAsync().WaitAsync(Timeout);
        TestTone source = await reopened.Task.WaitAsync(Timeout);
        Assert.That(await source.FirstSeek.Task.WaitAsync(Timeout), Is.EqualTo(10L * sampleRate));
        await AssertPlaybackAdvancesAsync(engine, target);
    }

    [Test]
    public async Task ATrackCanDrainAgainAfterSeekingNearItsEnd()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        TimeSpan duration = TimeSpan.FromSeconds(2);
        await engine.SetMutedAsync(true);
        await engine.LoadAsync(ATrack(duration));
        await engine.PlayAsync();

        await engine.SeekAsync(TimeSpan.FromSeconds(1.85));
        await engine.SeekAsync(TimeSpan.FromSeconds(1));
        await engine.SetRateAsync(1.5);
        PlaybackSnapshot final = await WaitForPlaybackAsync(engine, null, Timeout);
        Assert.That(final.Status, Is.EqualTo(PlaybackStatus.Ended), final.Error);
        Assert.That(final.Position, Is.EqualTo(duration));
    }

    [Test]
    public async Task A_Track_ReachesEndedAfterTheStreamDrains()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        await engine.LoadAsync(ATrack(TimeSpan.FromMilliseconds(250)));
        await engine.PlayAsync();
        PlaybackSnapshot snapshot = await WaitForPlaybackAsync(engine, minimumPosition: null, TimeSpan.FromSeconds(15));
        Assert.That(snapshot.Status, Is.EqualTo(PlaybackStatus.Ended), snapshot.Error);
    }

    [Test]
    public void The_Stream_Connects_And_Sends_Frames_To_The_Daemon()
    {
        RequirePipeWire();

        using var stream = new PipeWireStream(output =>
        {
            for (int i = 0; i < output.Length; i++)
            {
                output[i] = 0.05f * MathF.Sin(i * 0.05f);
            }
        });

        Assert.That(stream.WaitUntilReady(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(stream.Ready, Is.True);
        Assert.That(stream.SampleRate, Is.GreaterThan(0u));
        Assert.That(PipeWireStream.Channels, Is.EqualTo(2));

        stream.Start();
        bool submitted = SpinWait.SpinUntil(
            () => stream.FramesWritten > 0 || stream.Failure is not null, TimeSpan.FromSeconds(5));
        stream.Stop();
        Assert.That(submitted && stream.FramesWritten > 0, Is.True, "the PipeWire daemon took no frames");
        Assert.That(stream.Failure, Is.Null);
    }

    [Test]
    public async Task A_Pcm_Track_Plays_Pauses_Seeks_And_Resumes_Through_PipeWire()
    {
        RequirePipeWire();

        using var engine = new PipeWirePlaybackEngine();
        PlaybackTrack track = ATrack(TimeSpan.FromSeconds(4));

        await engine.LoadAsync(track);
        await engine.SetVolumeAsync(0.5);
        await engine.SetEqualizerAsync(EqualizerSettings.Flat with { IsEnabled = true, Preamp = 1 });
        await engine.PlayAsync();

        await AssertPlaybackAdvancesAsync(engine, TimeSpan.Zero);
        Assert.That(engine.Snapshot.Error, Is.Null);

        await engine.PauseAsync();
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Paused));

        await engine.SeekAsync(TimeSpan.FromMilliseconds(50));
        Assert.That(engine.Snapshot.Position, Is.EqualTo(TimeSpan.FromMilliseconds(50)));

        await engine.PlayAsync();
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Playing));

        await engine.SetMutedAsync(true);
        await engine.SetMutedAsync(false);
        await engine.SetRateAsync(1.25);

        await engine.StopAsync();
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
    }

    [Test]
    public async Task A_Full_Length_Pcm_Track_Plays_And_Seeks_Cleanly_Through_PipeWire()
    {
        RequirePipeWire();
        using var engine = new PipeWirePlaybackEngine();
        PlaybackTrack track = ATrack(TimeSpan.FromMinutes(4));

        await engine.LoadAsync(track);
        await engine.SetVolumeAsync(0.7);
        await engine.PlayAsync();

        await AssertPlaybackAdvancesAsync(engine, TimeSpan.Zero);

        TimeSpan seekTarget = TimeSpan.FromSeconds(30);
        await engine.SeekAsync(seekTarget);
        await AssertPlaybackAdvancesAsync(engine, seekTarget);
        Assert.That(engine.Snapshot.Error, Is.Null);

        await engine.StopAsync();
        Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Stopped));
    }
}
