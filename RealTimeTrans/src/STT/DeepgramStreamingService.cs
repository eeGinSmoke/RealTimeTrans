using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace RealTimeTrans.STT;

/// <summary>
/// Deepgram streaming STT via WebSocket. Connects to wss://api.deepgram.com,
/// pushes raw PCM audio, and parses JSON responses for interim/final transcripts.
///
/// Deepgram closes idle connections after about 10 seconds, and WASAPI loopback delivers nothing
/// while the desktop is silent, so this sends KeepAlive messages during quiet stretches and
/// reconnects whenever the connection drops anyway.
/// </summary>
public class DeepgramStreamingService : IStreamingSttService
{
    private static readonly byte[] KeepAliveMessage = """{"type":"KeepAlive"}"""u8.ToArray();
    private static readonly TimeSpan MaxReconnectDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);

    private readonly string _apiKey;
    private readonly Uri _endpoint;
    private readonly TimeSpan _keepAliveInterval;
    private readonly TimeSpan _firstReconnectDelay;

    private readonly SemaphoreSlim _sendLock = new(1, 1); // A WebSocket allows one send at a time
    private volatile ClientWebSocket? _webSocket;
    private CancellationTokenSource? _lifetimeCts;
    private Task? _connectionTask;
    private Task? _keepAliveTask;
    private long _lastSendTick;
    private bool _disposed;

    public event Action<SttResult>? ResultReceived;
    public event Action<SttConnectionStatus>? ConnectionChanged;

    public DeepgramStreamingService(string apiKey, string model = "nova-2", string language = "zh")
        : this(apiKey, BuildEndpoint(model, language), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(1))
    {
    }

    /// <summary>
    /// Mixed speech needs Deepgram's multilingual mode, which only covers Chinese on nova-3, whatever
    /// model is configured. Hints steer detection toward Chinese and English; "auto" sends none.
    /// endpointing=100 is Deepgram's recommendation for code-switching.
    /// </summary>
    public static Uri BuildEndpoint(string model, string language)
    {
        var languageQuery = $"model={model}&language={language}";
        if (language is "multi" or "auto")
        {
            var multilingualModel = model.StartsWith("nova-3", StringComparison.OrdinalIgnoreCase) ? model : "nova-3";
            var hints = language == "multi" ? "&language_hint=zh&language_hint=en" : string.Empty;
            languageQuery = $"model={multilingualModel}&language=multi{hints}&endpointing=100";
        }

        return new Uri($"wss://api.deepgram.com/v1/listen?{languageQuery}" +
                       "&encoding=linear16&sample_rate=16000&channels=1&interim_results=true");
    }

    /// <summary>
    /// Connects to an explicit endpoint with explicit timings. Tests use this with a local server.
    /// </summary>
    public DeepgramStreamingService(string apiKey, Uri endpoint, TimeSpan keepAliveInterval, TimeSpan firstReconnectDelay)
    {
        _apiKey = apiKey;
        _endpoint = endpoint;
        _keepAliveInterval = keepAliveInterval;
        _firstReconnectDelay = firstReconnectDelay;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_lifetimeCts != null)
            return;

        // A failure here (bad key, no network) goes to the caller. Only an established connection auto-reconnects.
        _webSocket = await ConnectAsync(ct);
        Volatile.Write(ref _lastSendTick, Environment.TickCount64);

        _lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lifetime = _lifetimeCts.Token;
        _connectionTask = Task.Run(() => MaintainConnectionAsync(lifetime), lifetime);
        _keepAliveTask = Task.Run(() => KeepAliveLoopAsync(lifetime), lifetime);
    }

    private async Task<ClientWebSocket> ConnectAsync(CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Token {_apiKey}");
        try
        {
            await socket.ConnectAsync(_endpoint, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task SendAudioAsync(byte[] pcmData, CancellationToken ct)
    {
        await SendAsync(pcmData, WebSocketMessageType.Binary, ct);
    }

    private async Task SendAsync(byte[] data, WebSocketMessageType type, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct);
        try
        {
            var socket = _webSocket;
            if (socket?.State != WebSocketState.Open)
                return; // Audio during a reconnect is dropped: late subtitles are worse than missing ones

            await socket.SendAsync(data, type, endOfMessage: true, ct);
            Volatile.Write(ref _lastSendTick, Environment.TickCount64);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            // The receive loop notices the same failure and takes care of reconnecting.
            Debug.WriteLine($"Deepgram send failed: {ex.Message}");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_keepAliveInterval, ct);

                var idleMs = Environment.TickCount64 - Volatile.Read(ref _lastSendTick);
                if (idleMs >= _keepAliveInterval.TotalMilliseconds)
                    await SendAsync(KeepAliveMessage, WebSocketMessageType.Text, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task MaintainConnectionAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var reason = await ReceiveUntilClosedAsync(_webSocket!, ct);
            if (ct.IsCancellationRequested)
                return;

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

                var socket = await ConnectAsync(ct);
                var old = _webSocket;
                _webSocket = socket;
                old?.Dispose();
                Volatile.Write(ref _lastSendTick, Environment.TickCount64);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (WebSocketException ex)
            {
                ConnectionChanged?.Invoke(new SttConnectionStatus(false, ex.Message));
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxReconnectDelay.Ticks));
            }
        }
        return false;
    }

    /// <summary>Runs until the socket closes and returns the reason, if there is one.</summary>
    private async Task<string?> ReceiveUntilClosedAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];

        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var sb = new StringBuilder();
                WebSocketReceiveResult result;

                do
                {
                    result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return result.CloseStatusDescription;

                    sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                } while (!result.EndOfMessage);

                ParseAndFireResult(sb.ToString());
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex)
        {
            return ex.Message;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Deepgram receive error: {ex}");
            return ex.Message;
        }

        return null;
    }

    public async Task StopAsync()
    {
        _lifetimeCts?.Cancel();

        var socket = _webSocket;
        if (socket?.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            using var closeCts = new CancellationTokenSource(CloseTimeout);
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Stopping", closeCts.Token);
            }
            catch { }
        }

        foreach (var task in new[] { _connectionTask, _keepAliveTask })
        {
            if (task != null)
            {
                try { await task; } catch { }
            }
        }

        _connectionTask = null;
        _keepAliveTask = null;
        _webSocket?.Dispose();
        _webSocket = null;
        _lifetimeCts?.Dispose();
        _lifetimeCts = null;
    }

    private void ParseAndFireResult(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("channel", out var channel))
                return;
            if (!channel.TryGetProperty("alternatives", out var alternatives))
                return;
            if (alternatives.GetArrayLength() == 0)
                return;

            var transcript = alternatives[0].GetProperty("transcript").GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(transcript))
                return;

            var isFinal = root.TryGetProperty("is_final", out var finalProp) && finalProp.GetBoolean();

            ResultReceived?.Invoke(new SttResult(transcript, isFinal));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Deepgram JSON parse error: {ex}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _lifetimeCts?.Cancel();
        _webSocket?.Dispose();
        _lifetimeCts?.Dispose();
    }
}
