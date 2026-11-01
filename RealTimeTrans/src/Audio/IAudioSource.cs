namespace RealTimeTrans.Audio;

/// <summary>
/// Abstraction for audio capture sources (system audio or per-process).
/// </summary>
public interface IAudioSource : IDisposable
{
    bool IsCapturing { get; }

    /// <summary>Recent peak level from 0 to 1; 0 when nothing is playing.</summary>
    float CurrentLevel { get; }

    /// <summary>Highest level since the last call, then starts over.</summary>
    float TakePeak() => CurrentLevel;

    /// <summary>
    /// Called while capture hears nothing. Says why if sound is playing somewhere it can't hear,
    /// or null if nothing is playing.
    /// </summary>
    string? DiagnoseSilence() => null;

    void Start();
    void Stop();
    event EventHandler? CaptureStopped;

    /// <summary>Something worth telling the user, such as the output device changing.</summary>
    event Action<string>? Notice;
}
