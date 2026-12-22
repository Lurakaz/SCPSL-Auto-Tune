namespace SLAutoTune.UI;

/// <summary>
/// The characters the console UI draws with. The Unicode set uses only box-drawing, block and shape characters that
/// the Windows console fonts (Consolas, Lucida Console, Cascadia) all contain; the ASCII set is the fallback.
/// </summary>
public sealed record Glyphs
{
    public required string H { get; init; }
    public required string V { get; init; }
    public required string TL { get; init; }
    public required string TR { get; init; }
    public required string BL { get; init; }
    public required string BR { get; init; }
    public required string LT { get; init; }
    public required string RT { get; init; }
    public required string TT { get; init; }
    public required string BT { get; init; }
    public required string X { get; init; }
    public required string DH { get; init; }
    public required string DV { get; init; }
    public required string DTL { get; init; }
    public required string DTR { get; init; }
    public required string DBL { get; init; }
    public required string DBR { get; init; }
    public required string Arrow { get; init; }
    public required string Bullet { get; init; }
    public required string Dot { get; init; }
    public required string Up { get; init; }
    public required string Down { get; init; }
    public required string Same { get; init; }
    public required string Ok { get; init; }
    public required string Fail { get; init; }
    public required string Filled { get; init; }
    public required string Hollow { get; init; }
    public required string BarFull { get; init; }
    public required string BarEmpty { get; init; }
    public required string Ellipsis { get; init; }
    public required string To { get; init; }
    /// <summary>A heavy bar before group names ("▌").</summary>
    public required string Block { get; init; }
    public required string PlusMinus { get; init; }
    /// <summary>The interval strip: its empty cells, and a difference beyond its left end.</summary>
    public required string Track { get; init; }
    public required string Left { get; init; }
    public required string[] Logo { get; init; }

    public static readonly Glyphs Fancy = new()
    {
        H = "─", V = "│", TL = "┌", TR = "┐", BL = "└", BR = "┘", LT = "├", RT = "┤", TT = "┬", BT = "┴", X = "┼",
        DH = "═", DV = "║", DTL = "╔", DTR = "╗", DBL = "╚", DBR = "╝",
        Arrow = "►", Bullet = "•", Dot = "·", Up = "▲", Down = "▼", Same = "=", Ok = "√", Fail = "×",
        Filled = "●", Hollow = "○", BarFull = "█", BarEmpty = "░", Ellipsis = "…", To = "→", Block = "▌", PlusMinus = "±", Track = "·", Left = "◄",
        Logo = new[]
        {
            "█▀▀ █▀▀ █▀█ █▀▀ █     █▀█ █ █ ▀█▀ █▀█    ▀█▀ █ █ █▄ █ █▀▀",
            "▀▀█ █   █▀▀ ▀▀█ █     █▀█ █ █  █  █ █ ▀▀  █  █ █ █ ▀█ █▀▀",
            "▀▀▀ ▀▀▀ ▀   ▀▀▀ ▀▀▀   ▀ ▀ ▀▀▀  ▀  ▀▀▀     ▀  ▀▀▀ ▀  ▀ ▀▀▀",
        },
    };

    public static readonly Glyphs Plain = new()
    {
        H = "-", V = "|", TL = "+", TR = "+", BL = "+", BR = "+", LT = "+", RT = "+", TT = "+", BT = "+", X = "+",
        DH = "=", DV = "|", DTL = "+", DTR = "+", DBL = "+", DBR = "+",
        Arrow = ">", Bullet = "*", Dot = "-", Up = "+", Down = "-", Same = "=", Ok = "ok", Fail = "x",
        Filled = "*", Hollow = "o", BarFull = "#", BarEmpty = ".", Ellipsis = "...", To = "->", Block = "|", PlusMinus = "+/-", Track = ".", Left = "<",
        Logo = new[] { "S C P S L   A U T O - T U N E" },
    };
}
