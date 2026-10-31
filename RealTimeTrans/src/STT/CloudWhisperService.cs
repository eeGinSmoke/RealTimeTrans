using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using RealTimeTrans.Models;

namespace RealTimeTrans.STT;

/// <summary>
/// Cloud-based Whisper-compatible STT service. Sends audio as multipart form data
/// to an OpenAI-compatible /v1/audio/transcriptions endpoint.
/// </summary>
public class CloudWhisperService : ISttService
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _model;
    private readonly string _language;

    public CloudWhisperService(string baseUrl, string apiKey, string model = "whisper-1", string language = "en")
    {
        baseUrl = baseUrl.TrimEnd('/');

        // Normalize: ensure base URL doesn't already end with /v1
        if (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            baseUrl = baseUrl[..^3]; // strip trailing /v1

        _baseUrl = baseUrl;
        _model = model;
        _language = language;

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public async Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct)
    {
        var wavData = ConvertPcmToWav(chunk.Data, chunk.SampleRate, chunk.Channels, chunk.BitsPerSample);

        using var content = new MultipartFormDataContent();

        var fileContent = new ByteArrayContent(wavData);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        content.Add(fileContent, "file", "audio.wav");

        content.Add(new StringContent(_model), "model");
        // The API auto-detects when no language is sent, and it rejects "auto" as a language code.
        if (_language is not ("auto" or "multi"))
            content.Add(new StringContent(_language), "language");

        var response = await _http.PostAsync($"{_baseUrl}/v1/audio/transcriptions", content, ct);
        var responseBody = await response.Content.ReadAsStringAsync(ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"STT API returned {(int)response.StatusCode}: {responseBody}");
        }

        using var doc = JsonDocument.Parse(responseBody);
        return doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            var response = await _http.GetAsync($"{_baseUrl}/v1/models", ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ConvertPcmToWav(byte[] pcmData, int sampleRate, int channels, int bitsPerSample)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        int byteRate = sampleRate * channels * bitsPerSample / 8;
        int blockAlign = channels * bitsPerSample / 8;
        int dataSize = pcmData.Length;

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)blockAlign);
        writer.Write((short)bitsPerSample);

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);
        writer.Write(pcmData);

        return ms.ToArray();
    }
}
