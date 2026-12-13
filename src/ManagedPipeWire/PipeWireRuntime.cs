using System.Runtime.InteropServices;

namespace ManagedPipeWire;

/// <summary>
/// Whether the managed PipeWire output can be used on this machine: there has to be a running
/// daemon to talk to. The check is cheap and does not open a connection.
/// </summary>
public static class PipeWireRuntime
{
    /// <summary>The name of the daemon's socket inside the runtime directory.</summary>
    private const string SocketName = "pipewire-0";

    /// <summary>Checks the platform, native library, and socket selected by the environment.</summary>
    /// <param name="problem">A description of the first failed check, or <see langword="null"/> on success.</param>
    /// <returns><see langword="true"/> when the prerequisites are present. This check does not connect to the daemon.</returns>
    public static bool IsAvailable(out string? problem)
    {
        if (!OperatingSystem.IsLinux())
        {
            problem = "PipeWire is only used on Linux.";
            return false;
        }

        if (!BitConverter.IsLittleEndian)
        {
            problem = "ManagedPipeWire requires a little-endian platform.";
            return false;
        }

        string remote = RemoteName();
        if (remote != "internal")
        {
            string? path = ResolveSocketPath(remote);
            if (path is null)
            {
                problem = "There is no runtime directory for the PipeWire socket.";
                return false;
            }
            if (!File.Exists(path))
            {
                problem = $"The PipeWire socket does not exist at '{path}'.";
                return false;
            }
        }
        problem = GetLibraryProblem()?.Message;
        return problem is null;
    }

    /// <summary>Resolves the socket selected by PIPEWIRE_REMOTE, which defaults to pipewire-0.</summary>
    /// <returns>The absolute remote path or the name under PIPEWIRE_RUNTIME_DIR, XDG_RUNTIME_DIR, or USERPROFILE,
    /// in that order. Returns <see langword="null"/> for an internal remote or when a relative name has no runtime directory.</returns>
    public static string? SocketPath() => ResolveSocketPath(RemoteName());

    private static string RemoteName() => Environment.GetEnvironmentVariable("PIPEWIRE_REMOTE") ?? SocketName;

    private static string? ResolveSocketPath(string remote)
    {
        if (remote == "internal") return null;
        if (Path.IsPathFullyQualified(remote)) return remote;
        string? runtimeDir = Environment.GetEnvironmentVariable("PIPEWIRE_RUNTIME_DIR")
            ?? Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            ?? Environment.GetEnvironmentVariable("USERPROFILE");
        return runtimeDir is null ? null : Path.Combine(runtimeDir, remote);
    }

    internal static Exception? GetLibraryProblem()
    {
        if (!NativeLibrary.TryLoad(NativeMethods.PipeWire, out nint library))
            return new DllNotFoundException($"The PipeWire library ({NativeMethods.PipeWire}) could not be loaded.");
        try
        {
            return NativeLibrary.TryGetExport(library, "pw_stream_set_param", out _)
                ? null
                : new PlatformNotSupportedException("ManagedPipeWire requires PipeWire 0.3.70 or later (pw_stream_set_param is missing).");
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }
}
