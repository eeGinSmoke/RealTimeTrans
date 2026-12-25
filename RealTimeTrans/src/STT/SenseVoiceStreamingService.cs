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

    public const string SpeakerModelFileName = "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx";
    public const long SpeakerModelExpectedBytes = 28_281_165L;

    public const string SegmentationModelFileName = "pyannote_segmentation_3.0.onnx";
    public const long SegmentationModelExpectedBytes = 5_992_913L;
    private const double MinDiarizeSplitDurationSeconds = 4.5;

    // Pre-roll captures quiet consonant onsets before Silero VAD crosses its speech threshold.
    private const int PreRollSamples = SampleRate * 350 / 1000; // 350ms
    private const int HistoryCapacitySamples = SampleRate * 20; // 20s (~1.28 MB)
    private const int MinInterimIntervalSamples = SampleRate * 800 / 1000; // 0.8s
    private const int MaxInterimBufferSamples = SampleRate * 15; // 15s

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
    private readonly bool _enableSpeakerDiarization;
    private readonly double _speakerSimilarityThreshold;
    private readonly bool _enableSpeakerTurnSplit;
    private readonly bool _enableInterimPreview;
    private VoiceActivityDetector? _vad;
    private OfflineRecognizer? _recognizer;
    private SpeakerEmbeddingExtractor? _speakerExtractor;
    private OfflineSpeakerDiarization? _diarizer;
    private OnlineSpeakerTracker? _speakerTracker;
    private Channel<float[]>? _audioChannel;
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private bool _disposed;

    public event Action<SttResult>? ResultReceived;
    public event Action<SttConnectionStatus>? ConnectionChanged;

    public SenseVoiceStreamingService(
        string variant = "int8",
        string language = "auto",
        bool enableSpeakerDiarization = false,
        double speakerSimilarityThreshold = OnlineSpeakerTracker.DefaultSimilarityThreshold,
        bool enableSpeakerTurnSplit = false,
        bool enableInterimPreview = true)
    {
        _variant = NormalizeVariant(variant);
        _language = MapSenseVoiceLanguage(language);
        _enableSpeakerDiarization = enableSpeakerDiarization;
        _speakerSimilarityThreshold = speakerSimilarityThreshold;
        _enableSpeakerTurnSplit = enableSpeakerTurnSplit;
        _enableInterimPreview = enableInterimPreview;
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

    public static bool IsSpeakerModelDownloaded()
    {
        var path = Path.Combine(ModelsDir, SpeakerModelFileName);
        return File.Exists(path);
    }

    public static long GetSpeakerModelActualSize()
    {
        var path = Path.Combine(ModelsDir, SpeakerModelFileName);
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    public static async Task DownloadSpeakerModelAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(ModelsDir);
        var urls = new[]
        {
            $"https://hf-mirror.com/csukuangfj/speaker-embedding-models/resolve/main/{SpeakerModelFileName}",
            $"https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/{SpeakerModelFileName}",
            $"https://huggingface.co/csukuangfj/speaker-embedding-models/resolve/main/{SpeakerModelFileName}",
        };
        var targetPath = Path.Combine(ModelsDir, SpeakerModelFileName);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        await DownloadWithFallbackAsync(
            http,
            urls,
            targetPath,
            p => progress?.Report(Math.Clamp(p, 0.0, 1.0)),
            ct);
    }

    public static bool IsSegmentationModelDownloaded()
    {
        var path = Path.Combine(ModelsDir, SegmentationModelFileName);
        return File.Exists(path);
    }

    public static long GetSegmentationModelActualSize()
    {
        var path = Path.Combine(ModelsDir, SegmentationModelFileName);
        return File.Exists(path) ? new FileInfo(path).Length : 0;
    }

    public static async Task DownloadSegmentationModelAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(ModelsDir);
        var urls = new[]
        {
            "https://hf-mirror.com/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/resolve/main/model.onnx",
            "https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/resolve/main/model.onnx",
        };
        var targetPath = Path.Combine(ModelsDir, SegmentationModelFileName);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        await DownloadWithFallbackAsync(
            http,
            urls,
            targetPath,
            p => progress?.Report(Math.Clamp(p, 0.0, 1.0)),
            ct);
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
        vadConfig.SileroVad.Threshold = 0.25f;
        vadConfig.SileroVad.MinSilenceDuration = 0.45f;
        vadConfig.SileroVad.MinSpeechDuration = 0.12f;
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

        if (_enableSpeakerDiarization)
        {
            var spkModelPath = Path.Combine(ModelsDir, SpeakerModelFileName);
            if (File.Exists(spkModelPath))
            {
                try
                {
                    var spkSw = Stopwatch.StartNew();
                    var spkConfig = new SpeakerEmbeddingExtractorConfig
                    {
                        Model = spkModelPath,
                        NumThreads = 2,
                        Provider = "cpu",
                        Debug = 0
                    };
                    _speakerExtractor = new SpeakerEmbeddingExtractor(spkConfig);
                    _speakerTracker = new OnlineSpeakerTracker(_speakerSimilarityThreshold);
                    AppLog.Write($"CAM++ 声纹模型已加载 (阈值={_speakerSimilarityThreshold:0.00}, 维度={_speakerExtractor.Dim})，用时 {spkSw.ElapsedMilliseconds}ms");

                    if (_enableSpeakerTurnSplit)
                    {
                        var segModelPath = Path.Combine(ModelsDir, SegmentationModelFileName);
                        if (File.Exists(segModelPath))
                        {
                            try
                            {
                                var diarSw = Stopwatch.StartNew();
                                var diarConfig = new OfflineSpeakerDiarizationConfig();
                                diarConfig.Segmentation.Pyannote.Model = segModelPath;
                                diarConfig.Segmentation.NumThreads = 2;
                                diarConfig.Segmentation.Provider = "cpu";
                                diarConfig.Segmentation.Debug = 0;
                                diarConfig.Embedding.Model = spkModelPath;
                                diarConfig.Embedding.NumThreads = 2;
                                diarConfig.Embedding.Provider = "cpu";
                                diarConfig.Embedding.Debug = 0;
                                // FastClusteringConfig.Threshold is cosine distance (1 - similarity):
                                // higher distance merges more aggressively (fewer speakers).
                                diarConfig.Clustering.NumClusters = -1;
                                diarConfig.Clustering.Threshold = (float)Math.Clamp(1.0 - _speakerSimilarityThreshold, 0.25, 0.80);
                                diarConfig.MinDurationOn = 0.35f;
                                diarConfig.MinDurationOff = 0.50f;
                                _diarizer = new OfflineSpeakerDiarization(diarConfig);
                                AppLog.Write($"pyannote 3.0 分段切分器已加载 (距离阈值={diarConfig.Clustering.Threshold:0.00})，用时 {diarSw.ElapsedMilliseconds}ms");
                            }
                            catch (Exception ex)
                            {
                                _diarizer?.Dispose();
                                _diarizer = null;
                                AppLog.Write($"pyannote 3.0 分段切分器加载失败，将仅使用 MVP 整句识别: {ex.Message}");
                            }
                        }
                        else
                        {
                            AppLog.Write($"未找到 pyannote 分段模型 ({SegmentationModelFileName})，将仅使用 MVP 整句识别");
                        }
                    }
                }
                catch (Exception ex)
                {
                    _speakerExtractor?.Dispose();
                    _speakerExtractor = null;
                    _speakerTracker = null;
                    AppLog.Write($"CAM++ 声纹模型加载失败，将忽略说话人标识: {ex.Message}");
                }
            }
            else
            {
                AppLog.Write($"未找到 CAM++ 声纹模型 ({SpeakerModelFileName})，将不显示说话人标识");
            }
        }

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
    private readonly AudioHistoryRingBuffer _history = new(HistoryCapacitySamples);
    private long _lastEmittedEndSample;
    private readonly List<float> _activeSpeechBuffer = new(SampleRate * 4);
    private bool _wasSpeechDetected;
    private int _samplesSinceLastInterim;
    private int _nextInterimThresholdSamples = MinInterimIntervalSamples;
    private string _lastInterimText = string.Empty;

    private async Task ProcessAudioLoopAsync(CancellationToken ct)
    {
        var pending = new List<float>(VadWindowSize * 4);
        var window = new float[VadWindowSize];
        _history.Reset();
        _lastEmittedEndSample = 0;
        _activeSpeechBuffer.Clear();
        _wasSpeechDetected = false;
        _samplesSinceLastInterim = 0;
        _nextInterimThresholdSamples = MinInterimIntervalSamples;
        _lastInterimText = string.Empty;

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

                    _history.Append(window);
                    _vad!.AcceptWaveform(window);
                    var emittedFinal = DrainSegments(ct);

                    if (emittedFinal)
                    {
                        ResetInterimState();
                    }
                    else if (_enableInterimPreview)
                    {
                        UpdateInterimPreview(window);
                    }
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

    private void ResetInterimState()
    {
        _activeSpeechBuffer.Clear();
        _wasSpeechDetected = false;
        _samplesSinceLastInterim = 0;
        _lastInterimText = string.Empty;
    }

    private void UpdateInterimPreview(float[] window)
    {
        var speaking = _vad!.IsSpeechDetected();
        if (!speaking)
        {
            if (_wasSpeechDetected)
                ResetInterimState();
            return;
        }

        if (!_wasSpeechDetected)
        {
            _wasSpeechDetected = true;
            _samplesSinceLastInterim = 0;
            _lastInterimText = string.Empty;
            _activeSpeechBuffer.Clear();

            // Seed with recent audio so the live preview also catches the opening syllable.
            var seed = _history.CopyTail(PreRollSamples + VadWindowSize * 4);
            if (seed.Length > 0)
                _activeSpeechBuffer.AddRange(seed);
        }
        else
        {
            if (_activeSpeechBuffer.Count + window.Length > MaxInterimBufferSamples)
            {
                var overflow = _activeSpeechBuffer.Count + window.Length - MaxInterimBufferSamples;
                _activeSpeechBuffer.RemoveRange(0, overflow);
            }
            _activeSpeechBuffer.AddRange(window);
        }

        _samplesSinceLastInterim += window.Length;
        if (_samplesSinceLastInterim < _nextInterimThresholdSamples || _activeSpeechBuffer.Count < SampleRate / 2)
            return;

        _samplesSinceLastInterim = 0;
        EmitInterimPreview();
    }

    private void EmitInterimPreview()
    {
        try
        {
            var raw = _activeSpeechBuffer.ToArray();
            var (_, prepared) = NormalizeAndPadSamples(raw);

            var sw = Stopwatch.StartNew();
            using var stream = _recognizer!.CreateStream();
            stream.AcceptWaveform(SampleRate, prepared);
            _recognizer.Decode(stream);

            var cleaned = CleanSenseVoiceText(stream.Result.Text);
            var elapsedMs = sw.ElapsedMilliseconds;

            // Adaptive throttle: keep CPU comfortable and never let preview decoding block final segments.
            var adaptiveSamples = (int)(elapsedMs * 3 * SampleRate / 1000);
            _nextInterimThresholdSamples = Math.Max(MinInterimIntervalSamples, adaptiveSamples);

            if (!string.IsNullOrWhiteSpace(cleaned) && cleaned != _lastInterimText)
            {
                _lastInterimText = cleaned;
                ResultReceived?.Invoke(new SttResult(cleaned, IsFinal: false));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Interim preview decode failed: {ex.Message}");
        }
    }

    private bool DrainSegments(CancellationToken ct)
    {
        var emittedAny = false;

        while (!ct.IsCancellationRequested && _vad != null && !_vad.IsEmpty())
        {
            var segment = _vad.Front();
            _vad.Pop();

            var samples = segment.Samples;
            if (samples == null || samples.Length < SampleRate / 5) // skip <200ms blips
                continue;

            var withPreRoll = PrependPreRoll(samples, segment.Start);
            _lastEmittedEndSample = Math.Max(_lastEmittedEndSample, segment.Start + samples.Length);

            var durationSeconds = (double)withPreRoll.Length / SampleRate;
            var (normalized, prepared) = NormalizeAndPadSamples(withPreRoll);
            emittedAny = true;

            // Slow path: only for long utterances (>=4.5s) where two speakers may hand off with no VAD pause.
            var hasOverlap = false;
            if (_diarizer != null && _speakerExtractor != null && _speakerTracker != null && durationSeconds >= MinDiarizeSplitDurationSeconds)
            {
                var (handled, overlapDetected) = TryProcessMultiSpeakerSegment(normalized, ct);
                if (handled)
                    continue;
                hasOverlap = overlapDetected;
            }

            // Fast path: transcribe and identify the whole segment directly (with overlap protection when detected).
            TranscribeAndEmit(normalized, prepared, durationSeconds, turnLabel: hasOverlap ? "重叠保留整句" : null, isOverlapping: hasOverlap);
        }

        return emittedAny;
    }

    private float[] PrependPreRoll(float[] samples, long segmentStartSample)
    {
        if (segmentStartSample <= 0)
            return samples;

        var preRollStart = Math.Max(_lastEmittedEndSample, segmentStartSample - PreRollSamples);
        var preRoll = _history.CopySlice(preRollStart, segmentStartSample);
        if (preRoll == null || preRoll.Length == 0)
            return samples;

        var combined = new float[preRoll.Length + samples.Length];
        Array.Copy(preRoll, 0, combined, 0, preRoll.Length);
        Array.Copy(samples, 0, combined, preRoll.Length, samples.Length);
        return combined;
    }

    private sealed class AudioHistoryRingBuffer
    {
        private readonly float[] _buffer;
        private int _writePos;
        public long TotalWritten { get; private set; }

        public AudioHistoryRingBuffer(int capacity)
        {
            _buffer = new float[capacity];
        }

        public void Reset()
        {
            _writePos = 0;
            TotalWritten = 0;
            Array.Clear(_buffer, 0, _buffer.Length);
        }

        public void Append(float[] samples)
        {
            var remaining = samples.Length;
            var srcOffset = 0;
            while (remaining > 0)
            {
                var toCopy = Math.Min(remaining, _buffer.Length - _writePos);
                Array.Copy(samples, srcOffset, _buffer, _writePos, toCopy);
                _writePos = (_writePos + toCopy) % _buffer.Length;
                srcOffset += toCopy;
                remaining -= toCopy;
                TotalWritten += toCopy;
            }
        }

        public float[] CopyTail(int maxCount)
        {
            var count = (int)Math.Min(Math.Min(maxCount, _buffer.Length), TotalWritten);
            if (count <= 0)
                return Array.Empty<float>();

            var result = new float[count];
            var start = (_writePos - count + _buffer.Length) % _buffer.Length;
            var firstPart = Math.Min(count, _buffer.Length - start);
            Array.Copy(_buffer, start, result, 0, firstPart);
            if (firstPart < count)
                Array.Copy(_buffer, 0, result, firstPart, count - firstPart);
            return result;
        }

        public float[]? CopySlice(long startSample, long endSample)
        {
            if (endSample <= startSample || endSample > TotalWritten)
                return null;

            var earliestAvailable = Math.Max(0, TotalWritten - _buffer.Length);
            if (startSample < earliestAvailable)
                return null;

            var count = (int)(endSample - startSample);
            var distFromEnd = (int)(TotalWritten - startSample);
            var start = (_writePos - distFromEnd + _buffer.Length) % _buffer.Length;
            if (start < 0) start += _buffer.Length;

            var result = new float[count];
            var firstPart = Math.Min(count, _buffer.Length - start);
            Array.Copy(_buffer, start, result, 0, firstPart);
            if (firstPart < count)
                Array.Copy(_buffer, 0, result, firstPart, count - firstPart);
            return result;
        }
    }

    private (bool Handled, bool HasOverlap) TryProcessMultiSpeakerSegment(float[] normalized, CancellationToken ct)
    {
        try
        {
            var splitSw = Stopwatch.StartNew();
            var rawSegments = _diarizer!.Process(normalized);
            var splitMs = splitSw.ElapsedMilliseconds;
            if (rawSegments == null || rawSegments.Length < 2)
                return (false, false);

            var rawTurns = new List<SpeakerTurnSplitter.RawTurn>(rawSegments.Length);
            foreach (var seg in rawSegments)
                rawTurns.Add(new SpeakerTurnSplitter.RawTurn(seg.Start, seg.End, seg.Speaker));

            var analysis = SpeakerTurnSplitter.AnalyzeAndBuildTurnRanges(
                rawTurns,
                normalized.Length,
                SampleRate,
                minTurnSeconds: SpeakerTurnSplitter.DefaultMinTurnSeconds,
                padSamples: SampleRate * 80 / 1000);

            if (analysis.HasSignificantOverlap)
            {
                AppLog.Write($"检测到多人重叠({analysis.OverlapSeconds:0.00}s, 切分分析{splitMs}ms)，保留整句不劈开");
                return (false, true);
            }

            if (analysis.Ranges.Count < 2)
                return (false, false);

            for (int i = 0; i < analysis.Ranges.Count && !ct.IsCancellationRequested; i++)
            {
                var range = analysis.Ranges[i];
                var slice = new float[range.Length];
                Array.Copy(normalized, range.StartSample, slice, 0, range.Length);
                var (subNorm, subPad) = NormalizeAndPadSamples(slice);
                var subDuration = (double)slice.Length / SampleRate;
                TranscribeAndEmit(subNorm, subPad, subDuration, $"切分={i + 1}/{analysis.Ranges.Count}({splitMs}ms)", isOverlapping: false);
            }

            return (true, false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"pyannote split failed, falling back to fast path: {ex.Message}");
            AppLog.Write($"长段换人切分异常，已回退整句识别: {ex.Message}");
            return (false, false);
        }
    }

    private void TranscribeAndEmit(float[] normalized, float[] prepared, double durationSeconds, string? turnLabel, bool isOverlapping)
    {
        var sw = Stopwatch.StartNew();
        using var stream = _recognizer!.CreateStream();
        stream.AcceptWaveform(SampleRate, prepared);
        _recognizer.Decode(stream);

        var rawText = stream.Result.Text;
        var cleaned = CleanSenseVoiceText(rawText);
        if (string.IsNullOrWhiteSpace(cleaned))
            return;

        var asrMs = sw.ElapsedMilliseconds;
        SpeakerAssignment? assignment = null;
        long spkMs = 0;

        if (_speakerExtractor != null && _speakerTracker != null)
        {
            var spkSw = Stopwatch.StartNew();
            assignment = IdentifySpeaker(normalized, durationSeconds, isOverlapping);
            spkMs = spkSw.ElapsedMilliseconds;
        }

        var spkInfo = assignment?.SpeakerId is { } sid
            ? $" 说话人=S{sid}({assignment.Value.Note},sim={assignment.Value.BestSimilarity:0.00},{spkMs}ms)"
            : string.Empty;
        var turnInfo = turnLabel != null ? $" {turnLabel}" : string.Empty;
        AppLog.Write($"SenseVoice 识别完成: 音频={(int)(durationSeconds * 1000)}ms 用时={asrMs}ms{spkInfo}{turnInfo} 字数={cleaned.Length}");
        ResultReceived?.Invoke(new SttResult(cleaned, IsFinal: true, SpeakerId: assignment?.SpeakerId));
    }

    private SpeakerAssignment? IdentifySpeaker(float[] normalizedSamples, double durationSeconds, bool isOverlapping)
    {
        try
        {
            using var spkStream = _speakerExtractor!.CreateStream();
            spkStream.AcceptWaveform(SampleRate, normalizedSamples);
            spkStream.InputFinished();
            if (!_speakerExtractor.IsReady(spkStream))
                return null;

            var embedding = _speakerExtractor.Compute(spkStream);
            return _speakerTracker!.AssignDetailed(embedding, durationSeconds, isOverlapping);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Speaker embedding failed: {ex.Message}");
            return null;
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
        // Fast attack both ways so quiet sentence openings wake up immediately after silence.
        float alpha = targetGain < gain ? 0.5f : 0.40f;
        gain += (targetGain - gain) * alpha;

        if (gain > 1.02f)
        {
            for (int i = 0; i < samples.Length; i++)
                samples[i] = Math.Clamp(samples[i] * gain, -1.0f, 1.0f);
        }
    }

    /// <summary>
    /// Normalizes segment amplitude and also builds a 160ms silence-padded copy for SenseVoice.
    /// SenseVoice CTC/encoder can clip the first or last syllable when speech sits right on frame 0/N,
    /// while CAM++ prefers unpadded normalized speech so short utterances aren't diluted by zeros.
    /// </summary>
    internal static (float[] Normalized, float[] Padded) NormalizeAndPadSamples(float[] samples)
    {
        const int padSamples = SampleRate * 160 / 1000; // 160ms = 2560 samples
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            var a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
        }

        float scale = peak > 0.004f ? Math.Min(0.85f / peak, 10.0f) : 1.0f;
        var normalized = new float[samples.Length];
        var padded = new float[samples.Length + padSamples * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            var v = Math.Clamp(samples[i] * scale, -1.0f, 1.0f);
            normalized[i] = v;
            padded[padSamples + i] = v;
        }

        return (normalized, padded);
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
        _diarizer?.Dispose();
        _diarizer = null;
        _speakerExtractor?.Dispose();
        _speakerExtractor = null;
        _speakerTracker = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts?.Cancel();
        _audioChannel?.Writer.TryComplete();
        _vad?.Dispose();
        _recognizer?.Dispose();
        _diarizer?.Dispose();
        _speakerExtractor?.Dispose();
        _cts?.Dispose();
    }
}
