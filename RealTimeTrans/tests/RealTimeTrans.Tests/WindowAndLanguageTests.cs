using RealTimeTrans.Models;
using RealTimeTrans.Pipeline;
using RealTimeTrans.Services;
using RealTimeTrans.SoundCaptions.Core;
using RealTimeTrans.STT;
using RealTimeTrans.UI;
using Xunit;

namespace RealTimeTrans.Tests;

public class ToolbarLayoutTests
{
    private static readonly ToolbarSlot[] Slots =
    {
        new(100, false), // provider text
        new(60, false),  // status
        new(90, true),   // context list
        new(30, true),   // a button
        new(30, true),   // another button
    };

    private static int Drop(double available) => ToolbarLayout.CountToDrop(Slots, 50, 30, available);

    [Theory]
    [InlineData(360, 0)] // Everything fits exactly
    [InlineData(359, 1)] // Provider text goes first, and needs no overflow button
    [InlineData(260, 1)]
    [InlineData(200, 2)] // Status goes too, still nothing in a menu
    [InlineData(199, 3)] // The context list moves to the menu, so the button needs room as well
    [InlineData(140, 3)]
    [InlineData(139, 4)]
    [InlineData(110, 4)]
    [InlineData(109, 5)]
    [InlineData(10, 5)]  // Never drops more than there is
    public void DropsOnlyWhatDoesntFit(double available, int expected) =>
        Assert.Equal(expected, Drop(available));

    [Fact]
    public void RemainingEntries_AlwaysFit_DownToTheFixedOnes()
    {
        for (double available = 80; available < 400; available++)
        {
            var dropped = Drop(available);
            var used = 50 + Slots.Skip(dropped).Sum(s => s.Width) + (Slots.Take(dropped).Any(s => s.MovesToMenu) ? 30 : 0);
            Assert.True(used <= available, $"{used} > {available}");
        }
    }
}

public class ResizeGeometryTests
{
    private static readonly PixelRect Start = new(100, 200, 800, 300);

    private static PixelRect Drag(ResizeEdge edge, int dx, int dy) =>
        ResizeGeometry.Compute(Start, edge, dx, dy, 300, 60);

    [Fact]
    public void RightAndBottom_GrowWithoutMoving() =>
        Assert.Equal(new PixelRect(100, 200, 850, 330), Drag(ResizeEdge.Right | ResizeEdge.Bottom, 50, 30));

    [Fact]
    public void LeftAndTop_MoveTheCorner_AndKeepTheOppositeEdges()
    {
        var r = Drag(ResizeEdge.Left | ResizeEdge.Top, -50, -30);
        Assert.Equal(new PixelRect(50, 170, 850, 330), r);
        Assert.Equal(Start.X + Start.Width, r.X + r.Width);
        Assert.Equal(Start.Y + Start.Height, r.Y + r.Height);
    }

    [Fact]
    public void SingleEdge_IgnoresTheOtherAxis() =>
        Assert.Equal(new PixelRect(100, 200, 850, 300), Drag(ResizeEdge.Right, 50, 999));

    [Fact]
    public void MinimumSize_StopsTheDrag_WithoutPushingTheOppositeEdge()
    {
        var r = Drag(ResizeEdge.Left, 5000, 0);
        Assert.Equal(300, r.Width);
        Assert.Equal(Start.X + Start.Width, r.X + r.Width);

        Assert.Equal(60, Drag(ResizeEdge.Bottom, 0, -5000).Height);
    }
}

public class TargetLanguageTextTests
{
    [Theory]
    [InlineData("今天天气真好", "zh", null, false)]
    [InlineData("这个 feature 要 review 一下", "zh", null, false)]
    [InlineData("12345！", "zh", null, false)]
    [InlineData("How are you doing today", "zh", null, true)]
    [InlineData("I think 这个 is really good", "zh", null, true)]
    [InlineData("我觉得 this is a really good idea", "zh", null, true)]
    [InlineData("こんにちは世界", "zh", null, true)]
    [InlineData("こんにちは世界", "ja", null, false)]
    [InlineData("今天天气", "ja", null, true)]
    [InlineData("안녕하세요 여러분", "ko", null, false)]
    [InlineData("Hello everyone", "ko", null, true)]
    [InlineData("Привет всем друзья", "ru", null, false)]
    [InlineData("Hello my friends", "ru", null, true)]
    public void NonLatinTargets_AreDecidedByScript(string text, string target, string? source, bool expected) =>
        Assert.Equal(expected, TargetLanguageText.NeedsTranslation(text, target, source));

    [Theory]
    [InlineData("Bonjour tout le monde", "en")]
    [InlineData("Guten Tag", "de")]
    [InlineData("Hello", "fr")]
    [InlineData("你好", null)]
    public void LatinAndUnknownTargets_AlwaysTranslate(string text, string? target) =>
        Assert.True(TargetLanguageText.NeedsTranslation(text, target, "en"));

