using System.Globalization;

namespace SLAutoTune.Core.Util;

/// <summary>A 24-bit sRGB colour: the console theme and Unity rich-text colours.</summary>
public readonly record struct Rgb(byte R, byte G, byte B)
{
    /// <summary>From 0xRRGGBB.</summary>
    public static Rgb Of(int rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>Parses "#rgb", "#rrggbb" or "#rrggbbaa" (the "#" is optional; alpha is read past and ignored).</summary>
    public static bool TryParse(string? text, out Rgb color)
    {
        color = default;
        if (text == null) return false;
        var s = text.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 3 && s.All(Uri.IsHexDigit)) s = new string(new[] { s[0], s[0], s[1], s[1], s[2], s[2] });
        if ((s.Length != 6 && s.Length != 8) || !s.All(Uri.IsHexDigit)) return false;
        color = new Rgb(Hex2(s, 0), Hex2(s, 2), Hex2(s, 4));
        return true;
    }

    private static byte Hex2(string s, int at) => byte.Parse(s.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>"#rrggbb", lower case (the form Unity's rich text and the HTML report take).</summary>
    public string Hex => string.Create(CultureInfo.InvariantCulture, $"#{R:x2}{G:x2}{B:x2}");

    public override string ToString() => Hex;

    /// <summary>The colour <paramref name="t"/> of the way (0...1) to <paramref name="to"/>.</summary>
    public Rgb Lerp(Rgb to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return new Rgb(Mix(R, to.R, t), Mix(G, to.G, t), Mix(B, to.B, t));
    }

    private static byte Mix(byte a, byte b, double t) => (byte)Math.Round(a + (b - a) * t);

    /// <summary>A point along a gradient through several colours (0 = first, 1 = last).</summary>
    public static Rgb Along(IReadOnlyList<Rgb> stops, double t)
    {
        if (stops.Count == 0) return default;
        if (stops.Count == 1) return stops[0];
        t = Math.Clamp(t, 0, 1) * (stops.Count - 1);
        int i = Math.Min((int)t, stops.Count - 2);
        return stops[i].Lerp(stops[i + 1], t - i);
    }

    /// <summary>From hue (degrees), saturation and value (0...1).</summary>
    public static Rgb FromHsv(double hue, double saturation, double value)
    {
        hue = ((hue % 360) + 360) % 360;
        double c = value * saturation;
        double x = c * (1 - Math.Abs(hue / 60 % 2 - 1));
        double m = value - c;
        var (r, g, b) = hue switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return new Rgb(To255(r + m), To255(g + m), To255(b + m));
    }

    private static byte To255(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);

    /// <summary>Perceived brightness 0...1 (Rec. 709 weights on sRGB values; good enough to pick readable text).</summary>
    public double Brightness => (0.2126 * R + 0.7152 * G + 0.0722 * B) / 255.0;

    /// <summary>The Windows console's default 16 colours (the "Campbell" scheme), in <see cref="ConsoleColor"/> order.</summary>
    private static readonly Rgb[] Console16 =
    {
        Of(0x0C0C0C), Of(0x0037DA), Of(0x13A10E), Of(0x3A96DD), Of(0xC50F1F), Of(0x881798), Of(0xC19C00), Of(0xCCCCCC),
        Of(0x767676), Of(0x3B78FF), Of(0x16C60C), Of(0x61D6D6), Of(0xE74856), Of(0xB4009E), Of(0xF9F1A5), Of(0xF2F2F2),
    };

    /// <summary>The closest of the 16 console colours, for consoles without 24-bit colour.</summary>
    public ConsoleColor Nearest()
    {
        int best = 0;
        double bestD = double.MaxValue;
        for (int i = 0; i < Console16.Length; i++)
        {
            var c = Console16[i];
            // Weighted distance ("redmean"): closer to how different two colours look than plain RGB distance.
            double rm = (R + c.R) / 2.0, dr = R - c.R, dg = G - c.G, db = B - c.B;
            double d = (2 + rm / 256) * dr * dr + 4 * dg * dg + (2 + (255 - rm) / 256) * db * db;
            if (d < bestD) { bestD = d; best = i; }
        }
        return (ConsoleColor)best;
    }
}
