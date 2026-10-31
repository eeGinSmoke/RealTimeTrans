namespace RealTimeTrans.SoundCaptions.Core;

public sealed class CaptionRow
{
    public required string RuleId { get; init; }
    public required string Text { get; set; }
    public CaptionDirection Direction { get; set; }
    public long LastHitMs { get; set; }
}

/// <summary>
/// The rows currently on screen, Minecraft style: a repeated caption refreshes its existing row
/// instead of stacking, and rows hold for the first half of their lifetime, then fade out.
/// </summary>
public sealed class CaptionBoard
{
    private const double HoldFraction = 0.5;

    private readonly List<CaptionRow> _rows = new();
    private readonly int _maxRows;
    private readonly long _displayMs;

    public CaptionBoard(int maxRows, long displayMs)
    {
        _maxRows = Math.Max(1, maxRows);
        _displayMs = Math.Max(1, displayMs);
    }

    /// <summary>Rows in display order, oldest first.</summary>
    public IReadOnlyList<CaptionRow> Rows => _rows;

    public void Push(Caption caption, long nowMs)
    {
        var existing = _rows.FirstOrDefault(r => r.RuleId == caption.RuleId);
        if (existing != null)
        {
            existing.Text = caption.Text;
            existing.Direction = caption.Direction;
            existing.LastHitMs = nowMs;
            return;
        }

        if (_rows.Count >= _maxRows)
        {
            var stalest = _rows.MinBy(r => r.LastHitMs)!;
            _rows.Remove(stalest);
        }

        _rows.Add(new CaptionRow
        {
            RuleId = caption.RuleId,
            Text = caption.Text,
            Direction = caption.Direction,
            LastHitMs = nowMs,
        });
    }

    public void Prune(long nowMs) => _rows.RemoveAll(r => nowMs - r.LastHitMs >= _displayMs);

    public void Clear() => _rows.Clear();

    public double OpacityAt(CaptionRow row, long nowMs)
    {
        var age = (nowMs - row.LastHitMs) / (double)_displayMs;
        if (age <= HoldFraction)
            return 1.0;
        return Math.Clamp((1.0 - age) / (1.0 - HoldFraction), 0.0, 1.0);
    }
}
