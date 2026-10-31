namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// Default captions. Every text ends in a kaomoji that acts out the event: a left click winks the
/// left eye, a window opening opens its eyes. Users can edit any of them.
/// Kaomoji stick to ASCII so they render in any font.
/// </summary>
public static class SoundCaptionPresets
{
    public const string DesktopSceneName = "桌面";
    public const string GameSceneName = "游戏";

    // Game scene: what mouse buttons do in a typical shooter.
    private static readonly Dictionary<SoundEventKind, string> GameMouseTexts = new()
    {
        [SoundEventKind.MouseLeft] = "开火 砰(>_o)",
        [SoundEventKind.MouseRight] = "瞄准 咔(-_o)",
        [SoundEventKind.MouseMiddle] = "标记 叮(o_o)",
        [SoundEventKind.MouseSide] = "快捷 嗒(^_^)",
        [SoundEventKind.MouseWheel] = "切换武器 咔哒(@_@)",
    };

    // Game scene: common PC game key bindings. A first version meant to be edited.
    private static readonly (string Chord, string Text, CaptionDirection Direction)[] GameKeys =
    {
        ("W", "前进 哒哒(^_^)", CaptionDirection.None),
        ("A", "左移 哒哒(<_<)", CaptionDirection.Left),
        ("S", "后退 哒哒(v_v)", CaptionDirection.None),
        ("D", "右移 哒哒(>_>)", CaptionDirection.Right),
        ("Space", "跳跃 咻\\(^o^)/", CaptionDirection.None),
        ("Shift", "冲刺 呼(>_<)", CaptionDirection.None),
        ("Ctrl", "下蹲 窸窣(._.)", CaptionDirection.None),
        ("E", "交互 咔哒(o_o)", CaptionDirection.None),
        ("F", "使用 叮(^_^)b", CaptionDirection.None),
        ("R", "换弹 咔嚓(-_-)", CaptionDirection.None),
        ("Q", "技能 唰(*o*)", CaptionDirection.None),
        ("G", "投掷 嗖(O_O)", CaptionDirection.None),
        ("Tab", "查看 哗(o_O)", CaptionDirection.None),
        ("M", "地图 唰(=_=)", CaptionDirection.None),
        ("Esc", "菜单 嗒(-_-)", CaptionDirection.None),
        ("1", "主武器 咔哒(^_^)", CaptionDirection.None),
        ("2", "副武器 咔哒(^o^)", CaptionDirection.None),
        ("3", "近战 唰(>_<)", CaptionDirection.None),
    };

    private sealed record Preset(
        SoundEventKind Kind,
        string Category,
        string EventName,
        string Text,
        int CooldownMs,
        CaptionDirection Direction = CaptionDirection.None,
        bool Enabled = true);

    private static readonly Preset[] Presets =
    {
        new(SoundEventKind.MouseLeft, "鼠标", "左键", "左键 click-_^", 30, CaptionDirection.FollowCursor),
        new(SoundEventKind.MouseRight, "鼠标", "右键", "右键 click^_-", 30, CaptionDirection.FollowCursor),
        new(SoundEventKind.MouseMiddle, "鼠标", "中键", "中键 click^o^", 30, CaptionDirection.FollowCursor),
        new(SoundEventKind.MouseSide, "鼠标", "侧键", "侧键 click>_>", 30, CaptionDirection.FollowCursor),
        new(SoundEventKind.MouseWheel, "鼠标", "滚轮", "滚轮 咔哒@_@", 80, CaptionDirection.FollowCursor),

        new(SoundEventKind.KeyboardKey, "键盘", "普通按键", "键盘 咔嗒o_o", 30),
        new(SoundEventKind.KeySpace, "键盘", "空格", "空格 啪嗒^_____^", 30),
        new(SoundEventKind.KeyEnter, "键盘", "回车", "回车 咔哒d(^_^)", 30),
        new(SoundEventKind.KeyBackspace, "键盘", "退格", "退格 咔哒T_T", 30),

        new(SoundEventKind.DeviceConnected, "设备", "USB 接入", "设备接入 叮咚\\(^o^)/", 500),
        new(SoundEventKind.DeviceDisconnected, "设备", "USB 拔出", "设备移除 咚叮(;_;)/~", 500),
        new(SoundEventKind.AudioDeviceChanged, "设备", "默认音频设备切换", "音频设备 切换d(-_-)b", 500),

        new(SoundEventKind.VolumeChanged, "音量", "音量变化", "音量 嘀(^o^)))", 100),
        new(SoundEventKind.MuteToggled, "音量", "静音切换", "静音 切换(-x-)", 100),

        new(SoundEventKind.SessionUnlocked, "会话和电源", "解锁", "解锁 叮(^_^)v", 1000),
        new(SoundEventKind.PowerConnected, "会话和电源", "电源接入", "电源接入 叮(^w^)+", 1000),
        new(SoundEventKind.PowerDisconnected, "会话和电源", "电源断开", "电源断开 咚(>_<)-", 1000),
        new(SoundEventKind.BatteryLow, "会话和电源", "低电量", "低电量 警告(x_x)", 1000),

        new(SoundEventKind.SystemSound, "系统提示", "系统提示音事件", "系统提示 叮(o_o)?", 200),
        new(SoundEventKind.DialogShown, "系统提示", "弹出提示框", "对话框 咚(O_O)!", 300),

        new(SoundEventKind.TaskbarFlash, "通知", "任务栏闪烁", "消息 叮(*o*)", 3000),
        new(SoundEventKind.ToastShown, "通知", "Windows 通知", "通知 叮(^_^)/", 500),

        new(SoundEventKind.WindowOpened, "窗口和菜单", "窗口打开", "窗口 打开(O_O)", 200, Enabled: false),
        new(SoundEventKind.WindowClosed, "窗口和菜单", "窗口关闭", "窗口 关闭(-_-)", 200, Enabled: false),
        new(SoundEventKind.WindowMinimized, "窗口和菜单", "最小化", "最小化 嗖(._.)", 200, Enabled: false),
        new(SoundEventKind.WindowRestored, "窗口和菜单", "还原", "还原 嗖(^_^)", 200, Enabled: false),
        new(SoundEventKind.MenuOpened, "窗口和菜单", "菜单弹出", "菜单 嗒(^_^)>", 100, Enabled: false),
    };

