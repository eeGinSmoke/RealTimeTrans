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

        var systemPrompt = $"Translate from {sourceLang} to {targetLang}. ";
        if (!string.IsNullOrWhiteSpace(contextSnippet))
            systemPrompt += contextSnippet + " ";
        systemPrompt += "Output ONLY the translation, no explanations. Keep proper nouns, numbers, and technical terms as-is.";

        var request = new
        {
            model = _model,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = text }
            },
            temperature = 0.3,
            stream = true
        };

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
