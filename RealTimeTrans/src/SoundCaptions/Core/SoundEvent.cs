namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// Things on the desktop that would normally make a sound. Captions are driven by these
/// events only: nothing here listens to or analyses actual audio.
/// Serialized by name in config, so members can be added or reordered freely.
/// </summary>
public enum SoundEventKind
{
    MouseLeft,
    MouseRight,
    MouseMiddle,
    MouseSide,
    MouseWheel,

    KeyboardKey,
    KeySpace,
    KeyEnter,
    KeyBackspace,

    DeviceConnected,
    DeviceDisconnected,
    AudioDeviceChanged,

    VolumeChanged,
    MuteToggled,

    SessionUnlocked,
    PowerConnected,
    PowerDisconnected,
    BatteryLow,

    SystemSound,
    DialogShown,

    TaskbarFlash,
    ToastShown,

    WindowOpened,
    WindowClosed,
    WindowMinimized,
    WindowRestored,
    MenuOpened,
}

[Flags]
public enum KeyModifiers
{
    None = 0,
    Ctrl = 1,
    Shift = 2,
    Alt = 4,
    Win = 8,
}

/// <summary>
/// Which side of the caption row shows an arrow, like Minecraft's subtitle direction.
/// </summary>
public enum CaptionDirection
{
    None,
    Left,
    Right,
    FollowCursor,
}

/// <param name="Kind">What happened.</param>
/// <param name="VirtualKey">Windows virtual-key code for keyboard events, otherwise 0. Kept in memory only.</param>
/// <param name="Modifiers">Modifiers held during a keyboard event.</param>
/// <param name="CursorFraction">Cursor X within its monitor (0 = left edge, 1 = right edge) for mouse events.</param>
public readonly record struct SoundEvent(
    SoundEventKind Kind,
    int VirtualKey = 0,
    KeyModifiers Modifiers = KeyModifiers.None,
    double? CursorFraction = null);

/// <summary>
/// A caption ready for display. Direction is always resolved, never FollowCursor.
/// </summary>
public readonly record struct Caption(string RuleId, string Text, CaptionDirection Direction);
