using RealTimeTrans.Models;

namespace RealTimeTrans.STT;

/// <summary>
/// Batch speech-to-text service. Sends a complete audio chunk and receives
/// the full transcription text. Used by Local Whisper and Cloud Whisper.
/// </summary>
public interface ISttService
{
    /// <summary>
    /// Transcribe a complete audio chunk to text.
    /// </summary>
    Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct);

    /// <summary>
    /// Verify the service is reachable and configured correctly.
    /// </summary>
    Task<bool> TestConnectionAsync(CancellationToken ct);
}
