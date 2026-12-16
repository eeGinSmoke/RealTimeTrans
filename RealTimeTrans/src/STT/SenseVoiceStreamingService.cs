using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RealTimeTrans.Services;
using SherpaOnnx;

namespace RealTimeTrans.STT;

/// <summary>
/// Local streaming-style STT powered by Sherpa-ONNX: Silero VAD segments continuous 16kHz PCM
/// on natural speech pauses, and SenseVoice-Small decodes each utterance in ~100-300ms on CPU.
/// Supports Chinese, English, Japanese, Korean, Cantonese, and mixed speech at zero API cost.
/// </summary>
public sealed partial class SenseVoiceStreamingService : IStreamingSttService
{
    private const int SampleRate = 16000;
    private const int VadWindowSize = 512; // 32ms at 16kHz, required by Silero VAD

    public static readonly string ModelsDir = Path.Combine(
        AppContext.BaseDirectory, "Models", "sense-voice");

    public sealed record ModelSpec(
        string Key,
        string DisplayName,
        string ModelFileName,
        long ExpectedBytes,
        string Summary);

    public static readonly IReadOnlyList<ModelSpec> AvailableModels = new[]
    {
        new ModelSpec(
            "int8",
            "SenseVoice-Small INT8（约 228 MB · 推荐）",
            "model.int8.onnx",
            239_233_841L,
            "量化极速版：纯 CPU 仅需 100~300ms，支持中/英/日/韩/粤及中英混说，自带标点与 Silero VAD 停顿断句。"),
        new ModelSpec(
            "fp32",
            "SenseVoice-Small FP32（约 894 MB · 高精度）",
            "model.onnx",
            937_617_178L,
            "完整精度版：体积更大、CPU 耗时约 400~800ms，复杂口音下略稳于 INT8，内存占用较高。"),
    };

    private readonly string _variant;
    private readonly string _language;
    private VoiceActivityDetector? _vad;
    private OfflineRecognizer? _recognizer;
    private Channel<float[]>? _audioChannel;
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private bool _disposed;

    public event Action<SttResult>? ResultReceived;
    public event Action<SttConnectionStatus>? ConnectionChanged;

    public SenseVoiceStreamingService(string variant = "int8", string language = "auto")
    {
        _variant = NormalizeVariant(variant);
        _language = MapSenseVoiceLanguage(language);
    }

    public static ModelSpec GetModelSpec(string? variant)
    {
        var key = NormalizeVariant(variant);
        return AvailableModels.First(m => m.Key == key);
    }

    private static string NormalizeVariant(string? variant) =>
        string.Equals(variant, "fp32", StringComparison.OrdinalIgnoreCase) ? "fp32" : "int8";

    /// <summary>
    /// SenseVoice supports zh, en, ja, ko, yue, and auto. Mixed speech or other languages fall back to auto.
    /// </summary>
    public static string MapSenseVoiceLanguage(string? langCode) => langCode?.Trim().ToLowerInvariant() switch
    {
        "zh" => "zh",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "yue" => "yue",
        _ => "auto"
    };

    public static bool IsModelDownloaded(string? variant = "int8")
    {
        var spec = GetModelSpec(variant);
        return File.Exists(Path.Combine(ModelsDir, spec.ModelFileName))
            && File.Exists(Path.Combine(ModelsDir, "tokens.txt"))
            && File.Exists(Path.Combine(ModelsDir, "silero_vad.onnx"));
    }

    public static long GetModelActualSize(string? variant = "int8")
    {
        var spec = GetModelSpec(variant);
        var modelPath = Path.Combine(ModelsDir, spec.ModelFileName);
        return File.Exists(modelPath) ? new FileInfo(modelPath).Length : 0;
    }

