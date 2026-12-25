using System.Text.Json;
using RealTimeTrans.SoundCaptions.Core;

namespace RealTimeTrans.Models;

/// <summary>
/// Application configuration model, serialized to/from config.json.
/// Covers STT provider settings, translator LLM configs, language pair,
/// and subtitle display style.
/// </summary>
public class AppConfig
{
    public AppMode Mode { get; set; } = AppMode.Translation;

    public SttProviderType SttProvider { get; set; } = SttProviderType.Cloud;
    public string CloudSttBaseUrl { get; set; } = string.Empty;
    public string CloudSttApiKey { get; set; } = string.Empty;
    public string CloudSttModel { get; set; } = string.Empty;

    public string LocalWhisperModel { get; set; } = "small";

    public string SenseVoiceModel { get; set; } = "int8";
    public bool EnableSpeakerDiarization { get; set; } = false;
    public bool EnableSpeakerTurnSplit { get; set; } = false;
    public bool EnableInterimPreview { get; set; } = true;
    public double SpeakerSimilarityThreshold { get; set; } = 0.44;

    public string DeepgramApiKey { get; set; } = string.Empty;
    public string DeepgramModel { get; set; } = "nova-2";
    public string DeepgramLanguage { get; set; } = "zh"; // Deprecated: use SourceLangCode

    public string DashScopeApiKey { get; set; } = string.Empty;
    public string DashScopeModel { get; set; } = "paraformer-realtime-v2";
    public string DashScopeEndpoint { get; set; } = "wss://dashscope.aliyuncs.com/api-ws/v1/inference/";

    public string VoskModelPath { get; set; } = string.Empty;

    public string TranslatorBaseUrl { get; set; } = string.Empty;
    public string TranslatorApiKey { get; set; } = string.Empty;
    public string TranslatorModel { get; set; } = string.Empty;

    public List<TranslatorLlmConfig> TranslatorLlms { get; set; } = new();
    public string ActiveTranslatorLlm { get; set; } = string.Empty;

    public string SourceLang { get; set; } = "English";    // Display name for LLM prompt
    public string SourceLangCode { get; set; } = "en";     // ISO 639-1 code for STT service
    public string TargetLang { get; set; } = "Chinese";    // Display name for LLM prompt

    public double OriginalFontSize { get; set; } = 12.0;
    public double TranslatedFontSize { get; set; } = 16.0;
    public double SubtitleOpacity { get; set; } = 0.85;
    public string SubtitleBgColor { get; set; } = "#000000";
    public double SubtitleBgOpacity { get; set; } = 0.67;
    public double SubtitleBottomMargin { get; set; } = 50.0;
    public string SubtitleTranslatedColor { get; set; } = TextColor.Default;
    public string SubtitleOriginalColor { get; set; } = TextColor.Default;
    public int SubtitleMaxEntries { get; set; } = 5;
    public bool SubtitleTransparentWhenIdle { get; set; } = true;

    /// <summary>Show sentences already in the target language directly, without calling the LLM.</summary>
    public bool SkipTranslationForTargetLanguage { get; set; } = true;

    /// <summary>Capture programs directly, so subtitles keep coming with the system muted.</summary>
    public bool CaptureIgnoresSystemVolume { get; set; }

    // Saved subtitle window geometry; null means the default position above the taskbar.
    public double? SubtitleLeft { get; set; }
    public double? SubtitleTop { get; set; }
    public double? SubtitleWidth { get; set; }
    public double? SubtitleHeight { get; set; }

    public List<TranslationContext> TranslationContexts { get; set; } = new();
    public string ActiveContext { get; set; } = "General";

    public SoundCaptionSettings SoundCaptions { get; set; } = new();

    // Global hotkeys as text such as "Ctrl+Alt+T"; empty turns one off.
    public string HotkeyToggleOverlay { get; set; } = "Ctrl+Alt+T";
    public string HotkeyPause { get; set; } = "Ctrl+Alt+P";
    public string HotkeySettings { get; set; } = "Ctrl+Alt+O";
    public bool HotkeyHintShown { get; set; }

    public bool IsConfigured { get; set; } = false;

    /// <summary>
    /// Deep copy, so a settings dialog can edit freely and only touch the fields it owns.
    /// </summary>
    public AppConfig Clone() =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(this)) ?? new AppConfig();
}

/// <summary>
/// What the app does while running. Saved as a number, so only add to the end.
/// </summary>
public enum AppMode
{
    Translation,
    SoundCaption,
    Both
}

public static class AppModeExtensions
{
    public static bool UsesTranslation(this AppMode mode) => mode != AppMode.SoundCaption;

    public static bool UsesSoundCaptions(this AppMode mode) => mode != AppMode.Translation;
}

/// <summary>
/// Supported speech-to-text backends.
/// </summary>
public enum SttProviderType
{
    Local,
    Cloud,
    StreamingDeepgram,
    StreamingVosk,
    StreamingSenseVoice,
    StreamingDashScope
}

/// <summary>
/// A named LLM endpoint configuration for translation.
/// Users can create multiple configs and switch between them.
/// </summary>
public class TranslatorLlmConfig
{
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
}

/// <summary>
/// A named translation context that injects a prompt snippet into the LLM system prompt.
/// </summary>
public class TranslationContext
{
    public string Name { get; set; } = string.Empty;
    public string PromptSnippet { get; set; } = string.Empty;
}
