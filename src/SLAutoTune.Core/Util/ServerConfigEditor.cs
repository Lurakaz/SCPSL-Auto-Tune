using SLAutoTune.Core.Config;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Edits <c>config_gameplay.txt</c> of the benchmark server port (YAML-like <c>key: value</c> lines).
/// Only touches the requested keys; everything else stays byte-for-byte.
/// </summary>
public static class ServerConfigEditor
{
    public const int BenchMapSeed = 1922612460;

    public static readonly (string Key, string Value)[] BenchSettings =
    {
        ("idle_mode_enabled", "false"),
        ("map_seed", BenchMapSeed.ToString(System.Globalization.CultureInfo.InvariantCulture)),
    };

    public static string? Get(byte[] bytes, string key)
    {
        var lines = TextLines.Parse(bytes);
        foreach (var l in lines.Lines)
            if (TryKey(l.Text, out var k, out var v) && k == key) return v;
        return null;
    }

    private static bool TryKey(string text, out string key, out string value)
    {
        key = value = "";
        string t = text.TrimStart();
        if (t.Length == 0 || t[0] == '#' || t[0] == '-') return false;
        int c = t.IndexOf(':');
        if (c <= 0) return false;
        key = t[..c].Trim();
        value = t[(c + 1)..].Trim();
        return key.Length > 0 && !key.Contains(' ');
    }

    /// <summary>Sets the keys; returns new bytes and whether anything changed.</summary>
    public static (byte[] Bytes, bool Changed) Apply(byte[] bytes, IEnumerable<(string Key, string Value)> settings)
    {
        var doc = TextLines.Parse(bytes);
        bool changed = false;
        foreach (var (key, value) in settings)
        {
            bool found = false;
            foreach (var l in doc.Lines)
            {
                if (!TryKey(l.Text, out var k, out var v) || k != key) continue;
                found = true;
                if (v != value)
                {
                    string indent = l.Text[..(l.Text.Length - l.Text.TrimStart().Length)];
                    l.Text = $"{indent}{key}: {value}";
                    changed = true;
                }
                break;
            }
            if (!found)
            {
                doc.AppendLine($"{key}: {value}");
                changed = true;
            }
        }
        return (doc.ToBytes(), changed);
    }

    public static bool IsBenchReady(byte[] bytes)
        => BenchSettings.All(s => string.Equals(Get(bytes, s.Key), s.Value, StringComparison.OrdinalIgnoreCase));
}
