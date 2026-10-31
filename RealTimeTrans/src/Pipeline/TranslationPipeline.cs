using System.Diagnostics;
using System.Net.Http;
using System.Threading.Channels;
using RealTimeTrans.Audio;
using RealTimeTrans.Models;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;

namespace RealTimeTrans.Pipeline;

/// <summary>
/// Core translation pipeline. Supports two modes:
/// - Batch: extracts fixed-duration chunks from AudioBuffer, sends to ISttService, then translates.
/// - Streaming: continuously pushes small audio pieces to IStreamingSttService, translates final results.
///
/// Concurrency safety: _stopped prevents double-stop; fire-and-forget tasks check _stopped
/// before accessing services; events fire from background threads (UI must use Dispatcher).
/// </summary>
public class TranslationPipeline : IDisposable
{
    private readonly IAudioSource _audioCapture;
    private readonly AudioBuffer _audioBuffer;
    private readonly Func<ISttService>? _sttFactory;
    private readonly Func<IStreamingSttService>? _streamingSttFactory;
    private readonly Func<ITranslatorService> _translatorFactory;

    private readonly Channel<AudioChunk>? _sttChannel;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private Task? _sttTask;

    private ISttService? _sttService;
    private IStreamingSttService? _streamingSttService;
    private ITranslatorService? _translatorService;

    public event Action<TranslationResult>? TranslationReady;
    public event Action<string>? InterimReady;
    public event Action<string>? ErrorOccurred;
    public event Action<string>? StatusChanged;

    public double ChunkDurationSeconds { get; set; } = 5.0;
    public double SilenceThreshold { get; set; } = 0.005;

    // Streaming mode: read 200ms of audio (16kHz * 2 bytes * 0.2s = 6400 bytes) every 100ms
    private const int StreamingChunkBytes = 6400;
    private const int StreamingReadIntervalMs = 100;

    public string SourceLang { get; set; } = "English";
    public string TargetLang { get; set; } = "Chinese";
    public string? TranslationContext { get; set; }

    private bool _isPaused;
    private string _lastTranslatedText = string.Empty;
    private readonly bool _isStreaming;
    private DateTime _streamStartTime;
    // Vosk often hallucinates common words (e.g. "the") from background noise on startup.
    // Skip all results during this warmup window.
    private static readonly TimeSpan WarmupPeriod = TimeSpan.FromSeconds(3);

    // Batch mode constructor
    public TranslationPipeline(
        IAudioSource audioCapture,
        AudioBuffer audioBuffer,
        Func<ISttService> sttFactory,
        Func<ITranslatorService> translatorFactory)
        : this(audioCapture, audioBuffer, sttFactory, null, translatorFactory) { }

    // Streaming mode constructor
    public TranslationPipeline(
        IAudioSource audioCapture,
        AudioBuffer audioBuffer,
        Func<IStreamingSttService> streamingSttFactory,
        Func<ITranslatorService> translatorFactory,
        bool streaming)
        : this(audioCapture, audioBuffer, null, streamingSttFactory, translatorFactory) { }

    private TranslationPipeline(
        IAudioSource audioCapture,
        AudioBuffer audioBuffer,
        Func<ISttService>? sttFactory,
        Func<IStreamingSttService>? streamingSttFactory,
        Func<ITranslatorService> translatorFactory)
    {
        _audioCapture = audioCapture;
        _audioBuffer = audioBuffer;
        _sttFactory = sttFactory;
        _streamingSttFactory = streamingSttFactory;
        _translatorFactory = translatorFactory;

        _isStreaming = streamingSttFactory != null;

        if (!_isStreaming)
        {
            _sttChannel = Channel.CreateBounded<AudioChunk>(new BoundedChannelOptions(5)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _translatorService = _translatorFactory();

        StatusChanged?.Invoke("正在初始化音频捕获...");

        try
        {
            _audioCapture.Start();
            StatusChanged?.Invoke("音频捕获已启动，等待系统音频...");
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"音频捕获启动失败: {ex.Message}");
            return;
        }

        if (_isStreaming)
        {
            _streamingSttService = _streamingSttFactory!();
            _streamingSttService.ResultReceived += OnStreamingResult;

            try
            {
                await _streamingSttService.StartAsync(_cts.Token);
                StatusChanged?.Invoke("流式 STT 已连接");
            }
            catch (Exception ex)
            {
                ErrorOccurred?.Invoke($"流式 STT 连接失败: {ex.Message}");
                return;
            }

            _streamStartTime = DateTime.UtcNow;
            _captureTask = Task.Run(() => StreamingCaptureLoopAsync(_cts.Token), _cts.Token);
        }
        else
        {
            _sttService = _sttFactory!();
            _captureTask = Task.Run(() => CaptureLoopAsync(_cts.Token), _cts.Token);
            _sttTask = Task.Run(() => SttTranslateLoopAsync(_cts.Token), _cts.Token);
        }

        await Task.CompletedTask;
    }

    private bool _stopped; // Prevents double-stop and signals fire-and-forget tasks to abort

    public async Task StopAsync()
    {
        if (_stopped) return;
        _stopped = true;

        _audioCapture.Stop();
        _cts?.Cancel();

        if (_streamingSttService != null)
        {
            try { await _streamingSttService.StopAsync(); } catch { }
        }

        if (_captureTask != null)
        {
            try { await _captureTask; } catch { }
        }
        if (_sttTask != null)
        {
            try { await _sttTask; } catch { }
        }

        _audioBuffer.Clear();
    }

    public void Pause() => _isPaused = true;
    public void Resume() => _isPaused = false;
    public bool IsPaused => _isPaused;

    // --- Batch mode capture loop (existing) ---

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_isPaused && _audioBuffer.HasEnoughData(ChunkDurationSeconds))
                {
                    var chunk = _audioBuffer.TryExtractChunk(ChunkDurationSeconds);
                    if (chunk != null && !IsSilent(chunk))
                    {
                        await _sttChannel!.Writer.WriteAsync(chunk, ct);
                    }
                }