    public static async Task DownloadModelAsync(string? variant, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var spec = GetModelSpec(variant);
        Directory.CreateDirectory(ModelsDir);

        var downloads = new (string FileName, string[] Urls, long ApproxBytes)[]
        {
            (
                "silero_vad.onnx",
                new[]
                {
                    "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx",
                    "https://hf-mirror.com/csukuangfj/sherpa-onnx-vad/resolve/main/silero_vad.onnx",
                    "https://huggingface.co/csukuangfj/sherpa-onnx-vad/resolve/main/silero_vad.onnx",
                },
                644_000L
            ),
            (
                "tokens.txt",
                new[]
                {
                    "https://hf-mirror.com/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/tokens.txt",
                    "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/tokens.txt",
                },
                320_000L
            ),
            (
                spec.ModelFileName,
                new[]
                {
                    $"https://hf-mirror.com/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/{spec.ModelFileName}",
                    $"https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/{spec.ModelFileName}",
                },
                spec.ExpectedBytes
            ),
        };

        long totalExpected = downloads.Sum(d => d.ApproxBytes);
        long completedBefore = 0;

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        foreach (var (fileName, urls, approxBytes) in downloads)
        {
            var targetPath = Path.Combine(ModelsDir, fileName);
            await DownloadWithFallbackAsync(
                http,
                urls,
                targetPath,
                fileProgress =>
                {
                    var overall = (completedBefore + approxBytes * fileProgress) / totalExpected;
                    progress?.Report(Math.Clamp(overall, 0.0, 1.0));
                },
                ct);
            completedBefore += approxBytes;
            progress?.Report(Math.Clamp((double)completedBefore / totalExpected, 0.0, 1.0));
        }
    }

