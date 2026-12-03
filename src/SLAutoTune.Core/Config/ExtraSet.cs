using System.Text.RegularExpressions;

namespace SLAutoTune.Core.Config;

/// <summary>One boot.config assignment. <see cref="Value"/> null means "the key must be absent".</summary>
public readonly record struct KeySetting(string Key, string? Value)
{
    public override string ToString() => Value == null ? $"{Key} (absent)" : $"{Key}={Value}";
}

/// <summary>
/// Canonical text form of a set of boot.config assignments: <c>key=value</c> or <c>key!</c> (key must be absent),
/// keys lower-cased (Unity matches them case-insensitively), sorted ordinally and joined with ';'.
/// Stored as a string in <see cref="TuneConfig.Extras"/> so configs keep value equality and a stable hash.
/// </summary>
public static partial class ExtraSet
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex KeyRx();

    private static readonly char[] BadValueChars = { ';', '=', '\r', '\n', '\0' };

    public static bool IsValidKey(string key) => key.Length is > 0 and <= 120 && KeyRx().IsMatch(key);

    public static bool IsValidValue(string value)
        => value.Length is > 0 and <= 200 && value.IndexOfAny(BadValueChars) < 0 && value.Trim() == value;

    public static string NormalizeKey(string key) => key.Trim().ToLowerInvariant();

    public static IReadOnlyList<KeySetting> Parse(string? extras)
    {
        var list = new List<KeySetting>();
        if (string.IsNullOrEmpty(extras)) return list;
        foreach (var part in extras.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.EndsWith('!'))
            {
                list.Add(new KeySetting(part[..^1], null));
                continue;
            }
            int eq = part.IndexOf('=');
            if (eq <= 0) throw new FormatException($"invalid extras entry '{part}'");
            list.Add(new KeySetting(part[..eq], part[(eq + 1)..]));
        }
        return list;
    }

    /// <summary>Canonical text of <paramref name="settings"/>; a later setting of the same key wins.</summary>
    public static string Format(IEnumerable<KeySetting> settings)
    {
        var map = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var s in settings)
        {
            var key = NormalizeKey(s.Key);
            if (!IsValidKey(key)) throw new FormatException($"invalid boot.config key '{s.Key}'");
            if (s.Value != null && !IsValidValue(s.Value)) throw new FormatException($"invalid value '{s.Value}' for {key}");
            map[key] = s.Value;
        }
        return string.Join(";", map.Select(kv => kv.Value == null ? kv.Key + "!" : kv.Key + "=" + kv.Value));
    }

    public static string Merge(string? extras, IEnumerable<KeySetting> add) => Format(Parse(extras).Concat(add));

    public static string Without(string? extras, string key)
    {
        key = NormalizeKey(key);
        return Format(Parse(extras).Where(s => s.Key != key));
    }
}