    private static readonly Dictionary<SoundEventKind, Preset> ByKind = Presets.ToDictionary(p => p.Kind);

    public static string Category(SoundEventKind kind) => ByKind[kind].Category;

    public static string EventName(SoundEventKind kind) => ByKind[kind].EventName;

    public static List<SoundCaptionRule> CreateDefaultRules() => Presets.Select(ToRule).ToList();

    /// <summary>
    /// Only the bound keys and mouse buttons speak in a game: ordinary keys and desktop events would be noise.
    /// </summary>
    public static List<SoundCaptionRule> CreateGameRules()
    {
        var rules = CreateDefaultRules();
        foreach (var rule in rules)
        {
            if (GameMouseTexts.TryGetValue(rule.Kind!.Value, out var text))
            {
                rule.Text = text;
                rule.Direction = CaptionDirection.None;
            }
            else
            {
                rule.Enabled = false;
            }
        }

        rules.AddRange(GameKeys.Select(key => new SoundCaptionRule
        {
            KeyChord = key.Chord,
            Text = key.Text,
            Direction = key.Direction,
            CooldownMs = 30,
        }));
        return rules;
    }

    /// <summary>
    /// Moves older single-list configs into scenes, makes sure both built-in scenes exist on first run,
    /// and fills in any preset added since the config was saved. Deleted scenes stay deleted.
    /// </summary>
    public static void Normalize(SoundCaptionSettings settings)
    {
        if (settings.Scenes.Count == 0)
        {
            settings.Scenes.Add(new SoundCaptionScene
            {
                Name = DesktopSceneName,
                Rules = MergeWithDefaults(settings.Rules),
            });
            settings.Scenes.Add(new SoundCaptionScene { Name = GameSceneName, Rules = CreateGameRules() });
        }
        else
        {
            foreach (var scene in settings.Scenes)
                scene.Rules = MergeWithDefaults(scene.Rules);
        }

        settings.Rules = null;
        if (settings.Scenes.All(s => s.Name != settings.ActiveScene))
            settings.ActiveScene = settings.Scenes[0].Name;
    }

    /// <summary>
    /// Restores a scene's built-in rules. Key rules the user added stay, so nothing they wrote is lost.
    /// </summary>
    public static List<SoundCaptionRule> ResetRules(string sceneName, IEnumerable<SoundCaptionRule> current)
    {
        var defaults = sceneName == GameSceneName ? CreateGameRules() : CreateDefaultRules();
        var builtInChords = defaults.Where(r => r.Kind == null).Select(r => r.KeyChord).ToHashSet();
        defaults.AddRange(current.Where(r => r.Kind == null && !builtInChords.Contains(r.KeyChord)));
        return defaults;
    }

    /// <summary>
    /// Returns rules in preset order followed by custom rules, keeping the user's edits and
    /// adding any preset the saved config doesn't have yet.
    /// </summary>
    public static List<SoundCaptionRule> MergeWithDefaults(IEnumerable<SoundCaptionRule>? saved)
    {
        var savedRules = saved?.ToList() ?? new List<SoundCaptionRule>();
        var merged = new List<SoundCaptionRule>(Presets.Length + savedRules.Count);

        foreach (var preset in Presets)
            merged.Add(savedRules.FirstOrDefault(r => r.Kind == preset.Kind) ?? ToRule(preset));

        merged.AddRange(savedRules.Where(r => r.Kind == null && !string.IsNullOrWhiteSpace(r.KeyChord)));
        return merged;
    }

    /// <summary>
    /// Event kinds the monitor must deliver for these rules. A custom key rule needs every
    /// keyboard kind, because it can match a key that has its own preset.
    /// </summary>
    public static HashSet<SoundEventKind> RequiredKinds(IEnumerable<SoundCaptionRule> rules)
    {
        var kinds = new HashSet<SoundEventKind>();
        foreach (var rule in rules.Where(r => r.Enabled))
        {
            if (rule.Kind is { } kind)
            {
                kinds.Add(kind);
            }
            else
            {
                kinds.Add(SoundEventKind.KeyboardKey);
                kinds.Add(SoundEventKind.KeySpace);
                kinds.Add(SoundEventKind.KeyEnter);
                kinds.Add(SoundEventKind.KeyBackspace);
            }
        }
        return kinds;
    }

    private static SoundCaptionRule ToRule(Preset preset) => new()
    {
        Kind = preset.Kind,
        Text = preset.Text,
        Enabled = preset.Enabled,
        CooldownMs = preset.CooldownMs,
        Direction = preset.Direction,
    };
}
