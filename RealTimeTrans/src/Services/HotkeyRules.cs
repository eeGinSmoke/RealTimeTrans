using RealTimeTrans.SoundCaptions.Core;

namespace RealTimeTrans.Services;

/// <summary>
/// What may be a global hotkey, and how to register it with Windows.
/// </summary>
public static class HotkeyRules
{
    private const int FirstFunctionKey = 0x70;
    private const int LastFunctionKey = 0x87;

    /// <summary>
    /// A global hotkey works in every program, so a bare key or Shift+key would swallow normal typing.
    /// It needs Ctrl, Alt or Win, unless it's a function key.
    /// </summary>
    public static bool IsAllowed(KeyChord chord)
    {
        if (chord.VirtualKey is 0x10 or 0x11 or 0x12)
            return false; // A modifier alone can't be registered

        return chord.VirtualKey is >= FirstFunctionKey and <= LastFunctionKey ||
               (chord.Modifiers & (KeyModifiers.Ctrl | KeyModifiers.Alt | KeyModifiers.Win)) != 0;
    }

    /// <summary>The fsModifiers value for RegisterHotKey.</summary>
    public static uint ToWin32Modifiers(KeyModifiers modifiers)
    {
        uint flags = 0;
        if (modifiers.HasFlag(KeyModifiers.Alt)) flags |= 0x0001;
        if (modifiers.HasFlag(KeyModifiers.Ctrl)) flags |= 0x0002;
        if (modifiers.HasFlag(KeyModifiers.Shift)) flags |= 0x0004;
        if (modifiers.HasFlag(KeyModifiers.Win)) flags |= 0x0008;
        return flags;
    }
}
