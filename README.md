# ManagedPipeWire

ManagedPipeWire is a C# library for playing stereo PCM through [PipeWire](https://pipewire.org/) on Linux. It was extracted from the Aibell music player and has no managed runtime package dependencies. It uses the system PipeWire library and routes playback through the session's default audio sink.

- Use `PipeWireStream` to feed a PipeWire stream from your own realtime render callback.
- Use `PipeWirePlaybackEngine` to buffer audio from a PCM source on a background thread and control playback, seeking, volume, mute, balance, a ten-band equalizer, playback speed, and spectrum analysis.

## Requirements

- The .NET 10 SDK to build and test the library.
- For playback, little-endian Linux with PipeWire 0.3.70 or later (`libpipewire-0.3.so.0`), a running PipeWire daemon, a session manager such as WirePlumber, and an available audio sink.
- Windows can build the library and run the tests that don't need PipeWire. In a cross-platform application, use `PipeWireRuntime.IsAvailable` to decide whether to enable the PipeWire backend.

## Add a project reference

Reference the library from a .NET 10 project. Adjust the path to match your checkout.

```xml
<ItemGroup>
  <ProjectReference Include="../ManagedPipeWire/src/ManagedPipeWire/ManagedPipeWire.csproj" />
</ItemGroup>
```

## Play a tone

This example plays a 440 Hz tone for two seconds. The phase carries across callbacks to keep the waveform continuous.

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
        output[i] = sample;
        output[i + 1] = sample;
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

Each frame contains two interleaved 32-bit float samples, left then right, normally in the range `[-1, 1]`. Fill the whole callback buffer, writing zero for silence. Keep the callback free of locks, allocations, and blocking I/O. Perform control operations such as starting, stopping, and disposing on the application side, and serialize those operations.

## Play decoded audio

Implement [`IPcmSource`](src/ManagedPipeWire/IPcmSource.cs) around a decoder or generator. The [`PlaybackTrack`](src/ManagedPipeWire/PlaybackTrack.cs) factory receives the output rate and opens a fresh source producing stereo PCM at that rate. Perform channel conversion or resampling in the source when necessary. The engine owns each source returned by the factory and calls its `Read` and `Seek` methods on a producer thread. Return zero frames at end of input. A source can decline a seek by returning `false`.

Given a `PcmSourceFactory` called `openSource` and a known `TimeSpan` called `duration`:

```csharp
using var engine = new PipeWirePlaybackEngine(nodeName: "My player");

await engine.LoadAsync(new PlaybackTrack(openSource, duration));
await engine.SetVolumeAsync(0.5);
await engine.PlayAsync();

await engine.PauseAsync();
await engine.SeekAsync(TimeSpan.FromSeconds(10));
await engine.PlayAsync();
```

Keep the engine alive while playing. Use `Snapshot` to read state and `StateChanged` to receive position, end-of-track, and error updates. Event handlers can run on background threads, so dispatch UI updates to the UI thread. For a live source, omit the duration. A seekable source provides accurate seeks and allows a speed change to resume from the current source position. [libaibell](https://github.com/tiglate/libaibell) provides managed file decoders that can be adapted to this interface.

## Build and test

| Task | Bash | PowerShell | Make |
| --- | --- | --- | --- |
| Build | `./make.sh build` | `./make.ps1 build` | `make build` |
| Test | `./make.sh test` | `./make.ps1 test` | `make test` |
| Check whitespace | `./make.sh format --verify-no-changes` | `./make.ps1 format --verify-no-changes` | `make format ARGS=--verify-no-changes` |
| Build a local NuGet package | `./make.sh pack` | `./make.ps1 pack` | `make pack` |
| Clean | `./make.sh clean` | `./make.ps1 clean` | `make clean` |

The scripts default to `Debug`. Set `CONFIGURATION=Release` to build and package a release. Arguments after the action go to the underlying `dotnet` command. With Make, pass them through `ARGS`.

The NUnit suite covers SPA payload encoding and decoding, native layout, format selection, runtime checks, and transport controls. Tests in the `Hardware` category send generated audio through the configured PipeWire sink and exercise stream errors, pausing, seeking, and draining. They skip when the runtime check fails. To run just the tests that do not need live audio:

```bash
./make.sh test --filter 'TestCategory!=Hardware'
```

## License

[MIT](LICENSE).
