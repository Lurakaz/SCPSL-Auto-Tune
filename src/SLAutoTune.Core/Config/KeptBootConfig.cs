using System.Text.RegularExpressions;

namespace SLAutoTune.Core.Config;

/// <summary>A boot.config line that Keep boot.config holds: the key and its value (null: the key must be absent).</summary>
public sealed record BootLine(string Key, string? Value);

/// <summary>
/// Keep boot.config: the tuned lines of boot.config (the keys SCPSL Auto-Tune manages), which Game priority's background
/// task sets again when a game update or Steam's file check puts the original file back. Every other line is left as
/// the game ships it (its build-guid included).
/// </summary>
public static partial class KeptBootConfig
{
    /// <summary>The keys kept: those SCPSL Auto-Tune tunes, and the dead lines it removes.</summary>
    public static IReadOnlyList<string> Keys =>
        ManagedKeys.All.Concat(ExtraParameters.OwnedKeys).Concat(ManagedKeys.InertRemoved.Select(x => x.Key))
                       .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The lines to keep from a tuned file as it is now (absent keys stay absent).</summary>
    public static List<BootLine> FromDocument(BootConfigDocument doc)
        => Keys.Select(k => new BootLine(k, doc.Get(k))).ToList();

    /// <summary>Sets <paramref name="lines"/> in <paramref name="doc"/>; "key: before -> after" for each change.</summary>
    public static List<string> Apply(BootConfigDocument doc, IEnumerable<BootLine> lines)
    {
        var changes = new List<string>();
        foreach (var l in lines)
        {
            string? before = doc.Get(l.Key);
            if (l.Value == null)
            {
                if (before != null && doc.Remove(l.Key)) changes.Add($"{l.Key}: {before} -> (removed)");
            }
            else if (doc.Set(l.Key, l.Value))
            {
                changes.Add($"{l.Key}: {before ?? "(absent)"} -> {l.Value}");
            }
        }
        return changes;
    }

    /// <summary><paramref name="lines"/> with <paramref name="key"/> set to <paramref name="value"/> (null: absent).</summary>
    public static List<BootLine> WithLine(IEnumerable<BootLine> lines, string key, string? value)
    {
        var list = lines.Where(l => !l.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        list.Add(new BootLine(key, value));
        return list;
    }

    /// <summary>A value that can stand in boot.config (letters, digits, "_", ".", "-").</summary>
    public static bool IsSafeValue(string value) => SafeValue().IsMatch(value);

    /// <summary>Why <paramref name="lines"/> cannot be kept (a key that is not one of <see cref="Keys"/>, a value with odd characters), or null.</summary>
    public static string? Problem(IReadOnlyList<BootLine> lines)
    {
        var keys = new HashSet<string>(Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines)
        {
            if (!keys.Contains(l.Key)) return $"'{l.Key}' is not a key SCPSL Auto-Tune keeps";
            if (l.Value != null && !SafeValue().IsMatch(l.Value)) return $"the value of {l.Key} has characters a boot.config value does not";
        }
        return null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$")]
    private static partial Regex SafeValue();
}
