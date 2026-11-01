using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace RealTimeTrans.Audio;

/// <summary>
/// Captures what every other program plays, using Windows process loopback. Unlike loopback on an
/// output device, it taps the programs' audio rather than the device's, so it's meant to keep
/// working while the system is turned down or muted. Needs a recent Windows, and
/// <see cref="StartRecording"/> throws where that isn't available.
/// </summary>
public sealed class ProcessLoopbackCapture : IWaveIn
{
    private const string ProcessLoopbackDevice = "VAD\\Process_Loopback";
    private const int ActivationTypeProcessLoopback = 1;
    private const int ModeExcludeTargetProcessTree = 1;
    private const ushort VtBlob = 65;

    private const int SampleRate = 44100;
    private const int Channels = 2;
    private const long BufferDuration100Ns = 2_000_000; // 200 ms
    private const int ActivationTimeoutMs = 5000;
    private const int StartTimeoutMs = ActivationTimeoutMs + 2000;
    private const int JoinTimeoutMs = 2000;

    private static readonly Guid AudioClientIid = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    private readonly ManualResetEvent _stop = new(false);
    private Thread? _thread;

    public WaveFormat WaveFormat { get; set; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);

    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        Exception? startFailure = null;
        var started = new ManualResetEventSlim(false); // Not disposed: a late thread may still set it

        // Core Audio objects shouldn't be created on an STA thread, so all of it lives on this one.
        _thread = new Thread(() => Run(error =>
        {
            startFailure = error;
            started.Set();
        }))
        {
            IsBackground = true,
            Name = "ProcessLoopbackCapture",
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();

        if (!started.Wait(StartTimeoutMs))
        {
            _stop.Set();
            throw new TimeoutException("进程环回启动超时");
        }
        if (startFailure != null)
            throw startFailure;
    }

    public void StopRecording() => _stop.Set();

    private void Run(Action<Exception?> reportStarted)
    {
        var reported = false;
        Exception? failure = null;

        try
        {
            using var client = new AudioClient((IAudioClient)Activate());

            // The sample format Microsoft's process loopback sample asks for. This kind of client
            // has no mix format to query, and Windows converts to whatever is requested here.
            client.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm,
                BufferDuration100Ns, 0, new WaveFormat(SampleRate, 16, Channels), Guid.Empty);

            using var ready = new AutoResetEvent(false);
            client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle());

            var captureClient = client.AudioCaptureClient;
            client.Start();

            reported = true;
            reportStarted(null);

            var waits = new WaitHandle[] { _stop, ready };
            while (WaitHandle.WaitAny(waits) != 0)
                ReadPackets(captureClient);

            client.Stop();
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        if (reported)
            RecordingStopped?.Invoke(this, new StoppedEventArgs(failure));
        else
            reportStarted(failure ?? new InvalidOperationException("进程环回没有启动"));
    }

    private void ReadPackets(AudioCaptureClient captureClient)
    {
        while (captureClient.GetNextPacketSize() > 0)
        {
            var source = captureClient.GetBuffer(out var frames, out var flags);
            var samples = frames * Channels;
            var pcm = new short[samples];
            if ((flags & AudioClientBufferFlags.Silent) == 0)
                Marshal.Copy(source, pcm, 0, samples);
            captureClient.ReleaseBuffer(frames);

            // Same format as device loopback, so both share one conversion path.
            var output = new byte[samples * sizeof(float)];
            for (var i = 0; i < samples; i++)
                BitConverter.TryWriteBytes(output.AsSpan(i * sizeof(float)), pcm[i] / 32768f);

            DataAvailable?.Invoke(this, new WaveInEventArgs(output, output.Length));
        }
    }

    /// <summary>Activates an audio client that hears every program except this one.</summary>
    private static object Activate()
    {
        var parameters = new ActivationParams
        {
            ActivationType = ActivationTypeProcessLoopback,
            TargetProcessId = (uint)Environment.ProcessId,
            ProcessLoopbackMode = ModeExcludeTargetProcessTree,
        };

        var parametersPtr = Marshal.AllocHGlobal(Marshal.SizeOf<ActivationParams>());
        var variantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
        try
        {
            Marshal.StructureToPtr(parameters, parametersPtr, false);
            Marshal.StructureToPtr(new PropVariantBlob
            {
                Vt = VtBlob,
                Size = (uint)Marshal.SizeOf<ActivationParams>(),
                Data = parametersPtr,
            }, variantPtr, false);

            var handler = new ActivationHandler();
            ActivateAudioInterfaceAsync(ProcessLoopbackDevice, AudioClientIid, variantPtr, handler, out _);

            if (!handler.Completed.WaitOne(ActivationTimeoutMs))
                throw new TimeoutException("进程环回激活超时");

            Marshal.ThrowExceptionForHR(handler.Result);
            return handler.ActivatedInterface ?? throw new InvalidOperationException("进程环回没有返回音频接口");
        }
        finally
        {
            Marshal.FreeHGlobal(variantPtr);
            Marshal.FreeHGlobal(parametersPtr);
        }
    }

    public void Dispose()
    {
        _stop.Set();

        // Stopping from inside a capture callback must not wait on its own thread.
        if (_thread != null && _thread != Thread.CurrentThread)
            _thread.Join(JoinTimeoutMs);
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        IActivateCompletionHandler completionHandler,
        out IActivateOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    // PROPVARIANT holding a BLOB. Field layout matches the native union on x64, the only target.
    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint Size;
        public IntPtr Data;
    }

    // Public and COM-visible, because Windows asks the handler for these interfaces by IID.
    [ComVisible(true), ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateOperation
    {
        void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComVisible(true), ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivateCompletionHandler
    {
        void ActivateCompleted(IActivateOperation activateOperation);
    }

    // Windows requires the handler to be agile, as it calls back on a thread of its own.
    [ComVisible(true), ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class ActivationHandler : IActivateCompletionHandler, IAgileObject
    {
        public ManualResetEvent Completed { get; } = new(false);
        public int Result { get; private set; }
        public object? ActivatedInterface { get; private set; }

        public void ActivateCompleted(IActivateOperation activateOperation)
        {
            activateOperation.GetActivateResult(out var result, out var activated);
            Result = result;
            ActivatedInterface = activated;
            Completed.Set();
        }
    }
}
