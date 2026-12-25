namespace RealTimeTrans.Models;

public enum SegmentState
{
    Translating,
    Done,
    Failed
}

/// <summary>
/// One confirmed sentence, from the moment STT finalizes it. The UI keeps a single row per Id
/// and updates it in place, so rows stay in speech order however translations finish.
/// </summary>
public sealed record SubtitleSegment(
    long Id,
    string Original,
    string Translated,
    SegmentState State,
    string? Error = null,
    int? SpeakerId = null);

public enum PipelineState
{
    Starting,
    Listening,
    Recognizing,
    Translating,
    Reconnecting,
    Paused,
    Error,
    AudioProblem
}

public sealed record PipelineStatus(PipelineState State, string Message);
