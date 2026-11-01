namespace RealTimeTrans.UI;

/// <summary>
/// One toolbar entry that can leave the toolbar when the window gets narrow.
/// With a menu entry it moves to the overflow menu; without one it just stops showing.
/// </summary>
public readonly record struct ToolbarSlot(double Width, bool MovesToMenu);

public static class ToolbarLayout
{
    /// <summary>
    /// How many slots must give way, taken from the start of the list, for the rest to fit.
    /// The overflow button only takes up room once something has moved to its menu.
    /// </summary>
    public static int CountToDrop(IReadOnlyList<ToolbarSlot> slots, double fixedWidth, double overflowButtonWidth, double available)
    {
        var remaining = fixedWidth + slots.Sum(s => s.Width);
        var overflowShown = false;

        for (var dropped = 0; dropped < slots.Count; dropped++)
        {
            if (remaining + (overflowShown ? overflowButtonWidth : 0) <= available)
                return dropped;

            remaining -= slots[dropped].Width;
            overflowShown |= slots[dropped].MovesToMenu;
        }
        return slots.Count;
    }
}
