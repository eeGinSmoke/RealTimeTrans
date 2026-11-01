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
    public float Peak { get; set; }
    public string? SilenceReason { get; set; }
    public float TakePeak() => Peak;
    public string? DiagnoseSilence() => SilenceReason;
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
    public int Calls;
    public byte[]? LastAudio;
    public Exception? Failure { get; set; }
    public FakeBatchStt(string text) => _text = text;
    public Task<string> TranscribeAsync(AudioChunk chunk, CancellationToken ct)
    {
        LastAudio = chunk.Data;
        Interlocked.Increment(ref Calls);
        return Failure != null ? Task.FromException<string>(Failure) : Task.FromResult(_text);
    }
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

    private static byte[] Pcm(short sample, int bytes = 3200)
    {
        var data = new byte[bytes];
        for (var i = 0; i + 1 < bytes; i += 2)
        {
            data[i] = (byte)(sample & 0xFF);
            data[i + 1] = (byte)(sample >> 8);
        }
        return data;
    }

    private static PipelineHarness Harness(FakeBatchStt stt) => new(self =>
        new TranslationPipeline(self.Audio, self.Buffer, () => stt, () => self.Translator)
        {
            ChunkDurationSeconds = 0.1,
        });

    [Fact]
    public async Task QuietAudio_AtLowSystemVolume_StillReachesRecognition_AtANormalLevel()
    {
        var stt = new FakeBatchStt("spoken");
        await using var h = Harness(stt);
        await h.Pipeline.StartAsync();

        // About -50 dBFS, which the old loudness threshold threw away as silence.
        var quiet = Pcm(100);
        h.Buffer.Write(quiet, 0, quiet.Length);

        await PipelineHarness.Until(() => stt.Calls > 0, "chunk sent to STT");
        Assert.True(AudioLevels.Peak(stt.LastAudio!) > 0.5f);
    }

    [Fact]
    public async Task DigitalSilence_IsNotSentToRecognition()
    {
        var stt = new FakeBatchStt("spoken");
        await using var h = Harness(stt);
        var log = new ConcurrentQueue<string>();
        h.Pipeline.DiagnosticWritten += log.Enqueue;
        h.Pipeline.AudioCheckInterval = TimeSpan.FromMilliseconds(20);
        await h.Pipeline.StartAsync();

        var silence = new byte[3200];
        h.Buffer.Write(silence, 0, silence.Length);

        await PipelineHarness.Until(() => log.Any(l => l.Contains("静音跳过=1")), "silent chunk counted");
        Assert.Equal(0, stt.Calls);
    }

    [Theory]
    [InlineData("[BLANK_AUDIO]")]
    [InlineData(" (upbeat music) ")]
    public async Task NonSpeechLabel_GetsNoRow(string label)
    {
        var stt = new FakeBatchStt(label);
        await using var h = Harness(stt);
        await h.Pipeline.StartAsync();

        var loud = Pcm(0x4000);
        h.Buffer.Write(loud, 0, loud.Length);

        await PipelineHarness.Until(() => stt.Calls > 0, "chunk sent to STT");
        await Task.Delay(50);
        Assert.Empty(h.Segments);
    }

    [Fact]
    public async Task RecognitionError_StaysOnTheWindow_UntilAChunkSucceeds()
    {
        var stt = new FakeBatchStt("spoken") { Failure = new InvalidOperationException("no model") };
        await using var h = Harness(stt);
        await h.Pipeline.StartAsync();

        var loud = Pcm(0x4000);
        h.Buffer.Write(loud, 0, loud.Length);
        await PipelineHarness.Until(() => h.Statuses.Last() is { State: PipelineState.Error } s && s.Message.Contains("no model"), "error status");

        stt.Failure = null;
        h.Buffer.Write(loud, 0, loud.Length);
        await PipelineHarness.Until(() => h.Statuses.Any(s => s.State == PipelineState.Translating), "recovered");
    }
}

public class AudioCheckTests
{
    [Fact]
    public async Task SoundThatCaptureCantHear_ShowsWhy_UntilAudioComesBack()
    {
        await using var h = new PipelineHarness();
        h.Pipeline.AudioCheckInterval = TimeSpan.FromMilliseconds(10);
        h.Audio.SilenceReason = "声音在别的设备上";
        await h.Pipeline.StartAsync();

        await PipelineHarness.Until(() => h.Statuses.Last() is { State: PipelineState.AudioProblem, Message: "声音在别的设备上" }, "problem shown");

        h.Audio.Peak = 0.2f;
        await PipelineHarness.Until(() => h.Statuses.Last().State == PipelineState.Listening, "problem cleared");
    }

    [Fact]
    public async Task WhilePaused_SilenceIsExpected()
    {
        await using var h = new PipelineHarness();
        h.Pipeline.AudioCheckInterval = TimeSpan.FromMilliseconds(10);
        h.Audio.SilenceReason = "声音在别的设备上";
        await h.Pipeline.StartAsync();
        h.Pipeline.Pause();

        await Task.Delay(60);
        Assert.Equal(PipelineState.Paused, h.Statuses.Last().State);
    }
}

public class AudioLevelsTests
{
    private static byte[] Samples(params short[] samples)
    {
        var data = new byte[samples.Length * 2];
        Buffer.BlockCopy(samples, 0, data, 0, data.Length);
        return data;
    }

    [Fact]
    public void Peak_FindsLargestSampleOfEitherSign()
    {
        Assert.Equal(0.5f, AudioLevels.Peak(Samples(100, -16384, 200)));
        Assert.Equal(1f, AudioLevels.Peak(Samples(short.MinValue)));
        Assert.Equal(0f, AudioLevels.Peak(Array.Empty<byte>()));
    }

    [Fact]
    public void Normalize_RaisesQuietAudio_KeepingItsShape()
    {
        var result = new short[2];
        Buffer.BlockCopy(AudioLevels.Normalize(Samples(1000, -500)), 0, result, 0, 4);

        Assert.InRange(result[0] / 32768f, 0.69f, 0.71f);
        Assert.Equal(result[0] / -2.0, result[1], 1.0);
    }

    [Fact]
    public void Normalize_LeavesLoudAudioAndSilenceAlone()
    {
        var loud = Samples(30000, -30000);
        Assert.Same(loud, AudioLevels.Normalize(loud));

        var silence = Samples(0, 0);
        Assert.Same(silence, AudioLevels.Normalize(silence));
    }

    [Fact]
    public void Normalize_LimitsGain_SoNoiseFloorStaysSmall()
    {
        var result = new short[1];
        Buffer.BlockCopy(AudioLevels.Normalize(Samples(1)), 0, result, 0, 2);
        Assert.Equal(200, result[0]);
    }

    [Theory]
    [InlineData("[BLANK_AUDIO]", true)]
    [InlineData("[Music] (applause)", true)]
    [InlineData("（音乐）", true)]
    [InlineData("♪ ♪", true)]
    [InlineData("...", true)]
    [InlineData("(laughs) hello there", false)]
    [InlineData("今天天气真好", false)]
    [InlineData("3", false)]
    public void NonSpeechLabels_AreToldFromSpeech(string text, bool expected) =>
        Assert.Equal(expected, AudioLevels.IsOnlyNonSpeechLabels(text));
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
