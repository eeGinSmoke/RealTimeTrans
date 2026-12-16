using System.Diagnostics;
using System.IO;
using System.Net.Http;
using RealTimeTrans.Models;
using RealTimeTrans.Services;
using Whisper.net;

namespace RealTimeTrans.STT;

/// <summary>
/// Local Whisper.net STT service. Downloads the model on first use,
/// converts PCM to WAV, and runs inference via Whisper.net native library.
/// Creates a fresh Processor per call to avoid native state corruption.
/// </summary>
public class LocalWhisperService : ISttService, IDisposable
{
    private readonly string _modelName;
    private readonly string _language;
    private readonly string _modelDir;
    private readonly string _modelPath;
    private WhisperFactory? _factory;
    private bool _initialized;
    private bool _disposed;
    private readonly SemaphoreSlim _initLock = new(1, 1);

    public static readonly string ModelsDir = Path.Combine(
        AppContext.BaseDirectory, "Models");

    private static readonly Dictionary<string, long> ModelSizes = new()
    {
        ["tiny"] = 75_000_000,
        ["base"] = 142_000_000,
        ["small"] = 466_000_000,
        ["medium"] = 1_500_000_000,
        ["large-v3-turbo-q5_0"] = 574_000_000,
        ["large-v3"] = 3_100_000_000,
    };

    public LocalWhisperService(string modelName = "small", string language = "en")
    {
        _modelName = modelName;
        _language = language == "multi" ? "auto" : language; // Whisper detects one language per chunk
        _modelDir = ModelsDir;
        _modelPath = Path.Combine(_modelDir, $"ggml-{_modelName}.bin");
    }

    public static bool IsModelDownloaded(string modelName)
    {
        var path = Path.Combine(ModelsDir, $"ggml-{modelName}.bin");
        return File.Exists(path);
    }

    public static long GetModelExpectedSize(string modelName)
    {
        return ModelSizes.TryGetValue(modelName, out var size) ? size : 0;
    }

    public static long GetModelActualSize(string modelName)
    {
        var path = Path.Combine(ModelsDir, $"ggml-{modelName}.bin");
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    public async Task EnsureInitializedAsync()
    {
        if (_initialized) return;

        await _initLock.WaitAsync();
        try
        {
            if (_initialized) return;

            Directory.CreateDirectory(_modelDir);

            if (!File.Exists(_modelPath))
            {
                await DownloadModelAsync();
            }

            var started = Stopwatch.StartNew();
            _factory = WhisperFactory.FromPath(_modelPath);
            _initialized = true;
            AppLog.Write($"Whisper 模型已加载: {_modelName}，用时 {started.ElapsedMilliseconds}ms");
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct)
    {
        await EnsureInitializedAsync();

        var wavData = ConvertPcmToWav(chunk.Data, chunk.SampleRate, chunk.Channels, chunk.BitsPerSample);

        // Create a fresh processor per call to avoid native state corruption
        // causing AccessViolationException on reuse
        using var processor = _factory!.CreateBuilder()
            .WithLanguage(_language)
            .Build();

        using var audioStream = new MemoryStream(wavData);
        var segments = processor.ProcessAsync(audioStream, ct);

        var text = new System.Text.StringBuilder();
        await foreach (var segment in segments.WithCancellation(ct))
        {
            text.Append(segment.Text);
        }

        return text.ToString().Trim();
    }

    public async Task<bool> TestConnectionAsync(CancellationToken ct)
    {
        try
        {
            await EnsureInitializedAsync();
            return _factory != null;
        }
        catch
        {
            return false;
        }
    }

    public static async Task DownloadModelAsync(string modelName, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var modelDir = ModelsDir;
        var modelPath = Path.Combine(modelDir, $"ggml-{modelName}.bin");
        var urls = new[]
        {
            $"https://hf-mirror.com/ggerganov/whisper.cpp/resolve/main/ggml-{modelName}.bin",
            $"https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-{modelName}.bin",
        };
        var tempPath = modelPath + ".downloading";

        Directory.CreateDirectory(modelDir);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        Exception? lastError = null;

        foreach (var url in urls)
        {
            try
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? 0;

                await using (var fileStream = File.Create(tempPath))
                await using (var httpStream = await response.Content.ReadAsStreamAsync(ct))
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

                    await fileStream.FlushAsync(ct);
                }

                File.Move(tempPath, modelPath, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                lastError = ex;
            }
        }

        throw new IOException($"无法下载 ggml-{modelName}.bin: {lastError?.Message}", lastError);
    }

    private async Task DownloadModelAsync()
    {
        await DownloadModelAsync(_modelName);
    }

    private static byte[] ConvertPcmToWav(byte[] pcmData, int sampleRate, int channels, int bitsPerSample)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);

        int byteRate = sampleRate * channels * bitsPerSample / 8;
        int blockAlign = channels * bitsPerSample / 8;
        int dataSize = pcmData.Length;

        writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((short)blockAlign);
        writer.Write((short)bitsPerSample);

        writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);
        writer.Write(pcmData);

        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _factory?.Dispose();
        _initLock.Dispose();
    }
}
