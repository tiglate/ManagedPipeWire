using System.Diagnostics;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace ManagedPipeWire.Tests;

[TestFixture]
[Category("Hardware")]
[NonParallelizable]
public sealed class PipeWireDaemonTests
{
    private const string RemoteVariable = "PIPEWIRE_REMOTE";
    private const string CoreName = "managedpipewire-test";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task DisconnectWhilePausedInvalidatesTheStreamAndPlaybackCanReconnect()
    {
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian)
            Assert.Ignore("The private PipeWire daemon test requires little-endian Linux.");
        if (PipeWireRuntime.GetLibraryProblem() is { } problem) Assert.Ignore(problem.Message);
        DirectoryInfo runtimeDirectory = Directory.CreateTempSubdirectory("mpw-");
        string socket = Path.Combine(runtimeDirectory.FullName, CoreName);
        string? previousManaged = Environment.GetEnvironmentVariable(RemoteVariable);
        string? previousNative = Marshal.PtrToStringUTF8(GetEnv(RemoteVariable));
        try
        {
            // PipeWire reads libc's environment. The managed availability probe reads .NET's copy.
            Assert.That(SetEnv(RemoteVariable, socket, 1), Is.Zero);
            Environment.SetEnvironmentVariable(RemoteVariable, socket);
            await using var daemon = await StartDaemonAsync(runtimeDirectory.FullName, socket);
            Assert.That(PipeWireRuntime.IsAvailable(out string? unavailable), Is.True, unavailable);
            Assert.That(PipeWireRuntime.SocketPath(), Is.EqualTo(socket));

            using var probe = new PipeWireStream(output => output.Clear());
            Assert.That(probe.WaitUntilReady(Timeout), Is.True);
            using var engine = new PipeWirePlaybackEngine("ManagedPipeWire recovery test");
            int openings = 0;
            await engine.LoadAsync(new PlaybackTrack((_, _) =>
            {
                openings++;
                return ValueTask.FromResult<IPcmSource>(new Silence());
            }));
            await engine.PlayAsync().WaitAsync(Timeout);
            await engine.PauseAsync();

            await daemon.DisposeAsync();
            Assert.That(SpinWait.SpinUntil(() => probe.Failure is not null, Timeout), Is.True);
            Assert.That(probe.Ready, Is.False);
            Assert.That(() => probe.WaitUntilReady(TimeSpan.Zero), Throws.InvalidOperationException);
            var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += (_, state) =>
            {
                if (state.Status == PlaybackStatus.Faulted) faulted.TrySetResult();
            };
            // The two streams receive the disconnect on independent native loops.
            try { await engine.PlayAsync().WaitAsync(Timeout); }
            catch (InvalidOperationException) { }
            await faulted.Task.WaitAsync(Timeout);

            await using var replacement = await StartDaemonAsync(runtimeDirectory.FullName, socket);
            await engine.PlayAsync().WaitAsync(Timeout);
            Assert.That(engine.Snapshot.Status, Is.EqualTo(PlaybackStatus.Playing));
            Assert.That(engine.Snapshot.Error, Is.Null);
            Assert.That(openings, Is.EqualTo(2));
            await engine.StopAsync();
        }
        finally
        {
            if (previousNative is null) UnsetEnv(RemoteVariable);
            else SetEnv(RemoteVariable, previousNative, 1);
            Environment.SetEnvironmentVariable(RemoteVariable, previousManaged);
            runtimeDirectory.Delete(recursive: true);
        }
    }

    private static async Task<TestDaemon> StartDaemonAsync(string runtimeDirectory, string socket)
    {
        var command = new ProcessStartInfo("pipewire") { UseShellExecute = false, RedirectStandardError = true };
        command.Environment["PIPEWIRE_RUNTIME_DIR"] = runtimeDirectory;
        command.Environment["PIPEWIRE_CORE"] = CoreName;
        command.Environment.Remove(RemoteVariable);
        Process process;
        try
        {
            process = Process.Start(command)!;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 2)
        {
            Assert.Ignore("The private daemon test requires the pipewire executable in PATH.");
            throw;
        }

        var daemon = new TestDaemon(process, socket);
        try
        {
            Assert.That(SpinWait.SpinUntil(() => File.Exists(socket) || process.HasExited, Timeout), Is.True,
                "The private PipeWire daemon did not create its socket.");
            if (process.HasExited) Assert.Fail(await daemon.Errors.WaitAsync(Timeout));
            return daemon;
        }
        catch
        {
            await daemon.DisposeAsync();
            throw;
        }
    }

    private sealed class TestDaemon(Process process, string socket) : IAsyncDisposable
    {
        private bool disposed;
        public Task<string> Errors { get; } = process.StandardError.ReadToEndAsync();

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            using (process)
            {
                if (!process.HasExited) process.Kill();
                await process.WaitForExitAsync().WaitAsync(Timeout);
                await Errors.WaitAsync(Timeout);
            }
            File.Delete(socket);
        }
    }

    private sealed class Silence : IPcmSource
    {
        public int Read(Span<float> destination, int frames)
        {
            destination.Clear();
            return frames;
        }

        public bool Seek(long frame) => true;
        public void Dispose() { }
    }

    [DllImport("libc", EntryPoint = "getenv")]
    private static extern nint GetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int SetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    [DllImport("libc", EntryPoint = "unsetenv")]
    private static extern int UnsetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
