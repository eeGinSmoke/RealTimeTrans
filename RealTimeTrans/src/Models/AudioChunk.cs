namespace RealTimeTrans.Models;

/// <summary>
/// A segment of raw PCM audio extracted from the ring buffer,
/// ready to be sent to an STT service for transcription.
/// </summary>
public class AudioChunk
{
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public int SampleRate { get; set; } = 16000;
    public int Channels { get; set; } = 1;
    public int BitsPerSample { get; set; } = 16;
    public TimeSpan Duration { get; set; }
}
