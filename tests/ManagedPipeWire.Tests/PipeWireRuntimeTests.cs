using NUnit.Framework;

namespace ManagedPipeWire.Tests;

[TestFixture]
[NonParallelizable]
public sealed class PipeWireRuntimeTests
{
    private static readonly string[] Variables = ["PIPEWIRE_REMOTE", "PIPEWIRE_RUNTIME_DIR", "XDG_RUNTIME_DIR", "USERPROFILE"];
    private string?[] previous = [];

    [SetUp]
    public void ClearRuntimeEnvironment()
    {
        previous = Variables.Select(Environment.GetEnvironmentVariable).ToArray();
        foreach (string variable in Variables) Environment.SetEnvironmentVariable(variable, null);
    }

    [TearDown]
    public void RestoreRuntimeEnvironment()
    {
        for (int i = 0; i < Variables.Length; i++) Environment.SetEnvironmentVariable(Variables[i], previous[i]);
    }

    [Test]
    public void SocketPathIsNullWithoutARuntimeDirectory()
    {
        Assert.That(PipeWireRuntime.SocketPath(), Is.Null);
    }

    [Test]
    public void SocketPathUsesXdgRuntimeDirectoryByDefault()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.GetTempPath());
        Assert.That(PipeWireRuntime.SocketPath(), Is.EqualTo(Path.Combine(Path.GetTempPath(), "pipewire-0")));
    }

    [Test]
    public void PipeWireRuntimeDirectoryOverridesXdgRuntimeDirectory()
    {
        string runtimeDir = Path.Combine(Path.GetTempPath(), "managedpipewire-socket");
        Environment.SetEnvironmentVariable("PIPEWIRE_RUNTIME_DIR", runtimeDir);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.GetTempPath());
        Assert.That(PipeWireRuntime.SocketPath(), Is.EqualTo(Path.Combine(runtimeDir, "pipewire-0")));
    }

    [Test]
    public void NamedRemoteUsesTheRuntimeDirectoryFallback()
    {
        Environment.SetEnvironmentVariable("PIPEWIRE_REMOTE", "custom-remote");
        Environment.SetEnvironmentVariable("USERPROFILE", Path.GetTempPath());
        Assert.That(PipeWireRuntime.SocketPath(), Is.EqualTo(Path.Combine(Path.GetTempPath(), "custom-remote")));
    }

    [Test]
    public void AbsoluteRemoteNeedsNoRuntimeDirectory()
    {
        string absolute = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "custom-remote"));
        Environment.SetEnvironmentVariable("PIPEWIRE_REMOTE", absolute);
        Assert.That(PipeWireRuntime.SocketPath(), Is.EqualTo(absolute));
    }

    [Test]
    public void InternalRemoteHasNoSocketPath()
    {
        Environment.SetEnvironmentVariable("PIPEWIRE_REMOTE", "internal");
        Environment.SetEnvironmentVariable("PIPEWIRE_RUNTIME_DIR", Path.GetTempPath());
        Assert.That(PipeWireRuntime.SocketPath(), Is.Null);
    }

    [Test]
    public void IsAvailableRejectsPlatformsWithoutPipeWireSupport()
    {
        if (OperatingSystem.IsLinux()) Assert.Ignore("This check requires a non-Linux platform.");
        Assert.That(PipeWireRuntime.IsAvailable(out string? problem), Is.False);
        Assert.That(problem, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void IsAvailableReportsTheMissingRemote()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("PipeWire only runs on Linux.");
        DirectoryInfo directory = Directory.CreateTempSubdirectory("managedpipewire-no-socket-");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("PIPEWIRE_REMOTE", "custom-remote");
            Assert.That(PipeWireRuntime.IsAvailable(out string? problem), Is.False);
            Assert.That(problem, Does.Contain("custom-remote"));
        }
        finally
        {
            directory.Delete();
        }
    }
}
