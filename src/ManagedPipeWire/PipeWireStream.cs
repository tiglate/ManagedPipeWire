using System.Runtime.InteropServices;

namespace ManagedPipeWire;

/// <summary>
/// A playback stream to the PipeWire daemon: it negotiates an audio format with the daemon and
/// hands the audio over through shared memory buffers on the realtime process callback.
///
/// </summary>
/// <remarks>Call the stream's control methods from one application thread or serialize them externally.
/// The render callback runs on a separate PipeWire thread and must never call those methods.</remarks>
public sealed unsafe class PipeWireStream : IDisposable
{
    /// <summary>Fills a PipeWire output buffer with interleaved left and right floating-point samples.</summary>
    /// <param name="output">The buffer owned by PipeWire. Fill all samples, using zero for silence, and use it only during the callback.</param>
    /// <remarks>This runs on the realtime thread. Avoid allocations, locks, I/O, and other blocking work.
    /// A thrown exception stops rendering and is exposed through <see cref="Failure"/>.</remarks>
    public delegate void RenderCallback(Span<float> output);

    /// <summary>How many frames to write when the daemon does not ask for a specific quantum.</summary>
    private const int BufferFrames = 1024;

    private static readonly Lazy<bool> Initialization = new(() =>
    {
        if (PipeWireRuntime.GetLibraryProblem() is { } problem) throw problem;
        NativeMethods.PwInit(0, 0);
        return true;
    });

    private readonly Func<Span<float>, object?> render;
    private readonly object lifetimeGate = new();
    private readonly ManualResetEventSlim readyGate = new(false);
    private GCHandle selfHandle;
    private nint eventsPtr;
    private nint threadLoop;
    private nint stream;
    private volatile bool running;
    private volatile bool ready;
    private volatile uint sampleRate = FormatChooser.PreferredRate;
    private volatile bool disposed;
    private volatile Exception? failure;
    private volatile int queueError;
    private long framesWritten;
    private volatile object? queuedEnd;
    private bool drainRequested;
    private volatile bool drained;

    /// <summary>Opens a stream routed to the session manager's default audio sink.</summary>
    /// <param name="render">The realtime callback supplying stereo floating-point PCM.</param>
    /// <param name="nodeName">The stream name shown by PipeWire and desktop mixers.</param>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="nodeName"/> is empty or whitespace.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform or installed PipeWire version is unsupported.</exception>
    /// <exception cref="DllNotFoundException">The native PipeWire library is missing.</exception>
    /// <exception cref="IOException">The PipeWire socket, stream, or thread loop could not be opened.</exception>
    public PipeWireStream(RenderCallback render, string nodeName = "ManagedPipeWire")
        : this(Adapt(render), nodeName)
    {
    }

    private static Func<Span<float>, object?> Adapt(RenderCallback render)
    {
        ArgumentNullException.ThrowIfNull(render);
        return output =>
        {
            render(output);
            return null;
        };
    }

    internal static PipeWireStream OpenPlayback(Func<Span<float>, object?> render, string nodeName) => new(render, nodeName);

    private PipeWireStream(Func<Span<float>, object?> render, string nodeName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeName);
        if (!OperatingSystem.IsLinux() || !BitConverter.IsLittleEndian)
            throw new PlatformNotSupportedException("ManagedPipeWire requires little-endian Linux.");
        this.render = render;

