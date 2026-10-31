using System.Collections.Concurrent;
using RealTimeTrans.Audio;
using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;
using RealTimeTrans.STT;
using RealTimeTrans.Translation;
using Xunit;

namespace RealTimeTrans.Tests;

internal sealed class FakeAudioSource : IAudioSource
{
    public bool IsCapturing { get; private set; }
    public float CurrentLevel => 0f;
    public Exception? StartFailure { get; set; }
#pragma warning disable CS0067
    public event EventHandler? CaptureStopped;
    public event Action<string>? Notice;
#pragma warning restore CS0067
    public void Start()
    {
        if (StartFailure != null) throw StartFailure;
        IsCapturing = true;
    }
    public void Stop() => IsCapturing = false;
    public void Dispose() { }
}

internal sealed class FakeStreamingStt : IStreamingSttService
{
    public ConcurrentQueue<byte[]> Sent { get; } = new();
    public event Action<SttResult>? ResultReceived;
    public event Action<SttConnectionStatus>? ConnectionChanged;
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    public Task SendAudioAsync(byte[] pcmData, CancellationToken ct)
    {
        Sent.Enqueue(pcmData);
        return Task.CompletedTask;
    }
    public Task StopAsync() => Task.CompletedTask;
    public void Dispose() { }
    public void Emit(string text, bool isFinal) => ResultReceived?.Invoke(new SttResult(text, isFinal));
    public void EmitConnection(bool connected, string? detail = null) =>
        ConnectionChanged?.Invoke(new SttConnectionStatus(connected, detail));
}

/// <summary>Each translation waits until the test releases it, so tests control the finishing order.</summary>
internal sealed class ControlledTranslator : ITranslatorService
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _pending = new();
    private readonly ConcurrentDictionary<string, Action<string>?> _partials = new();
    private int _running;
    public int MaxRunning;

    private TaskCompletionSource<string> Pending(string text) =>
        _pending.GetOrAdd(text, _ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously));

    public void Finish(string text, string result) => Pending(text).TrySetResult(result);
    public void Fail(string text, Exception ex) => Pending(text).TrySetException(ex);
    public void Partial(string text, string partial) => _partials[text]?.Invoke(partial);
    public bool HasStarted(string text) => _partials.ContainsKey(text);

    public async Task<string> TranslateAsync(string text, string sourceLang, string targetLang, string? contextSnippet, CancellationToken ct, Action<string>? onPartial = null)
    {
        var running = Interlocked.Increment(ref _running);
        InterlockedMax(ref MaxRunning, running);
        _partials[text] = onPartial;
        try
        {
            return await Pending(text).Task.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    public Task<bool> TestConnectionAsync(CancellationToken ct) => Task.FromResult(true);

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)))
            Interlocked.CompareExchange(ref target, value, current);
    }
}

internal sealed class FakeBatchStt : ISttService
{
    private readonly string _text;
    public FakeBatchStt(string text) => _text = text;
    public Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct) => Task.FromResult(_text);
    public Task<bool> TestConnectionAsync(CancellationToken ct) => Task.FromResult(true);
}

internal sealed class PipelineHarness : IAsyncDisposable
{
    public FakeAudioSource Audio { get; } = new();
    public AudioBuffer Buffer { get; } = new();
    public FakeStreamingStt Stt { get; } = new();
    public ControlledTranslator Translator { get; } = new();
    public TranslationPipeline Pipeline { get; }
    public ConcurrentQueue<SubtitleSegment> Segments { get; } = new();
    public ConcurrentQueue<PipelineStatus> Statuses { get; } = new();
    public ConcurrentQueue<string> Interims { get; } = new();
    public ConcurrentQueue<string> Errors { get; } = new();
    public int InterimClears;

    public PipelineHarness(Func<PipelineHarness, TranslationPipeline>? create = null)
    {
        Pipeline = create?.Invoke(this) ?? new TranslationPipeline(Audio, Buffer, () => Stt, () => Translator, streaming: true);
        Pipeline.SegmentChanged += Segments.Enqueue;
        Pipeline.StatusChanged += Statuses.Enqueue;
        Pipeline.InterimReady += Interims.Enqueue;
        Pipeline.ErrorOccurred += Errors.Enqueue;
        Pipeline.InterimCleared += () => Interlocked.Increment(ref InterimClears);
    }

    public SubtitleSegment Last(string original) => Segments.Last(s => s.Original == original);

    public static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for: {what}");
            await Task.Delay(10);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Pipeline.StopAsync();
        Pipeline.Dispose();
    }
}

public class StreamingPipelineTests
{
    [Fact]
    public async Task Final_ShowsARowBeforeTranslationFinishes()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Stt.Emit("hello", isFinal: true);