    private static async Task DownloadWithFallbackAsync(
        HttpClient http,
        string[] urls,
        string targetPath,
        Action<double> onFileProgress,
        CancellationToken ct)
    {
        Exception? lastError = null;
        var tempPath = targetPath + ".downloading";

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
                            onFileProgress((double)downloaded / totalBytes);
                    }
                    await fileStream.FlushAsync(ct);
                }

                File.Move(tempPath, targetPath, overwrite: true);
                onFileProgress(1.0);
                return;
            }
            catch (OperationCanceledException)
            {
                TryDelete(tempPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDelete(tempPath);
                lastError = ex;
            }
        }

        throw new IOException($"无法下载 {Path.GetFileName(targetPath)}: {lastError?.Message}", lastError);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public Task StartAsync(CancellationToken ct)
    {
        if (_workerTask != null)
            return Task.CompletedTask;

        var spec = GetModelSpec(_variant);
        var modelPath = Path.Combine(ModelsDir, spec.ModelFileName);
        var tokensPath = Path.Combine(ModelsDir, "tokens.txt");
        var vadPath = Path.Combine(ModelsDir, "silero_vad.onnx");

        if (!File.Exists(modelPath) || !File.Exists(tokensPath) || !File.Exists(vadPath))
            throw new FileNotFoundException($"SenseVoice 模型未下载完整，请先在设置中下载 ({spec.DisplayName})。");

        var started = Stopwatch.StartNew();

        var vadConfig = new VadModelConfig();
        vadConfig.SileroVad.Model = vadPath;
        vadConfig.SileroVad.Threshold = 0.30f;
        vadConfig.SileroVad.MinSilenceDuration = 0.35f;
        vadConfig.SileroVad.MinSpeechDuration = 0.20f;
        vadConfig.SileroVad.WindowSize = VadWindowSize;
        vadConfig.SileroVad.MaxSpeechDuration = 15.0f;
        vadConfig.SampleRate = SampleRate;
        vadConfig.NumThreads = 1;
        vadConfig.Provider = "cpu";
        _vad = new VoiceActivityDetector(vadConfig, bufferSizeInSeconds: 30.0f);

        var recConfig = new OfflineRecognizerConfig();
        recConfig.ModelConfig.SenseVoice.Model = modelPath;
        recConfig.ModelConfig.SenseVoice.Language = _language;
        recConfig.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
        recConfig.ModelConfig.Tokens = tokensPath;
        recConfig.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        recConfig.ModelConfig.Provider = "cpu";
        recConfig.DecodingMethod = "greedy_search";
        _recognizer = new OfflineRecognizer(recConfig);

        AppLog.Write($"SenseVoice + Silero VAD 已加载: {_variant} (lang={_language})，用时 {started.ElapsedMilliseconds}ms");

        _audioChannel = Channel.CreateBounded<float[]>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _workerTask = Task.Run(() => ProcessAudioLoopAsync(_cts.Token), _cts.Token);
        ConnectionChanged?.Invoke(new SttConnectionStatus(true));

        return Task.CompletedTask;
    }

    public async Task SendAudioAsync(byte[] pcmData, CancellationToken ct)
    {
        var channel = _audioChannel;
        if (channel == null || pcmData.Length < 2)
            return;

        int sampleCount = pcmData.Length / 2;
        var samples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            short s = (short)(pcmData[i * 2] | (pcmData[i * 2 + 1] << 8));
            samples[i] = s / 32768.0f;
        }

        await channel.Writer.WriteAsync(samples, ct);
    }

    private float _agcGain = 1.0f;

    private async Task ProcessAudioLoopAsync(CancellationToken ct)
    {
        var pending = new List<float>(VadWindowSize * 4);
        var window = new float[VadWindowSize];

        try
        {
            await foreach (var chunk in _audioChannel!.Reader.ReadAllAsync(ct))
            {
                ApplySoftAgc(chunk, ref _agcGain);
                pending.AddRange(chunk);

                while (pending.Count >= VadWindowSize)
                {
                    pending.CopyTo(0, window, 0, VadWindowSize);
                    pending.RemoveRange(0, VadWindowSize);

                    _vad!.AcceptWaveform(window);
                    DrainSegments(ct);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Write($"SenseVoice 识别循环出错: {ex.Message}");
            Debug.WriteLine($"SenseVoice worker error: {ex}");
        }
    }

    private void DrainSegments(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _vad != null && !_vad.IsEmpty())
        {
            var segment = _vad.Front();
            _vad.Pop();

            var samples = segment.Samples;
            if (samples == null || samples.Length < SampleRate / 5) // skip <200ms blips
                continue;

            var prepared = NormalizeAndPadSamples(samples);

            var sw = Stopwatch.StartNew();
            using var stream = _recognizer!.CreateStream();
            stream.AcceptWaveform(SampleRate, prepared);
            _recognizer.Decode(stream);

            var rawText = stream.Result.Text;
            var cleaned = CleanSenseVoiceText(rawText);
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                AppLog.Write($"SenseVoice 识别完成: 音频={samples.Length * 1000 / SampleRate}ms 用时={sw.ElapsedMilliseconds}ms 字数={cleaned.Length}");
                ResultReceived?.Invoke(new SttResult(cleaned, IsFinal: true));
            }
        }
    }

    /// <summary>
    /// Smoothly boosts quiet desktop/headset audio (e.g. peak 0.03-0.15) before Silero VAD
    /// so soft consonants and sentence starts/ends are not mistakenly dropped as silence.
    /// </summary>
    internal static void ApplySoftAgc(float[] samples, ref float gain)
    {
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            var a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }

        // Ignore pure background noise floor below 0.004
        float targetGain = peak > 0.004f ? Math.Clamp(0.45f / peak, 1.0f, 8.0f) : 1.0f;
        // Fast attack when volume jumps up, slower release when volume drops
        float alpha = targetGain < gain ? 0.5f : 0.15f;
        gain += (targetGain - gain) * alpha;

        if (gain > 1.02f)
        {
            for (int i = 0; i < samples.Length; i++)
                samples[i] = Math.Clamp(samples[i] * gain, -1.0f, 1.0f);
        }
    }

    /// <summary>
    /// Normalizes segment amplitude and adds 160ms silence padding on both ends.
    /// SenseVoice CTC/encoder can clip the first or last syllable when speech sits right on frame 0/N.
    /// </summary>
    internal static float[] NormalizeAndPadSamples(float[] samples)
    {
        const int padSamples = SampleRate * 160 / 1000; // 160ms = 2560 samples
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            var a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }

        float scale = peak > 0.004f ? Math.Min(0.85f / peak, 10.0f) : 1.0f;
        var padded = new float[samples.Length + padSamples * 2];
        for (int i = 0; i < samples.Length; i++)
            padded[padSamples + i] = Math.Clamp(samples[i] * scale, -1.0f, 1.0f);

        return padded;
    }

    internal static string CleanSenseVoiceText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        // Strip SenseVoice special tags like <|en|><|NEUTRAL|><|Speech|><|withitn|> if any slip through
        var stripped = SpecialTagRegex().Replace(raw, string.Empty).Trim();
        return stripped;
    }

    [GeneratedRegex(@"<\|[^|>]+\|>")]
    private static partial Regex SpecialTagRegex();

    public async Task StopAsync()
    {
        _audioChannel?.Writer.TryComplete();
        _cts?.Cancel();

        if (_workerTask != null)
        {
            try { await _workerTask; } catch { }
            _workerTask = null;
        }

        _cts?.Dispose();
        _cts = null;

        _vad?.Dispose();
        _vad = null;
        _recognizer?.Dispose();
        _recognizer = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts?.Cancel();
        _audioChannel?.Writer.TryComplete();
        _vad?.Dispose();
        _recognizer?.Dispose();
        _cts?.Dispose();
    }
}
