namespace UsageMeter.Core;

/// <summary>A rectangle in physical screen pixels.</summary>
public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
}

/// <summary>
/// Where the strip floats: a gap from the nearest corner of a monitor's work area. Measuring from a corner
/// keeps it in place when the strip grows, the resolution changes or the taskbar moves.
/// </summary>
public sealed record WidgetAnchor
{
    private const int SnapDistance = 20;
    public const int EdgeGap = 8;

    /// <summary>Monitor name. Null, or a monitor that is unplugged, means the main one.</summary>
    public string? Screen { get; init; }
    public bool FromRight { get; init; } = true;
    public bool FromBottom { get; init; } = true;
    public int GapX { get; init; } = EdgeGap;
    public int GapY { get; init; } = EdgeGap;

    /// <summary>The anchor for a strip dropped at <paramref name="strip"/>. It snaps when close to an edge.</summary>
    public static WidgetAnchor FromDrop(PixelRect strip, PixelRect area, string? screen)
    {
        var right = strip.CenterX > area.CenterX;
        var bottom = strip.CenterY > area.CenterY;
        return new()
        {
            Screen = screen, FromRight = right, FromBottom = bottom,
            GapX = Snap(right ? area.Right - strip.Right : strip.Left - area.Left),
            GapY = Snap(bottom ? area.Bottom - strip.Bottom : strip.Top - area.Top),
        };
        static int Snap(int gap) => gap < SnapDistance ? EdgeGap : gap;
    }

    public (int X, int Y) Position(int width, int height, PixelRect area) => (
        Clamp(FromRight ? area.Right - GapX - width : area.Left + GapX, area.Left, area.Right - width),
        Clamp(FromBottom ? area.Bottom - GapY - height : area.Top + GapY, area.Top, area.Bottom - height));

    /// <summary>Top-left for a panel that opens next to the strip: above it in the lower half of the screen, below it otherwise.</summary>
    public static (int X, int Y) Beside(PixelRect strip, int width, int height, PixelRect area) => (
        Clamp(strip.CenterX - width / 2, area.Left + EdgeGap, area.Right - EdgeGap - width),
        Clamp(strip.CenterY > area.CenterY ? strip.Top - EdgeGap - height : strip.Bottom + EdgeGap,
            area.Top + EdgeGap, area.Bottom - EdgeGap - height));

    private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(value, max));
}