        var row = Assert.Single(h.Segments);
        Assert.Equal("hello", row.Original);
        Assert.Equal(SegmentState.Translating, row.State);
        Assert.Empty(row.Translated);
    }

    [Fact]
    public async Task OutOfOrderTranslations_StayOnTheirOwnRows()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Stt.Emit("first", isFinal: true);
        h.Stt.Emit("second", isFinal: true);
        var firstId = h.Segments.ElementAt(0).Id;
        var secondId = h.Segments.ElementAt(1).Id;
        Assert.True(firstId < secondId);

        h.Translator.Finish("second", "第二");
        await PipelineHarness.Until(() => h.Segments.Any(s => s.State == SegmentState.Done), "second done");
        h.Translator.Finish("first", "第一");
        await PipelineHarness.Until(() => h.Segments.Count(s => s.State == SegmentState.Done) == 2, "both done");

        Assert.Equal(("第二", secondId), (h.Last("second").Translated, h.Last("second").Id));
        Assert.Equal(("第一", firstId), (h.Last("first").Translated, h.Last("first").Id));
    }

    [Fact]
    public async Task Partials_ReachTheRow_AndDoneCarriesFullText()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Stt.Emit("hi", isFinal: true);
        await PipelineHarness.Until(() => h.Translator.HasStarted("hi"), "translation start");

        h.Translator.Partial("hi", "你");
        await PipelineHarness.Until(() => h.Segments.Any(s => s.Translated == "你"), "first partial");
        Assert.Equal(SegmentState.Translating, h.Segments.Last().State);

        h.Translator.Finish("hi", "你好");
        await PipelineHarness.Until(() => h.Last("hi").State == SegmentState.Done, "done");
        Assert.Equal("你好", h.Last("hi").Translated);
    }

    [Fact]
    public async Task RapidPartials_AreThrottled()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Stt.Emit("hi", isFinal: true);
        await PipelineHarness.Until(() => h.Translator.HasStarted("hi"), "translation start");

        for (var i = 0; i < 1000; i++)
            h.Translator.Partial("hi", new string('x', i + 1));

        Assert.True(h.Segments.Count < 20, $"{h.Segments.Count} updates for 1000 tokens");
    }

    [Fact]
    public async Task PartialAfterStop_IsNotEmitted()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();
        h.Stt.Emit("hi", isFinal: true);
        await PipelineHarness.Until(() => h.Translator.HasStarted("hi"), "translation start");

        await h.Pipeline.StopAsync();
        var count = h.Segments.Count;
        h.Translator.Partial("hi", "late");

        Assert.Equal(count, h.Segments.Count);
    }

    [Fact]
    public async Task FailedTranslation_MarksOnlyItsOwnRow_WithoutTrayError()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Stt.Emit("bad", isFinal: true);
        h.Stt.Emit("good", isFinal: true);
        h.Translator.Fail("bad", new InvalidOperationException("boom"));
        h.Translator.Finish("good", "好");

        await PipelineHarness.Until(() => h.Last("good").State == SegmentState.Done, "good done");
        await PipelineHarness.Until(() => h.Last("bad").State == SegmentState.Failed, "bad failed");
        Assert.Equal("boom", h.Last("bad").Error);
        Assert.Empty(h.Errors);
    }

    [Fact]
    public async Task EmptyTranslation_IsAFailure()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();
        h.Stt.Emit("x", isFinal: true);
        h.Translator.Finish("x", "   ");
        await PipelineHarness.Until(() => h.Last("x").State == SegmentState.Failed, "failed");
    }

    [Fact]
    public async Task HungTranslation_TimesOutOnItsOwnRow()
    {
        await using var h = new PipelineHarness();
        h.Pipeline.TranslationTimeout = TimeSpan.FromMilliseconds(50);
        await h.Pipeline.StartAsync();

        h.Stt.Emit("slow", isFinal: true);

        await PipelineHarness.Until(() => h.Last("slow").State == SegmentState.Failed, "timeout");
        Assert.Equal("翻译超时", h.Last("slow").Error);
    }

    [Fact]
    public async Task Translations_RunAtMostTwoAtATime_ButRowsAppearImmediately()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        foreach (var text in new[] { "a", "b", "c", "d" })
            h.Stt.Emit(text, isFinal: true);
        Assert.Equal(4, h.Segments.Count);

        await PipelineHarness.Until(() => h.Translator.MaxRunning == 2, "two running");
        await Task.Delay(50);
        Assert.Equal(2, h.Translator.MaxRunning);

        foreach (var text in new[] { "a", "b", "c", "d" })
            h.Translator.Finish(text, text.ToUpperInvariant());

        await PipelineHarness.Until(() => h.Segments.Count(s => s.State == SegmentState.Done) == 4, "all done");
        Assert.Equal(2, h.Translator.MaxRunning);
    }

    [Fact]
    public async Task DuplicateFinal_GetsNoRow_ButClearsThePartial()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Stt.Emit("same", isFinal: true);
        h.Stt.Emit(" same ", isFinal: true);

        Assert.Single(h.Segments);
        Assert.Equal(1, h.InterimClears);
    }

    [Fact]
    public async Task Warmup_DropsEarlyResults_AndDefaultsToNone()
    {
        await using (var h = new PipelineHarness())
        {
            await h.Pipeline.StartAsync();
            h.Stt.Emit("right away", isFinal: false);
            Assert.Single(h.Interims);
        }

        await using (var h = new PipelineHarness())
        {
            h.Pipeline.StreamingWarmup = TimeSpan.FromMilliseconds(150);
            await h.Pipeline.StartAsync();

            h.Stt.Emit("the", isFinal: true);
            Assert.Empty(h.Segments);

            await Task.Delay(200);
            h.Stt.Emit("real", isFinal: true);
            Assert.Single(h.Segments);
        }
    }

    [Fact]
    public async Task Pause_DropsAudioFromThePause_AndResumesFresh()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Pipeline.Pause();
        h.Buffer.Write(new byte[64000], 0, 64000);
        await PipelineHarness.Until(() => h.Buffer.Length == 0, "buffer cleared while paused");

        h.Pipeline.Resume();
        await Task.Delay(250);
        Assert.Empty(h.Stt.Sent);

        h.Buffer.Write(new byte[100], 0, 100);
        await PipelineHarness.Until(() => !h.Stt.Sent.IsEmpty, "audio after resume");
    }

    [Fact]
    public async Task Pause_IgnoresResultsAndClearsThePartial()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();

        h.Pipeline.Pause();
        Assert.Equal(1, h.InterimClears);

        h.Stt.Emit("partial", isFinal: false);
        h.Stt.Emit("final", isFinal: true);

        Assert.Empty(h.Interims);
        Assert.Empty(h.Segments);
    }

    [Fact]
    public async Task Status_FollowsConnectionTranslationAndPause()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();
        Assert.Equal(PipelineState.Listening, h.Statuses.Last().State);

        h.Stt.EmitConnection(false, "network down");
        Assert.Equal(PipelineState.Reconnecting, h.Statuses.Last().State);
        Assert.Contains("network down", h.Statuses.Last().Message);

        h.Stt.EmitConnection(true);
        Assert.Equal(PipelineState.Listening, h.Statuses.Last().State);

        h.Stt.Emit("hi", isFinal: true);
        Assert.Equal(PipelineState.Translating, h.Statuses.Last().State);

        h.Pipeline.Pause();
        Assert.Equal(PipelineState.Paused, h.Statuses.Last().State);
        h.Pipeline.Resume();
        Assert.Equal(PipelineState.Translating, h.Statuses.Last().State);

        h.Translator.Finish("hi", "你好");
        await PipelineHarness.Until(() => h.Statuses.Last().State == PipelineState.Listening, "back to listening");
    }

    [Fact]
    public async Task Status_DoesNotRepeatItself()
    {
        await using var h = new PipelineHarness();
        await h.Pipeline.StartAsync();
        var count = h.Statuses.Count;

        h.Stt.EmitConnection(true);
        h.Pipeline.Resume();

        Assert.Equal(count, h.Statuses.Count);
    }

    [Fact]
    public async Task AudioStartFailure_ShowsErrorStatus()
    {
        await using var h = new PipelineHarness();
        h.Audio.StartFailure = new InvalidOperationException("no device");
        await h.Pipeline.StartAsync();

        Assert.Equal(PipelineState.Error, h.Statuses.Last().State);
        Assert.Contains("no device", h.Statuses.Last().Message);
        Assert.Single(h.Errors);
    }
}

