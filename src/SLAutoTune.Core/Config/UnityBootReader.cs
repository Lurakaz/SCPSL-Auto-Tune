using System.Text;

namespace SLAutoTune.Core.Config;

/// <summary>
/// Reads boot.config the way the game does. Taken from the parser in SCP:SL's UnityPlayer.dll (Unity 6000.0.43f1):
/// whitespace and blank lines are skipped; a key runs to '=' or the end of the line, a value from the first '=' to
/// the end of the line ('=', '#' and '&lt;' are ordinary characters there; there are no comments); spaces and tabs
/// around both are trimmed; keys match case-insensitively and the first occurrence wins.
/// One quirk matters: a line with no '=' and a plain LF line ending takes the NEXT line as its value, so the game
/// never sees that next line's key. <see cref="BootConfigDocument"/> reads such a file differently, so the tool
/// checks what it writes with this reader.
/// </summary>
public static class UnityBootReader
{
    /// <summary>One key/value pair as the game reads it. <see cref="Line"/>: 1-based line of the key.</summary>
    public sealed record Entry(string Key, string Value, int Line, bool HasEquals);

    public static List<Entry> Parse(byte[] bytes)
    {
        var lineOf = LineIndex(bytes);
        var list = new List<Entry>();
        int n = bytes.Length;
        int i = 0;
        // A UTF-8 byte order mark is not skipped by the game: it becomes part of the first key, as here.
        while (i < n && bytes[i] != 0)
        {
            byte c = bytes[i];
            if (c == (byte)' ' || (c >= 9 && c <= 13)) { i++; continue; }
            int ks = i, ke = i;
            while (i < n && bytes[i] != 0 && !(bytes[i] >= 10 && bytes[i] <= 13) && bytes[i] != (byte)'=')
            {
                if (bytes[i] != (byte)' ' && bytes[i] != (byte)'\t') ke = i + 1;
                i++;
            }
            if (i >= n || bytes[i] == 0)
            {
                if (ke > ks) list.Add(new Entry(Decode(bytes, ks, ke), "", lineOf(ks), false));
                break;
            }
            bool eq = bytes[i] == (byte)'=';
            i++;    // the '=' - or, without one, the line break
            while (i < n && (bytes[i] == (byte)' ' || bytes[i] == (byte)'\t')) i++;
            int vs = i, ve = i;
            while (i < n && bytes[i] != 0 && !(bytes[i] >= 10 && bytes[i] <= 13))
            {
                if (bytes[i] != (byte)' ' && bytes[i] != (byte)'\t') ve = i + 1;
                i++;
            }
            if (i < n && bytes[i] != 0) i++;
            list.Add(new Entry(Decode(bytes, ks, ke), Decode(bytes, vs, ve), lineOf(ks), eq));
        }
        return list;
    }

    /// <summary>Every key the game sees with its value (the first occurrence; keys case-insensitive).</summary>
    public static Dictionary<string, string> Read(byte[] bytes)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Parse(bytes))
            map.TryAdd(e.Key, e.Value);
        return map;
    }

    /// <summary>The value the game reads for <paramref name="key"/>, or null.</summary>
    public static string? Get(byte[] bytes, string key) => Read(bytes).TryGetValue(key, out var v) ? v : null;

    /// <summary>A line without '=' that hides the next line from the game.</summary>
    public sealed record Swallow(int Line, string Text, int HiddenLine, string Hidden);

    /// <summary>Lines without '=' whose following line the game reads as their value (that line's key is lost).</summary>
    public static List<Swallow> Swallowing(byte[] bytes)
    {
        var lines = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new List<Swallow>();
        foreach (var e in Parse(bytes))
        {
            if (e.HasEquals || e.Value.Length == 0) continue;
            // The value is the next non-blank line: find where it starts.
            int hidden = e.Line;
            while (hidden < lines.Length && lines[hidden].Trim().Length == 0) hidden++;
            if (hidden >= lines.Length || lines[hidden].Trim(' ', '\t') != e.Value) hidden = e.Line;
            result.Add(new Swallow(e.Line, e.Key, hidden + 1, e.Value));
        }
        return result;
    }

    /// <summary>
    /// Keys whose value the game would read differently from <paramref name="expected"/> (key, expected, what the game
    /// reads or null when it doesn't see the key).
    /// </summary>
    public static List<(string Key, string Expected, string? Actual)> Mismatches(byte[] bytes, IEnumerable<KeyValuePair<string, string>> expected)
    {
        var read = Read(bytes);
        var list = new List<(string, string, string?)>();
        foreach (var (k, v) in expected)
        {
            read.TryGetValue(k, out var actual);
            if (actual != v.Trim(' ', '\t')) list.Add((k, v, actual));
        }
        return list;
    }

    /// <summary>True if the file starts with a UTF-8 byte order mark: the game then misses the first line's key.</summary>
    public static bool HasBom(byte[] bytes) => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    /// <summary>
    /// Null when the game reads the file the way the tool does; else what is wrong: a line without '=' that hides
    /// the next line (and its setting) from the game. (A byte order mark is fixed by every write of the tool.)
    /// </summary>
    public static string? Problem(byte[] bytes)
    {
        var sw = Swallowing(bytes);
        if (sw.Count == 0) return null;
        var s0 = sw[0];
        return $"boot.config line {s0.Line} (\"{Cut(s0.Text)}\") has no '=', so the game reads line {s0.HiddenLine} " +
               $"(\"{Cut(s0.Hidden)}\") as its value and never sees that setting. Delete line {s0.Line} " +
               "(or let Steam verify the game files), then start again.";
    }

    private static string Cut(string s) => s.Length <= 40 ? s : s[..37] + "...";

    private static string Decode(byte[] b, int start, int end) => end <= start ? "" : Encoding.UTF8.GetString(b, start, end - start);

    /// <summary>Byte offset to 1-based line number (CRLF, LF and lone CR each end a line).</summary>
    private static Func<int, int> LineIndex(byte[] b)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < b.Length; i++)
        {
            if (b[i] == (byte)'\r')
            {
                if (i + 1 < b.Length && b[i + 1] == (byte)'\n') i++;
                starts.Add(i + 1);
            }
            else if (b[i] == (byte)'\n') starts.Add(i + 1);
        }
        return off =>
        {
            int k = starts.BinarySearch(off);
            return (k >= 0 ? k : ~k - 1) + 1;
        };
    }
}
