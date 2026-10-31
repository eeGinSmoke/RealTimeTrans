namespace RealTimeTrans.Translation;

/// <summary>
/// Translation service abstraction. Takes text in the source language
/// and returns the translated text in the target language.
/// </summary>
public interface ITranslatorService
{
    /// <summary>
    /// Translate text from sourceLang to targetLang.
    /// </summary>
    Task<string> TranslateAsync(string text, string sourceLang, string targetLang, string? contextSnippet, CancellationToken ct);

    /// <summary>
    /// Verify the translation service is reachable and configured correctly.
    /// </summary>
    Task<bool> TestConnectionAsync(CancellationToken ct);
}
