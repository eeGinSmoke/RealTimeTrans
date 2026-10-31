using RealTimeTrans.Models;
using RealTimeTrans.SoundCaptions.Core;
using Xunit;

namespace RealTimeTrans.Tests;

public class EngineTests
{
    private const int VkC = 0x43;
    private const int VkW = 0x57;

    private static SoundCaptionEngine DefaultEngine(params SoundCaptionRule[] extra) =>
        new(SoundCaptionPresets.CreateDefaultRules().Concat(extra));

    private static SoundCaptionRule KeyRule(string chord, string text) =>
        new() { KeyChord = chord, Text = text };

    [Fact]
    public void LeftClick_ShowsDefaultCaptionWithKaomoji()
    {
        var caption = DefaultEngine().Process(new SoundEvent(SoundEventKind.MouseLeft), 0);
        Assert.Equal("左键 click-_^", caption?.Text);
    }

    [Fact]
    public void OrdinaryKey_NeverRevealsWhichKeyWasPressed()
    {
        var engine = DefaultEngine();
        var a = engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, 0x41), 0);
        var b = engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, 0x42), 1000);
        Assert.Equal("键盘 咔嗒o_o", a?.Text);
        Assert.Equal(a?.Text, b?.Text);
        Assert.Equal(a?.RuleId, b?.RuleId);
    }

    [Fact]
    public void DisabledRule_ProducesNothing()
    {
        Assert.Null(DefaultEngine().Process(new SoundEvent(SoundEventKind.WindowOpened), 0));
    }

    [Fact]
    public void BlankText_ProducesNothing()
    {
        var engine = new SoundCaptionEngine(new[]
        {
            new SoundCaptionRule { Kind = SoundEventKind.MouseLeft, Text = "  " },
        });
        Assert.Null(engine.Process(new SoundEvent(SoundEventKind.MouseLeft), 0));
    }

    [Fact]
    public void Cooldown_BlocksUntilElapsed()
    {
        var engine = new SoundCaptionEngine(new[]
        {
            new SoundCaptionRule { Kind = SoundEventKind.TaskbarFlash, Text = "x", CooldownMs = 3000 },
        });
        var e = new SoundEvent(SoundEventKind.TaskbarFlash);
        Assert.NotNull(engine.Process(e, 1000));
        Assert.Null(engine.Process(e, 3999));
        Assert.NotNull(engine.Process(e, 4000));
    }

    [Fact]
    public void BlockedEvent_DoesNotExtendCooldown()
    {
        var engine = new SoundCaptionEngine(new[]
        {
            new SoundCaptionRule { Kind = SoundEventKind.MouseWheel, Text = "x", CooldownMs = 100 },
        });
        var e = new SoundEvent(SoundEventKind.MouseWheel);
        Assert.NotNull(engine.Process(e, 0));
        Assert.Null(engine.Process(e, 90));
        Assert.NotNull(engine.Process(e, 100));
    }

    [Fact]
    public void CustomKeyRule_BeatsGenericKeyPreset()
    {
        var engine = DefaultEngine(KeyRule("W", "脚步声"));
        Assert.Equal("脚步声", engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, VkW), 0)?.Text);
    }

    [Fact]
    public void CustomKeyRule_StillFiresWithExtraModifierHeld()
    {
        var engine = DefaultEngine(KeyRule("W", "脚步声"));
        var e = new SoundEvent(SoundEventKind.KeyboardKey, VkW, KeyModifiers.Shift);
        Assert.Equal("脚步声", engine.Process(e, 0)?.Text);
    }

    [Fact]
    public void MostSpecificChordWins_RegardlessOfOrder()
    {
        var engine = DefaultEngine(KeyRule("C", "c"), KeyRule("Ctrl+C", "复制"));
        Assert.Equal("复制", engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, VkC, KeyModifiers.Ctrl), 0)?.Text);
        Assert.Equal("c", engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, VkC), 1000)?.Text);
    }

    [Fact]
    public void ChordWithMissingModifier_FallsBackToPreset()
    {
        var engine = DefaultEngine(KeyRule("Ctrl+C", "复制"));
        Assert.Equal("键盘 咔嗒o_o", engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, VkC), 0)?.Text);
    }

    [Fact]
    public void CustomRuleOnSpace_BeatsSpacePreset()
    {
        var engine = DefaultEngine(KeyRule("Space", "跳跃"));
        Assert.Equal("跳跃", engine.Process(new SoundEvent(SoundEventKind.KeySpace, 0x20), 0)?.Text);
    }

    [Fact]
    public void DisabledCustomRule_FallsBackToPreset()
    {
        var rule = KeyRule("W", "脚步声");
        rule.Enabled = false;
        Assert.Equal("键盘 咔嗒o_o", DefaultEngine(rule).Process(new SoundEvent(SoundEventKind.KeyboardKey, VkW), 0)?.Text);
    }

    [Theory]
    [InlineData(0.1, CaptionDirection.Left)]
    [InlineData(0.5, CaptionDirection.None)]
    [InlineData(0.9, CaptionDirection.Right)]
    public void FollowCursor_ResolvesFromCursorPosition(double fraction, CaptionDirection expected)
    {
        var caption = DefaultEngine().Process(new SoundEvent(SoundEventKind.MouseLeft, CursorFraction: fraction), 0);
        Assert.Equal(expected, caption?.Direction);
    }

    [Fact]
    public void FollowCursor_WithoutPosition_HasNoArrow()
    {
        var caption = DefaultEngine().Process(new SoundEvent(SoundEventKind.MouseLeft), 0);
        Assert.Equal(CaptionDirection.None, caption?.Direction);
    }

    [Fact]
    public void ExplicitDirection_IsKept()
    {
        var rule = KeyRule("A", "向左");
        rule.Direction = CaptionDirection.Left;
        var caption = DefaultEngine(rule).Process(new SoundEvent(SoundEventKind.KeyboardKey, 0x41), 0);
        Assert.Equal(CaptionDirection.Left, caption?.Direction);
    }
}

