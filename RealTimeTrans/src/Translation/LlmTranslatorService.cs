using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace RealTimeTrans.Translation;

/// <summary>
/// LLM-based translation service using OpenAI Chat Completions compatible API.
/// Uses SSE streaming (stream: true) and reports the translation as delta.content chunks arrive.
/// </summary>
public class LlmTranslatorService : ITranslatorService
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly string _model;

    public LlmTranslatorService(string baseUrl, string apiKey, string model, HttpMessageHandler? handler = null)
    {
        baseUrl = baseUrl.TrimEnd('/');
        if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            baseUrl = baseUrl[..^3];

        _baseUrl = baseUrl;
        _apiKey = apiKey;
        _model = model;
        _http = (handler == null ? new HttpClient() : new HttpClient(handler));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<string> TranslateAsync(string text, string sourceLang, string targetLang, string? contextSnippet, CancellationToken ct, Action<string>? onPartial = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var request = BuildRequestBody(text, sourceLang, targetLang, contextSnippet);

        using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/v1/chat/completions");
        httpReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _apiKey);
        httpReq.Content = JsonContent.Create(request);

        using var response = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"LLM API returned {(int)response.StatusCode}: {errBody}");
        }

        // SSE stream parsing: lines starting with "data: " carry JSON with
        // incremental delta.content tokens. "[DONE]" signals end of stream.
        var sb = new StringBuilder();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        while (!reader.EndOfStream)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line == null) break;

            if (!line.StartsWith("data: "))
                continue;

            var data = line[6..]; // strip "data: " prefix
            if (data == "[DONE]")
                break;

            try
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;

                // Safely navigate: choices may be empty array or missing delta
                if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                    continue;

                var choice = choices[0];
                if (!choice.TryGetProperty("delta", out var delta))
                    continue;

                if (delta.TryGetProperty("content", out var contentElement))
                {
                    var content = contentElement.GetString();
                    if (!string.IsNullOrEmpty(content))
                    {
                        sb.Append(content);
                        onPartial?.Invoke(sb.ToString());
                    }
                }
            }
            catch (JsonException)
            {
                // Malformed SSE chunk — skip and continue
            }
        }

        return sb.ToString();
    }

    internal Dictionary<string, object> BuildRequestBody(string text, string sourceLang, string targetLang, string? contextSnippet)
    {
        // Alibaba Cloud Bailian Qwen-MT models require a single user message and top-level translation_options.
        if (IsQwenMtModel(_model))
        {
            var options = new Dictionary<string, object>
            {
                ["source_lang"] = NormalizeMtLanguage(sourceLang, allowAuto: true),
                ["target_lang"] = NormalizeMtLanguage(targetLang, allowAuto: false),
            };
            if (!string.IsNullOrWhiteSpace(contextSnippet))
                options["domains"] = contextSnippet.Trim();

            return new Dictionary<string, object>
            {
                ["model"] = _model,
                ["messages"] = new object[]
                {
                    new { role = "user", content = text }
                },
                ["translation_options"] = options,
                ["stream"] = true
            };
        }

        var systemPrompt = $"Translate from {sourceLang} to {targetLang}. ";
        if (!string.IsNullOrWhiteSpace(contextSnippet))
            systemPrompt += contextSnippet + " ";
        systemPrompt += "Output ONLY the translation, no explanations. Keep proper nouns, numbers, and technical terms as-is.";

        var body = new Dictionary<string, object>
        {
            ["model"] = _model,
            ["messages"] = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = text }
            },
            ["temperature"] = 0.3,
            ["stream"] = true
        };

        // DeepSeek V4 / deepseek-flash enables high-effort thinking by default, which burns output tokens
        // silently because subtitles only display delta.content. Disable thinking for real-time translation.
        if (ShouldDisableDeepSeekThinking(_baseUrl, _model))
        {
            body["thinking"] = new { type = "disabled" };
        }

        return body;
    }

    internal static bool IsQwenMtModel(string model) =>
        model.Trim().StartsWith("qwen-mt", StringComparison.OrdinalIgnoreCase);

    internal static bool ShouldDisableDeepSeekThinking(string baseUrl, string model)
    {
        var trimmedModel = model.Trim();
        if (trimmedModel.Contains("reasoner", StringComparison.OrdinalIgnoreCase))
            return false;

        return baseUrl.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase)
            || trimmedModel.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase);
    }

    internal static string NormalizeMtLanguage(string lang, bool allowAuto)
    {
        if (string.IsNullOrWhiteSpace(lang))
            return allowAuto ? "auto" : "Chinese";

        var s = lang.Trim();
        if (s.Contains("Auto", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("混合", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("multi", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return allowAuto ? "auto" : "Chinese";

        if (s.Contains("Chinese", StringComparison.OrdinalIgnoreCase) || s.Contains("中文") || s.Equals("zh", StringComparison.OrdinalIgnoreCase))
            return "Chinese";
        if (s.Contains("English", StringComparison.OrdinalIgnoreCase) || s.Equals("en", StringComparison.OrdinalIgnoreCase))
            return "English";
        if (s.Contains("Japanese", StringComparison.OrdinalIgnoreCase) || s.Contains("日本語") || s.Equals("ja", StringComparison.OrdinalIgnoreCase))
            return "Japanese";
        if (s.Contains("Korean", StringComparison.OrdinalIgnoreCase) || s.Contains("한국어") || s.Equals("ko", StringComparison.OrdinalIgnoreCase))
            return "Korean";
        if (s.Contains("French", StringComparison.OrdinalIgnoreCase) || s.Contains("Français") || s.Equals("fr", StringComparison.OrdinalIgnoreCase))
            return "French";
        if (s.Contains("German", StringComparison.OrdinalIgnoreCase) || s.Contains("Deutsch") || s.Equals("de", StringComparison.OrdinalIgnoreCase))
            return "German";
        if (s.Contains("Russian", StringComparison.OrdinalIgnoreCase) || s.Contains("Русский") || s.Equals("ru", StringComparison.OrdinalIgnoreCase))
            return "Russian";
        if (s.Contains("Arabic", StringComparison.OrdinalIgnoreCase) || s.Contains("العربية") || s.Equals("ar", StringComparison.OrdinalIgnoreCase))
            return "Arabic";

        return s;
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            var result = await TranslateAsync("Hello", "English", "Chinese", null, ct);
            return !string.IsNullOrWhiteSpace(result);
        }
        catch
        {
            return false;
        }
    }
}
