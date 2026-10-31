namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// Separates real key presses from auto-repeat while a key is held. A key-up can get lost
/// (secure desktop, elevated window in front), so a "held" key that has gone quiet for longer
/// than the longest Windows repeat delay counts as pressed again instead of staying stuck.
/// </summary>
public sealed class KeyRepeatFilter
{
    private const long StuckAfterMs = 1200;

    private readonly Dictionary<int, long> _held = new();

    /// <summary>Returns true when this key event is a new press.</summary>
    public bool OnKey(int virtualKey, bool isDown, long nowMs)
    {
        if (!isDown)
        {
            _held.Remove(virtualKey);
            return false;
        }

        var isNewPress = !_held.TryGetValue(virtualKey, out var lastSeen) || nowMs - lastSeen > StuckAfterMs;
        _held[virtualKey] = nowMs;
        return isNewPress;
    }

    public void Reset() => _held.Clear();
}

/// <summary>
/// Turns SYSTEM_POWER_STATUS readings into edge events. The first reading is only a baseline,
/// and machines without a battery never produce battery events.
/// </summary>
public sealed class PowerStateTracker
{
    private const byte Unknown = 255;
    private const byte FlagLow = 2;
    private const byte FlagCritical = 4;
    private const byte FlagNoBattery = 128;

    private byte? _lastAcLine;
    private bool _wasLow;

    public IReadOnlyList<SoundEventKind> Update(byte acLineStatus, byte batteryFlag)
    {
        var events = new List<SoundEventKind>(2);

        if (acLineStatus != Unknown)
        {
            if (_lastAcLine is { } last && last != acLineStatus)
                events.Add(acLineStatus == 1 ? SoundEventKind.PowerConnected : SoundEventKind.PowerDisconnected);
            _lastAcLine = acLineStatus;
        }

        var hasBattery = batteryFlag != Unknown && (batteryFlag & FlagNoBattery) == 0;
        var isLow = hasBattery && acLineStatus != 1 && (batteryFlag & (FlagLow | FlagCritical)) != 0;
        if (isLow && !_wasLow)
            events.Add(SoundEventKind.BatteryLow);
        _wasLow = isLow;

        return events;
    }
}
