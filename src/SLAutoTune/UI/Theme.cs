using SLAutoTune.Core.Util;

namespace SLAutoTune.UI;

/// <summary>
/// The 24-bit colours behind the console's semantic colours, and the brand gradient (cyan to violet). Consoles
/// without 24-bit colour get the 16 console colours instead (see <see cref="ConsoleUi"/>).
/// </summary>
public static class Theme
{
    public static readonly Rgb Cyan = Rgb.Of(0x38D9F5);
    public static readonly Rgb Periwinkle = Rgb.Of(0x7C8CFF);
    public static readonly Rgb Violet = Rgb.Of(0xC084FC);
    /// <summary>Text drawn on a coloured chip.</summary>
    public static readonly Rgb Ink = Rgb.Of(0x0B1016);
    /// <summary>Empty part of a bar, quiet rules.</summary>
    public static readonly Rgb Track = Rgb.Of(0x334050);

    /// <summary>Stops of the brand gradient.</summary>
    public static readonly Rgb[] Brand = { Cyan, Periwinkle, Violet };

    /// <summary>The colour <paramref name="t"/> (0...1) of the way along the brand gradient.</summary>
    public static Rgb BrandAt(double t) => Rgb.Along(Brand, t);

    /// <summary>The 24-bit colour shown for a semantic console colour.</summary>
    public static Rgb Of(ConsoleColor c) => c switch
    {
        ConsoleColor.Cyan => Cyan,                       // accent
        ConsoleColor.DarkCyan => Rgb.Of(0x3E8FB0),       // accent, dim (borders)
        ConsoleColor.White => Rgb.Of(0xF4F7FB),          // strong
        ConsoleColor.Gray => Rgb.Of(0xC3CCD8),           // text
        ConsoleColor.DarkGray => Rgb.Of(0x6E7A8A),       // dim
        ConsoleColor.Green => Rgb.Of(0x4ADE80),          // good
        ConsoleColor.Red => Rgb.Of(0xFF6B6B),            // bad
        ConsoleColor.Yellow => Rgb.Of(0xFFC857),         // neutral
        ConsoleColor.Magenta => Rgb.Of(0xC792EA),        // prompt
        ConsoleColor.DarkYellow => Rgb.Of(0xD9A441),
        ConsoleColor.Blue => Rgb.Of(0x6CA0FF),
        ConsoleColor.DarkBlue => Rgb.Of(0x3B5BDB),
        ConsoleColor.DarkGreen => Rgb.Of(0x2F9E5B),
        ConsoleColor.DarkRed => Rgb.Of(0xC8453A),
        ConsoleColor.DarkMagenta => Rgb.Of(0x9D4EDD),
        ConsoleColor.Black => Rgb.Of(0x101418),
        _ => Rgb.Of(0xC3CCD8),
    };

    /// <summary><paramref name="c"/> darker (factor 0...1), for borders and shadows.</summary>
    public static Rgb Shade(Rgb c, double factor) => new((byte)(c.R * factor), (byte)(c.G * factor), (byte)(c.B * factor));
}