    [Fact]
    public void EnglishTarget_SkipsOnlyForKnownChineseEnglishSpeech()
    {
        const string mixed = TargetLanguageText.MixedSourceCode;
        Assert.False(TargetLanguageText.NeedsTranslation("How are you doing today", "en", mixed));
        Assert.True(TargetLanguageText.NeedsTranslation("今天天气真好", "en", mixed));
        Assert.True(TargetLanguageText.NeedsTranslation("How are you doing today", "en", "fr"));
    }

    [Theory]
    [InlineData("中文 (Chinese)", "zh")]
    [InlineData("Chinese", "zh")]
    [InlineData("English", "en")]
    [InlineData("日本語 (Japanese)", "ja")]
    [InlineData("한국어 (Korean)", "ko")]
    [InlineData("Français (French)", "fr")]
    [InlineData("Deutsch (German)", "de")]
    [InlineData("Русский (Russian)", "ru")]
    [InlineData("العربية (Arabic)", "ar")]
    [InlineData("Klingon", null)]
    [InlineData("", null)]
    public void LanguageCode_ComesFromTheDisplayName(string name, string? code) =>
        Assert.Equal(code, TargetLanguageText.CodeFromName(name));
}

public class MixedLanguagePipelineTests
{
    private static async Task<PipelineHarness> StartAsync(bool skip = true, string target = "zh")
    {
        var h = new PipelineHarness();
        h.Pipeline.SkipTranslationForTargetLanguage = skip;
        h.Pipeline.TargetLangCode = target;
        await h.Pipeline.StartAsync();
        return h;
    }

    [Fact]
    public async Task TargetLanguageSentence_ShowsDirectly_WithoutCallingTheLlm()
    {
        await using var h = await StartAsync();

        h.Stt.Emit("今天天气真好", isFinal: true);

        var row = Assert.Single(h.Segments);
        Assert.Equal(SegmentState.Done, row.State);
        Assert.Equal("今天天气真好", row.Translated);
        await Task.Delay(50);
        Assert.False(h.Translator.HasStarted("今天天气真好"));
        Assert.Equal(PipelineState.Listening, h.Statuses.Last().State);
    }

    [Fact]
    public async Task ForeignSentence_StillGoesToTheLlm()
    {
        await using var h = await StartAsync();

        h.Stt.Emit("今天天气真好", isFinal: true);
        h.Stt.Emit("How are you doing today", isFinal: true);
        await PipelineHarness.Until(() => h.Translator.HasStarted("How are you doing today"), "translation");

        h.Translator.Finish("How are you doing today", "你今天怎么样");
        await PipelineHarness.Until(() => h.Last("How are you doing today").State == SegmentState.Done, "done");

        var ids = h.Segments.Select(s => s.Id).Distinct().ToList();
        Assert.Equal(2, ids.Count);
        Assert.True(ids[0] < ids[1], "rows keep speech order");
    }

    [Fact]
    public async Task SwitchedOff_EverythingGoesToTheLlm()
    {
        await using var h = await StartAsync(skip: false);

        h.Stt.Emit("今天天气真好", isFinal: true);

        await PipelineHarness.Until(() => h.Translator.HasStarted("今天天气真好"), "translation");
        Assert.Equal(SegmentState.Translating, h.Segments.Last().State);
    }
}

public class DeepgramEndpointTests
{
    [Fact]
    public void SingleLanguage_KeepsTheConfiguredModel()
    {
        var query = DeepgramStreamingService.BuildEndpoint("nova-2", "zh").Query;
        Assert.Contains("model=nova-2", query);
        Assert.Contains("language=zh", query);
        Assert.DoesNotContain("language_hint", query);
        Assert.DoesNotContain("endpointing", query);
    }

    [Theory]
    [InlineData("nova-2", "nova-3")]
    [InlineData("nova-3", "nova-3")]
    [InlineData("nova-3-general", "nova-3-general")]
    public void MixedSpeech_UsesNova3Multilingual_WithChineseAndEnglishHints(string configured, string expected)
    {
        var query = DeepgramStreamingService.BuildEndpoint(configured, "multi").Query;
        Assert.Contains($"model={expected}&", query);
        Assert.Contains("language=multi", query);
        Assert.Contains("language_hint=zh", query);
        Assert.Contains("language_hint=en", query);
        Assert.Contains("endpointing=100", query);
        Assert.Contains("interim_results=true", query);
    }

    [Fact]
    public void AutoDetect_UsesMultilingualWithoutHints()
    {
        var query = DeepgramStreamingService.BuildEndpoint("nova-2", "auto").Query;
        Assert.Contains("language=multi", query);
        Assert.DoesNotContain("language_hint", query);
    }
}

public class AppModeTests
{
    [Theory]
    [InlineData(AppMode.Translation, true, false)]
    [InlineData(AppMode.SoundCaption, false, true)]
    [InlineData(AppMode.Both, true, true)]
    public void Mode_SaysWhatRuns(AppMode mode, bool translation, bool captions)
    {
        Assert.Equal(translation, mode.UsesTranslation());
        Assert.Equal(captions, mode.UsesSoundCaptions());
    }

