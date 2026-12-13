namespace ManagedPipeWire;

/// <summary>Creates a fresh PCM source each time playback starts from a stopped or ended state.</summary>
/// <param name="sampleRate">The negotiated output rate in frames per second.</param>
/// <param name="cancellationToken">Cancels opening the source.</param>
/// <returns>A source positioned at its beginning. The engine takes ownership of it.</returns>
public delegate ValueTask<IPcmSource> PcmSourceFactory(uint sampleRate, CancellationToken cancellationToken);

/// <summary>A playable PCM source factory with an optional known duration.</summary>
public sealed record PlaybackTrack
{
    /// <summary>Creates a track that can open a new source at the negotiated output sample rate.</summary>
    /// <param name="openSource">The factory invoked by the playback engine.</param>
    /// <param name="duration">The known duration, or <see langword="null"/> for an unknown duration.</param>
    /// <exception cref="ArgumentNullException"><paramref name="openSource"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative.</exception>
    public PlaybackTrack(PcmSourceFactory openSource, TimeSpan? duration = null)
    {
        ArgumentNullException.ThrowIfNull(openSource);
        if (duration < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));

        OpenSource = openSource;
        Duration = duration;
    }

    /// <summary>Gets the factory used to open this track for playback.</summary>
    public PcmSourceFactory OpenSource { get; }

    /// <summary>Gets the known duration, or <see langword="null"/> when it is unknown.</summary>
    public TimeSpan? Duration { get; }
}