public class BatchPipelineTests
{
    [Fact]
    public async Task Chunk_BecomesARow_ThenFillsIn()
    {
        await using var h = new PipelineHarness(self =>
            new TranslationPipeline(self.Audio, self.Buffer, () => new FakeBatchStt("spoken"), () => self.Translator)
            {
                ChunkDurationSeconds = 0.1,
            });
        await h.Pipeline.StartAsync();

        var loud = new byte[3200];
        for (var i = 1; i < loud.Length; i += 2) loud[i] = 0x40;
        h.Buffer.Write(loud, 0, loud.Length);

        await PipelineHarness.Until(() => !h.Segments.IsEmpty, "row after STT");
        Assert.Equal(SegmentState.Translating, h.Segments.First().State);
        Assert.Equal("spoken", h.Segments.First().Original);

        h.Translator.Finish("spoken", "说的话");
        await PipelineHarness.Until(() => h.Last("spoken").State == SegmentState.Done, "done");
    }
}

public class InterimTextTests
{
    [Theory]
    [InlineData("", "hello", 0)]
    [InlineData("hello wor", "hello world", 6)]
    [InlineData("hello ", "hello world", 6)]
    [InlineData("hello there", "hello world", 6)]
    [InlineData("hello world", "hello", 5)]
    [InlineData("helloworld", "hello", 0)]
    [InlineData("你好世", "你好世界", 3)]
    [InlineData("你好世界", "你好吗", 2)]
    [InlineData("same text", "same text", 9)]
    public void StablePrefix_NeverSplitsAWord(string previous, string current, int expected)
    {
        Assert.Equal(expected, InterimText.StablePrefixLength(previous, current));
    }
}
