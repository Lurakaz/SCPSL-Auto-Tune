using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SLAutoTune.Core.Config;

/// <summary>
/// The game's video settings in registry.txt, for the game settings test: which keys they are, their names, the
/// difference between two files, and the form a test config carries them in. Keys are
/// <c>&lt;prefix&gt;UserSettings_&lt;type hash&gt;_&lt;member&gt;</c> (see <see cref="GameSettingsKeys"/>) of the enums
/// DisplayVideoSetting, LightingVideoSetting, MiscVideoSetting and PerformanceVideoSetting (namespace
/// UserSettings.VideoSettings, the same in 14.2 and 15.0 apart from the members noted below). The test only ever
/// writes values the game itself wrote, so no value's meaning has to be known.
/// </summary>
public static class GameVideoSettings
{
    /// <summary>One video setting: its registry.txt key, group, enum member, name, and whether the test can measure it.</summary>
    public sealed record Setting(string Key, string Group, int Member, string Name, string Prefix, string? NotTested)
    {
        public bool Testable => NotTested == null;
        public bool IsBool => Prefix == GameSettingsKeys.PrefixBool;
    }

    /// <summary>A setting whose value differs between two files (null: the key is absent, the game's default).</summary>
    public sealed record Change(Setting Setting, string? Before, string? After);

    private const string NoCap = "it caps the frame rate, so every benchmark run switches it off";

    /// <summary>The four enums with their members' names (both game versions: an index a version lacks is never written by it).</summary>
    private static readonly (string Type, string Group, string[] Names)[] Types =
    {
        // 14.2: member 2 is FullscreenMode, 15.0: DisplayMode (the same setting); 15.0 adds MinimizeOnUnfocus.
        ("DisplayVideoSetting", "Display", new[] { "Resolution", "Aspect ratio", "Display mode", "VSync", "FPS limiter", "Graphics API", "Minimize when unfocused" }),
        ("LightingVideoSetting", "Lighting", new[] { "Shadows", "Shadow resolution", "Lights" }),
        // 15.0 adds PickupOutlines.
        ("MiscVideoSetting", "Misc", new[] { "Brightness boost", "Explosion shake", "Head bobbing", "Flashbang dark mode", "Show needles", "SCP-939 vision blur", "Pickup outlines" }),
        // 14.2 has AnimationQuality (member 10); 15.0 removed it.
        ("PerformanceVideoSetting", "Performance", new[] { "Texture resolution", "Anti-aliasing type", "Anti-aliasing quality", "Ragdoll freeze", "Bloom",
            "Ambient occlusion", "Blood decals", "Bullet decals", "Blood decal limit", "Bullet decal limit", "Animation quality" }),
    };