public class BoardTests
{
    private static Caption C(string id) => new(id, id + " text", CaptionDirection.None);

    [Fact]
    public void RepeatedCaption_RefreshesInsteadOfStacking()
    {
        var board = new CaptionBoard(8, 3000);
        board.Push(C("a"), 0);
        board.Push(C("b"), 100);
        board.Push(C("a"), 200);
        Assert.Equal(new[] { "a", "b" }, board.Rows.Select(r => r.RuleId));
        Assert.Equal(200, board.Rows[0].LastHitMs);
    }

    [Fact]
    public void RefreshedRow_OutlivesItsOriginalExpiry()
    {
        var board = new CaptionBoard(8, 3000);
        board.Push(C("a"), 0);
        board.Push(C("a"), 2500);
        board.Prune(3100);
        Assert.Single(board.Rows);
        board.Prune(5500);
        Assert.Empty(board.Rows);
    }

    [Fact]
    public void FullBoard_EvictsLeastRecentlyHit()
    {
        var board = new CaptionBoard(2, 3000);
        board.Push(C("a"), 0);
        board.Push(C("b"), 100);
        board.Push(C("a"), 200);
        board.Push(C("c"), 300);
        Assert.Equal(new[] { "a", "c" }, board.Rows.Select(r => r.RuleId));
    }

    [Fact]
    public void Opacity_HoldsThenFadesToZero()
    {
        var board = new CaptionBoard(8, 3000);
        board.Push(C("a"), 0);
        var row = board.Rows[0];
        Assert.Equal(1.0, board.OpacityAt(row, 0));
        Assert.Equal(1.0, board.OpacityAt(row, 1500));
        Assert.Equal(0.5, board.OpacityAt(row, 2250), 3);
        Assert.Equal(0.0, board.OpacityAt(row, 3000));
        Assert.Equal(0.0, board.OpacityAt(row, 9000));
    }
}

