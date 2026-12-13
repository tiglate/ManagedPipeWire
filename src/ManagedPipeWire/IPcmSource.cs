namespace ManagedPipeWire;

/// <summary>Provides interleaved stereo floating-point PCM at the requested output sample rate.</summary>
/// <remarks>The playback engine calls <see cref="Read"/> and <see cref="Seek"/> on its producer thread
/// and disposes the source after that thread exits. Implementations should return promptly so the engine
/// can process seeks and release the source. Samples normally range from -1 to 1.</remarks>
public interface IPcmSource : IDisposable
{
    /// <summary>Reads up to the requested number of stereo frames, advancing the source position.</summary>
    /// <param name="destination">The destination for interleaved left and right samples.</param>
    /// <param name="frames">The maximum number of frames to read.</param>
    /// <returns>The number of frames written, or zero at end of input.</returns>
    int Read(Span<float> destination, int frames);

    /// <summary>Moves the source position to a zero-based PCM frame.</summary>
    /// <param name="frame">The absolute frame index at the sample rate requested by the engine.</param>
    /// <returns><see langword="true"/> on success. Return <see langword="false"/> and leave the position unchanged
    /// if the source cannot seek to the requested frame.</returns>
    bool Seek(long frame);
}
