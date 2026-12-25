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
/// A sentence becomes a <see cref="SubtitleSegment"/> as soon as STT confirms it, before translation
/// starts, and every later update carries the same Id. Translations may run concurrently and finish
/// in any order without disturbing the display order.
///
/// Concurrency safety: _stopped prevents double-stop; background translation tasks check _stopped
/// before emitting; events fire from background threads (UI must use Dispatcher).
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

    public event Action<SubtitleSegment>? SegmentChanged;
    public event Action<string>? InterimReady;
    public event Action? InterimCleared;
    public event Action<string>? ErrorOccurred;
    public event Action<PipelineStatus>? StatusChanged;

    /// <summary>What happened and when, for the log. Holds levels and errors, never speech or translations.</summary>
    public event Action<string>? DiagnosticWritten;

    public double ChunkDurationSeconds { get; set; } = 5.0;

    /// <summary>How often capture levels are checked and logged.</summary>
    public TimeSpan AudioCheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    // Streaming mode: read 200ms of audio (16kHz * 2 bytes * 0.2s = 6400 bytes) every 100ms
    private const int StreamingChunkBytes = 6400;
    private const int StreamingReadIntervalMs = 100;

    // Partial translations can arrive per token; the display doesn't need them faster than this.
    private const long PartialUpdateIntervalMs = 50;
    private const int MaxConcurrentTranslations = 2;

    // Log every audio check at first, when problems show up, then settle down.
    private const int ChecksLoggedInFull = 12;
    private const int ChecksPerLogLine = 6;

    public string SourceLang { get; set; } = "English";
    public string TargetLang { get; set; } = "Chinese";
    public string? TranslationContext { get; set; }

    public string? SourceLangCode { get; set; }
    public string? TargetLangCode { get; set; }

    /// <summary>Sentences already in the target language are shown directly, with no LLM call.</summary>
    public bool SkipTranslationForTargetLanguage { get; set; }

    /// <summary>Streaming results are ignored for this long after connecting.</summary>
    public TimeSpan StreamingWarmup { get; set; } = TimeSpan.Zero;

    /// <summary>Include the previous source sentence as read-only context for translation continuity.</summary>
    public bool UsePreviousLineContext { get; set; } = true;

    public TimeSpan TranslationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private volatile bool _isPaused;
    private string _lastTranslatedText = string.Empty;
    private string _previousSourceContext = string.Empty;
    private readonly object _dedupeLock = new();
    private readonly bool _isStreaming;
    private DateTime _streamStartTime;
    private readonly SemaphoreSlim _translationGate = new(MaxConcurrentTranslations);

    // Ids are unique across pipelines, because the subtitle window outlives a pipeline restart.
    private static long s_lastSegmentId;

    // Status inputs. PublishStatus derives the one state to show from these.
    private readonly object _statusLock = new();
    private PipelineStatus? _lastStatus;
    private string? _fatalError;
    private bool _isStarting = true;
    private string? _disconnectedDetail;
    private bool _isDisconnected;
    private int _activeTranslations;
    private bool _isRecognizing;
    private string? _recognitionError;
    private string? _audioProblem;

    private Task? _audioCheckTask;
    private long _chunksSent;
    private long _chunksSilent;
    private long _chunksEmpty;
    private long _rowsShown;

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

        PublishStatus();

        try
        {
            _translatorService = _translatorFactory();
        }
        catch (Exception ex)
        {
            FailStartup($"翻译服务启动失败: {ex.Message}");
            return;
        }

        try
        {
            _audioCapture.Start();
        }
        catch (Exception ex)
        {
            FailStartup($"音频捕获启动失败: {ex.Message}");
            return;
        }

        if (_isStreaming)
        {
            try
            {
                _streamingSttService = _streamingSttFactory!();
                _streamingSttService.ResultReceived += OnStreamingResult;
                _streamingSttService.ConnectionChanged += OnConnectionChanged;

                await _streamingSttService.StartAsync(_cts.Token);
            }
            catch (Exception ex)
            {
                FailStartup($"流式 STT 连接失败: {ex.Message}");
                return;
            }

            _streamStartTime = DateTime.UtcNow;
            _captureTask = Task.Run(() => StreamingCaptureLoopAsync(_cts.Token), _cts.Token);
        }
        else
        {
            try
            {
                _sttService = _sttFactory!();
            }
            catch (Exception ex)
            {
                FailStartup($"语音识别启动失败: {ex.Message}");
                return;
            }

            _captureTask = Task.Run(() => CaptureLoopAsync(_cts.Token), _cts.Token);
            _sttTask = Task.Run(() => SttTranslateLoopAsync(_cts.Token), _cts.Token);
        }

        _audioCheckTask = Task.Run(() => AudioCheckLoopAsync(_cts.Token), _cts.Token);

        lock (_statusLock) _isStarting = false;
        PublishStatus();
    }

    private void FailStartup(string message)
    {
        lock (_statusLock)
        {
            _isStarting = false;
            _fatalError = message;
        }
        PublishStatus();
        DiagnosticWritten?.Invoke($"启动失败: {message}");
        ErrorOccurred?.Invoke(message);
    }

    private volatile bool _stopped; // Prevents double-stop and signals background tasks to abort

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
        if (_audioCheckTask != null)
        {
            try { await _audioCheckTask; } catch { }
        }

        _audioBuffer.Clear();
    }

    public void Pause()
    {
        _isPaused = true;
        InterimCleared?.Invoke();
        PublishStatus();
    }

    public void Resume()
    {
        _isPaused = false;
        PublishStatus();
    }

    public bool IsPaused => _isPaused;

    // --- Status ---

    private void PublishStatus()
    {
        PipelineStatus status;
        lock (_statusLock)
        {
            status = ComputeStatus();
            if (status == _lastStatus)
                return;
            _lastStatus = status;
        }
        StatusChanged?.Invoke(status);
    }

    private PipelineStatus ComputeStatus()
    {
        if (_fatalError != null)
            return new PipelineStatus(PipelineState.Error, _fatalError);
        if (_isPaused)
            return new PipelineStatus(PipelineState.Paused, "已暂停");
        if (_isStarting)
            return new PipelineStatus(PipelineState.Starting, "正在启动...");
        if (_isDisconnected)
        {
            var detail = string.IsNullOrWhiteSpace(_disconnectedDetail) ? string.Empty : $": {_disconnectedDetail}";
            return new PipelineStatus(PipelineState.Reconnecting, $"连接断开，正在重连{detail}");
        }
        if (_recognitionError != null)
            return new PipelineStatus(PipelineState.Error, _recognitionError);
        if (_activeTranslations > 0)
            return new PipelineStatus(PipelineState.Translating, "翻译中...");
        if (_isRecognizing)
            return new PipelineStatus(PipelineState.Recognizing, "识别中...");
        if (_audioProblem != null)
            return new PipelineStatus(PipelineState.AudioProblem, _audioProblem);
        return new PipelineStatus(PipelineState.Listening, string.Empty);
    }

    private void OnConnectionChanged(SttConnectionStatus status)
    {
        if (_stopped) return;

        lock (_statusLock)
        {
            _isDisconnected = !status.IsConnected;
            _disconnectedDetail = status.Detail;
        }
        PublishStatus();
    }

    // --- Audio check ---

    /// <summary>
    /// Watches whether capture hears anything, so "no subtitles" comes with a reason on the window
    /// and in the log. Notifications can't carry this: Windows holds them back during fullscreen video.
    /// </summary>
    private async Task AudioCheckLoopAsync(CancellationToken ct)
    {
        for (long check = 1; !ct.IsCancellationRequested; check++)
        {
            try
            {
                await Task.Delay(AudioCheckInterval, ct);

                var peak = _audioCapture.TakePeak();
                var problem = !_isPaused && peak < AudioLevels.SilencePeak ? _audioCapture.DiagnoseSilence() : null;

                bool changed;
                lock (_statusLock)
                {
                    changed = problem != _audioProblem;
                    _audioProblem = problem;
                }
                PublishStatus();

                if (changed || check <= ChecksLoggedInFull || check % ChecksPerLogLine == 0)
                {
                    DiagnosticWritten?.Invoke(
                        $"音频: 峰值={peak:0.0000} 暂停={_isPaused} 送识别={Interlocked.Read(ref _chunksSent)} " +
                        $"静音跳过={Interlocked.Read(ref _chunksSilent)} 无语音结果={Interlocked.Read(ref _chunksEmpty)} 出字={Interlocked.Read(ref _rowsShown)} 提示={problem ?? "无"}");
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                DiagnosticWritten?.Invoke($"音频检查出错: {ex.Message}");
            }
        }
    }

    // --- Batch mode capture loop (existing) ---

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_isPaused)
                {
                    _audioBuffer.Clear(); // Audio from a pause must not play back as stale subtitles
                }
                else if (_audioBuffer.HasEnoughData(ChunkDurationSeconds))
                {
                    var chunk = _audioBuffer.TryExtractChunk(ChunkDurationSeconds);
                    if (chunk != null)
                    {
                        if (AudioLevels.Peak(chunk.Data) < AudioLevels.SilencePeak)
                        {
                            Interlocked.Increment(ref _chunksSilent);
                        }
                        else
                        {
                            chunk.Data = AudioLevels.Normalize(chunk.Data);
                            Interlocked.Increment(ref _chunksSent);
                            await _sttChannel!.Writer.WriteAsync(chunk, ct);
                        }
                    }
                }

                await Task.Delay(100, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Debug.WriteLine($"Capture error: {ex}");
                DiagnosticWritten?.Invoke($"捕获循环出错: {ex}");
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
                if (_isPaused)
                {
                    _audioBuffer.Clear(); // Audio from a pause must not play back as stale subtitles
                }
                else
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
                DiagnosticWritten?.Invoke($"流式发送出错: {ex}");
                ErrorOccurred?.Invoke($"Streaming capture error: {ex.Message}");
            }
        }
    }

    // --- Streaming result handler ---

    private void OnStreamingResult(SttResult result)
    {
        if (_stopped || _isPaused || string.IsNullOrWhiteSpace(result.Text))
            return;

        if (DateTime.UtcNow - _streamStartTime < StreamingWarmup)
            return;

        if (!result.IsFinal)
        {
            InterimReady?.Invoke(result.Text);
            return;
        }

        if (!TryClaimNewText(result.Text))
        {
            // The final won't get a row of its own, but its partial is finished either way.
            InterimCleared?.Invoke();
            return;
        }

        if (ShowDirectlyIfInTargetLanguage(result.Text, result.SpeakerId))
            return;

        // Emit the row here, in arrival order, before any translation work can reorder things.
        var segment = StartSegment(result.Text, result.SpeakerId);
        _ = Task.Run(() => TranslateSegmentAsync(segment));
    }

    private bool ShowDirectlyIfInTargetLanguage(string text, int? speakerId = null)
    {
        if (!SkipTranslationForTargetLanguage ||
            TargetLanguageText.NeedsTranslation(text, TargetLangCode, SourceLangCode))
            return false;

        Interlocked.Increment(ref _rowsShown);
        SegmentChanged?.Invoke(new SubtitleSegment(
            Interlocked.Increment(ref s_lastSegmentId), text, text, SegmentState.Done, SpeakerId: speakerId));
        return true;
    }

    private bool TryClaimNewText(string text)
    {
        var trimmed = text.Trim();
        lock (_dedupeLock)
        {
            if (trimmed == _lastTranslatedText)
                return false;
            _lastTranslatedText = trimmed;
            return true;
        }
    }

    private SubtitleSegment StartSegment(string original, int? speakerId = null)
    {
        var segment = new SubtitleSegment(
            Interlocked.Increment(ref s_lastSegmentId), original, string.Empty, SegmentState.Translating, SpeakerId: speakerId);

        Interlocked.Increment(ref _rowsShown);
        lock (_statusLock) _activeTranslations++;
        SegmentChanged?.Invoke(segment);
        PublishStatus();
        return segment;
    }

    /// <summary>
    /// Translates one segment and reports the outcome on the segment itself. Never throws:
    /// one failed sentence must not stop the sentences after it.
    /// </summary>
    private async Task TranslateSegmentAsync(SubtitleSegment segment)
    {
        var lifetime = _cts?.Token ?? CancellationToken.None;
        var gateEntered = false;

        try
        {
            await _translationGate.WaitAsync(lifetime);
            gateEntered = true;

            if (_stopped || _translatorService == null)
                return;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            timeout.CancelAfter(TranslationTimeout);

            string? previousLine;
            lock (_dedupeLock)
            {
                previousLine = _previousSourceContext;
                _previousSourceContext = segment.Original;
            }
            var effectiveContext = BuildEffectiveContext(TranslationContext, UsePreviousLineContext ? previousLine : null);

            long lastPartialTick = 0;
            var translated = await _translatorService.TranslateAsync(
                segment.Original, SourceLang, TargetLang, effectiveContext, timeout.Token,
                partial =>
                {
                    var now = Environment.TickCount64;
                    if (_stopped || now - lastPartialTick < PartialUpdateIntervalMs)
                        return;
                    lastPartialTick = now;
                    SegmentChanged?.Invoke(segment with { Translated = partial });
                });

            if (_stopped)
                return;

            SegmentChanged?.Invoke(string.IsNullOrWhiteSpace(translated)
                ? segment with { State = SegmentState.Failed, Error = "翻译结果为空" }
                : segment with { Translated = translated, State = SegmentState.Done });
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // Shutting down. The window marks unfinished rows when the next session begins.
        }
        catch (OperationCanceledException)
        {
            EmitFailure(segment, "翻译超时");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Translate error: {ex}");
            EmitFailure(segment, ex.Message);
        }
        finally
        {
            if (gateEntered)
                _translationGate.Release();

            lock (_statusLock) _activeTranslations--;
            PublishStatus();
        }
    }

    private void EmitFailure(SubtitleSegment segment, string error)
    {
        DiagnosticWritten?.Invoke($"翻译失败: {error}");
        if (!_stopped)
            SegmentChanged?.Invoke(segment with { State = SegmentState.Failed, Error = error });
    }

    internal static string? BuildEffectiveContext(string? baseContext, string? previousSourceLine)
    {
        const int maxPrevChars = 160;
        var cleanBase = string.IsNullOrWhiteSpace(baseContext) ? null : baseContext.Trim();
        var cleanPrev = string.IsNullOrWhiteSpace(previousSourceLine)
            ? null
            : previousSourceLine.Replace('\r', ' ').Replace('\n', ' ').Trim();

        if (cleanPrev == null)
            return cleanBase;

        if (cleanPrev.Length > maxPrevChars)
            cleanPrev = cleanPrev[^maxPrevChars..].TrimStart();

        var prevHint = $"Previous utterance for context only (do NOT translate it): \"{cleanPrev}\"";
        return cleanBase == null ? prevHint : $"{cleanBase} {prevHint}";
    }

    // --- Batch mode STT+translate loop ---

    private async Task SttTranslateLoopAsync(CancellationToken ct)
    {
        await foreach (var chunk in _sttChannel!.Reader.ReadAllAsync(ct))
        {
            try
            {
                if (_sttService == null) continue;

                SetRecognizing(true);

                var started = Stopwatch.StartNew();
                string text;
                try
                {
                    // Per-chunk timeout to prevent hangs
                    using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    chunkCts.CancelAfter(TimeSpan.FromSeconds(30));
                    text = await _sttService.TranscribeAsync(chunk, chunkCts.Token);
                }
                finally
                {
                    SetRecognizing(false);
                }

                SetRecognitionError(null);
                DiagnosticWritten?.Invoke($"识别完成: 用时={started.ElapsedMilliseconds}ms 字数={text.Length}");

                if (string.IsNullOrWhiteSpace(text) || AudioLevels.IsOnlyNonSpeechLabels(text))
                {
                    Interlocked.Increment(ref _chunksEmpty);
                    continue;
                }

                if (!TryClaimNewText(text) || ShowDirectlyIfInTargetLanguage(text))
                    continue;

                await TranslateSegmentAsync(StartSegment(text));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                Debug.WriteLine("STT chunk timed out");
                ReportRecognitionError("识别超时，跳过当前片段");
            }
            catch (HttpRequestException ex)
            {
                Debug.WriteLine($"Network error: {ex}");
                ReportRecognitionError($"网络错误: {ex.Message}");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"STT error: {ex}");
                DiagnosticWritten?.Invoke($"识别出错: {ex}");
                ReportRecognitionError($"识别错误: {ex.Message}");
            }
        }

        Debug.WriteLine("SttTranslateLoopAsync exited");
    }

    /// <summary>Stays on the window until a chunk succeeds, as a notification may never be seen.</summary>
    private void ReportRecognitionError(string message)
    {
        SetRecognitionError(message);
        DiagnosticWritten?.Invoke(message);
        ErrorOccurred?.Invoke(message);
    }

    private void SetRecognitionError(string? message)
    {
        lock (_statusLock) _recognitionError = message;
        PublishStatus();
    }

    private void SetRecognizing(bool value)
    {
        lock (_statusLock) _isRecognizing = value;
        PublishStatus();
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