public class KeyChordTests
{
    [Theory]
    [InlineData("W", KeyModifiers.None, 0x57)]
    [InlineData("w", KeyModifiers.None, 0x57)]
    [InlineData("Ctrl+C", KeyModifiers.Ctrl, 0x43)]
    [InlineData("Ctrl+Shift+Alt+Win+F5", KeyModifiers.Ctrl | KeyModifiers.Shift | KeyModifiers.Alt | KeyModifiers.Win, 0x74)]
    [InlineData("Space", KeyModifiers.None, 0x20)]
    [InlineData("F24", KeyModifiers.None, 0x87)]
    [InlineData("7", KeyModifiers.None, 0x37)]
    [InlineData("Num3", KeyModifiers.None, 0x63)]
    [InlineData("Num+", KeyModifiers.None, 0x6B)]
    [InlineData("Ctrl+Num+", KeyModifiers.Ctrl, 0x6B)]
    [InlineData("VK7E", KeyModifiers.None, 0x7E)]
    public void Parse_ReadsKeyAndModifiers(string text, KeyModifiers modifiers, int vk)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        Assert.Equal(new KeyChord(modifiers, vk), chord);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Ctrl+")]
    [InlineData("Foo+C")]
    [InlineData("F25")]
    [InlineData("NotAKey")]
    public void Parse_RejectsInvalid(string? text)
    {
        Assert.False(KeyChord.TryParse(text, out _));
    }

    [Fact]
    public void EveryVirtualKey_RoundTripsThroughText()
    {
        for (var vk = 1; vk < 0xFF; vk++)
        {
            var chord = new KeyChord(KeyModifiers.Ctrl | KeyModifiers.Shift, vk);
            Assert.True(KeyChord.TryParse(chord.ToString(), out var parsed), chord.ToString());
            Assert.Equal(chord, parsed);
        }
    }
}

public class TrackerTests
{
    [Fact]
    public void AutoRepeat_CountsAsOnePress()
    {
        var filter = new KeyRepeatFilter();
        Assert.True(filter.OnKey(65, true, 0));
        Assert.False(filter.OnKey(65, true, 500));
        Assert.False(filter.OnKey(65, true, 530));
        Assert.False(filter.OnKey(65, false, 560));
        Assert.True(filter.OnKey(65, true, 600));
    }

    [Fact]
    public void LostKeyUp_DoesNotStickForever()
    {
        var filter = new KeyRepeatFilter();
        Assert.True(filter.OnKey(65, true, 0));
        Assert.True(filter.OnKey(65, true, 5000));
    }

    [Fact]
    public void Keys_AreTrackedIndependently()
    {
        var filter = new KeyRepeatFilter();
        Assert.True(filter.OnKey(65, true, 0));
        Assert.True(filter.OnKey(66, true, 10));
    }

    [Fact]
    public void Power_FirstReadingIsOnlyABaseline()
    {
        Assert.Empty(new PowerStateTracker().Update(1, 1));
    }

    [Fact]
    public void Power_ReportsPlugAndUnplug()
    {
        var tracker = new PowerStateTracker();
        tracker.Update(1, 1);
        Assert.Equal(new[] { SoundEventKind.PowerDisconnected }, tracker.Update(0, 1));
        Assert.Empty(tracker.Update(0, 1));
        Assert.Equal(new[] { SoundEventKind.PowerConnected }, tracker.Update(1, 1));
    }

    [Fact]
    public void Power_LowBatteryFiresOncePerDrop()
    {
        var tracker = new PowerStateTracker();
        tracker.Update(0, 1);
        Assert.Equal(new[] { SoundEventKind.BatteryLow }, tracker.Update(0, 2));
        Assert.Empty(tracker.Update(0, 4));
        tracker.Update(1, 8);
        tracker.Update(0, 1);
        Assert.Equal(new[] { SoundEventKind.BatteryLow }, tracker.Update(0, 2));
    }

    [Fact]
    public void Power_DesktopWithoutBatteryStaysSilent()
    {
        var tracker = new PowerStateTracker();
        tracker.Update(1, 128);
        Assert.Empty(tracker.Update(1, 128));
        Assert.Empty(tracker.Update(255, 255));
    }
}

