namespace SLAutoTune.Core.Config;

/// <summary>
/// SCP:SL settings file <c>%APPDATA%\SCP Secret Laboratory\registry.txt</c>: lines <c>KEY::-%(|::VALUE</c>.
/// The game rewrites this file on exit, so it may only be edited while the client is closed.
/// Always written as UTF-8 without BOM.
/// </summary>
public sealed class RegistryTxtDocument
{
    public const string Separator = "::-%(|::";

    private readonly TextLines _lines;

    private RegistryTxtDocument(TextLines lines) => _lines = lines;

    public static RegistryTxtDocument Parse(byte[] bytes) => new(TextLines.Parse(bytes));

    public static RegistryTxtDocument Empty() => new(TextLines.Parse(Array.Empty<byte>()));

    /// <summary>Serializes without BOM, as the game expects.</summary>
    public byte[] ToBytes() => _lines.ToBytes(withBom: false);

    private static bool TrySplit(string line, out string key, out string value)
    {
        int idx = line.IndexOf(Separator, StringComparison.Ordinal);
        if (idx <= 0)
        {
            key = value = "";
            return false;
        }
        key = line[..idx];
        value = line[(idx + Separator.Length)..];
        return true;
    }

    public IEnumerable<KeyValuePair<string, string>> Entries
    {
        get
        {
            foreach (var l in _lines.Lines)
                if (TrySplit(l.Text, out var k, out var v))
                    yield return new(k, v);
        }
    }

    public string? Get(string key)
    {
        foreach (var l in _lines.Lines)
            if (TrySplit(l.Text, out var k, out var v) && k == key)
                return v;
        return null;
    }

    public bool Set(string key, string value)
    {
        foreach (var l in _lines.Lines)
        {
            if (TrySplit(l.Text, out var k, out var v) && k == key)
            {
                if (v == value) return false;
                l.Text = key + Separator + value;
                return true;
            }
        }
        _lines.AppendLine(key + Separator + value);
        return true;
    }

    public bool Remove(string key)
    {
        for (int i = 0; i < _lines.Lines.Count; i++)
        {
            if (TrySplit(_lines.Lines[i].Text, out var k, out _) && k == key)
            {
                bool wasLast = i == _lines.Lines.Count - 1;
                string eol = _lines.Lines[i].Eol;
                _lines.Lines.RemoveAt(i);
                if (wasLast && eol.Length == 0 && _lines.Lines.Count > 0)
                    _lines.Lines[^1].Eol = "";
                return true;
            }
        }
        return false;
    }
}
