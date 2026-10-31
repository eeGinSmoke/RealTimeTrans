using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using Vosk;

namespace RealTimeTrans.STT;

/// <summary>
/// Vosk local streaming STT service. Downloads the model on first use,
/// then uses the VoskRecognizer native API for continuous offline recognition.
/// </summary>
public class VoskStreamingService : IStreamingSttService
{
    private readonly string _modelPath;
    private Model? _model;
    private VoskRecognizer? _recognizer;
    private bool _disposed;

    public static readonly string ModelsDir = Path.Combine(
        AppContext.BaseDirectory, "Models", "vosk");

    private static readonly Dictionary<string, string> ModelUrls = new()
    {
        ["vosk-model-small-cn-0.22"] = "https://alphacephei.com/vosk/models/vosk-model-small-cn-0.22.zip",
        ["vosk-model-cn-0.22"] = "https://alphacephei.com/vosk/models/vosk-model-cn-0.22.zip",
        ["vosk-model-small-en-us-0.15"] = "https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip",
        ["vosk-model-en-us-0.22"] = "https://alphacephei.com/vosk/models/vosk-model-en-us-0.22-lgraph.zip",
    };

    // Maps model key → actual folder name after zip extraction
    private static readonly Dictionary<string, string> ModelFolderNames = new()
    {
        ["vosk-model-small-cn-0.22"] = "vosk-model-small-cn-0.22",
        ["vosk-model-cn-0.22"] = "vosk-model-cn-0.22",
        ["vosk-model-small-en-us-0.15"] = "vosk-model-small-en-us-0.15",
        ["vosk-model-en-us-0.22"] = "vosk-model-en-us-0.22-lgraph",
    };

    public static readonly Dictionary<string, string> ModelDescriptions = new()
    {
        ["vosk-model-small-cn-0.22"] = "中文 小 (~42MB) — 轻量，速度快",
        ["vosk-model-cn-0.22"] = "中文 大 (~1.3GB) — 准确率高",
        ["vosk-model-small-en-us-0.15"] = "英文 小 (~40MB) — 轻量，速度快",
        ["vosk-model-en-us-0.22"] = "英文 大 (~1.8GB) — 准确率高",
    };

    // Maps language code → (small model key, large model key)
    public static readonly Dictionary<string, (string Small, string Large)> ModelsByLanguage = new()
    {
        ["en"] = ("vosk-model-small-en-us-0.15", "vosk-model-en-us-0.22"),
        ["zh"] = ("vosk-model-small-cn-0.22", "vosk-model-cn-0.22"),
    };

    /// <summary>
    /// Returns the (small, large) model keys for a given language code.
    /// Returns null if the language is not supported by Vosk.
    /// </summary>
    public static (string Small, string Large)? GetModelsForLanguage(string langCode)
    {
        return ModelsByLanguage.TryGetValue(langCode, out var models) ? models : null;
    }

    private static string GetModelFolderName(string modelName)
    {
        return ModelFolderNames.TryGetValue(modelName, out var folder) ? folder : modelName;
    }

    public event Action<SttResult>? ResultReceived;

    // Runs in-process, so there is no connection to lose.
    public event Action<SttConnectionStatus>? ConnectionChanged { add { } remove { } }

    public VoskStreamingService(string modelPath)
    {
        _modelPath = modelPath;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_model != null) return;

        // _modelPath is a model key (e.g. "vosk-model-en-us-0.22") from config
        var modelName = string.IsNullOrWhiteSpace(_modelPath)
            ? "vosk-model-small-en-us-0.15"
            : _modelPath;

        var resolvedPath = Path.Combine(ModelsDir, GetModelFolderName(modelName));

        if (!Directory.Exists(resolvedPath))
        {
            if (ModelUrls.ContainsKey(modelName))
                await DownloadModelAsync(modelName, null, ct);
            else
                throw new DirectoryNotFoundException($"Vosk model not found: {resolvedPath}");
        }

        if (!Directory.Exists(resolvedPath))
            throw new DirectoryNotFoundException($"Vosk model not found: {resolvedPath}");

        _model = new Model(resolvedPath);
        _recognizer = new VoskRecognizer(_model, 16000.0f);
        _recognizer.SetWords(true);
    }

    public Task SendAudioAsync(byte[] pcmData, CancellationToken ct)
    {
        if (_recognizer == null)
            return Task.CompletedTask;

        if (_recognizer.AcceptWaveform(pcmData, pcmData.Length))
        {
            // Final result
            var resultJson = _recognizer.Result();
            var text = ParseText(resultJson);
            if (!string.IsNullOrWhiteSpace(text))
                ResultReceived?.Invoke(new SttResult(text, IsFinal: true));
        }
        else
        {
            // Interim result
            var partialJson = _recognizer.PartialResult();
            var text = ParsePartialText(partialJson);
            if (!string.IsNullOrWhiteSpace(text))
                ResultReceived?.Invoke(new SttResult(text, IsFinal: false));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        if (_recognizer != null)
        {
            // Get final result
            var finalJson = _recognizer.FinalResult();
            var text = ParseText(finalJson);
            if (!string.IsNullOrWhiteSpace(text))
                ResultReceived?.Invoke(new SttResult(text, IsFinal: true));
        }

        _recognizer?.Dispose();
        _recognizer = null;
        _model?.Dispose();
        _model = null;

        return Task.CompletedTask;
    }

    private static string ParseText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ParsePartialText(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("partial", out var partial))
                return partial.GetString() ?? string.Empty;
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static async Task DownloadModelAsync(string modelName, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!ModelUrls.TryGetValue(modelName, out var url))
            throw new ArgumentException($"Unknown Vosk model: {modelName}");

        Directory.CreateDirectory(ModelsDir);

        var zipPath = Path.Combine(ModelsDir, $"{modelName}.zip");
        var extractPath = Path.Combine(ModelsDir, modelName);

        if (Directory.Exists(extractPath))
            return;

        // Download zip to a temp file first, then rename — avoids file-locking issues
        var tempPath = zipPath + ".downloading";

        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RealTimeTrans/1.0");

            HttpResponseMessage response;
            try
            {
                response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception ex)
            {
                throw new Exception($"无法下载模型，请检查网络连接: {ex.Message}", ex);
            }

            var totalBytes = response.Content.Headers.ContentLength ?? 0;

            await using (var httpStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = File.Create(tempPath))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int bytesRead;

                while ((bytesRead = await httpStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                    downloaded += bytesRead;

                    if (totalBytes > 0)
                        progress?.Report((double)downloaded / totalBytes);
                }
            }
        }

        // Both streams are now fully closed — wait for OS to release the file handle
        for (int retry = 0; retry < 10; retry++)
        {
            try
            {
                File.Move(tempPath, zipPath, overwrite: true);
                break;
            }
            catch (IOException) when (retry < 9)
            {
                await Task.Delay(500, ct);
            }
        }

        try
        {
            ZipFile.ExtractToDirectory(zipPath, ModelsDir, overwriteFiles: true);
        }
        catch (Exception ex)
        {
            throw new Exception($"模型解压失败: {ex.Message}", ex);
        }
        finally
        {
            try { File.Delete(zipPath); } catch { }
        }
    }

    public static bool IsModelDownloaded(string modelName)
    {
        return Directory.Exists(Path.Combine(ModelsDir, GetModelFolderName(modelName)));
    }

    public static IReadOnlyDictionary<string, string> AvailableModels => ModelUrls;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _recognizer?.Dispose();
        _model?.Dispose();
    }
}