public class ConfigTests
{
    [Fact]
    public void AllEventKinds_HaveAPreset()
    {
        var kinds = SoundCaptionPresets.CreateDefaultRules().Select(r => r.Kind).ToHashSet();
        foreach (var kind in Enum.GetValues<SoundEventKind>())
            Assert.Contains(kind, kinds);
    }

    [Fact]
    public void LeftAndRightClick_WinkTheMatchingEye()
    {
        var rules = SoundCaptionPresets.CreateDefaultRules();
        Assert.EndsWith("-_^", rules.Single(r => r.Kind == SoundEventKind.MouseLeft).Text);
        Assert.EndsWith("^_-", rules.Single(r => r.Kind == SoundEventKind.MouseRight).Text);
    }

    [Fact]
    public void EveryPreset_HasItsOwnText()
    {
        var texts = SoundCaptionPresets.CreateDefaultRules().Select(r => r.Text).ToList();
        Assert.Equal(texts.Count, texts.Distinct().Count());
    }

    [Fact]
    public void WindowAndMenuPresets_AreOffByDefault()
    {
        foreach (var rule in SoundCaptionPresets.CreateDefaultRules())
            Assert.Equal(SoundCaptionPresets.Category(rule.Kind!.Value) != "窗口和菜单", rule.Enabled);
    }

    [Fact]
    public void Merge_KeepsEditsAndCustomRules_AddsMissingPresets()
    {
        var saved = new[]
        {
            new SoundCaptionRule { Kind = SoundEventKind.MouseLeft, Text = "改过的", Enabled = false },
            new SoundCaptionRule { KeyChord = "W", Text = "脚步声" },
        };

        var merged = SoundCaptionPresets.MergeWithDefaults(saved);

        Assert.Equal(Enum.GetValues<SoundEventKind>().Length + 1, merged.Count);
        var left = merged.Single(r => r.Kind == SoundEventKind.MouseLeft);
        Assert.Equal("改过的", left.Text);
        Assert.False(left.Enabled);
        Assert.Equal("脚步声", merged[^1].Text);
    }

    [Fact]
    public void RequiredKinds_SkipsDisabled_AndCustomRulesNeedAllKeyKinds()
    {
        var kinds = SoundCaptionPresets.RequiredKinds(new[]
        {
            new SoundCaptionRule { Kind = SoundEventKind.MouseLeft, Enabled = false },
            new SoundCaptionRule { Kind = SoundEventKind.MouseRight },
            new SoundCaptionRule { KeyChord = "W" },
        });
        Assert.DoesNotContain(SoundEventKind.MouseLeft, kinds);
        Assert.Contains(SoundEventKind.MouseRight, kinds);
        Assert.Contains(SoundEventKind.KeySpace, kinds);
        Assert.Contains(SoundEventKind.KeyboardKey, kinds);
    }

    [Fact]
    public void Clone_IsDeepAndKeepsEveryField()
    {
        var config = new AppConfig
        {
            Mode = AppMode.SoundCaption,
            SubtitleBottomMargin = 123,
            SoundCaptions = new SoundCaptionSettings
            {
                AnchorRight = 800,
                Scenes =
                {
                    new SoundCaptionScene
                    {
                        Name = "x",
                        Rules = { new SoundCaptionRule { KeyChord = "W", Text = "脚步声", Direction = CaptionDirection.Left } },
                    },
                },
            },
        };

        var clone = config.Clone();
        clone.SoundCaptions.Scenes[0].Rules[0].Text = "changed";

        Assert.Equal(AppMode.SoundCaption, clone.Mode);
        Assert.Equal(123, clone.SubtitleBottomMargin);
        Assert.Equal(800, clone.SoundCaptions.AnchorRight);
        Assert.Equal(CaptionDirection.Left, clone.SoundCaptions.Scenes[0].Rules[0].Direction);
        Assert.Equal("脚步声", config.SoundCaptions.Scenes[0].Rules[0].Text);
    }

