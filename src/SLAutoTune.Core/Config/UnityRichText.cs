using System.Text;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Core.Config;

public enum BuildNameStyle
{
    /// <summary>No colour tag: the game's default text colour.</summary>
    Plain,
    /// <summary>One colour.</summary>
    Solid,
    /// <summary>Each letter a step from the first colour to the second.</summary>
    Gradient,
    /// <summary>Each letter a step through the colour wheel.</summary>
    Rainbow,
}

/// <summary>A build name as the user designed it (kept so it can be shown and applied again after a game update).</summary>
public sealed record BuildNameDesign
{
    public string Name { get; init; } = "";
    public BuildNameStyle Style { get; init; }
    public string Color1 { get; init; } = "";
    public string Color2 { get; init; } = "";
    public bool Bold { get; init; }
    public bool Italic { get; init; }
}

/// <summary>
/// Unity rich text for the build-guid line. SCP:SL shows that value as the "Build:" line of its debug info panel
/// (a Unity UI Text) and in the console's buildinfo output. The tool writes colours as hex (#rrggbb): the named
/// colours differ between Unity UI Text and TextMeshPro (TextMeshPro knows ten names, some with other values), hex
/// looks the same in both. Tags are always closed in reverse order, because Unity UI Text shows an unbalanced tag
/// as plain text.
/// </summary>
public static class UnityRichText
{
    public const int MaxNameLength = 48;

    /// <summary>The named colours of Unity rich text (Unity manual, "Rich Text"), with their values.</summary>
    public static readonly IReadOnlyList<(string Name, Rgb Color)> NamedColors = new (string, Rgb)[]
    {
        ("aqua", Rgb.Of(0x00FFFF)), ("black", Rgb.Of(0x000000)), ("blue", Rgb.Of(0x0000FF)), ("brown", Rgb.Of(0xA52A2A)),
        ("cyan", Rgb.Of(0x00FFFF)), ("darkblue", Rgb.Of(0x0000A0)), ("fuchsia", Rgb.Of(0xFF00FF)), ("green", Rgb.Of(0x008000)),
        ("grey", Rgb.Of(0x808080)), ("lightblue", Rgb.Of(0xADD8E6)), ("lime", Rgb.Of(0x00FF00)), ("magenta", Rgb.Of(0xFF00FF)),
        ("maroon", Rgb.Of(0x800000)), ("navy", Rgb.Of(0x000080)), ("olive", Rgb.Of(0x808000)), ("orange", Rgb.Of(0xFFA500)),
        ("purple", Rgb.Of(0x800080)), ("red", Rgb.Of(0xFF0000)), ("silver", Rgb.Of(0xC0C0C0)), ("teal", Rgb.Of(0x008080)),
        ("white", Rgb.Of(0xFFFFFF)), ("yellow", Rgb.Of(0xFFFF00)),
    };

