namespace RealTimeTrans.Audio;

/// <summary>
/// Abstraction for audio capture sources (system audio or per-process).
/// </summary>
public interface IAudioSource : IDisposable
{
    bool IsCapturing { get; }

    /// <summary>Recent peak level from 0 to 1; 0 when nothing is playing.</summary>
    float CurrentLevel { get; }

    void Start();
    void Stop();
    event EventHandler? CaptureStopped;

    /// <summary>Something worth telling the user, such as the output device changing.</summary>
    event Action<string>? Notice;
}