    [Fact]
    public void Rules_RoundTripThroughJson_StoredByName()
    {
        var config = new AppConfig();
        var saved = SoundCaptionPresets.MergeWithDefaults(new[]
        {
            new SoundCaptionRule { KeyChord = "Ctrl+C", Text = "复制", Direction = CaptionDirection.Right },
        });
        config.SoundCaptions.Scenes.Add(new SoundCaptionScene { Name = "x", Rules = saved });

        var json = System.Text.Json.JsonSerializer.Serialize(config);
        Assert.Contains("\"MouseLeft\"", json);
        Assert.Contains("\"FollowCursor\"", json);

        var rules = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json)!.SoundCaptions.Scenes[0].Rules;
        Assert.Equal(saved.Count, rules.Count);
        Assert.Equal("左键 click-_^", rules.Single(r => r.Kind == SoundEventKind.MouseLeft).Text);
        var custom = rules.Single(r => r.Kind == null);
        Assert.Equal("Ctrl+C", custom.KeyChord);
        Assert.Equal(CaptionDirection.Right, custom.Direction);
    }

    [Fact]
    public void OldConfigWithoutNewFields_LoadsInTranslationMode()
    {
        var config = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(
            """{"SttProvider":2,"SubtitleLeft":10,"IsConfigured":true}""")!;
        Assert.Equal(AppMode.Translation, config.Mode);
        Assert.Equal(SttProviderType.StreamingDeepgram, config.SttProvider);
        Assert.Empty(config.SoundCaptions.Scenes);
    }
}

public class SceneTests
{
    private const int VkW = 0x57;
    private const int VkShift = 0x10;

    [Fact]
    public void FirstRun_HasDesktopAndGameScenes_DesktopActive()
    {
        var settings = new SoundCaptionSettings();
        SoundCaptionPresets.Normalize(settings);

        Assert.Equal(new[] { "桌面", "游戏" }, settings.Scenes.Select(s => s.Name));
        Assert.Equal("桌面", settings.ActiveScene);
        Assert.Contains(settings.ActiveRules, r => r.Text == "左键 click-_^");
    }

    [Fact]
    public void OldSingleListConfig_MovesIntoTheDesktopScene_KeepingEdits()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<SoundCaptionSettings>(
            """{"Rules":[{"Kind":"MouseLeft","Text":"改过的","Enabled":false},{"KeyChord":"W","Text":"脚步声"}]}""")!;

        SoundCaptionPresets.Normalize(settings);

