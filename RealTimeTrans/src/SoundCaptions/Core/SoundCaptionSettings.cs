using System.Text.Json.Serialization;

namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// Sound caption mode settings, stored inside AppConfig.
/// </summary>
public class SoundCaptionSettings
{
    public List<SoundCaptionRule> Rules { get; set; } = new();

    public double FontSize { get; set; } = 14.0;
    public double DisplaySeconds { get; set; } = 3.0;
    public int MaxRows { get; set; } = 8;
    public double BackgroundOpacity { get; set; } = 0.65;

    // Bottom-right corner of the overlay on screen; null means the default corner of the primary monitor.
    public double? AnchorRight { get; set; }
    public double? AnchorBottom { get; set; }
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
