using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace RealTimeTrans.STT;

/// <summary>
/// Alibaba Cloud Bailian (DashScope) streaming STT via WebSocket.
/// Supports paraformer-realtime-v2 and fun-asr-realtime using the duplex run-task / result-generated protocol.
/// </summary>
public sealed class DashScopeStreamingService : IStreamingSttService
{
    public const string DefaultEndpoint = "wss://dashscope.aliyuncs.com/api-ws/v1/inference/";
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartHandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _language;
    private readonly Uri _endpoint;
    private readonly TimeSpan _firstReconnectDelay;

    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private volatile ClientWebSocket? _webSocket;
    private volatile string? _currentTaskId;
    private volatile bool _taskReady;
    private CancellationTokenSource? _lifetimeCts;
    private Task? _connectionTask;
    private bool _disposed;

    public event Action<SttResult>? ResultReceived;
    public event Action<SttConnectionStatus>? ConnectionChanged;

    public DashScopeStreamingService(
        string apiKey,
        string model = "paraformer-realtime-v2",
        string language = "auto",
        string? endpoint = null)
        : this(
            apiKey,
            model,
            language,
            new Uri(string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim()),
            TimeSpan.FromSeconds(1))
    {
    }

    public DashScopeStreamingService(
        string apiKey,
        string model,
        string language,
        Uri endpoint,
        TimeSpan firstReconnectDelay)
    {
        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "paraformer-realtime-v2" : model.Trim();
        _language = language;
        _endpoint = endpoint;
        _firstReconnectDelay = firstReconnectDelay;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_lifetimeCts != null)
            return;

