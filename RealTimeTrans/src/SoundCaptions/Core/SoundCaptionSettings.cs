using System.Text.Json.Serialization;

namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// Sound caption mode settings, stored inside AppConfig.
/// </summary>
public class SoundCaptionSettings
{
    public List<SoundCaptionScene> Scenes { get; set; } = new();
    public string ActiveScene { get; set; } = string.Empty;

    // Older configs kept one rule list here. SoundCaptionPresets.Normalize moves it into a scene.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SoundCaptionRule>? Rules { get; set; }

    [JsonIgnore]
    public List<SoundCaptionRule> ActiveRules =>
        (Scenes.FirstOrDefault(s => s.Name == ActiveScene) ?? Scenes.FirstOrDefault())?.Rules ?? new List<SoundCaptionRule>();

    public double FontSize { get; set; } = 14.0;
    public double DisplaySeconds { get; set; } = 3.0;
    public int MaxRows { get; set; } = 8;
    public double BackgroundOpacity { get; set; } = 0.65;
    public string TextColor { get; set; } = "#FFFFFF";

    // Bottom-right corner of the overlay on screen; null means the default corner of the primary monitor.
    public double? AnchorRight { get; set; }
    public double? AnchorBottom { get; set; }
}

/// <summary>
/// A named set of rules, such as the desktop defaults or key bindings for games.
/// </summary>
public class SoundCaptionScene
{
    public string Name { get; set; } = string.Empty;
    public List<SoundCaptionRule> Rules { get; set; } = new();

    public SoundCaptionScene Clone() => new()
    {
        Name = Name,
        Rules = Rules.Select(r => r.Clone()).ToList(),
    };
}

/// <summary>
/// One caption rule: a preset for an event kind, or a user rule for a key chord.
/// Exactly one of Kind and KeyChord is set.
/// </summary>
public class SoundCaptionRule
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SoundEventKind? Kind { get; set; }

    public string? KeyChord { get; set; }

    public string Text { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int CooldownMs { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CaptionDirection Direction { get; set; } = CaptionDirection.None;

    [JsonIgnore]
    public string Id => Kind is { } kind ? $"kind:{kind}" : $"key:{KeyChord}";

    [JsonIgnore]
    public string CategoryName => Kind is { } kind ? SoundCaptionPresets.Category(kind) : "自定义按键";

    [JsonIgnore]
    public string EventName => Kind is { } kind ? SoundCaptionPresets.EventName(kind) : KeyChord ?? string.Empty;

    public SoundCaptionRule Clone() => (SoundCaptionRule)MemberwiseClone();
}
