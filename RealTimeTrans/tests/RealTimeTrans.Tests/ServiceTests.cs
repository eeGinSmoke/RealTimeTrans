using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;
using Xunit;

namespace RealTimeTrans.Tests;

public class LlmTranslatorTests
{
    private sealed class SseHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public SseHandler(string body, HttpStatusCode status = HttpStatusCode.OK)
        {
            _body = body;
            _status = status;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
    }

    private static string Delta(string content) =>
        "data: {\"choices\":[{\"delta\":{\"content\":\"" + content + "\"}}]}\n\n";

    [Fact]
    public async Task ReportsGrowingText_AndReturnsTheWhole()
    {
        var body = Delta("你") + "data: {\"choices\":[]}\n\n" + ": comment\n\n" +
                   "data: {not json\n\n" + Delta("好") + Delta("") + "data: [DONE]\n\n" + Delta("ignored");
        var service = new LlmTranslatorService("http://test/v1", "key", "model", new SseHandler(body));
        var partials = new List<string>();

        var result = await service.TranslateAsync("hi", "English", "Chinese", null, CancellationToken.None, partials.Add);

        Assert.Equal("你好", result);
        Assert.Equal(new[] { "你", "你好" }, partials);
    }

    [Fact]
    public async Task WorksWithoutAPartialCallback()
    {
        var service = new LlmTranslatorService("http://test", "key", "model", new SseHandler(Delta("好")));
        Assert.Equal("好", await service.TranslateAsync("hi", "en", "zh", null, CancellationToken.None));
    }