    private static readonly Regex KeyPattern = new(@"^(\d\d)UserSettings_([0-9A-F]{4})_([0-9A-F]{4})$", RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, (string Type, string Group, string[] Names)> ByHash =
        Types.ToDictionary(t => GameSettingsKeys.Nibbles(GameSettingsKeys.TypeHash(t.Type)), t => t, StringComparer.Ordinal);

    /// <summary>The video setting a registry.txt key is, or null for any other key.</summary>
    public static Setting? Identify(string key)
    {
        var m = KeyPattern.Match(key);
        if (!m.Success || !ByHash.TryGetValue(m.Groups[2].Value, out var type)) return null;
        int member = FromNibbles(m.Groups[3].Value);
        string name = member < type.Names.Length ? type.Names[member] : $"{type.Type} #{member}";
        string? why = null;
        if (type.Type == "DisplayVideoSetting")
        {
            why = member switch
            {
                3 or 4 => NoCap,
                5 => "the graphics API test (menu 3) measures the graphics API",
                6 => "it does nothing while you play",
                _ => null,
            };
        }
        return new Setting(key, type.Group, member, name, m.Groups[1].Value, why);
    }

    /// <summary>"A000" → 10 (hex digits, lowest first).</summary>
    private static int FromNibbles(string s)
    {
        int v = 0;
        for (int i = s.Length - 1; i >= 0; i--) v = v * 16 + Convert.ToInt32(s[i].ToString(), 16);
        return v;
    }

    /// <summary>The video settings whose value differs between two registry.txt files, in the game's menu order.</summary>
    public static List<Change> Diff(RegistryTxtDocument before, RegistryTxtDocument after)
    {
        var b = VideoEntries(before);
        var a = VideoEntries(after);
        var list = new List<Change>();
        foreach (var key in b.Keys.Union(a.Keys))
        {
            b.TryGetValue(key, out var bv);
            a.TryGetValue(key, out var av);
            if (bv == av) continue;
            if (Identify(key) is { } s) list.Add(new Change(s, bv, av));
        }
        return list.OrderBy(c => GroupOrder(c.Setting.Group)).ThenBy(c => c.Setting.Member).ToList();
    }

    private static int GroupOrder(string group) => Array.FindIndex(Types, t => t.Group == group);

    private static Dictionary<string, string> VideoEntries(RegistryTxtDocument doc)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in doc.Entries)
            if (Identify(e.Key) != null) d[e.Key] = e.Value;
        return d;
    }

    /// <summary>The video settings of a registry.txt file by name ("Shadows": "1"), for the record of a session.</summary>
    public static Dictionary<string, string> Named(RegistryTxtDocument doc)
        => VideoEntries(doc).Select(e => (Setting: Identify(e.Key)!, e.Value)).OrderBy(e => GroupOrder(e.Setting.Group)).ThenBy(e => e.Setting.Member)
                            .GroupBy(e => e.Setting.Name).ToDictionary(g => g.Key, g => g.First().Value);

    /// <summary>
    /// The settings in a test config's form: "key=value;key!" (key! = absent), sorted by key; ';', '=', '!' and '%'
    /// in a value are written as %3B, %3D, %21 and %25. Empty for none.
    /// </summary>
    public static string Encode(IEnumerable<(string Key, string? Value)> settings)
    {
        var sb = new StringBuilder();
        foreach (var (key, value) in settings.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (sb.Length > 0) sb.Append(';');
            sb.Append(key);
            if (value == null) sb.Append('!');
            else sb.Append('=').Append(Escape(value));
        }
        return sb.ToString();
    }

    public static List<(string Key, string? Value)> Decode(string? encoded)
    {
        var list = new List<(string, string?)>();
        if (string.IsNullOrEmpty(encoded)) return list;
        foreach (var part in encoded.Split(';'))
        {
            if (part.Length == 0) continue;
            int eq = part.IndexOf('=');
            if (eq > 0) list.Add((part[..eq], Unescape(part[(eq + 1)..])));
            else if (part.EndsWith('!')) list.Add((part[..^1], null));
        }
        return list;
    }

    private static string Escape(string v) => v.Replace("%", "%25").Replace(";", "%3B").Replace("=", "%3D").Replace("!", "%21");

    private static string Unescape(string v) => v.Replace("%3B", ";").Replace("%3D", "=").Replace("%21", "!").Replace("%25", "%");

    /// <summary>Writes the encoded settings into a registry.txt document (absent ones removed).</summary>
    public static void ApplyTo(RegistryTxtDocument doc, string? encoded)
    {
        foreach (var (key, value) in Decode(encoded))
        {
            if (value == null) doc.Remove(key);
            else doc.Set(key, value);
        }
    }

    /// <summary>A value in words: "on"/"off" for a switch, the display mode's name, the number the game wrote otherwise, "default" when absent.</summary>
    public static string ValueWords(Setting s, string? value)
    {
        // The display mode's numbers are known (see ScreenModes; no number is exclusive full screen).
        if (s.Key == ScreenModes.Key) return ScreenModes.Words(ScreenModes.Of(value));
        if (value == null) return "default";
        if (s.IsBool)
        {
            if (value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) return "on";
            if (value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase)) return "off";
        }
        if (s.Prefix == GameSettingsKeys.PrefixFloat && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f))
            return f.ToString("0.##", CultureInfo.InvariantCulture);
        return value.Trim();
    }

    /// <summary>"Shadows off, Ambient occlusion 0" (the values of <paramref name="encoded"/>).</summary>
    public static string Words(string? encoded)
    {
        var parts = new List<string>();
        foreach (var (key, value) in Decode(encoded))
        {
            var s = Identify(key);
            parts.Add(s == null ? $"{key} {value ?? "default"}" : $"{s.Name} {ValueWords(s, value)}");
        }
        return string.Join(", ", parts);
    }

    /// <summary>"Shadows on -> off" for a change (the console shows its own arrow for " -> ").</summary>
    public static string ChangeWords(Change c) => $"{c.Setting.Name} {ValueWords(c.Setting, c.Before)} -> {ValueWords(c.Setting, c.After)}";

    /// <summary>A short label for progress lines: "Shadows=off" for one setting, "3 game settings" for more.</summary>
    public static string Short(string? encoded)
    {
        var list = Decode(encoded);
        if (list.Count == 0) return "";
        if (list.Count > 1) return $"{list.Count} game settings";
        var s = Identify(list[0].Key);
        if (s?.Key == ScreenModes.Key) return $"{s.Name.Replace(' ', '-')}={ScreenModes.Words(ScreenModes.Of(list[0].Value), brief: true)}";
        return s == null ? "1 game setting" : $"{s.Name.Replace(' ', '-')}={ValueWords(s, list[0].Value)}";
    }
}