        var desktop = settings.Scenes.Single(s => s.Name == "桌面").Rules;
        Assert.Equal("改过的", desktop.Single(r => r.Kind == SoundEventKind.MouseLeft).Text);
        Assert.Contains(desktop, r => r.KeyChord == "W");
        Assert.Null(settings.Rules);
        Assert.DoesNotContain("\"Rules\":null", System.Text.Json.JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void Normalize_DoesNotBringBackADeletedScene_AndFixesABadActiveName()
    {
        var settings = new SoundCaptionSettings
        {
            ActiveScene = "gone",
            Scenes = { new SoundCaptionScene { Name = "mine" } },
        };

        SoundCaptionPresets.Normalize(settings);

        Assert.Equal("mine", Assert.Single(settings.Scenes).Name);
        Assert.Equal("mine", settings.ActiveScene);
        Assert.NotEmpty(settings.Scenes[0].Rules);
    }

    [Theory]
    [InlineData(0x57, KeyModifiers.None, "前进")]
    [InlineData(0x41, KeyModifiers.None, "左移")]
    [InlineData(0x53, KeyModifiers.None, "后退")]
    [InlineData(0x44, KeyModifiers.None, "右移")]
    [InlineData(0x20, KeyModifiers.None, "跳跃")]
    [InlineData(VkShift, KeyModifiers.Shift, "冲刺")]
    [InlineData(0x11, KeyModifiers.Ctrl, "下蹲")]
    [InlineData(0x1B, KeyModifiers.None, "菜单")]
    [InlineData(0x31, KeyModifiers.None, "主武器")]
    public void GameScene_NamesTheAction(int virtualKey, KeyModifiers modifiers, string action)
    {
        var engine = new SoundCaptionEngine(SoundCaptionPresets.CreateGameRules());
        var kind = virtualKey == 0x20 ? SoundEventKind.KeySpace : SoundEventKind.KeyboardKey;

        var caption = engine.Process(new SoundEvent(kind, virtualKey, modifiers), 0);

        Assert.StartsWith(action, caption?.Text);
    }

    [Fact]
    public void GameScene_MovingKeysStillFireWhileSprinting()
    {
        var engine = new SoundCaptionEngine(SoundCaptionPresets.CreateGameRules());
        var caption = engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, VkW, KeyModifiers.Shift), 0);
        Assert.StartsWith("前进", caption?.Text);
    }

    [Fact]
    public void GameScene_AAndDPointTheirWay()
    {
        var engine = new SoundCaptionEngine(SoundCaptionPresets.CreateGameRules());
        Assert.Equal(CaptionDirection.Left, engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, 0x41), 0)?.Direction);
        Assert.Equal(CaptionDirection.Right, engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, 0x44), 0)?.Direction);
    }

    [Fact]
    public void GameScene_UnboundKeysAndDesktopEventsStayQuiet()
    {
        var engine = new SoundCaptionEngine(SoundCaptionPresets.CreateGameRules());
        Assert.Null(engine.Process(new SoundEvent(SoundEventKind.KeyboardKey, 0x5A), 0));
        Assert.Null(engine.Process(new SoundEvent(SoundEventKind.KeyEnter, 0x0D), 0));
        Assert.Null(engine.Process(new SoundEvent(SoundEventKind.VolumeChanged), 0));
        Assert.Null(engine.Process(new SoundEvent(SoundEventKind.TaskbarFlash), 0));
    }

    [Fact]
    public void GameScene_MouseButtonsHaveGameMeanings()
    {
        var engine = new SoundCaptionEngine(SoundCaptionPresets.CreateGameRules());
        Assert.StartsWith("开火", engine.Process(new SoundEvent(SoundEventKind.MouseLeft, CursorFraction: 0.1), 0)?.Text);
        Assert.Equal(CaptionDirection.None, engine.Process(new SoundEvent(SoundEventKind.MouseRight, CursorFraction: 0.1), 0)?.Direction);
    }

    [Fact]
    public void GameScene_MonitorReceivesKeyboardEvenWithGenericKeysOff()
    {
        var kinds = SoundCaptionPresets.RequiredKinds(SoundCaptionPresets.CreateGameRules());
        Assert.Contains(SoundEventKind.KeyboardKey, kinds);
        Assert.Contains(SoundEventKind.KeySpace, kinds);
        Assert.DoesNotContain(SoundEventKind.VolumeChanged, kinds);
    }

    [Fact]
    public void Reset_RestoresTheSceneDefaults_AndKeepsUserKeys()
    {
        var current = SoundCaptionPresets.CreateGameRules();
        current.Single(r => r.KeyChord == "W").Text = "改过的";
        current.Add(new SoundCaptionRule { KeyChord = "Z", Text = "我的按键" });

        var reset = SoundCaptionPresets.ResetRules("游戏", current);

        Assert.StartsWith("前进", reset.Single(r => r.KeyChord == "W").Text);
        Assert.Equal("我的按键", reset.Single(r => r.KeyChord == "Z").Text);
        Assert.Single(reset, r => r.KeyChord == "W");

        var desktop = SoundCaptionPresets.ResetRules("桌面", current);
        Assert.Equal("左键 click-_^", desktop.Single(r => r.Kind == SoundEventKind.MouseLeft).Text);
        Assert.True(desktop.Single(r => r.Kind == SoundEventKind.KeyboardKey).Enabled);
    }

    [Theory]
    [InlineData("Shift", KeyModifiers.None, VkShift)]
    [InlineData("Ctrl", KeyModifiers.None, 0x11)]
    [InlineData("Alt", KeyModifiers.None, 0x12)]
    [InlineData("Ctrl+Shift", KeyModifiers.Ctrl, VkShift)]
    public void ModifierKeys_CanBeBoundOnTheirOwn(string text, KeyModifiers modifiers, int virtualKey)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        Assert.Equal(new KeyChord(modifiers, virtualKey), chord);
        Assert.Equal(text, chord.ToString());
    }
}
