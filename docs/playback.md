# Playback guide

[ManagedPipeWire](../README.md) plays stereo floating-point PCM through a PipeWire session. The [quick start](../README.md#quick-start) uses a direct render callback. Use the engine when a decoder, file reader, or other source needs to prepare samples on a background thread.

## Play a finite PCM source

Put this example in a .NET 10 console app that references ManagedPipeWire. It generates a quiet, seekable tone and waits for the engine to report that PipeWire drained the output.

```csharp
using ManagedPipeWire;

if (!PipeWireRuntime.IsAvailable(out string? problem))
{
    Console.Error.WriteLine(problem);
    return;
}

TimeSpan duration = TimeSpan.FromSeconds(2);
using var engine = new PipeWirePlaybackEngine("ManagedPipeWire generated tone");
var finished = new TaskCompletionSource<PlaybackSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
engine.StateChanged += (_, state) =>
{
    if (state.Status is PlaybackStatus.Ended or PlaybackStatus.Faulted)
        finished.TrySetResult(state);
};

await engine.LoadAsync(new PlaybackTrack(
    (rate, _) => ValueTask.FromResult<IPcmSource>(new Tone(rate, duration)), duration));
await engine.SetVolumeAsync(0.5);
await engine.PlayAsync();

PlaybackSnapshot result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
if (result.Error is { } error)
    Console.Error.WriteLine(error);

sealed class Tone(uint sampleRate, TimeSpan duration) : IPcmSource
{
    private readonly long length = (long)(sampleRate * duration.TotalSeconds);
    private long position;

    public int Read(Span<float> destination, int frames)
    {
        int count = (int)Math.Min(frames, length - position);
        for (int i = 0; i < count; i++)
        {
            float sample = 0.05f * (float)Math.Sin(2 * Math.PI * 440 * (position + i) / sampleRate);
            destination[2 * i] = destination[2 * i + 1] = sample;
        }
        position += count;
        return count;
    }

    public bool Seek(long frame)
    {
        if (frame < 0 || frame > length) return false;
        position = frame;
        return true;
    }

    public void Dispose() { }
}
```

## Adapt a decoder

| Member | Contract |
| --- | --- |
| [`PcmSourceFactory`](../src/ManagedPipeWire/PlaybackTrack.cs) | Open a fresh source at the beginning. Use the requested sample rate and honor the cancellation token when opening takes time. |
| [`IPcmSource.Read`](../src/ManagedPipeWire/IPcmSource.cs) | Fill up to the requested number of stereo frames. Return the frame count, with zero reserved for end of input. |
| [`IPcmSource.Seek`](../src/ManagedPipeWire/IPcmSource.cs) | Move to an absolute frame at the requested output rate. Return `false` and leave the input position alone if the source cannot seek. |
| `IPcmSource.Dispose` | Release the source and its resources. The engine calls this after the producer exits, or directly if the factory completes after a pending start was superseded. |

Each frame consists of two interleaved `float` samples in left/right order. Mix to stereo and resample in the source when your decoder uses a different layout or rate. Supply a duration when you know it. For live sources, leave it unset.

The engine calls `Read` and `Seek` on the source's producer thread. Keep those methods responsive. A blocked read delays seeking and source disposal.

## Transport and processing

- `LoadAsync` selects a track. `PlayAsync` opens and buffers it, or resumes the paused source. While opening, a seek sets the start position and a speed change sets the initial rate. Pausing supersedes a pending start and retains its requested position.
- `SeekAsync` accepts a position and lets the producer apply it asynchronously. The position is clamped to zero and to the known duration. Seeking and changing speed on a live source can make the displayed position approximate. Continuous playback from the requested position requires a seekable source.
- `StopAsync` resets the current track to its beginning and releases the playback stream. The next play opens a fresh source. `Ended` means the source ran out of PCM and PipeWire finished draining the queued audio.
- Read `Snapshot` for the current state and source position. Position updates follow frames consumed from the engine's buffer and exclude the sink's latency. `StateChanged` can run on a caller or background thread. Dispatch UI updates to the UI thread and return promptly.
- Speed ranges from 0.5× to 4× with pitch preservation. Gain is linear from 0 to 1. Stereo balance ranges from −1 (left) to +1 (right). The equalizer uses decibels. Spectrum samples are taken after equalization and before balance, gain, and mute.

## Stream lifecycle and troubleshooting

For direct playback, call `WaitUntilReady` before reading `SampleRate` and starting the stream. Serialize stream control calls on the application side. The render callback should only fill its current span and return. Dispose the stream when playback is finished.

| Symptom | What to check |
| --- | --- |
| Availability check fails | Read the returned message for the selected socket or native library. The check inspects prerequisites without connecting. |
| Playing through a different daemon | Set `PIPEWIRE_REMOTE` before launching the application. It accepts a socket name such as `pipewire-1` or an absolute path. PipeWire resolves names under `PIPEWIRE_RUNTIME_DIR`, `XDG_RUNTIME_DIR`, or `USERPROFILE`, in that order. |
| Stream binds but there is no sound | Check that the session manager is running, the stream is linked to an available sink, and both the application and sink are unmuted. A bound stream can wait for a route. |
| The direct callback throws or the daemon disconnects | Read `PipeWireStream.Failure` and create a new stream when the problem is resolved. The failed stream rejects a subsequent `Start`. |
| The engine reports `Faulted` | Inspect `Snapshot.Error` and `ErrorDetails`. Retry `PlayAsync` once the source or daemon is available. If the daemon disconnects while paused, the next play opens a fresh connection. |

## How audio reaches the sink

```mermaid
flowchart LR
    S[PCM source] --> P[Producer thread]
    P --> B[Stereo ring buffer]
    B --> R[Realtime render callback]
    A[Application render callback] --> W[PipeWire stream]
    R --> W
    W --> D[Session audio sink]
```

The engine copies buffered PCM and applies audio processing on the realtime thread. It reports the end only after the last buffer is queued. A separate timer requests the native drain and publishes the transport state.
