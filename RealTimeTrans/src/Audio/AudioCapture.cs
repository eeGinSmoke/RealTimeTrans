using NAudio.Wave;

namespace RealTimeTrans.Audio;

/// <summary>
/// Captures all system audio via WASAPI loopback, resamples it to
/// 16 kHz / 16-bit / mono (Whisper format), and writes it into an
/// <see cref="AudioBuffer"/>. Follows the default output device: capture restarts by itself when
/// the device changes or disappears.
/// </summary>
public class AudioCapture : IAudioSource
{
    private WasapiLoopbackCapture? _capture;
    private AudioBuffer _audioBuffer;

    // Target format for Whisper
    private const int TargetSampleRate = 16000;
    private const int TargetBitsPerSample = 16;
    private const int TargetChannels = 1;

    // A device switch fires several notifications; wait for them to settle.
    private const int RestartDelayMs = 300;
    private const int RetryDelayMs = 2000;
    private const long LevelStaleAfterMs = 300;

    private readonly object _captureLock = new();
    private DefaultRenderDeviceWatcher? _deviceWatcher;
    private bool _wantCapture;
    private int _restartVersion; // Newer restart requests and Stop() cancel older ones
    private bool _disposed;

    private float _level;
    private long _levelTick;

    public event EventHandler? CaptureStopped;
    public event Action<string>? Notice;

    public float CurrentLevel =>
        Environment.TickCount64 - Volatile.Read(ref _levelTick) > LevelStaleAfterMs ? 0f : Volatile.Read(ref _level);

    /// <summary>
    /// Whether the capture is currently running.
    /// </summary>
    public bool IsCapturing => _capture != null;

    /// <summary>
    /// The shared audio buffer that receives resampled PCM data.
    /// </summary>
    public AudioBuffer Buffer => _audioBuffer;

    public AudioCapture(AudioBuffer? audioBuffer = null)
    {
        _audioBuffer = audioBuffer ?? new AudioBuffer(
            sampleRate: TargetSampleRate,
            bytesPerSample: TargetBitsPerSample / 8,
            overlapSeconds: 0.5);
    }

