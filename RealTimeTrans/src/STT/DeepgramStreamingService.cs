using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace RealTimeTrans.STT;

/// <summary>
/// Deepgram streaming STT via WebSocket. Connects to wss://api.deepgram.com,
/// pushes raw PCM audio, and parses JSON responses for interim/final transcripts.
/// </summary>
public class DeepgramStreamingService : IStreamingSttService
{
    private readonly string _apiKey;
    private readonly string _model;
    private readonly string _language;

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;
    private bool _disposed;

    public event Action<SttResult>? ResultReceived;

    public DeepgramStreamingService(string apiKey, string model = "nova-2", string language = "zh")
    {
        _apiKey = apiKey;
        _model = model;
        _language = language;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        if (_webSocket != null)
            return;

        _webSocket = new ClientWebSocket();
        _webSocket.Options.SetRequestHeader("Authorization", $"Token {_apiKey}");

        var uri = $"wss://api.deepgram.com/v1/listen?model={_model}&language={_language}" +
                  "&encoding=linear16&sample_rate=16000&channels=1&interim_results=true";

        await _webSocket.ConnectAsync(new Uri(uri), ct);

        _receiveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _receiveTask = Task.Run(() => ReceiveLoopAsync(_receiveCts.Token), _receiveCts.Token);
    }

    public async Task SendAudioAsync(byte[] pcmData, CancellationToken ct)
    {
        if (_webSocket?.State != WebSocketState.Open) return;

        await _webSocket.SendAsync(
            pcmData,
            WebSocketMessageType.Binary,
            endOfMessage: true,
            ct);
    }

    public async Task StopAsync()
    {
        _receiveCts?.Cancel();

        if (_webSocket?.State == WebSocketState.Open)
        {
            try
            {
                await _webSocket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "Stopping",
                    CancellationToken.None);
            }
            catch { }
        }

        if (_receiveTask != null)
        {
            try { await _receiveTask; } catch { }
        }

        _webSocket?.Dispose();
        _webSocket = null;
        _receiveCts?.Dispose();
        _receiveCts = null;
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[4096];

        try
        {
            while (!ct.IsCancellationRequested && _webSocket?.State == WebSocketState.Open)
            {
                var sb = new StringBuilder();
                WebSocketReceiveResult result;

                do
                {
                    result = await _webSocket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;

                    sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                } while (!result.EndOfMessage);

                var json = sb.ToString();
                ParseAndFireResult(json);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            Debug.WriteLine($"Deepgram receive error: {ex}");
        }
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

        _receiveCts?.Cancel();
        _webSocket?.Dispose();
        _receiveCts?.Dispose();
    }
}
