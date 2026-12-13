namespace ManagedPipeWire;

/// <summary>The transport state of a playback engine.</summary>
public enum PlaybackStatus
{
    /// <summary>Playback is stopped.</summary>
    Stopped,
    /// <summary>The source is being played.</summary>
    Playing,
    /// <summary>Playback is paused and can resume from the current position.</summary>
    Paused,
    /// <summary>The source ended and PipeWire drained the queued audio.</summary>
    Ended,
    /// <summary>A playback error occurred.</summary>
    Faulted
}

/// <summary>A point-in-time view of playback.</summary>
/// <param name="Status">The current transport state.</param>
/// <param name="Track">The loaded track, if any.</param>
/// <param name="Position">The current position on the source timeline.</param>
/// <param name="Volume">The linear gain from 0 to 1 before muting.</param>
/// <param name="IsMuted">Whether output is muted.</param>
/// <param name="Error">A short description of a playback failure, if any.</param>
/// <param name="ErrorDetails">Diagnostic details of a playback failure, if any.</param>
public sealed record PlaybackSnapshot(
    PlaybackStatus Status,
    PlaybackTrack? Track,
    TimeSpan Position,
    double Volume,
    bool IsMuted = false,
    string? Error = null,
    string? ErrorDetails = null);
