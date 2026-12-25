namespace RealTimeTrans.STT;

/// <summary>
/// Streaming speech-to-text service. Maintains a long-lived connection,
/// accepts continuous audio push, and fires events for interim/final results.
/// Used by Deepgram and Vosk.
/// </summary>
public interface IStreamingSttService : IDisposable
{
    /// <summary>
    /// Establish the connection and prepare to receive audio.
    /// </summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>
    /// Push a chunk of PCM audio data to the service.
    /// </summary>
    Task SendAudioAsync(byte[] pcmData, CancellationToken ct);

    /// <summary>
    /// Fires when the service produces a transcription result (interim or final).
    /// </summary>
    event Action<SttResult> ResultReceived;

    /// <summary>
    /// Fires when a connection drops or comes back. Services with no connection never raise it.
    /// </summary>
    event Action<SttConnectionStatus> ConnectionChanged;

    /// <summary>
    /// Gracefully close the connection and flush any pending results.
    /// </summary>
    Task StopAsync();
}

/// <param name="Text">Recognized text.</param>
/// <param name="IsFinal">True if this is a confirmed final result; false for interim/partial.</param>
/// <param name="SpeakerId">Optional 1-based speaker ID when diarization is enabled (e.g., 1 for S1).</param>
public record SttResult(string Text, bool IsFinal, int? SpeakerId = null);

/// <param name="IsConnected">False while the service is trying to reconnect.</param>
/// <param name="Detail">Why the connection dropped, when known.</param>
public record SttConnectionStatus(bool IsConnected, string? Detail = null);
