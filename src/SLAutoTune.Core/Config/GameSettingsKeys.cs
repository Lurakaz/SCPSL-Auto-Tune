using System.Text.RegularExpressions;

namespace SLAutoTune.Core.Config;

/// <summary>
/// Hashed settings keys used by SCP:SL in registry.txt: <c>&lt;prefix&gt;UserSettings_&lt;hash&gt;_&lt;value&gt;</c>.
/// hash = 23, then h = h*31 + c over the enum type name; low 16 bits; hex written lowest nibble first.
/// The enum value is written the same way. Type prefixes: 00 bool, 06 float, 07 int, 13 string, 27 list.
/// </summary>
public static class GameSettingsKeys
{
    /// <summary>
    /// What animation quality "Very low" and hidden hotkey icons save (see <see cref="GameTweaks"/>), without a number: the tune
    /// measures it on each PC. Also what reports of tunes from before 1.9 say of them, which only offered them at the end (1.4
    /// wrote "measured +10% FPS" into every report, a number from another PC).
    /// </summary>
    public const string AnimationQualityGain = "simpler animation of other players, less CPU work";
    public const string HotkeyIconsGain = "fewer HUD updates";

    public const string PrefixBool = "00";
    public const string PrefixFloat = "06";
    public const string PrefixInt = "07";
    public const string PrefixString = "13";
    public const string PrefixList = "27";

    public static ushort TypeHash(string enumTypeName)
    {
        unchecked
        {
            int h = 23;
            foreach (char c in enumTypeName)
                h = h * 31 + c;
            return (ushort)(h & 0xFFFF);
        }
    }

    /// <summary>Hex digits of a 16-bit value, lowest nibble first ("A000" for 10).</summary>
    public static string Nibbles(ushort value)
    {
        const string hex = "0123456789ABCDEF";
        Span<char> s = stackalloc char[4];
        for (int i = 0; i < 4; i++)
            s[i] = hex[(value >> (4 * i)) & 0xF];
        return new string(s);
    }

    public static string Key(string typePrefix, string enumTypeName, int enumValue)
        => $"{typePrefix}UserSettings_{Nibbles(TypeHash(enumTypeName))}_{Nibbles((ushort)enumValue)}";

    // Known keys (verified: PerformanceVideoSetting -> E8BE, DisplayVideoSetting -> 0A50).

    /// <summary>Graphics API, legacy key. 1 = DX11, 2 = DX12, 3 = Vulkan.</summary>
    public const string GraphicsApiLegacy = "07graphics_api";

    /// <summary>Graphics API, DisplayVideoSetting member 5.</summary>
    public static readonly string GraphicsApi = Key(PrefixInt, "DisplayVideoSetting", 5);

    /// <summary>PerformanceVideoSetting.AnimationQuality (member 10). 0 = lowest.</summary>
    public static readonly string AnimationQuality = Key(PrefixInt, "PerformanceVideoSetting", 10);

    /// <summary>Hotkey HUD definitions (list).</summary>
    public const string CustomHotkeyDefinitions = "27CustomHotkeyDefinitions";

    /// <summary>A hotkey definition's icon hidden (see <see cref="SetHotkeyAppearance"/>).</summary>
    public const int HotkeyHidden = 2;

    /// <summary>Separator between list items in registry.txt lists.</summary>
    public const string ListSeparator = ";;`'.+=;;";

    private static readonly Regex AppearanceField = new("\"Apperance\"\\s*:\\s*-?\\d+", RegexOptions.CultureInvariant);

    /// <summary>
    /// Sets the (misspelled) <c>"Apperance"</c> field of every hotkey definition. 0 normal, 1 small, 2 hidden.
    /// Returns the new list value and how many entries changed.
    /// </summary>
    public static (string Value, int Changed, int Total) SetHotkeyAppearance(string listValue, int appearance)
    {
        if (string.IsNullOrEmpty(listValue))
            return (listValue, 0, 0);
        var items = listValue.Split(ListSeparator);
        int changed = 0, total = 0;
        for (int i = 0; i < items.Length; i++)
        {
            if (!AppearanceField.IsMatch(items[i]))
                continue;
            total++;
            string replaced = AppearanceField.Replace(items[i], $"\"Apperance\":{appearance}");
            if (replaced != items[i])
            {
                changed++;
                items[i] = replaced;
            }
        }
        return (string.Join(ListSeparator, items), changed, total);
    }

    /// <summary>
    /// Shows the icons in <paramref name="list"/> again that <paramref name="original"/> showed: every hidden definition gets
    /// the appearance the same one had there. Hotkeys set up or changed since then are left as they are. Returns the new list
    /// value and how many icons came back.
    /// </summary>
    public static (string Value, int Shown) RestoreHotkeyAppearance(string list, string original)
    {
        static string Same(string item) => AppearanceField.Replace(item, "");
        static string? Appearance(string item) => AppearanceField.Match(item) is { Success: true } m ? m.Value[(m.Value.IndexOf(':') + 1)..].Trim() : null;
        string hidden = HotkeyHidden.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var before = original.Split(ListSeparator).Where(x => Appearance(x) != null).ToList();
        var items = list.Split(ListSeparator);
        int shown = 0;
        for (int i = 0; i < items.Length; i++)
        {
            if (Appearance(items[i]) is not { } now) continue;
            int at = before.FindIndex(x => Same(x) == Same(items[i]));
            if (at < 0) continue;
            string was = Appearance(before[at])!;
            before.RemoveAt(at);   // two hotkeys alike: each has its own
            if (now != hidden || was == hidden) continue;
            items[i] = AppearanceField.Replace(items[i], $"\"Apperance\":{was}");
            shown++;
        }
        return (string.Join(ListSeparator, items), shown);
    }
}