                await Task.Delay(100, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Debug.WriteLine($"Capture error: {ex}");
                ErrorOccurred?.Invoke($"Capture error: {ex.Message}");
            }
        }
    }

    // --- Streaming mode capture loop ---

    private async Task StreamingCaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_isPaused)
                {
                    var data = _audioBuffer.TryReadAvailable(StreamingChunkBytes);
                    if (data != null && data.Length > 0)
                    {
                        await _streamingSttService!.SendAudioAsync(data, ct);
                    }
                }

                await Task.Delay(StreamingReadIntervalMs, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Debug.WriteLine($"Streaming capture error: {ex}");
                ErrorOccurred?.Invoke($"Streaming capture error: {ex.Message}");
            }
        }
    }

    // --- Streaming result handler ---

    private void OnStreamingResult(SttResult result)
    {
        if (_stopped || string.IsNullOrWhiteSpace(result.Text))
            return;

        // Skip results during warmup period to avoid noise hallucinations
        if (DateTime.UtcNow - _streamStartTime < WarmupPeriod)
            return;

        if (!result.IsFinal)
        {
            InterimReady?.Invoke(result.Text);
            return;
        }

        // Final result — translate
        _ = Task.Run(async () =>
        {
            try
            {
                if (_stopped || _translatorService == null) return;

                // Skip duplicate text
                if (result.Text.Trim() == _lastTranslatedText.Trim()) return;
                _lastTranslatedText = result.Text;

                StatusChanged?.Invoke("翻译中...");

                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(_cts?.Token ?? CancellationToken.None);
                chunkCts.CancelAfter(TimeSpan.FromSeconds(30));

                var translated = await _translatorService.TranslateAsync(
                    result.Text, SourceLang, TargetLang, TranslationContext, chunkCts.Token);

                StatusChanged?.Invoke(string.Empty);

                TranslationReady?.Invoke(new TranslationResult
                {
                    OriginalText = result.Text,
                    TranslatedText = translated,
                    Timestamp = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Streaming translate error: {ex}");
                ErrorOccurred?.Invoke($"翻译错误: {ex.Message}");
            }
        });
    }

    // --- Batch mode STT+translate loop ---

    private async Task SttTranslateLoopAsync(CancellationToken ct)
    {
        await foreach (var chunk in _sttChannel!.Reader.ReadAllAsync(ct))
        {
            try
            {
                if (_sttService == null || _translatorService == null) continue;

                StatusChanged?.Invoke("识别中...");

                // Per-chunk timeout to prevent hangs
                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chunkCts.CancelAfter(TimeSpan.FromSeconds(30));

                var text = await _sttService.TranscribeAsync(chunk, chunkCts.Token);
                if (string.IsNullOrWhiteSpace(text)) continue;

                // Skip duplicate text
                if (text.Trim() == _lastTranslatedText.Trim()) continue;
                _lastTranslatedText = text;

                StatusChanged?.Invoke("翻译中...");

                var translated = await _translatorService.TranslateAsync(
                    text, SourceLang, TargetLang, TranslationContext, chunkCts.Token);

                StatusChanged?.Invoke(string.Empty);

                TranslationReady?.Invoke(new TranslationResult
                {
                    OriginalText = text,
                    TranslatedText = translated,
                    Timestamp = DateTime.UtcNow
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                Debug.WriteLine("STT/Translate chunk timed out");
                ErrorOccurred?.Invoke("处理超时，跳过当前片段");
            }
            catch (HttpRequestException ex)
            {
                Debug.WriteLine($"Network error: {ex}");
                ErrorOccurred?.Invoke($"网络错误: {ex.Message}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"STT/Translate error: {ex}");
                ErrorOccurred?.Invoke($"翻译错误: {ex.Message}");
            }
        }

        Debug.WriteLine("SttTranslateLoopAsync exited");
    }

    private bool IsSilent(AudioChunk chunk)
    {
        var samples = new short[chunk.Data.Length / 2];
        Buffer.BlockCopy(chunk.Data, 0, samples, 0, chunk.Data.Length);

        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            sum += Math.Abs(samples[i] / 32768.0);
        }
        var average = sum / samples.Length;

        return average < SilenceThreshold;
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _cts?.Cancel();
        _sttChannel?.Writer.TryComplete();

        try { _audioCapture.Dispose(); } catch { }

        if (_sttService is IDisposable sttDisposable)
            try { sttDisposable.Dispose(); } catch { }

        try { _streamingSttService?.Dispose(); } catch { }
    }
}
