namespace ManagedPipeWire;

/// <summary>
/// Plays caller-provided PCM through PipeWire with transport controls and audio processing.
/// </summary>
public sealed class PipeWirePlaybackEngine : IDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PlaybackPollInterval = TimeSpan.FromMilliseconds(20);
    private const int PositionIntervalMilliseconds = 200;
    private readonly object gate = new();
    private readonly object stateLock = new();
    private readonly string nodeName;
    private readonly Timer playbackTimer;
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
    private bool opening;
    private bool draining;
    private long lastPositionUpdate;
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
        playbackTimer = new Timer(_ => PollPlayback(), null, Timeout.Infinite, Timeout.Infinite);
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
    /// <returns>A task that completes once playback starts or the request is superseded. A pause,
    /// stop, load, or newer play request can supersede a pending start.</returns>
    /// <exception cref="InvalidOperationException">No track is loaded, or the stream or source could not start.</exception>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled.</exception>
    public async Task PlayAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlaybackTrack track;
        long mine;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            track = Snapshot.Track ?? throw new InvalidOperationException("Load a track before starting playback.");
            if (pipeline is not null)
            {
                try { StartPlayback(); }
                catch (Exception exception)
                {
                    pendingStart = ClampPosition(pipeline.Position, track);
                    throw ReportStartFailure(exception);
                }
                Publish(current => current with { Status = PlaybackStatus.Playing, Error = null, ErrorDetails = null });
                return;
            }
            mine = ++generation;
            opening = true;
        }

        IPcmSource? source = null;
        DecodePipeline? opened = null;
        try
        {
            uint deviceRate;
            lock (gate)
            {
                // The stream has to be open before the decoder, because the rate PipeWire agreed on
                // is the rate the audio is decoded at.
                if (disposed || mine != generation) return;
                deviceRate = EnsureStream().SampleRate;
            }
            source = await track.OpenSource(deviceRate, cancellationToken).ConfigureAwait(false);
            TimeSpan start;
            double speed;
            lock (gate)
            {
                if (disposed || mine != generation) return;
                cancellationToken.ThrowIfCancellationRequested();
                start = pendingStart;
                speed = playbackRate;
                opened = new DecodePipeline(source, deviceRate, DecodePipeline.FrameAt(start, deviceRate), speed);
                source = null; // The producer now owns the source.
            }
            await Task.Run(() => opened.WaitUntilReady(StartTimeout, cancellationToken), cancellationToken).ConfigureAwait(false);
            lock (gate)
            {
                if (disposed || mine != generation) return;
                cancellationToken.ThrowIfCancellationRequested();
                if (opened.Failure is { } error) throw new InvalidDataException(error.Message, error);

                if (start != pendingStart || speed != playbackRate)
                    opened.SetStart(pendingStart, playbackRate);

                pipeline = opened;
                rendering = opened;
                opened = null;
                StartPlayback();
                start = pendingStart;
                pendingStart = TimeSpan.Zero;
                opening = false;
                Publish(current => current with { Status = PlaybackStatus.Playing, Position = start, Error = null, ErrorDetails = null });
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            lock (gate)
            {
                if (disposed || mine != generation) return;
                throw ReportStartFailure(exception);
            }
        }
        finally
        {
            lock (gate)
            {
                if (mine == generation && opening)
                {
                    opening = false;
                    CloseStream();
                }
            }
            opened?.Dispose();
            try { source?.Dispose(); }
            catch (Exception) { /* An abandoned source must not replace the start request's result. */ }
        }
    }

    /// <summary>Pauses playback, or supersedes a pending start while retaining the requested position.</summary>
    /// <param name="cancellationToken">Cancels the request before it is processed.</param>
    /// <returns>A task that completes after the pause request is processed.</returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task PauseAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (opening)
            {
                ReleasePipeline();
                Publish(current => current with { Status = PlaybackStatus.Paused, Position = pendingStart });
            }
            else if (pipeline is not null && Snapshot.Status == PlaybackStatus.Playing)
            {
                if (draining) CloseStream();
                else stream?.Stop();
                playbackTimer.Change(Timeout.Infinite, Timeout.Infinite);
                TimeSpan position = pipeline.Position;
                Publish(current => current with { Status = PlaybackStatus.Paused, Position = ClampPosition(position, current.Track) });
            }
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
                active.Seek(clamped);
                RestartAfterDrain();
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
            playbackTimer.Dispose();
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
                active.SetRate(rate);
                RestartAfterDrain();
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
        if (stream is { Ready: false }) CloseStream();
        if (stream is not null) return stream;
        PipeWireStream opened = PipeWireStream.OpenPlayback(Render, nodeName);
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
        opening = false;
        playbackTimer.Change(Timeout.Infinite, Timeout.Infinite);
        rendering = null;
        CloseStream();
        pipeline?.Dispose();
        pipeline = null;
    }

    private void CloseStream()
    {
        stream?.Dispose();
        stream = null;
        draining = false;
        equalizerProcessor = null;
    }

    private void StartPlayback()
    {
        EnsureStream().Start();
        lastPositionUpdate = Environment.TickCount64;
        playbackTimer.Change(PlaybackPollInterval, PlaybackPollInterval);
    }

    private void RestartAfterDrain()
    {
        if (!draining) return;
        // PipeWire's drained event has no request ID. Retire the stream so its drain
        // can neither stop processing new audio nor complete a later drain.
        CloseStream();
        if (Snapshot.Status != PlaybackStatus.Playing) return;
        try { StartPlayback(); }
        catch (Exception exception)
        {
            throw ReportStartFailure(exception);
        }
    }

    private InvalidOperationException ReportStartFailure(Exception error)
    {
        string message = error is NotSupportedException or InvalidOperationException ? error.Message
            : $"The PipeWire player could not play this track: {error.Message}";
        ReleasePipeline();
        Publish(current => current with { Status = PlaybackStatus.Faulted, Error = message, ErrorDetails = error.ToString() });
        return new InvalidOperationException(message, error);
    }

    // Runs on the audio thread: copy and process PCM, then return the end of this decode epoch.
    private object? Render(Span<float> buffer)
    {
        DecodePipeline? active = rendering;
        if (active is null)
        {
            buffer.Clear();
            return null;
        }
        object? end = active.Render(buffer);
        equalizerProcessor?.Process(buffer);
        spectrum.Write(buffer);
        balanceProcessor.Process(buffer);
        float from = currentGain, to = targetGain;
        if (from == to)
        {
            if (to != 1f)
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
        return end;
    }

    private void PollPlayback()
    {
        // Timer callbacks can overlap. A later poll can handle anything this poll skips.
        if (!Monitor.TryEnter(gate)) return;
        try
        {
            if (pipeline is not { } active || stream is not { } output || Snapshot.Status != PlaybackStatus.Playing) return;
            if (output.Failure is { } streamFailure)
            {
                ReportPlaybackFailure(streamFailure, "The PipeWire player failed");
                return;
            }
            if (!draining && active.IsFinished(output.QueuedEnd))
            {
                draining = true;
                output.Drain();
            }
            if (draining && output.Drained)
            {
                if (active.Failure is { } sourceFailure)
                {
                    ReportPlaybackFailure(sourceFailure, "The PipeWire player could not continue this track");
                    return;
                }
                TimeSpan position = active.Position;
                ReleasePipeline();
                Publish(current => current with { Status = PlaybackStatus.Ended, Position = current.Track?.Duration ?? position });
                return;
            }
            long now = Environment.TickCount64;
            if (now - lastPositionUpdate < PositionIntervalMilliseconds) return;
            lastPositionUpdate = now;
            Publish(current => current with { Position = ClampPosition(active.Position, current.Track) });
        }
        catch (Exception exception)
        {
            if (disposed) return;
            try
            {
                ReportPlaybackFailure(exception, "The PipeWire player failed while updating playback");
            }
            catch (Exception)
            {
                // Nothing more can be done from here; the original failure was the one that mattered.
            }
        }
        finally { Monitor.Exit(gate); }
    }

    private void ReportPlaybackFailure(Exception error, string message)
    {
        ReleasePipeline();
        Publish(current => current with { Status = PlaybackStatus.Faulted, Error = $"{message}: {error.Message}", ErrorDetails = error.ToString() });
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