    [Fact]
    public async Task ApiError_Throws()
    {
        var service = new LlmTranslatorService("http://test", "key", "model", new SseHandler("nope", HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.TranslateAsync("hi", "en", "zh", null, CancellationToken.None));
        Assert.Contains("401", ex.Message);
    }

    [Fact]
    public void QwenMtModel_BuildsTranslationOptionsWithoutSystemMessage()
    {
        var service = new LlmTranslatorService("https://dashscope.aliyuncs.com/compatible-mode/v1", "key", "qwen-mt-flash");
        var body = service.BuildRequestBody("Hello world", "English", "中文 (Chinese)", "Technical terms");
        var json = System.Text.Json.JsonSerializer.Serialize(body);

        Assert.Contains("\"translation_options\"", json);
        Assert.Contains("\"source_lang\":\"English\"", json);
        Assert.Contains("\"target_lang\":\"Chinese\"", json);
        Assert.Contains("\"domains\":\"Technical terms\"", json);
        Assert.DoesNotContain("\"role\":\"system\"", json);
    }

    [Fact]
    public void DeepSeekFlash_DisablesThinkingByDefault()
    {
        var service = new LlmTranslatorService("https://api.deepseek.com", "key", "deepseek-flash");
        var body = service.BuildRequestBody("Hello", "English", "Chinese", null);
        var json = System.Text.Json.JsonSerializer.Serialize(body);

        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", json);
    }

    [Fact]
    public void DashScope_BuildsRunTaskAndParsesResult()
    {
        var runTask = DashScopeStreamingService.BuildRunTaskJson("task123", "paraformer-realtime-v2", "multi");
        Assert.Contains("\"action\":\"run-task\"", runTask);
        Assert.Contains("\"model\":\"paraformer-realtime-v2\"", runTask);
        Assert.Contains("\"language_hints\":[\"zh\",\"en\"]", runTask);

        var (ev, _) = DashScopeStreamingService.ParseControlEvent("{\"header\":{\"event\":\"task-started\"}}");
        Assert.Equal("task-started", ev);

        var finalJson = "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":{\"sentence\":{\"text\":\"你好世界\",\"sentence_end\":true,\"heartbeat\":false}}}}";
        var res = DashScopeStreamingService.ParseTranscriptResult(finalJson);
        Assert.Equal(new SttResult("你好世界", true), res);

        var hbJson = "{\"header\":{\"event\":\"result-generated\"},\"payload\":{\"output\":{\"sentence\":{\"text\":\"\",\"sentence_end\":false,\"heartbeat\":true}}}}";
        Assert.Null(DashScopeStreamingService.ParseTranscriptResult(hbJson));
    }

    [Fact]
    public void OnlineSpeakerTracker_ClustersDistinctSpeakersAndGuardsShortBlips()
    {
        var tracker = new OnlineSpeakerTracker(similarityThreshold: 0.55, maxSpeakers: 3, minEnrollDurationSeconds: 1.0);

        // Zero/invalid vectors are ignored
        Assert.Null(tracker.Assign(new float[] { 0f, 0f, 0f }, 1.5));

        // First very short utterance does not enroll S1
        Assert.Null(tracker.Assign(new float[] { 1f, 0f, 0f }, 0.3));
        Assert.Equal(0, tracker.SpeakerCount);

        // Normal utterance enrolls S1
        Assert.Equal(1, tracker.Assign(new float[] { 1f, 0.05f, 0f }, 1.5));
        Assert.Equal(1, tracker.Assign(new float[] { 0.98f, 0.12f, 0f }, 1.2));

        // Single outlier (e.g. shout/laugh) stays pending and does NOT spawn a ghost S2
        Assert.Equal(1, tracker.Assign(new float[] { 0f, 1f, 0.05f }, 1.4));
        Assert.Equal(1, tracker.SpeakerCount);

        // Overlapping speech never creates a new speaker
        Assert.Equal(1, tracker.Assign(new float[] { 0f, 1f, 0.05f }, 1.4, isOverlapping: true));
        Assert.Equal(1, tracker.SpeakerCount);

        // Second consistent occurrence confirms and enrolls S2!
        Assert.Equal(2, tracker.Assign(new float[] { 0.02f, 0.99f, 0.04f }, 1.4));
        Assert.Equal(2, tracker.SpeakerCount);

        // Short filler with orthogonal vector does not mint S3
        var shortId = tracker.Assign(new float[] { 0f, 0f, 1f }, 0.3);
        Assert.NotNull(shortId);
        Assert.Equal(2, tracker.SpeakerCount);

        // Distinct S3 requires two consistent occurrences too
        Assert.Equal(2, tracker.Assign(new float[] { 0f, 0f, 1f }, 1.2));
        Assert.Equal(2, tracker.SpeakerCount);
        Assert.Equal(3, tracker.Assign(new float[] { 0f, 0.02f, 0.99f }, 1.2));
        Assert.Equal(3, tracker.SpeakerCount);

        // 4th speaker at cap never creates S4
        Assert.InRange(tracker.Assign(new float[] { -1f, 0.05f, 0f }, 1.5)!.Value, 1, 3);
        Assert.InRange(tracker.Assign(new float[] { -0.99f, 0.04f, 0f }, 1.5)!.Value, 1, 3);
        Assert.Equal(3, tracker.SpeakerCount);

        tracker.Reset();
        Assert.Equal(0, tracker.SpeakerCount);
    }

    [Fact]
    public void SpeakerTurnSplitter_KeepsOverlappingSpeechIntactAndSplitsCleanTurns()
    {
        const int sr = 16000;
        const int totalSamples = sr * 8; // 8s audio

        // Overlapping crosstalk -> must NOT slice mid-sentence
        var overlap = SpeakerTurnSplitter.AnalyzeAndBuildTurnRanges(
            new[]
            {
                new SpeakerTurnSplitter.RawTurn(0.0, 5.0, 0),
                new SpeakerTurnSplitter.RawTurn(2.5, 6.0, 1), // 2.5s overlap!
            },
            totalSamples, sr);
        Assert.True(overlap.HasSignificantOverlap);
        Assert.Empty(overlap.Ranges);

        // Only one distinct speaker -> empty (keep intact)
        var single = SpeakerTurnSplitter.BuildTurnRanges(
            new[]
            {
                new SpeakerTurnSplitter.RawTurn(0.0, 3.0, 0),
                new SpeakerTurnSplitter.RawTurn(3.2, 7.8, 0),
            },
            totalSamples, sr);
        Assert.Empty(single);

        // Two genuine speakers with a tiny 0.2s glitch in between -> clean 2-turn split at midpoint
        var split = SpeakerTurnSplitter.BuildTurnRanges(
            new[]
            {
                new SpeakerTurnSplitter.RawTurn(0.0, 3.8, 0),
                new SpeakerTurnSplitter.RawTurn(3.85, 4.05, 1), // tiny fragment absorbed
                new SpeakerTurnSplitter.RawTurn(4.06, 4.20, 0), // absorbed -> merges with turn 0
                new SpeakerTurnSplitter.RawTurn(4.40, 7.9, 1),
            },
            totalSamples, sr, minTurnSeconds: 1.5);

        Assert.Equal(2, split.Count);
        Assert.Equal(0, split[0].StartSample);
        Assert.Equal(totalSamples, split[1].EndSample);
        Assert.Equal(split[0].EndSample, split[1].StartSample);
        Assert.NotEqual(split[0].LocalSpeaker, split[1].LocalSpeaker);
    }

    [Fact]
    public void BuildEffectiveContext_AppendsPreviousLineCleanly()
    {
        var combined = RealTimeTrans.Pipeline.TranslationPipeline.BuildEffectiveContext(
            "CS2 commentary.",
            "He is holding banana\nwith an AWP");
        Assert.Contains("CS2 commentary.", combined);
        Assert.Contains("Previous utterance for context only (do NOT translate it): \"He is holding banana with an AWP\"", combined);

        Assert.Null(RealTimeTrans.Pipeline.TranslationPipeline.BuildEffectiveContext(null, null));
    }
}

/// <summary>Exercises the real WebSocket code against a local server that behaves like Deepgram.</summary>
public sealed class DeepgramConnectionTests : IAsyncDisposable
{
    private sealed record Received(WebSocketMessageType Type, string Text, int Length);

    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<Received> _received = new();
    private readonly ConcurrentQueue<WebSocket> _connections = new();
    private readonly Uri _endpoint;
    private int _connectionCount;

    public DeepgramConnectionTests()
    {
        var port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _endpoint = new Uri($"ws://127.0.0.1:{port}/v1/listen");
        _ = Task.Run(AcceptLoopAsync);
    }

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync();
                if (RejectConnections)
                {
                    context.Response.StatusCode = 503;
                    context.Response.Close();
                    continue;
                }

                var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                Interlocked.Increment(ref _connectionCount);
                _connections.Enqueue(ws);
                _ = Task.Run(() => ServerReadLoopAsync(ws));
            }
        }
        catch (Exception) { }
    }

    private async Task ServerReadLoopAsync(WebSocket ws)
    {
        var buffer = new byte[65536];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, _cts.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    return;
                }
                _received.Enqueue(new Received(result.MessageType,
                    Encoding.UTF8.GetString(buffer, 0, result.Count), result.Count));
            }
        }
        catch (Exception) { }
    }

    private volatile bool RejectConnections;

    private DeepgramStreamingService CreateService(int keepAliveMs = 60000, int reconnectMs = 20) =>
        new("key", _endpoint, TimeSpan.FromMilliseconds(keepAliveMs), TimeSpan.FromMilliseconds(reconnectMs));

    private static async Task SendTranscript(WebSocket ws, string text, bool isFinal)
    {
        var json = "{\"channel\":{\"alternatives\":[{\"transcript\":\"" + text + "\"}]},\"is_final\":" +
                   (isFinal ? "true" : "false") + "}";
        await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None);
    }

    [Fact]
    public async Task ReceivesTranscripts_AndSendsAudio()
    {
        var service = CreateService();
        var results = new ConcurrentQueue<SttResult>();
        service.ResultReceived += results.Enqueue;
        await service.StartAsync(CancellationToken.None);
        await PipelineHarness.Until(() => !_connections.IsEmpty, "connection");

        await service.SendAudioAsync(new byte[320], CancellationToken.None);
        await PipelineHarness.Until(() => _received.Any(r => r.Type == WebSocketMessageType.Binary && r.Length == 320), "audio");

        var server = _connections.First();
        await SendTranscript(server, "你好", isFinal: false);
        await SendTranscript(server, "你好世界", isFinal: true);
        await PipelineHarness.Until(() => results.Count == 2, "transcripts");

        Assert.Equal(new SttResult("你好", false), results.ElementAt(0));
        Assert.Equal(new SttResult("你好世界", true), results.ElementAt(1));
        await service.StopAsync();
    }

    [Fact]
    public async Task SendsKeepAlive_WhileNoAudioFlows()
    {
        var service = CreateService(keepAliveMs: 30);
        await service.StartAsync(CancellationToken.None);

        await PipelineHarness.Until(() => _received.Count(r => r.Type == WebSocketMessageType.Text) >= 3, "keepalives");
        Assert.All(_received, r => Assert.Contains("KeepAlive", r.Text));
        await service.StopAsync();
    }

    [Fact]
    public async Task SkipsKeepAlive_WhileAudioFlows()
    {
        var service = CreateService(keepAliveMs: 200);
        await service.StartAsync(CancellationToken.None);

        for (var i = 0; i < 12; i++)
        {
            await service.SendAudioAsync(new byte[10], CancellationToken.None);
            await Task.Delay(50);
        }

        Assert.DoesNotContain(_received, r => r.Type == WebSocketMessageType.Text);
        await service.StopAsync();
    }

    [Fact]
    public async Task Reconnects_AfterServerCloses_AndKeepsWorking()
    {
        var service = CreateService();
        var results = new ConcurrentQueue<SttResult>();
        var states = new ConcurrentQueue<SttConnectionStatus>();
        service.ResultReceived += results.Enqueue;
        service.ConnectionChanged += states.Enqueue;
        await service.StartAsync(CancellationToken.None);
        await PipelineHarness.Until(() => _connectionCount == 1, "first connection");

        await _connections.First().CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "idle", CancellationToken.None);

        await PipelineHarness.Until(() => _connectionCount == 2, "reconnect");
        await PipelineHarness.Until(() => states.Any(s => s.IsConnected), "connected state");
        Assert.False(states.First().IsConnected);
        Assert.Equal("idle", states.First().Detail);

        await SendTranscript(_connections.Last(), "回来了", isFinal: true);
        await PipelineHarness.Until(() => !results.IsEmpty, "transcript after reconnect");

        await service.SendAudioAsync(new byte[99], CancellationToken.None);
        await PipelineHarness.Until(() => _received.Any(r => r.Length == 99), "audio after reconnect");
        await service.StopAsync();
    }

    [Fact]
    public async Task KeepsRetrying_WhileServerRefuses()
    {
        var service = CreateService(reconnectMs: 10);
        var states = new ConcurrentQueue<SttConnectionStatus>();
        service.ConnectionChanged += states.Enqueue;
        await service.StartAsync(CancellationToken.None);
        await PipelineHarness.Until(() => _connectionCount == 1, "first connection");

        RejectConnections = true;
        await _connections.First().CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await PipelineHarness.Until(() => states.Count >= 3, "failed attempts reported");
        Assert.All(states, s => Assert.False(s.IsConnected));

        RejectConnections = false;
        await PipelineHarness.Until(() => _connectionCount == 2 && states.Last().IsConnected, "recovered");
        await service.StopAsync();
    }

    [Fact]
    public async Task AudioDuringAnOutage_IsDroppedQuietly()
    {
        var service = CreateService(reconnectMs: 5000);
        await service.StartAsync(CancellationToken.None);
        await PipelineHarness.Until(() => _connectionCount == 1, "first connection");

        await _connections.First().CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await Task.Delay(100);

        await service.SendAudioAsync(new byte[10], CancellationToken.None);
        await service.StopAsync();
    }

    [Fact]
    public async Task Stop_ClosesCleanly_WithoutReconnecting()
    {
        var service = CreateService();
        var states = new ConcurrentQueue<SttConnectionStatus>();
        service.ConnectionChanged += states.Enqueue;
        await service.StartAsync(CancellationToken.None);
        await PipelineHarness.Until(() => _connectionCount == 1, "first connection");

        await service.StopAsync();
        await Task.Delay(100);

        Assert.Equal(1, _connectionCount);
        Assert.Empty(states);

        await service.SendAudioAsync(new byte[10], CancellationToken.None);
    }

    [Fact]
    public async Task FirstConnectFailure_GoesToTheCaller()
    {
        RejectConnections = true;
        var service = CreateService();
        await Assert.ThrowsAsync<WebSocketException>(() => service.StartAsync(CancellationToken.None));
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Close();
        return ValueTask.CompletedTask;
    }
}
