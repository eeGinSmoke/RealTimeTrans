namespace RealTimeTrans.Audio;

/// <summary>
/// Abstraction for audio capture sources (system audio or per-process).
/// </summary>
public interface IAudioSource : IDisposable
{
    bool IsCapturing { get; }
    void Start();
    void Stop();
    event EventHandler? CaptureStopped;
}
