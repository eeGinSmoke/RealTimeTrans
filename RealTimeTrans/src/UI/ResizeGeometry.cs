namespace RealTimeTrans.UI;

[Flags]
public enum ResizeEdge
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
}

/// <summary>A window rectangle in physical pixels.</summary>
public readonly record struct PixelRect(int X, int Y, int Width, int Height);

public static class ResizeGeometry
{
    /// <summary>
    /// Applies a mouse movement to the dragged edges. The opposite edge never moves, even when the
    /// minimum size stops the drag.
    /// </summary>
    public static PixelRect Compute(PixelRect start, ResizeEdge edge, int dx, int dy, int minWidth, int minHeight)
    {
        var (x, width) = Axis(start.X, start.Width, edge.HasFlag(ResizeEdge.Left), edge.HasFlag(ResizeEdge.Right), dx, minWidth);
        var (y, height) = Axis(start.Y, start.Height, edge.HasFlag(ResizeEdge.Top), edge.HasFlag(ResizeEdge.Bottom), dy, minHeight);
        return new PixelRect(x, y, width, height);
    }

    private static (int Position, int Length) Axis(int position, int length, bool near, bool far, int delta, int minimum)
    {
        if (near)
        {
            var newLength = Math.Max(minimum, length - delta);
            return (position + length - newLength, newLength);
        }

        return far ? (position, Math.Max(minimum, length + delta)) : (position, length);
    }
}