        var (socket, taskId) = await ConnectAndStartTaskAsync(ct);
        _webSocket = socket;
        _currentTaskId = taskId;
        _taskReady = true;

        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lifetime = _lifetimeCts.Token;
        _connectionTask = Task.Run(() => MaintainConnectionAsync(lifetime), lifetime);
    }

    private async Task<(ClientWebSocket Socket, string TaskId)> ConnectAndStartTaskAsync(CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {_apiKey}");

        try
        {
            await socket.ConnectAsync(_endpoint, ct);

            var taskId = Guid.NewGuid().ToString("N");
            var runTaskJson = BuildRunTaskJson(taskId, _model, _language);
            var bytes = Encoding.UTF8.GetBytes(runTaskJson);
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);

            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            handshakeCts.CancelAfter(StartHandshakeTimeout);

            while (!handshakeCts.IsCancellationRequested)
            {
                var msg = await ReceiveTextMessageAsync(socket, handshakeCts.Token);
                if (msg == null)
                    throw new WebSocketException("百炼连接在 task-started 前被服务端关闭。");

                var (ev, err) = ParseControlEvent(msg);
                if (ev == "task-started")
                    return (socket, taskId);
                if (ev == "task-failed")
                    throw new InvalidOperationException($"百炼识别启动失败: {err ?? "未知错误"}");
            }

            throw new TimeoutException("等待百炼 task-started 响应超时。");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static string BuildRunTaskJson(string taskId, string model, string language)
    {
        var parameters = new Dictionary<string, object>
        {
            ["format"] = "pcm",
            ["sample_rate"] = 16000,
        };

        var hints = BuildLanguageHints(language);
        if (hints is { Length: > 0 })
            parameters["language_hints"] = hints;

        var payload = new
        {
            header = new
            {
                action = "run-task",
                task_id = taskId,
                streaming = "duplex"
            },
            payload = new
            {
                task_group = "audio",
                task = "asr",
                function = "recognition",
                model,
                parameters,
                input = new { }
            }
        };

        return JsonSerializer.Serialize(payload);
    }

    internal static string[]? BuildLanguageHints(string? language) => language?.Trim().ToLowerInvariant() switch
    {
        null or "" or "auto" => null,
        "multi" => new[] { "zh", "en" },
        var code => new[] { code }
    };

    private static string BuildFinishTaskJson(string taskId) => JsonSerializer.Serialize(new
    {
        header = new
        {
            action = "finish-task",
            task_id = taskId,
            streaming = "duplex"
        },
        payload = new
        {
            input = new { }
        }
    });

    public async Task SendAudioAsync(byte[] pcmData, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var socket = _webSocket;
            if (!_taskReady || socket?.State != WebSocketState.Open)
                return;

            await socket.SendAsync(pcmData, WebSocketMessageType.Binary, endOfMessage: true, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            Debug.WriteLine($"DashScope send failed: {ex.Message}");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task MaintainConnectionAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var reason = await ReceiveUntilClosedAsync(_webSocket!, ct);
            if (ct.IsCancellationRequested)
                return;

            _taskReady = false;
            ConnectionChanged?.Invoke(new SttConnectionStatus(false, reason));

            if (!await ReconnectAsync(ct))
                return;

            ConnectionChanged?.Invoke(new SttConnectionStatus(true));
        }
    }

    private async Task<bool> ReconnectAsync(CancellationToken ct)
    {
        var delay = _firstReconnectDelay;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, ct);

                var (socket, taskId) = await ConnectAndStartTaskAsync(ct);
                var old = _webSocket;
                _webSocket = socket;
                _currentTaskId = taskId;
                _taskReady = true;
                old?.Dispose();
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                ConnectionChanged?.Invoke(new SttConnectionStatus(false, ex.Message));
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
            }
        }
        return false;
    }

    private async Task<string?> ReceiveUntilClosedAsync(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var json = await ReceiveTextMessageAsync(socket, ct);
                if (json == null)
                    return socket.CloseStatusDescription;

                var (ev, err) = ParseControlEvent(json);
                if (ev == "task-failed")
                    return err ?? "百炼任务失败";
                if (ev == "task-finished")
                    return "服务端结束了会话";

                if (ev == "result-generated")
                {
                    var result = ParseTranscriptResult(json);
                    if (result != null)
                        ResultReceived?.Invoke(result);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            return ex.Message;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"DashScope receive error: {ex}");
            return ex.Message;
        }

        return null;
    }

    private static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];
        var sb = new StringBuilder();
        WebSocketReceiveResult result;

        do
        {
            result = await socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        } while (!result.EndOfMessage);

        return sb.ToString();
    }

    internal static (string? Event, string? ErrorMessage) ParseControlEvent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("header", out var header))
                return (null, null);

            var ev = header.TryGetProperty("event", out var evProp) ? evProp.GetString() : null;
            var err = header.TryGetProperty("error_message", out var errProp) ? errProp.GetString() : null;
            return (ev, err);
        }
        catch
        {
            return (null, null);
        }
    }

    internal static SttResult? ParseTranscriptResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("payload", out var payload))
                return null;
            if (!payload.TryGetProperty("output", out var output))
                return null;
            if (!output.TryGetProperty("sentence", out var sentence))
                return null;

            if (sentence.TryGetProperty("heartbeat", out var hb) && hb.ValueKind == JsonValueKind.True)
                return null;

            var text = sentence.TryGetProperty("text", out var textProp) ? textProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(text))
                return null;

            var isFinal = sentence.TryGetProperty("sentence_end", out var endProp) && endProp.ValueKind == JsonValueKind.True;
            return new SttResult(text.Trim(), isFinal);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"DashScope JSON parse error: {ex}");
            return null;
        }
    }

    public async Task StopAsync()
    {
        _taskReady = false;
        _lifetimeCts?.Cancel();

        var socket = _webSocket;
        var taskId = _currentTaskId;
        if (socket?.State == WebSocketState.Open && !string.IsNullOrEmpty(taskId))
        {
            using var closeCts = new CancellationTokenSource(CloseTimeout);
            try
            {
                var finishBytes = Encoding.UTF8.GetBytes(BuildFinishTaskJson(taskId));
                await socket.SendAsync(finishBytes, WebSocketMessageType.Text, endOfMessage: true, closeCts.Token);
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", closeCts.Token);
            }
            catch { }
        }

        if (_connectionTask != null)
        {
            try { await _connectionTask; } catch { }
            _connectionTask = null;
        }

        _webSocket?.Dispose();
        _webSocket = null;
        _lifetimeCts?.Dispose();
        _lifetimeCts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _lifetimeCts?.Cancel();
        _webSocket?.Dispose();
        _lifetimeCts?.Dispose();
        _sendLock.Dispose();
    }
}