    /// <summary>A colour from a Unity colour name ("red", "gray" for grey) or hex ("#ff8800", "#f80", "ff8800").</summary>
    public static bool TryColor(string? input, out Rgb color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(input)) return false;
        string s = input.Trim().Trim('"').ToLowerInvariant();
        if (s == "gray") s = "grey";
        foreach (var (name, c) in NamedColors)
            if (name == s) { color = c; return true; }
        return Rgb.TryParse(s, out color);
    }

    /// <summary>The Unity name of <paramref name="c"/>, or null if it is not a named colour.</summary>
    public static string? NameOf(Rgb c)
    {
        foreach (var (name, v) in NamedColors)
            if (v == c && name is not ("cyan" or "magenta")) return name;
        return null;
    }

    /// <summary>Why <paramref name="name"/> can't be a build name, or null if it can (trim it first).</summary>
    public static string? NameError(string name)
    {
        if (name.Length == 0) return "type at least one character";
        if (name.Length > MaxNameLength) return $"at most {MaxNameLength} characters (this is {name.Length})";
        if (name.IndexOfAny(new[] { '<', '>' }) >= 0) return "'<' and '>' are not allowed: Unity would read them as a rich-text tag";
        if (name.Any(char.IsSurrogate)) return "emoji and other symbols outside the basic character set don't show in the game's font";
        if (name.Any(char.IsControl)) return "no line breaks, tabs or other control characters";
        if (name != name.Trim()) return "no spaces at the start or end (the game drops them)";
        return null;
    }

    /// <summary>The build-guid value for <paramref name="d"/>: the name with balanced tags, colours as hex.</summary>
    public static string Compose(BuildNameDesign d)
    {
        var colors = LetterColors(d);
        var sb = new StringBuilder();
        if (d.Bold) sb.Append("<b>");
        if (d.Italic) sb.Append("<i>");
        if (colors == null)
        {
            sb.Append(d.Name);
        }
        else
        {
            // One tag per run of letters with the same colour; spaces join the run they sit in.
            int i = 0;
            while (i < d.Name.Length)
            {
                var c = colors[i];
                int j = i + 1;
                while (j < d.Name.Length && (colors[j] == c || char.IsWhiteSpace(d.Name[j]))) j++;
                // Trailing spaces of a run belong to the next run (they have no colour of their own).
                int end = j;
                while (end > i + 1 && char.IsWhiteSpace(d.Name[end - 1]) && end < d.Name.Length) end--;
                sb.Append("<color=").Append(c.Hex).Append('>').Append(d.Name, i, end - i).Append("</color>");
                i = end;
            }
        }
        if (d.Italic) sb.Append("</i>");
        if (d.Bold) sb.Append("</b>");
        return sb.ToString();
    }

    /// <summary>The colour of each character of the name (spaces take the colour of the next letter), or null for Plain.</summary>
    public static Rgb[]? LetterColors(BuildNameDesign d)
    {
        int n = d.Name.Length;
        if (n == 0 || d.Style == BuildNameStyle.Plain) return null;
        TryColor(d.Color1, out var c1);
        TryColor(d.Color2.Length > 0 ? d.Color2 : d.Color1, out var c2);
        var letters = Enumerable.Range(0, n).Where(k => !char.IsWhiteSpace(d.Name[k])).ToList();
        var result = new Rgb[n];
        for (int k = 0; k < letters.Count; k++)
        {
            double t = letters.Count == 1 ? 0 : (double)k / (letters.Count - 1);
            result[letters[k]] = d.Style switch
            {
                BuildNameStyle.Gradient => c1.Lerp(c2, t),
                // Red to violet, bright but not neon: readable on the game's dark panel.
                BuildNameStyle.Rainbow => Rgb.FromHsv(300 * t, 0.75, 1.0),
                _ => c1,
            };
        }
        // Spaces: colour of the next letter (or the last one), so they never split a run needlessly.
        Rgb next = letters.Count > 0 ? result[letters[^1]] : default;
        for (int k = n - 1; k >= 0; k--)
        {
            if (char.IsWhiteSpace(d.Name[k])) result[k] = next;
            else next = result[k];
        }
        return result;
    }

    /// <summary>A piece of text with the style the game draws it in (for the console preview).</summary>
    public sealed record Segment(string Text, Rgb? Color, bool Bold, bool Italic);

    /// <summary>
    /// The value split into styled segments, reading the tags Unity UI Text understands (b, i, size and color with a
    /// name or #rrggbb[aa]). Anything else, and a tag that never closes, stays visible text, as in the game.
    /// </summary>
    public static List<Segment> Parse(string value)
    {
        var segs = new List<Segment>();
        var colors = new Stack<Rgb>();
        int bold = 0, italic = 0, size = 0;
        var text = new StringBuilder();
        void Flush()
        {
            if (text.Length == 0) return;
            segs.Add(new Segment(text.ToString(), colors.Count > 0 ? colors.Peek() : null, bold > 0, italic > 0));
            text.Clear();
        }
        int i = 0;
        while (i < value.Length)
        {
            if (value[i] == '<')
            {
                int close = value.IndexOf('>', i + 1);
                if (close > i)
                {
                    string tag = value[(i + 1)..close];
                    string lower = tag.ToLowerInvariant();
                    bool handled = true;
                    if (lower == "b" && HasClose(value, close, "b")) { Flush(); bold++; }
                    else if (lower == "/b" && bold > 0) { Flush(); bold--; }
                    else if (lower == "i" && HasClose(value, close, "i")) { Flush(); italic++; }
                    else if (lower == "/i" && italic > 0) { Flush(); italic--; }
                    else if (lower.StartsWith("size=", StringComparison.Ordinal) && HasClose(value, close, "size")) { Flush(); size++; }
                    else if (lower == "/size" && size > 0) { Flush(); size--; }
                    else if (lower.StartsWith("color=", StringComparison.Ordinal) && TryColor(tag[6..], out var c) && HasClose(value, close, "color"))
                    {
                        Flush();
                        colors.Push(c);
                    }
                    else if (lower == "/color" && colors.Count > 0) { Flush(); colors.Pop(); }
                    else handled = false;
                    if (handled) { i = close + 1; continue; }
                }
            }
            text.Append(value[i]);
            i++;
        }
        Flush();
        return segs;
    }

    private static bool HasClose(string value, int after, string tag)
        => value.IndexOf("</" + tag + ">", after, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>The text the game shows, without tags.</summary>
    public static string PlainText(string value) => string.Concat(Parse(value).Select(s => s.Text));

    /// <summary>True for a Unity build GUID: 32 hexadecimal digits.</summary>
    public static bool LooksLikeGuid(string? value) => value is { Length: 32 } && value.All(Uri.IsHexDigit);
}
