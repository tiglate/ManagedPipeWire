# ManagedPipeWire

**Play stereo PCM through PipeWire from .NET.**

![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet) ![Linux playback](https://img.shields.io/badge/playback-Linux-FCC624?logo=linux&logoColor=black) [![MIT license](https://img.shields.io/badge/license-MIT-0891b2)](https://github.com/tiglate/ManagedPipeWire/blob/main/LICENSE)

[Quick start](https://github.com/tiglate/ManagedPipeWire#quick-start) · [Playback guide](https://github.com/tiglate/ManagedPipeWire/blob/main/docs/playback.md) · [Build and test](https://github.com/tiglate/ManagedPipeWire#build-and-test)

ManagedPipeWire connects a .NET application to the default audio sink in its PipeWire session. It was extracted from the Aibell music player and has no managed runtime package dependencies. Pair it with [libaibell](https://github.com/tiglate/libaibell) to decode audio files, or feed it samples from your own decoder, generator, or mixer.

| Choose | When you need |
| --- | --- |
| `PipeWireStream` | A realtime callback that writes directly into PipeWire's output buffer |
| `PipeWirePlaybackEngine` | Background PCM buffering, play/pause/seek, pitch-preserving speed control, volume, mute, stereo balance, a ten-band equalizer, and spectrum analysis |

Both APIs take interleaved stereo `float` samples in left/right order. A frame is one left sample plus one right sample. Sample values normally range from −1 to +1.

## Quick start

Build with the [.NET 10 SDK](https://dotnet.microsoft.com/download). Playback requires little-endian Linux, PipeWire **0.3.70 or later**, a running daemon, and a session manager such as WirePlumber with an available audio sink.

Install the package in a .NET 10 application.

```bash
dotnet package add ManagedPipeWire
```

To build against a local checkout, add a project reference and adjust the path.

```xml
<ItemGroup>
  <ProjectReference Include="../ManagedPipeWire/src/ManagedPipeWire/ManagedPipeWire.csproj" />
</ItemGroup>
```

This console app plays a quiet 440 Hz tone for two seconds.

```csharp
using ManagedPipeWire;

if (!PipeWireRuntime.IsAvailable(out string? problem))
{
    Console.Error.WriteLine(problem);
    return;
}

double phase = 0;
double step = 0;
using var stream = new PipeWireStream(output =>
{
    for (int i = 0; i < output.Length; i += PipeWireStream.Channels)
    {
        float sample = 0.05f * (float)Math.Sin(phase);
        output[i] = output[i + 1] = sample;
        phase = (phase + step) % (2 * Math.PI);
    }
}, nodeName: "ManagedPipeWire tone");

stream.WaitUntilReady(TimeSpan.FromSeconds(5));
step = 2 * Math.PI * 440 / stream.SampleRate;
stream.Start();
await Task.Delay(TimeSpan.FromSeconds(2));
stream.Stop();

if (stream.Failure is { } failure)
    Console.Error.WriteLine(failure.Message);
```

The callback runs on PipeWire's realtime thread. Fill the entire buffer, use zeros for silence, and keep allocations, locks, and blocking I/O out of the callback.

## Play decoded audio

Implement [`IPcmSource`](https://github.com/tiglate/ManagedPipeWire/blob/main/src/ManagedPipeWire/IPcmSource.cs) around a decoder or generator. Give the engine a [`PlaybackTrack`](https://github.com/tiglate/ManagedPipeWire/blob/main/src/ManagedPipeWire/PlaybackTrack.cs) whose factory opens a fresh source at the requested sample rate. The engine takes ownership of that source.

```csharp
using var engine = new PipeWirePlaybackEngine(nodeName: "My player");

await engine.LoadAsync(new PlaybackTrack(openSource, duration));
await engine.SetVolumeAsync(0.5);
await engine.PlayAsync();

// Later, in response to transport controls:
await engine.PauseAsync();
await engine.SeekAsync(TimeSpan.FromSeconds(10));
await engine.PlayAsync();
```

See the [playback guide](https://github.com/tiglate/ManagedPipeWire/blob/main/docs/playback.md) for a complete engine example, the source contract, transport behavior, and troubleshooting.

## Build and test

```bash
./make.sh build
./make.sh test
./make.sh test --filter 'TestCategory!=Hardware'
./make.sh format --verify-no-changes
make pack CONFIGURATION=Release
```

The same build, test, format, and pack actions are available in `make.ps1` and `Makefile`. Builds default to Debug. The unit tests run without a PipeWire daemon, including on Windows. The `Hardware` category includes tests against the current Linux audio session and a recovery test that launches a private daemon using the `pipewire` executable.

Collect line and branch coverage for the library with the test project's Coverlet collector.

```bash
./make.sh test --collect 'XPlat Code Coverage' --results-directory TestResults/coverage
```

Open the generated `coverage.cobertura.xml` under `TestResults/coverage/`. Run with a working Linux session to include the native playback and recovery paths.

## License

ManagedPipeWire is [MIT licensed](https://github.com/tiglate/ManagedPipeWire/blob/main/LICENSE).