        bool succeeded = false;
        try
        {
            _ = Initialization.Value;
            selfHandle = GCHandle.Alloc(this);
            NativeMethods.PwStreamEvents* events = (NativeMethods.PwStreamEvents*)NativeMemory.AllocZeroed((nuint)sizeof(NativeMethods.PwStreamEvents));
            events->Version = NativeMethods.PwVersionStreamEvents;
            events->StateChanged = (nint)(delegate* unmanaged<nint, int, int, nint, void>)&OnStateChanged;
            events->ParamChanged = (nint)(delegate* unmanaged<nint, uint, nint, void>)&OnParamChanged;
            events->Process = (nint)(delegate* unmanaged<nint, void>)&OnProcess;
            events->Drained = (nint)(delegate* unmanaged<nint, void>)&OnDrained;
            eventsPtr = (nint)events;

            threadLoop = NativeMethods.PwThreadLoopNew(nodeName, 0);
            if (threadLoop == 0)
            {
                throw new IOException("The PipeWire thread loop could not be created.");
            }

            nint loop = NativeMethods.PwThreadLoopGetLoop(threadLoop);
            nint props = NativeMethods.PwPropertiesNewString(
                "media.type=Audio media.category=Playback media.role=Music node.autoconnect=true");
            stream = NativeMethods.PwStreamNewSimple(loop, nodeName, props, eventsPtr, GCHandle.ToIntPtr(selfHandle));
            if (stream == 0)
            {
                throw new IOException("The PipeWire stream could not be created.");
            }

            byte[] formatBytes = FormatPod(new AudioFormat(SampleRate, (uint)Channels, SpaAudioFormat.F32Le), SpaParams.EnumFormat).Write();
            fixed (byte* formatPtr = formatBytes)
            {
                nint paramPtr = (nint)formatPtr;
                uint flags = NativeMethods.PwStreamFlagAutoconnect
                    | NativeMethods.PwStreamFlagInactive
                    | NativeMethods.PwStreamFlagMapBuffers
                    | NativeMethods.PwStreamFlagRtProcess;
                int connectResult = NativeMethods.PwStreamConnect(
                    stream,
                    NativeMethods.PwDirectionOutput,
                    NativeMethods.PwIdAny,
                    flags,
                    &paramPtr,
                    1);
                if (connectResult < 0)
                {
                    throw new IOException($"The PipeWire stream could not connect (error {connectResult}).");
                }
            }

            if (NativeMethods.PwThreadLoopStart(threadLoop) < 0)
            {
                throw new IOException("The PipeWire thread loop could not be started.");
            }

            succeeded = true;
        }
        finally
        {
            if (!succeeded)
            {
                Cleanup();
            }
        }
    }

    /// <summary>Gets the stream sample rate in frames per second. Read after <see cref="WaitUntilReady"/>.</summary>
    public uint SampleRate => sampleRate;

    /// <summary>How many channels the stream carries.</summary>
    public static int Channels => AudioChannels.Channels;

    /// <summary>The failure that stopped the stream, if any.</summary>
    public Exception? Failure => failure ?? (queueError < 0 ? new IOException($"PipeWire could not queue audio (error {queueError}).") : null);

    /// <summary>True when PipeWire has bound the stream and the stream is usable.</summary>
    public bool Ready => ready && !disposed && failure is null && queueError == 0;

    /// <summary>Gets the total number of frames rendered by the callback and successfully submitted to PipeWire.</summary>
    public long FramesWritten => Interlocked.Read(ref framesWritten);

    /// <summary>Waits for the daemon to bind the stream so playback can start.</summary>
    /// <param name="timeout">The maximum time to wait.</param>
    /// <returns><see langword="true"/> when the stream is ready.</returns>
    /// <exception cref="TimeoutException">The stream was not ready before the timeout elapsed.</exception>
    /// <exception cref="InvalidOperationException">The stream failed during setup.</exception>
    /// <exception cref="ObjectDisposedException">The stream has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is outside the range supported by <see cref="ManualResetEventSlim.Wait(TimeSpan)"/>.</exception>
    public bool WaitUntilReady(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        readyGate.Wait(timeout);
        if (Failure is { } error)
            throw new InvalidOperationException("The PipeWire stream could not be set up.", error);
        if (Ready) return true;
        throw new TimeoutException("The PipeWire stream was not ready in time.");
    }

    /// <summary>Starts or resumes rendering and asks PipeWire to restore the stream's master volume to unity.</summary>
    /// <exception cref="ObjectDisposedException">The stream has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The stream has failed or could not be activated.</exception>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        NativeMethods.PwThreadLoopLock(threadLoop);
        try
        {
            if (Failure is { } error)
                throw new InvalidOperationException("The PipeWire stream has failed.", error);
            if (running) return;

            ResetMasterVolume();
            int result = NativeMethods.PwStreamSetActive(stream, true);
            if (result < 0)
            {
                var activationError = new IOException($"PipeWire could not activate the stream (error {result}).");
                SetFailure(activationError);
                throw new InvalidOperationException("The PipeWire stream could not start.", activationError);
            }
            running = true;
        }
        finally { NativeMethods.PwThreadLoopUnlock(threadLoop); }
    }

    /// <summary>
    /// Resets the master gain that WirePlumber can restore for the Music role. Desktop mixer
    /// channel gains and mute are preserved. Called with the thread loop locked.
    /// </summary>
    private void ResetMasterVolume()
    {
        byte[] pod = MasterVolumePod().Write();
        fixed (byte* podPtr = pod)
        {
            _ = NativeMethods.PwStreamSetParam(stream, SpaParams.Props, (nint)podPtr);
        }
    }

    internal static SpaPod MasterVolumePod() =>
        SpaPod.Object(SpaObjectType.Props, SpaParams.Props, new SpaProperty(SpaPropVolume, SpaPropFlags.None, SpaPod.Float(1f)));

    /// <summary>SPA_PROP_volume: SPA_PROP_START_Audio (0x10000) + 3.</summary>
    internal const uint SpaPropVolume = 0x10003;

    /// <summary>Stops filling the shared buffer and pauses the PipeWire stream.</summary>
    public void Stop()
    {
        if (!running) return;
        running = false;
        if (threadLoop != 0 && stream != 0)
        {
            NativeMethods.PwThreadLoopLock(threadLoop);
            try
            {
                int result = NativeMethods.PwStreamSetActive(stream, false);
                if (result < 0) SetFailure(new IOException($"PipeWire could not deactivate the stream (error {result})."));
            }
            finally
            {
                NativeMethods.PwThreadLoopUnlock(threadLoop);
            }
        }
    }

    internal object? QueuedEnd => queuedEnd;
    internal bool Drained => drained;

    internal void Drain()
    {
        NativeMethods.PwThreadLoopLock(threadLoop);
        try
        {
            drainRequested = true;
            int result = NativeMethods.PwStreamFlush(stream, true);
            if (result < 0) SetFailure(new IOException($"PipeWire could not drain the stream (error {result})."));
        }
        finally { NativeMethods.PwThreadLoopUnlock(threadLoop); }
    }

    /// <summary>Stops rendering and releases the stream and its native resources.</summary>
    public void Dispose()
    {
        lock (lifetimeGate)
        {
            if (disposed) return;
            disposed = true;
            running = false;
            Cleanup();
        }
    }

    private void SetFailure(Exception error) => Interlocked.CompareExchange(ref failure, error, null);

    private void Cleanup()
    {
        if (threadLoop != 0)
        {
            NativeMethods.PwThreadLoopStop(threadLoop);
        }
        if (stream != 0)
        {
            NativeMethods.PwStreamDestroy(stream);
            stream = 0;
        }
        if (threadLoop != 0)
        {
            NativeMethods.PwThreadLoopDestroy(threadLoop);
            threadLoop = 0;
        }
        if (eventsPtr != 0)
        {
            NativeMemory.Free((void*)eventsPtr);
            eventsPtr = 0;
        }
        if (selfHandle.IsAllocated)
        {
            selfHandle.Free();
        }
        readyGate.Dispose();
    }

    [UnmanagedCallersOnly]
    private static void OnStateChanged(nint data, int oldState, int state, nint error)
    {
        if (data == 0) return;
        if (GCHandle.FromIntPtr(data).Target is not PipeWireStream self || self.disposed) return;

        if (state == NativeMethods.PwStreamStateError)
        {
            string message = error != 0
                ? Marshal.PtrToStringUTF8(error) ?? "The PipeWire stream failed."
                : "The PipeWire stream failed.";
            self.SetFailure(new IOException(message));
            self.readyGate.Set();
        }
        else if (state is NativeMethods.PwStreamStatePaused or NativeMethods.PwStreamStateStreaming)
        {
            self.ready = true;
            self.readyGate.Set();
            if (state == NativeMethods.PwStreamStatePaused && self.running && self.Ready && !self.drainRequested)
            {
                int result = NativeMethods.PwStreamSetActive(self.stream, true);
                if (result < 0) self.SetFailure(new IOException($"PipeWire could not reactivate the stream (error {result})."));
            }
        }
        else if (state == NativeMethods.PwStreamStateUnconnected && oldState != NativeMethods.PwStreamStateUnconnected)
        {
            self.ready = false;
            self.SetFailure(new IOException("The PipeWire stream was disconnected."));
            self.readyGate.Set();
        }
    }

    [UnmanagedCallersOnly]
    private static void OnParamChanged(nint data, uint id, nint param)
    {
        if (data == 0 || param == 0 || id != SpaParams.Format) return;
        if (GCHandle.FromIntPtr(data).Target is not PipeWireStream self || self.disposed) return;

        try
        {
            uint bodySize = *(uint*)param;
            int totalBytes = SpaPod.AllocatedSize((int)bodySize);
            ReadOnlySpan<byte> raw = new((void*)param, totalBytes);
            SpaPod pod = SpaPod.Read(raw);
            foreach (SpaProperty prop in pod.Properties)
            {
                if (prop.Key == SpaFormatKeys.Rate && prop.Value.Type == SpaPodType.Int)
                {
                    int rate = prop.Value.AsInt();
                    if (rate > 0) self.sampleRate = (uint)rate;
                }
            }
        }
        catch
        {
            // Keep the preferred rate if the daemon's format POD cannot be parsed.
        }
    }

    [UnmanagedCallersOnly]
    private static void OnDrained(nint data)
    {
        if (data != 0 && GCHandle.FromIntPtr(data).Target is PipeWireStream self && !self.disposed)
            self.drained = true;
    }

    [UnmanagedCallersOnly]
    private static void OnProcess(nint data)
    {
        if (data == 0) return;
        if (GCHandle.FromIntPtr(data).Target is not PipeWireStream self || self.disposed || self.stream == 0) return;

        NativeMethods.PwBuffer* pwBuffer = NativeMethods.PwStreamDequeueBuffer(self.stream);
        if (pwBuffer == null) return;

        uint renderedFrames = 0;
        object? end = null;
        pwBuffer->Size = 0;
        try
        {
            NativeMethods.SpaBuffer* spaBuffer = pwBuffer->Buffer;
            if (spaBuffer == null || spaBuffer->NDatas == 0 || spaBuffer->Datas == null) return;

            NativeMethods.SpaData* spaData = &spaBuffer->Datas[0];
            if (spaData->Chunk == null) return;
            spaData->Chunk->Size = 0;
            if (spaData->Data == 0) return;

            int stride = Channels * sizeof(float);
            uint maxFrames = spaData->MaxSize / (uint)stride;
            if (maxFrames == 0) return;

            uint requested = pwBuffer->Requested > 0
                ? (uint)Math.Min(pwBuffer->Requested, maxFrames)
                : Math.Min(maxFrames, (uint)BufferFrames);

            Span<float> destination = new((void*)spaData->Data, (int)(requested * (uint)Channels));
            if (self.running && self.failure is null && self.queueError == 0)
            {
                try
                {
                    end = self.render(destination);
                    renderedFrames = requested;
                }
                catch (Exception exception)
                {
                    destination.Clear();
                    self.SetFailure(exception);
                }
            }
            else
            {
                destination.Clear();
            }

            spaData->Chunk->Offset = 0;
            spaData->Chunk->Stride = stride;
            spaData->Chunk->Size = requested * (uint)stride;
            spaData->Chunk->Flags = 0;
            pwBuffer->Size = requested;
        }
        catch (Exception exception)
        {
            self.SetFailure(exception);
        }
        finally
        {
            int result = NativeMethods.PwStreamQueueBuffer(self.stream, pwBuffer);
            if (result < 0) self.queueError = result;
            else
            {
                if (renderedFrames > 0) Interlocked.Add(ref self.framesWritten, renderedFrames);
                // The control thread may drain as soon as it observes this marker.
                if (end is not null) self.queuedEnd = end;
            }
        }
    }

    /// <summary>Builds the format the client asks the daemon for.</summary>
    internal static SpaPod FormatPod(AudioFormat format, uint paramId = SpaParams.Format) =>
        SpaPod.Object(SpaObjectType.Format, paramId,
            new SpaProperty(SpaFormatKeys.MediaType, SpaPropFlags.None, SpaPod.Id(SpaMediaType.Audio)),
            new SpaProperty(SpaFormatKeys.MediaSubtype, SpaPropFlags.None, SpaPod.Id(SpaMediaSubtype.Raw)),
            new SpaProperty(SpaFormatKeys.Format, SpaPropFlags.None, SpaPod.Id(format.Format)),
            new SpaProperty(SpaFormatKeys.Rate, SpaPropFlags.None, SpaPod.Int((int)format.SampleRate)),
            new SpaProperty(SpaFormatKeys.Channels, SpaPropFlags.None, SpaPod.Int((int)format.Channels)),
            new SpaProperty(SpaFormatKeys.Position, SpaPropFlags.None,
                SpaPod.ArrayPod(SpaPod.Id(0), SpaPod.Id(SpaAudioPosition.FrontLeft), SpaPod.Id(SpaAudioPosition.FrontRight))));

    /// <summary>Reads the formats out of the daemon's answer.</summary>
    internal static List<AudioFormat> ReadFormats(SpaPod param)
    {
        List<AudioFormat> formats = [];
        foreach (SpaPod child in param.Children)
        {
            if (child.Type != SpaPodType.Object) continue;
            uint rate = 0, channels = 0;
            foreach (SpaProperty property in child.Properties)
            {
                if ((property.Key == SpaFormatKeys.Rate || property.Key == SpaParamKey.Rate) && property.Value.Type == SpaPodType.Int)
                    rate = (uint)property.Value.AsInt();
                if ((property.Key == SpaFormatKeys.Channels || property.Key == SpaParamKey.Channels) && property.Value.Type == SpaPodType.Int)
                    channels = (uint)property.Value.AsInt();
            }
            if (rate > 0 && channels > 0) formats.Add(new AudioFormat(rate, channels, SpaAudioFormat.F32Le));
        }
        return formats;
    }
}
