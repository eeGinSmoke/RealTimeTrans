using NAudio.CoreAudioApi;
using NAudio.Wave;
using RealTimeTrans.Services;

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

    // Output device meters show the current instant, so a pause between words reads as silence.
    private const int MeterSamples = 5;
    private const int MeterSampleIntervalMs = 100;
    private const float AudibleMeterLevel = 0.01f;

    private readonly object _captureLock = new();
    private DefaultRenderDeviceWatcher? _deviceWatcher;
    private bool _wantCapture;
    private int _restartVersion; // Newer restart requests and Stop() cancel older ones
    private bool _disposed;

    private float _level;
    private long _levelTick;
    private float _peakSinceTake;
    private string? _captureDeviceId;
    private string? _captureDeviceName;

    public event EventHandler? CaptureStopped;
    public event Action<string>? Notice;

    public float CurrentLevel =>
        Environment.TickCount64 - Volatile.Read(ref _levelTick) > LevelStaleAfterMs ? 0f : Volatile.Read(ref _level);

    public float TakePeak() => Interlocked.Exchange(ref _peakSinceTake, 0f);

    public string? DiagnoseSilence()
    {
        var captureId = _captureDeviceId;
        if (captureId == null)
            return null;

        using var enumerator = new MMDeviceEnumerator();
        var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
        try
        {
            var peaks = new float[endpoints.Count];
            for (var sample = 0; sample < MeterSamples; sample++)
            {
                for (var i = 0; i < endpoints.Count; i++)
                    peaks[i] = Math.Max(peaks[i], endpoints[i].AudioMeterInformation.MasterPeakValue);
                Thread.Sleep(MeterSampleIntervalMs);
            }

            AppLog.Write("输出设备音量: " + string.Join("，", endpoints.Select((d, i) =>
                $"{d.FriendlyName}={peaks[i]:0.000}{(d.ID == captureId ? "(捕获中)" : string.Empty)}")));

            string? soundingElsewhere = null;
            for (var i = 0; i < endpoints.Count; i++)
            {
                if (peaks[i] < AudibleMeterLevel)
                    continue;
                if (endpoints[i].ID == captureId)
                    return $"「{_captureDeviceName}」在放声音但捕获不到，播放器可能开了独占模式";
                soundingElsewhere ??= endpoints[i].FriendlyName;
            }

            return soundingElsewhere != null
                ? $"声音在「{soundingElsewhere}」上播放，这里只听默认输出设备「{_captureDeviceName}」"
                : null;
        }
        finally
        {
            foreach (var endpoint in endpoints)
                endpoint.Dispose();
        }
    }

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
        var device = WasapiLoopbackCapture.GetDefaultLoopbackCaptureDevice();
        var capture = new WasapiLoopbackCapture(device);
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
        _captureDeviceId = device.ID;
        _captureDeviceName = device.FriendlyName;
        AppLog.Write($"开始捕获: 设备={device.FriendlyName} 格式={capture.WaveFormat}");
    }

    private void CloseCapture()
    {
        var capture = _capture;
        if (capture == null)
            return;

        _capture = null;
        _captureDeviceId = null;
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
                    AppLog.Write($"重启捕获失败: {ex.Message}");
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
        if (peak > Volatile.Read(ref _peakSinceTake))
            Volatile.Write(ref _peakSinceTake, peak);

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
            AppLog.Write($"捕获中断: {e.Exception.Message}");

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
