namespace RealTimeTrans.Models;

/// <summary>
/// A completed translation result: original text, translated text, and timestamp.
/// Emitted by the pipeline and consumed by the subtitle window.
/// </summary>
public class TranslationResult
{
    public string OriginalText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
