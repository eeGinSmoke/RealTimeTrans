using System.Globalization;

namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// A key plus required modifiers, stored in config as text such as "Ctrl+C" or "W".
/// </summary>
public readonly record struct KeyChord(KeyModifiers Modifiers, int VirtualKey)
{
    private static readonly Dictionary<int, string> NamedKeys = new()
    {
        [0x08] = "Backspace",
        [0x09] = "Tab",
        [0x0D] = "Enter",
        [0x10] = "Shift",
        [0x11] = "Ctrl",
        [0x12] = "Alt",
        [0x13] = "Pause",
        [0x14] = "CapsLock",
        [0x1B] = "Esc",
        [0x20] = "Space",
        [0x21] = "PageUp",
        [0x22] = "PageDown",
        [0x23] = "End",
        [0x24] = "Home",
        [0x25] = "Left",
        [0x26] = "Up",
        [0x27] = "Right",
        [0x28] = "Down",
        [0x2C] = "PrintScreen",
        [0x2D] = "Insert",
        [0x2E] = "Delete",
        [0x6A] = "Num*",
        [0x6B] = "Num+",
        [0x6D] = "Num-",
        [0x6E] = "Num.",
        [0x6F] = "Num/",
        [0xBA] = ";",
        [0xBB] = "=",
        [0xBC] = ",",
        [0xBD] = "-",
        [0xBE] = ".",
        [0xBF] = "/",
        [0xC0] = "`",
        [0xDB] = "[",
        [0xDC] = "\\",
        [0xDD] = "]",
        [0xDE] = "'",
    };

    private static readonly Dictionary<string, int> KeysByName =
        NamedKeys.ToDictionary(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);

    public static string KeyName(int virtualKey)
    {
        if (virtualKey is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A)
            return ((char)virtualKey).ToString();
        if (virtualKey is >= 0x60 and <= 0x69)
            return $"Num{virtualKey - 0x60}";
        if (virtualKey is >= 0x70 and <= 0x87)
            return $"F{virtualKey - 0x6F}";
        return NamedKeys.TryGetValue(virtualKey, out var name)
            ? name
            : $"VK{virtualKey.ToString("X2", CultureInfo.InvariantCulture)}";
    }

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Modifiers.HasFlag(KeyModifiers.Ctrl)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(KeyModifiers.Win)) parts.Add("Win");
        parts.Add(KeyName(VirtualKey));
        return string.Join('+', parts);
    }

    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        // "+" is itself a key name fragment ("Num+"), so only split on separators followed by more text.
        var modifiers = KeyModifiers.None;
        var rest = text.Trim();
        while (true)
        {
            var idx = rest.IndexOf('+');
            if (idx <= 0 || idx == rest.Length - 1)
                break;

            var modifier = rest[..idx];
            if (modifier.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)) modifiers |= KeyModifiers.Ctrl;
            else if (modifier.Equals("Shift", StringComparison.OrdinalIgnoreCase)) modifiers |= KeyModifiers.Shift;
            else if (modifier.Equals("Alt", StringComparison.OrdinalIgnoreCase)) modifiers |= KeyModifiers.Alt;
            else if (modifier.Equals("Win", StringComparison.OrdinalIgnoreCase)) modifiers |= KeyModifiers.Win;
            else return false;

            rest = rest[(idx + 1)..];
        }

        if (!TryParseKey(rest, out var virtualKey))
            return false;

        chord = new KeyChord(modifiers, virtualKey);
        return true;
    }

    private static bool TryParseKey(string name, out int virtualKey)
    {
        virtualKey = 0;
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0]))
        {
            virtualKey = char.ToUpperInvariant(name[0]);
            return true;
        }

        if (KeysByName.TryGetValue(name, out virtualKey))
            return true;

        if (name.Length == 4 && name.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && char.IsAsciiDigit(name[3]))
        {
            virtualKey = 0x60 + (name[3] - '0');
            return true;
        }

        if (name.Length >= 2 && (name[0] == 'F' || name[0] == 'f') &&
            int.TryParse(name[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var function) &&
            function is >= 1 and <= 24)
        {
            virtualKey = 0x6F + function;
            return true;
        }

        if (name.StartsWith("VK", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var raw) &&
            raw is > 0 and < 0xFF)
        {
            virtualKey = raw;
            return true;
        }

        return false;
    }
}
