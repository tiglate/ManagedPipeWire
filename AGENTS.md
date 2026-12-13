# Repository Guidelines

## Project Structure

`ManagedPipeWire.slnx` opens the library in `src/ManagedPipeWire/` and its NUnit suite in `tests/ManagedPipeWire.Tests/`. `PipeWireStream.cs` and `NativeMethods.cs` handle native playback. `PipeWirePlaybackEngine.cs` manages transport and uses caller-provided PCM sources. SPA payloads, format selection, and audio processing live in the library project. The playback tests generate their own audio.

## Build and Development

Use the .NET 10 SDK from the repository root.

- `make build` builds the library and test projects.
- `make test` runs the full suite. To run only the unit tests, use `./make.sh test --filter 'TestCategory!=Hardware'`.
- `./make.sh format --verify-no-changes` checks C# whitespace without editing files.
- `make pack CONFIGURATION=Release` creates a local NuGet package. `make clean` clears build outputs.

The same actions are available through `./make.ps1` in PowerShell. For a runnable playback example, see the tone example in [README.md](README.md).

## Coding Style

Use four spaces for indentation, file-scoped namespaces, PascalCase for public types and members, and camelCase for locals and private fields. Add XML documentation comments to public APIs. The library build treats missing public documentation as an error. Keep allocations, locks, and blocking I/O out of PipeWire's realtime render callback.

## Testing

Name fixtures after the component they cover, such as `SpaPodTests`, and name test methods for the behavior they verify. Keep unit tests independent of the PipeWire daemon. Put tests that need a live stream in the NUnit `Hardware` category. These tests need Linux, the PipeWire library and daemon, a session manager such as WirePlumber, and an audio sink. Wait for observable playback progress with a timeout when testing asynchronous behavior. The repository has no minimum coverage threshold.

## Commits and Pull Requests

Use short, descriptive commit subjects in the imperative mood, following the existing “Extract standalone ManagedPipeWire library from Aibell” commit. In pull requests, explain the behavior change, link the relevant issue when available, and report which tests ran, including whether the live PipeWire tests ran.
