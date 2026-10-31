using System.Globalization;

namespace RealTimeTrans.Models;

/// <summary>
/// Text colors stored as #RRGGBB, with contrast checks so a chosen color can be flagged before
/// it turns out unreadable.
/// </summary>
public static class TextColor
{
    public const string Default = "#FFFFFF";

    /// <summary>Below this, text is hard to read. WCAG uses 3:1 as the floor for large text.</summary>
    public const double MinReadableContrast = 3.0;

    /// <summary>
    /// Pale on purpose: each stays readable on the default black background, even as the slightly
    /// transparent original text. Colored backgrounds lower the contrast, which the settings page flags.
    /// </summary>
    public static readonly string[] Presets =
    {
        "#FFFFFF", "#FFF176", "#FFCC80", "#F8BBD0", "#E1BEE7", "#BBDEFB", "#B2EBF2", "#C8E6C9",
    };

    /// <summary>Accepts #RRGGBB or #RGB, with or without the #, and returns the #RRGGBB form.</summary>
    public static bool TryNormalize(string? text, out string hex)
    {
        hex = Default;
        var digits = text?.Trim().TrimStart('#') ?? string.Empty;
        if (digits.Length == 3)
            digits = string.Concat(digits.Select(c => new string(c, 2)));

        if (digits.Length != 6 || !digits.All(char.IsAsciiHexDigit))
            return false;

        hex = "#" + digits.ToUpperInvariant();
        return true;
    }

    /// <summary>Parses a stored color, falling back to white if the config holds something invalid.</summary>
    public static (byte R, byte G, byte B) ToRgb(string? text)
    {
        TryNormalize(text, out var hex);
        return (Channel(hex, 1), Channel(hex, 3), Channel(hex, 5));

        static byte Channel(string value, int start) =>
            byte.Parse(value.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Contrast of text against its background box, on whichever is worse of a white and a black page,
    /// since the box is translucent and the page behind it can be anything.
    /// </summary>
    public static double WorstContrast(string text, double textAlpha, string background, double backgroundAlpha, double windowOpacity)
    {
        return Math.Min(ContrastOverPage(255), ContrastOverPage(0));

        double ContrastOverPage(byte page)
        {
            var box = Blend(ToRgb(background), backgroundAlpha * windowOpacity, (page, page, page));
            var glyph = Blend(ToRgb(text), textAlpha * windowOpacity, box);
            var (lighter, darker) = (Math.Max(Luminance(glyph), Luminance(box)), Math.Min(Luminance(glyph), Luminance(box)));
            return (lighter + 0.05) / (darker + 0.05);
        }
    }

    private static (double R, double G, double B) Blend((byte R, byte G, byte B) top, double alpha, (double R, double G, double B) under) =>
        (top.R * alpha + under.R * (1 - alpha),
         top.G * alpha + under.G * (1 - alpha),
         top.B * alpha + under.B * (1 - alpha));

    private static (double R, double G, double B) Blend((byte R, byte G, byte B) top, double alpha, (byte R, byte G, byte B) under) =>
        Blend(top, alpha, ((double)under.R, (double)under.G, (double)under.B));

    private static double Luminance((double R, double G, double B) color)
    {
        return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

        static double Linear(double channel)
        {
            var value = channel / 255;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
    }
}
