namespace SLAutoTune.Core.Config;

/// <summary>
/// Unity <c>boot.config</c>: <c>key=value</c> lines. Edits touch only the keys asked for and keep every
/// other line (including <c>build-guid</c>) byte-for-byte.
/// </summary>
public sealed class BootConfigDocument
{
    private readonly TextLines _lines;

    private BootConfigDocument(TextLines lines) => _lines = lines;

    public static BootConfigDocument Parse(byte[] bytes) => new(TextLines.Parse(bytes));

    public byte[] ToBytes() => _lines.ToBytes();

    /// <summary>
    /// The file without a UTF-8 byte order mark (Notepad adds one). The game reads the mark as part of the first key,
    /// so it never sees the first line's setting: the tool writes boot.config without it.
    /// </summary>
    public byte[] ToBytesForGame() => _lines.ToBytes(withBom: false);

    /// <summary>The file started with a UTF-8 byte order mark.</summary>
    public bool HasBom => _lines.HasBom;

    private static bool TrySplit(string line, out string key, out string value)
    {
        int idx = line.IndexOf('=');
        if (idx <= 0)
        {
            key = value = "";
            return false;
        }
        key = line[..idx].Trim();
        value = line[(idx + 1)..].Trim();
        return key.Length > 0;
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

    public bool Contains(string key) => Get(key) != null;

    /// <summary>Keys are matched case-insensitively, as Unity does.</summary>
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Value of the first occurrence of <paramref name="key"/> (any letter case), or null.</summary>
    public string? Get(string key)
    {
        foreach (var l in _lines.Lines)
            if (TrySplit(l.Text, out var k, out var v) && Same(k, key))
                return v;
        return null;
    }

    /// <summary>
    /// Sets <paramref name="key"/>. The first occurrence (any letter case) is rewritten in place, later duplicates are
    /// removed, and a missing key is appended. Returns true if the document changed.
    /// </summary>
    public bool Set(string key, string value)
    {
        bool changed = false;
        bool found = false;
        for (int i = 0; i < _lines.Lines.Count; i++)
        {
            var l = _lines.Lines[i];
            if (!TrySplit(l.Text, out var k, out var v) || !Same(k, key))
                continue;
            if (!found)
            {
                found = true;
                // Only rewrite if the value differs, so an unchanged line keeps its exact bytes.
                if (v != value)
                {
                    l.Text = $"{key}={value}";
                    changed = true;
                }
            }
            else
            {
                RemoveAt(i);
                i--;
                changed = true;
            }
        }
        if (!found)
        {
            _lines.AppendLine($"{key}={value}");
            changed = true;
        }
        return changed;
    }

    /// <summary>Removes every occurrence of <paramref name="key"/>. Returns true if anything was removed.</summary>
    public bool Remove(string key)
    {
        bool removed = false;
        for (int i = 0; i < _lines.Lines.Count; i++)
        {
            if (TrySplit(_lines.Lines[i].Text, out var k, out _) && Same(k, key))
            {
                RemoveAt(i);
                i--;
                removed = true;
            }
        }
        return removed;
    }

    /// <summary>Removes every key matching <paramref name="predicate"/>; returns the removed keys.</summary>
    public List<string> RemoveWhere(Func<string, bool> predicate)
    {
        var removed = new List<string>();
        for (int i = 0; i < _lines.Lines.Count; i++)
        {
            if (TrySplit(_lines.Lines[i].Text, out var k, out _) && predicate(k))
            {
                removed.Add(k);
                RemoveAt(i);
                i--;
            }
        }
        return removed;
    }

    private void RemoveAt(int i)
    {
        var lines = _lines.Lines;
        bool wasLast = i == lines.Count - 1;
        string eol = lines[i].Eol;
        lines.RemoveAt(i);
        // If we removed the last line and it had no newline, the new last line must lose its newline too,
        // so the file keeps its "no trailing newline" convention.
        if (wasLast && eol.Length == 0 && lines.Count > 0)
            lines[^1].Eol = "";
    }

    public string? BuildGuid => Get("build-guid");
}
