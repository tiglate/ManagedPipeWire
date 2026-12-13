namespace ManagedPipeWire;

/// <summary>
/// Plays caller-provided PCM through PipeWire with transport controls and audio processing.
/// </summary>
public sealed class PipeWirePlaybackEngine : IDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    private readonly object gate = new();
    private readonly object stateLock = new();
    private readonly string nodeName;
    private readonly Timer positionTimer;
    private PlaybackSnapshot snapshot = new(PlaybackStatus.Stopped, null, TimeSpan.Zero, 0.8, false);
    private double playbackRate = 1.0;
    private EqualizerSettings equalizer = EqualizerSettings.Flat;
    private volatile EqualizerProcessor? equalizerProcessor;
    private readonly BalanceProcessor balanceProcessor = new();
    private readonly SpectrumAnalyzer spectrum = new();
    private PipeWireStream? stream;
    private DecodePipeline? pipeline;
    private volatile DecodePipeline? rendering;
    private TimeSpan pendingStart;
    private long generation;
    private int endHandled;
    private int endVersion;
    private volatile float targetGain = 0.8f;
    private float currentGain = 0.8f;
    private bool disposed;

    /// <summary>Creates a playback engine. The first play request opens the PipeWire stream.</summary>
    /// <param name="nodeName">The stream name shown by PipeWire and desktop mixers.</param>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="nodeName"/> is null.</exception>
    public PipeWirePlaybackEngine(string nodeName = "ManagedPipeWire")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeName);
        this.nodeName = nodeName;
        positionTimer = new Timer(_ => Guarded(PublishPosition, "updating the playback position"), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Gets the current transport state, source position, volume, and any playback error.</summary>
    public PlaybackSnapshot Snapshot
    {
        get
        {
            lock (stateLock) return snapshot;
        }
    }

    /// <summary>Raised when the playback snapshot changes, including periodic position updates.</summary>
    /// <remarks>Handlers can run on a calling thread or a background thread. Marshal UI work to the
    /// UI thread and return promptly.</remarks>
    public event EventHandler<PlaybackSnapshot>? StateChanged;

    /// <summary>Stops current playback and selects a track without opening its PCM source.</summary>
    /// <param name="track">The track to load.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the track is selected.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="track"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task LoadAsync(PlaybackTrack track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ReleasePipeline();
            pendingStart = TimeSpan.Zero;
            Publish(current => current with { Status = PlaybackStatus.Stopped, Track = track, Position = TimeSpan.Zero, Error = null, ErrorDetails = null });
        }
        return Task.CompletedTask;
    }

    /// <summary>Starts the loaded track or resumes paused playback.</summary>
    /// <param name="cancellationToken">Cancels opening and buffering the source.</param>
    /// <returns>A task that completes once playback starts or the request is superseded.</returns>
    /// <exception cref="InvalidOperationException">No track is loaded, or the stream or source could not start.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlaybackTrack track;
        TimeSpan start;
        long mine;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            track = Snapshot.Track ?? throw new InvalidOperationException("Load a track before starting playback.");
            if (pipeline is not null)
            {
                EnsureStream().Start();
                positionTimer.Change(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
                Publish(current => current with { Status = PlaybackStatus.Playing, Error = null, ErrorDetails = null });
                return;
            }
            mine = ++generation;
            start = pendingStart;
            pendingStart = TimeSpan.Zero;
        }

        DecodePipeline? opened = null;
        try
        {
            uint deviceRate;
            double speed;
            lock (gate)
            {
                // The stream has to be open before the decoder, because the rate PipeWire agreed on
                // is the rate the audio is decoded at.
                if (disposed || mine != generation) return;
                deviceRate = EnsureStream().SampleRate;
                speed = playbackRate;
            }
            IPcmSource source = await track.OpenSource(deviceRate, cancellationToken).ConfigureAwait(false);
            try
            {
                opened = new DecodePipeline(source, deviceRate, DecodePipeline.FrameAt(start, deviceRate), speed);
            }
            catch
            {
                source.Dispose();
                throw;
            }
            await Task.Run(() => opened.WaitUntilReady(StartTimeout, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            opened?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            opened?.Dispose();
            string message = exception is NotSupportedException or InvalidOperationException ? exception.Message
                : $"The PipeWire player could not play this track: {exception.Message}";
            lock (gate)
            {
                if (mine == generation) Publish(current => current with { Status = PlaybackStatus.Faulted, Error = message, ErrorDetails = exception.ToString() });
            }
            throw new InvalidOperationException(message, exception);
        }

        lock (gate)
        {
            if (disposed || mine != generation || cancellationToken.IsCancellationRequested)
            {
                opened.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }
            pipeline = opened;
            endHandled = 0;
            rendering = opened;
            EnsureStream().Start();
            Publish(current => current with { Status = PlaybackStatus.Playing, Position = start, Error = null, ErrorDetails = null });
            positionTimer.Change(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200));
        }
    }

    /// <summary>Pauses active playback and retains the source and position for resuming.</summary>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes after the pause request is processed.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (pipeline is null || Snapshot.Status != PlaybackStatus.Playing) return Task.CompletedTask;
            stream?.Stop();
            Interlocked.Increment(ref endVersion);
            endHandled = 0;
            positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
            TimeSpan position = pipeline.Position;
            Publish(current => current with { Status = PlaybackStatus.Paused, Position = ClampPosition(position, current.Track) });
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops playback, releases the source, and resets the loaded track to its beginning.</summary>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes after the transport stops. The source is disposed when its producer exits.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ReleasePipeline();
            pendingStart = TimeSpan.Zero;
            Publish(current => current with { Status = PlaybackStatus.Stopped, Position = TimeSpan.Zero, Error = null, ErrorDetails = null });
        }
        return Task.CompletedTask;
    }

    /// <summary>Requests a position on the loaded track, within its duration when known.</summary>
    /// <param name="position">The source position relative to the start of the track.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the request is accepted. The producer seeks asynchronously.</returns>
    /// <remarks>Exact seeking requires a source that supports <see cref="IPcmSource.Seek"/>.</remarks>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Snapshot.Track is not { } track) return Task.CompletedTask;
            TimeSpan clamped = ClampPosition(position, track);
            if (pipeline is { } active)
            {
                stream?.CancelDrain();
                Interlocked.Increment(ref endVersion);
                endHandled = 0;
                active.Seek(clamped);
            }
            else
            {
                pendingStart = clamped;
            }
            Publish(current => current with { Position = clamped });
        }
        return Task.CompletedTask;
    }

    /// <summary>Sets the playback gain and keeps it for subsequent tracks.</summary>
    /// <param name="volume">Linear gain. Finite values are clamped to the range 0 to 1.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the gain is stored.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="volume"/> is not finite.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(volume)) throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be finite.");
        double clamped = Math.Clamp(volume, 0, 1);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Publish(current => current with { Volume = clamped });
            targetGain = Snapshot.IsMuted ? 0f : (float)clamped;
        }
        return Task.CompletedTask;
    }

    /// <summary>Mutes or unmutes output while retaining the volume setting.</summary>
    /// <param name="isMuted"><see langword="true"/> to mute output.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the mute setting is stored.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task SetMutedAsync(bool isMuted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Publish(current => current with { IsMuted = isMuted });
            targetGain = isMuted ? 0f : (float)Snapshot.Volume;
        }
        return Task.CompletedTask;
    }

    /// <summary>Stops playback and releases the PipeWire stream and playback resources.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ReleasePipeline();
            positionTimer.Dispose();
            stream?.Dispose();
            stream = null;
        }
    }

    /// <summary>Gets the playback speed multiplier.</summary>
    public double Rate
    {
        get
        {
            lock (gate) return playbackRate;
        }
    }

    /// <summary>Changes playback speed using pitch-preserving time stretching.</summary>
    /// <param name="rate">A speed multiplier from 0.5 to 4, inclusive.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the speed is stored and any active producer is notified.</returns>
    /// <remarks>A seekable source is needed for a continuous transition from the current position.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="rate"/> is outside the supported range or is not finite.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task SetRateAsync(double rate, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!double.IsFinite(rate) || rate is < 0.5 or > 4)
            throw new ArgumentOutOfRangeException(nameof(rate), "Playback speed must be between 0.5x and 4x.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (playbackRate == rate) return Task.CompletedTask;
            playbackRate = rate;
            if (pipeline is { } active)
            {
                stream?.CancelDrain();
                Interlocked.Increment(ref endVersion);
                endHandled = 0;
                active.SetRate(rate);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>Gets the normalized equalizer settings.</summary>
    public EqualizerSettings Equalizer
    {
        get
        {
            lock (gate) return equalizer;
        }
    }

    /// <summary>Gets a value indicating whether the engine supports spectrum analysis.</summary>
    public bool IsSpectrumAvailable => true;

    /// <summary>Enables or disables collection of samples for spectrum analysis.</summary>
    /// <param name="enabled"><see langword="true"/> to start collecting samples.</param>
    public void SetSpectrumEnabled(bool enabled) => spectrum.Enabled = enabled;

    /// <summary>Reads the latest spectrum after equalization and before balance, volume, and mute.</summary>
    /// <param name="bands">The destination for up to 512 logarithmically spaced bands, ordered from low to high.
    /// Each output value is normalized from 0 to 1.</param>
    /// <returns><see langword="true"/> when fresh spectrum data was written. Otherwise, the destination is cleared.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The destination is longer than 512 elements.</exception>
    public bool TryReadSpectrum(Span<float> bands)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bands.Length, 512);
        lock (gate) return spectrum.Read(bands);
    }

    /// <summary>Gets stereo balance from -1 (left) to 1 (right), with 0 centered.</summary>
    public double Balance => balanceProcessor.Balance;

    /// <summary>Changes the left-to-right balance by attenuating the opposite channel.</summary>
    /// <param name="balance">A value clamped to -1 through 1. Non-finite values select center.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the balance is stored.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task SetBalanceAsync(double balance, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            balanceProcessor.Set(balance);
        }
        return Task.CompletedTask;
    }

    /// <summary>Applies a normalized ten-band equalizer curve and preamp setting.</summary>
    /// <param name="settings">The settings to apply to current and subsequent playback.</param>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes when the settings are stored.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task SetEqualizerAsync(EqualizerSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            equalizer = settings.Normalized();
            // Before the first play there is no device, so the values wait here and are applied when it opens.
            equalizerProcessor?.Set(equalizer);
        }
        return Task.CompletedTask;
    }

    private PipeWireStream EnsureStream()
    {
        // A stream that failed (the daemon dropped it, or a render error) never recovers; reusing it left playback dead until a restart.
        if (stream is { Failure: not null })
        {
            stream.Dispose();
            stream = null;
            equalizerProcessor = null;
        }
        if (stream is not null) return stream;
        PipeWireStream opened = new(Render, nodeName);
        try
        {
            opened.WaitUntilReady(StartTimeout);
            EqualizerProcessor processor = new(opened.SampleRate);
            processor.Set(equalizer);
            spectrum.SampleRate = opened.SampleRate;
            equalizerProcessor = processor;
            return stream = opened;
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    private void ReleasePipeline()
    {
        generation++;
        Interlocked.Increment(ref endVersion);
        positionTimer.Change(Timeout.Infinite, Timeout.Infinite);
        stream?.Stop();
        rendering = null;
        pipeline?.Dispose();
        pipeline = null;
    }

    // Runs on the audio thread: copy decoded frames, apply the volume with a short ramp (no clicks), and report the end.
    private void Render(Span<float> buffer)
    {
        DecodePipeline? active = rendering;
        if (active is null)
        {
            buffer.Clear();
            return;
        }
        active.Render(buffer);
        equalizerProcessor?.Process(buffer);
        spectrum.Write(buffer);
        balanceProcessor.Process(buffer);
        float from = currentGain, to = targetGain;
        if (from == 1f && to == 1f)
        {
        }
        else if (from == to)
        {
            for (int i = 0; i < buffer.Length; i++) buffer[i] *= to;
        }
        else
        {
            int frames = buffer.Length / AudioChannels.Channels;
            for (int frame = 0; frame < frames; frame++)
            {
                float gain = from + (to - from) * (frame + 1) / frames;
                buffer[frame * 2] *= gain;
                buffer[(frame * 2) + 1] *= gain;
            }
            currentGain = to;
        }
        if (active.Finished && Interlocked.Exchange(ref endHandled, 1) == 0)
        {
            int version = Volatile.Read(ref endVersion);
            stream?.RequestDrain(() => _ = Task.Run(() => Guarded(() => HandleEnd(active, version), "finishing the track")));
        }
    }

    // Background work must never let an exception escape: on a thread-pool or timer thread that would end the process, with nothing
    // shown to the user. The failure is published as a Faulted snapshot instead, carrying the full exception for the log.
    private void Guarded(Action work, string what)
    {
        try
        {
            work();
        }
        catch (Exception exception)
        {
            try
            {
                lock (gate) { if (!disposed) ReleasePipeline(); }
                Publish(current => current with { Status = PlaybackStatus.Faulted, Error = $"The PipeWire player failed while {what}: {exception.Message}", ErrorDetails = exception.ToString() });
            }
            catch (Exception)
            {
                // Nothing more can be done from here; the original failure was the one that mattered.
            }
        }
    }

    private void HandleEnd(DecodePipeline finished, int version)
    {
        lock (gate)
        {
            if (disposed || version != Volatile.Read(ref endVersion) || !ReferenceEquals(pipeline, finished) || !finished.Finished) return;
            Exception? failure = finished.Failure;
            ReleasePipeline();
            if (failure is not null)
            {
                string message = $"The PipeWire player could not continue this track: {failure.Message}";
                Publish(current => current with { Status = PlaybackStatus.Faulted, Error = message, ErrorDetails = failure.ToString() });
            }
            else
            {
                Publish(current => current with { Status = PlaybackStatus.Ended, Position = current.Track?.Duration ?? finished.Position });
            }
        }
    }

    private void PublishPosition()
    {
        lock (gate)
        {
            if (pipeline is not { } active || Snapshot.Status != PlaybackStatus.Playing) return;
            if (stream?.Failure is { } streamFailure)
            {
                ReleasePipeline();
                Publish(current => current with { Status = PlaybackStatus.Faulted, Error = $"The PipeWire player failed: {streamFailure.Message}", ErrorDetails = streamFailure.ToString() });
                return;
            }

            Publish(current => current with { Position = ClampPosition(active.Position, current.Track) });
        }
    }

    private static TimeSpan ClampPosition(TimeSpan position, PlaybackTrack? track) =>
        position < TimeSpan.Zero ? TimeSpan.Zero
            : track?.Duration is { } duration && position > duration ? duration : position;

    private void Publish(Func<PlaybackSnapshot, PlaybackSnapshot> update)
    {
        PlaybackSnapshot next;
        lock (stateLock)
        {
            PlaybackSnapshot updated = update(snapshot);
            if (updated == snapshot) return;
            snapshot = next = updated;
        }
        StateChanged?.Invoke(this, next);
    }
}