    [Fact]
    public void SavedModeNumbers_KeepTheirMeaning()
    {
        Assert.Equal(AppMode.Translation, System.Text.Json.JsonSerializer.Deserialize<AppConfig>("""{"Mode":0}""")!.Mode);
        Assert.Equal(AppMode.SoundCaption, System.Text.Json.JsonSerializer.Deserialize<AppConfig>("""{"Mode":1}""")!.Mode);
        Assert.Equal(AppMode.Both, System.Text.Json.JsonSerializer.Deserialize<AppConfig>("""{"Mode":2}""")!.Mode);
    }
}

public class TextColorTests
{
    [Theory]
    [InlineData("#FFD54F", "#FFD54F")]
    [InlineData("ffd54f", "#FFD54F")]
    [InlineData("  #abc ", "#AABBCC")]
    public void ValidColors_Normalize(string input, string expected)
    {
        Assert.True(TextColor.TryNormalize(input, out var hex));
        Assert.Equal(expected, hex);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("#FFD5")]
    [InlineData("#GGGGGG")]
    [InlineData("red")]
    public void InvalidColors_AreRejected(string? input) =>
        Assert.False(TextColor.TryNormalize(input, out _));

    [Fact]
    public void BadStoredColor_FallsBackToWhite() =>
        Assert.Equal(((byte)255, (byte)255, (byte)255), TextColor.ToRgb("nonsense"));

    [Fact]
    public void ToRgb_ReadsEachChannel() =>
        Assert.Equal(((byte)0x12, (byte)0x34, (byte)0x56), TextColor.ToRgb("#123456"));

    [Theory]
    [InlineData(1.0)]       // Translated text
    [InlineData(0xDD / 255.0)] // Original text
    public void EveryPreset_IsReadableOnTheDefaultBackground(double textAlpha)
    {
        foreach (var color in TextColor.Presets)
        {
            var contrast = TextColor.WorstContrast(color, textAlpha, "#000000", 0.85, 0.85);
            Assert.True(contrast >= TextColor.MinReadableContrast, $"{color}: {contrast:0.0}");
        }
    }

    [Fact]
    public void WhiteOriginalTextOnAColoredBackground_IsFlagged() =>
        Assert.True(TextColor.WorstContrast("#FFFFFF", 0xDD / 255.0, "#B71C1C", 0.85, 0.85) < TextColor.MinReadableContrast);

    [Fact]
    public void DarkTextOnDarkBackground_IsFlagged() =>
        Assert.True(TextColor.WorstContrast("#222222", 1.0, "#000000", 0.85, 0.85) < TextColor.MinReadableContrast);

    [Fact]
    public void WhiteOnBlack_MatchesTheKnownValue()
    {
        // A solid box hides the page, so this is plain white on black.
        Assert.Equal(21.0, TextColor.WorstContrast("#FFFFFF", 1.0, "#000000", 1.0, 1.0), 1);
    }

    [Fact]
    public void WhiteTextOnWhitePage_WithNoBox_HasNoContrast()
    {
        Assert.Equal(1.0, TextColor.WorstContrast("#FFFFFF", 1.0, "#000000", 0.0, 1.0), 1);
    }
}

public class HotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+T", true)]
    [InlineData("Ctrl+T", true)]
    [InlineData("Alt+F4", true)]
    [InlineData("Win+Y", true)]
    [InlineData("Ctrl+Shift+P", true)]
    [InlineData("F9", true)]
    [InlineData("Shift+F2", true)]
    [InlineData("T", false)]
    [InlineData("Shift+T", false)]
    [InlineData("Space", false)]
    [InlineData("Ctrl", false)]
    [InlineData("Ctrl+Shift", false)]
    public void GlobalHotkeys_MustNotHijackTyping(string text, bool allowed)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        Assert.Equal(allowed, HotkeyRules.IsAllowed(chord));
    }

    [Theory]
    [InlineData(KeyModifiers.None, 0u)]
    [InlineData(KeyModifiers.Alt, 1u)]
    [InlineData(KeyModifiers.Ctrl, 2u)]
    [InlineData(KeyModifiers.Shift, 4u)]
    [InlineData(KeyModifiers.Win, 8u)]
    [InlineData(KeyModifiers.Ctrl | KeyModifiers.Alt, 3u)]
    public void Modifiers_UseTheWindowsFlags(KeyModifiers modifiers, uint flags) =>
        Assert.Equal(flags, HotkeyRules.ToWin32Modifiers(modifiers));

    [Fact]
    public void DefaultHotkeys_AreValidAndDifferent()
    {
        var config = new AppConfig();
        var defaults = new[] { config.HotkeyToggleOverlay, config.HotkeyPause, config.HotkeySettings };

        Assert.Equal(3, defaults.Distinct().Count());
        foreach (var text in defaults)
        {
            Assert.True(KeyChord.TryParse(text, out var chord), text);
            Assert.True(HotkeyRules.IsAllowed(chord), text);
            Assert.Equal(text, chord.ToString());
        }
    }
}
