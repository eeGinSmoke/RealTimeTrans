using System.Numerics;

namespace RealTimeTrans.SoundCaptions.Core;

/// <summary>
/// Turns desktop events into captions: picks the matching rule, applies its cooldown,
/// and resolves direction. Not thread-safe; call from one thread.
/// </summary>
public sealed class SoundCaptionEngine
{
    // Cursor must be clearly on one side of the monitor before an arrow shows.
    private const double LeftThreshold = 0.4;
    private const double RightThreshold = 0.6;

    private readonly Dictionary<SoundEventKind, SoundCaptionRule> _kindRules = new();
    private readonly List<(KeyChord Chord, SoundCaptionRule Rule)> _keyRules = new();
    private readonly Dictionary<string, long> _lastFired = new();

    public SoundCaptionEngine(IEnumerable<SoundCaptionRule> rules)
    {
        foreach (var rule in rules.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Text)))
        {
            if (rule.Kind is { } kind)
                _kindRules[kind] = rule;
            else if (KeyChord.TryParse(rule.KeyChord, out var chord))
                _keyRules.Add((chord, rule));
        }
    }

    /// <summary>
    /// Returns the caption to show, or null when no rule matches or its cooldown is still running.
    /// </summary>
    public Caption? Process(SoundEvent e, long nowMs)
    {
        var rule = FindRule(e);
        if (rule == null)
            return null;

        if (_lastFired.TryGetValue(rule.Id, out var last) && nowMs - last < rule.CooldownMs)
            return null;
        _lastFired[rule.Id] = nowMs;

        return new Caption(rule.Id, rule.Text, ResolveDirection(rule.Direction, e.CursorFraction));
    }

    private SoundCaptionRule? FindRule(SoundEvent e)
    {
        if (e.VirtualKey != 0)
        {
            // A rule's modifiers only have to be held, not be the only ones, so "W" still fires
            // while sprinting with Shift. The most specific match wins, so "Ctrl+C" beats "C".
            SoundCaptionRule? best = null;
            var bestModifierCount = -1;
            foreach (var (chord, rule) in _keyRules)
            {
                if (chord.VirtualKey != e.VirtualKey || (chord.Modifiers & ~e.Modifiers) != 0)
                    continue;

                var modifierCount = BitOperations.PopCount((uint)chord.Modifiers);
                if (modifierCount > bestModifierCount)
                {
                    best = rule;
                    bestModifierCount = modifierCount;
                }
            }

            if (best != null)
                return best;
        }

        return _kindRules.GetValueOrDefault(e.Kind);
    }

    private static CaptionDirection ResolveDirection(CaptionDirection direction, double? cursorFraction)
    {
        if (direction != CaptionDirection.FollowCursor)
            return direction;

        return cursorFraction switch
        {
            < LeftThreshold => CaptionDirection.Left,
            > RightThreshold => CaptionDirection.Right,
            _ => CaptionDirection.None,
        };
    }
}
