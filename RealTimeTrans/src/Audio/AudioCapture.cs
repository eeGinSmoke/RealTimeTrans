using NAudio.Wave;

namespace RealTimeTrans.Audio;

/// <summary>
/// Captures all system audio via WASAPI loopback, resamples it to
/// 16 kHz / 16-bit / mono (Whisper format), and writes it into an
/// <see cref="AudioBuffer"/>.
/// </summary>
public class AudioCapture : IAudioSource
{
    private WasapiLoopbackCapture? _capture;
    private AudioBuffer _audioBuffer;

    // Target format for Whisper
    private const int TargetSampleRate = 16000;
    private const int TargetBitsPerSample = 16;
    private const int TargetChannels = 1;

    private bool _disposed;

    /// <summary>
    /// Raised when the default audio output device changes (format switch,
    /// device hot-plug, etc.). The caller should Stop() and re-Start()
    /// to pick up the new device.
    /// </summary>
    public event EventHandler? AudioDeviceChanged;
    public event EventHandler? CaptureStopped;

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

        if (_capture != null)
            return; // already capturing

        _capture = new WasapiLoopbackCapture();
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();
    }

    /// <summary>
    /// Stop capturing.
    /// </summary>
    public void Stop()
    {
        if (_capture == null)
            return;

        try
        {
            _capture.StopRecording();
        }
        catch
        {
            // Device may have been removed; swallow.
        }

        DetachCapture();
        CaptureStopped?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------
    //  WASAPI callback -- runs on a WASAPI thread
    // ---------------------------------------------------------------
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0)
            return;

        var sourceFormat = _capture!.WaveFormat;

        // WASAPI loopback always delivers 32-bit IEEE float samples.
        // Convert to 16-bit PCM, mix down to mono, and resample to 16 kHz.
        byte[] resampled = ConvertToTargetFormat(
            e.Buffer, e.BytesRecorded, sourceFormat);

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

            // Notify listeners so the UI can react / restart
            AudioDeviceChanged?.Invoke(this, EventArgs.Empty);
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
        byte[] input, int bytesRecorded, WaveFormat sourceFormat)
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
        for (int i = 0; i < resampled.Length; i++)
        {
            // Clamp to [-1, 1] and scale to Int16 range
            float sample = Math.Clamp(resampled[i], -1f, 1f);
            short pcm = (short)(sample * short.MaxValue);
            output[i * 2] = (byte)(pcm & 0xFF);
            output[i * 2 + 1] = (byte)((pcm >> 8) & 0xFF);
        }

        return output;
    }

    // ---------------------------------------------------------------
    //  Cleanup helpers
    // ---------------------------------------------------------------

    private void DetachCapture()
    {
        if (_capture == null)
            return;

        _capture.DataAvailable -= OnDataAvailable;
        _capture.RecordingStopped -= OnRecordingStopped;
        _capture.Dispose();
        _capture = null;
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