    /// <summary>
    /// Begin capturing system audio via WASAPI loopback.
    /// </summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_captureLock)
        {
            if (_capture != null)
                return; // already capturing

            _wantCapture = true;
            OpenCapture();
            _deviceWatcher ??= new DefaultRenderDeviceWatcher(() => ScheduleRestart("音频设备已切换"));
        }
    }

    /// <summary>
    /// Stop capturing.
    /// </summary>
    public void Stop()
    {
        lock (_captureLock)
        {
            _wantCapture = false;
            Interlocked.Increment(ref _restartVersion);

            _deviceWatcher?.Dispose();
            _deviceWatcher = null;

            if (_capture == null)
                return;

            CloseCapture();
        }

        CaptureStopped?.Invoke(this, EventArgs.Empty);
    }

    private void OpenCapture()
    {
        var capture = new WasapiLoopbackCapture();
        capture.DataAvailable += OnDataAvailable;
        capture.RecordingStopped += OnRecordingStopped;
        try
        {
            capture.StartRecording();
        }
        catch
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
            capture.Dispose();
            throw;
        }
        _capture = capture;
    }

    private void CloseCapture()
    {
        var capture = _capture;
        if (capture == null)
            return;

        _capture = null;
        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;

        try
        {
            capture.StopRecording();
        }
        catch
        {
            // Device may have been removed; swallow.
        }

        try
        {
            capture.Dispose();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AudioCapture dispose failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Reopens capture on the current default device, retrying until one is available.
    /// Always runs off the capture thread: disposing a capture joins that thread.
    /// </summary>
    private void ScheduleRestart(string successNotice)
    {
        var version = Interlocked.Increment(ref _restartVersion);
        _ = Task.Run(async () =>
        {
            await Task.Delay(RestartDelayMs);

            var warned = false;
            while (Volatile.Read(ref _restartVersion) == version)
            {
                try
                {
                    lock (_captureLock)
                    {
                        if (!_wantCapture || Volatile.Read(ref _restartVersion) != version)
                            return;

                        CloseCapture();
                        OpenCapture();
                    }

                    Notice?.Invoke(successNotice);
                    return;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"AudioCapture restart failed: {ex.Message}");
                    if (!warned)
                    {
                        warned = true;
                        Notice?.Invoke("音频设备不可用，恢复后会自动继续");
                    }
                    await Task.Delay(RetryDelayMs);
                }
            }
        });
    }

    // ---------------------------------------------------------------
    //  WASAPI callback -- runs on a WASAPI thread
    // ---------------------------------------------------------------
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0 || sender is not WasapiLoopbackCapture capture)
            return;

        // WASAPI loopback always delivers 32-bit IEEE float samples.
        // Convert to 16-bit PCM, mix down to mono, and resample to 16 kHz.
        byte[] resampled = ConvertToTargetFormat(
            e.Buffer, e.BytesRecorded, capture.WaveFormat, out var peak);

        Volatile.Write(ref _level, peak);
        Volatile.Write(ref _levelTick, Environment.TickCount64);

        if (resampled.Length > 0)
        {
            _audioBuffer.Write(resampled, 0, resampled.Length);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            System.Diagnostics.Debug.WriteLine(
                $"AudioCapture recording stopped with error: {e.Exception.Message}");

            ScheduleRestart("音频捕获已恢复");
        }
    }

    // ---------------------------------------------------------------
    //  Format conversion pipeline
    // ---------------------------------------------------------------

    /// <summary>
    /// Convert raw WASAPI loopback bytes (32-bit float, device rate, stereo/multi)
    /// to 16-bit PCM, mono, 16 kHz.
    /// </summary>
    private static byte[] ConvertToTargetFormat(
        byte[] input, int bytesRecorded, WaveFormat sourceFormat, out float peak)
    {
        int sourceRate = sourceFormat.SampleRate;
        int sourceChannels = sourceFormat.Channels;
        int bytesPerFloatSample = 4; // 32-bit float

        int totalFloatSamples = bytesRecorded / bytesPerFloatSample;
        int totalSourceFrames = totalFloatSamples / sourceChannels;

        // Step 1: float32 -> float mono (mix channels)
        float[] monoFloat = new float[totalSourceFrames];

        if (sourceChannels == 1)
        {
            for (int i = 0; i < totalSourceFrames; i++)
            {
                monoFloat[i] = BitConverter.ToSingle(input, i * bytesPerFloatSample);
            }
        }
        else
        {
            for (int frame = 0; frame < totalSourceFrames; frame++)
            {
                float sum = 0f;
                int baseIdx = frame * sourceChannels * bytesPerFloatSample;
                for (int ch = 0; ch < sourceChannels; ch++)
                {
                    sum += BitConverter.ToSingle(input, baseIdx + ch * bytesPerFloatSample);
                }
                monoFloat[frame] = sum / sourceChannels;
            }
        }

        // Step 2: Resample to target rate using linear interpolation
        float[] resampled;
        if (sourceRate != TargetSampleRate)
        {
            double ratio = (double)sourceRate / TargetSampleRate;
            int outputLength = (int)(totalSourceFrames / ratio);
            resampled = new float[outputLength];

            for (int i = 0; i < outputLength; i++)
            {
                double srcPos = i * ratio;
                int idx = (int)srcPos;
                double frac = srcPos - idx;

                if (idx + 1 < totalSourceFrames)
                {
                    resampled[i] = (float)(monoFloat[idx] * (1.0 - frac) +
                                           monoFloat[idx + 1] * frac);
                }
                else if (idx < totalSourceFrames)
                {
                    resampled[i] = monoFloat[idx];
                }
            }
        }
        else
        {
            resampled = monoFloat;
        }

        // Step 3: float -> PCM16
        byte[] output = new byte[resampled.Length * 2];
        peak = 0f;
        for (int i = 0; i < resampled.Length; i++)
        {
            // Clamp to [-1, 1] and scale to Int16 range
            float sample = Math.Clamp(resampled[i], -1f, 1f);
            peak = Math.Max(peak, Math.Abs(sample));
            short pcm = (short)(sample * short.MaxValue);
            output[i * 2] = (byte)(pcm & 0xFF);
            output[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
        }

        return output;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Stop();
        GC.SuppressFinalize(this);
    }
}
