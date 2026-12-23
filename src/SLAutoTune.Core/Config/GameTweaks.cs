using System.Globalization;
using System.Text.Json.Serialization;

namespace SLAutoTune.Core.Config;

/// <summary>Game settings a tune measures, and changes when they are faster, if the player agrees (see <see cref="GameTweaks"/>).</summary>
[Flags]
[JsonConverter(typeof(JsonStringEnumConverter<GameTweak>))]
public enum GameTweak
{
    None = 0,
    /// <summary>Animation quality "Very low".</summary>
    Animation = 1,
    /// <summary>The icons of the player's item hotkeys hidden (the hotkeys keep working).</summary>
    HotkeyIcons = 2,
}

/// <summary>The two settings as the player has them (registry.txt).</summary>
/// <param name="AnimationQuality">0 (very low) to 4 (ultra); the game's default when the file does not say.</param>
/// <param name="Hotkeys">Item hotkeys the player has set up.</param>
/// <param name="IconsShown">Those with an icon on the HUD, normal or small.</param>
public sealed record GameTweakState(int AnimationQuality, int Hotkeys, int IconsShown)
{
    /// <summary>What is left to change: a tune asks about these and measures them.</summary>
    [JsonIgnore]
    public GameTweak Open => (AnimationQuality != GameTweaks.AnimationVeryLow ? GameTweak.Animation : 0) | (IconsShown > 0 ? GameTweak.HotkeyIcons : 0);
}

/// <summary>
/// Two game settings that cost the game's main thread time in every frame: the icons of the item hotkeys on the HUD, and
/// animation quality. That thread is what limits the frame rate on nearly every PC that sent in a tune, and the two were worth
/// as much there as everything boot.config has. They change what the player sees, so a tune asks first; then it measures each
/// one and keeps it only if it is faster.
/// <para>
/// What they cost, from tunes of the same PC before and after (each keeps the settings file it ran with), over the same
/// seconds of the same scene:
/// a Ryzen 7 7800X3D with an RX 9070 XT whose 6 icons were hidden, with no other setting, driver or Windows build changed: 13-15%
/// faster on DirectX 11 and 12, 0.8 ms per frame. A Ryzen 7 7700 on DirectX 12: 13% slower with 5 icons shown than days before,
/// and as fast as then once they were hidden (its resolution changed there and back, too). A Ryzen 5 5600X whose 9 icons were
/// hidden: 6-17% faster, with other changes too. An i7-14700K whose animation quality went from Medium to Very low: 5-10%
/// faster in every config, 0.7 ms per frame. (Its second tune also ran with VSync off, but VSync had held nothing back: on
/// DirectX 12 the main thread was busy 99.6% of the time before and 98.9% after, with that much less to do.) Of the 19 PCs that
/// sent in a tune, 13 showed icons and 9 had a higher animation quality in their first one. (Until 1.9 a tune only offered both
/// at its end, without a number.)
/// </para>
/// <para>
/// Animation quality sets how often the game updates the animations of the other players, by their distance (SCP:SL 14.2,
/// CullingSubcontroller). Medium, the default: every frame within 9 m, every 2nd within 18 m, up to every 4th. Very low: every
/// 2nd frame within 5 m, every 3rd within 10 m, up to every 6th, though never fewer than 13 updates a second. Each update also
/// moves the player's feet, hands and armour.
/// </para>
/// </summary>
public static class GameTweaks
{
    public const int AnimationVeryLow = 0;
    /// <summary>The game's default (Medium).</summary>
    public const int AnimationDefault = 2;

    /// <summary>The settings in a config's name and in A/B test specs ("dx12 w5 m3 noicons anim0").</summary>
    public const string AnimationToken = "anim0", IconsToken = "noicons";

    /// <summary>What each was worth between two tunes of the same PC (see the class), for the question that asks about them.</summary>
    public static string SeenGain(GameTweak one)
        => one == GameTweak.HotkeyIcons ? "hidden hotkey icons gave a Ryzen 7 7800X3D 13-15% more FPS" : "animation quality Very low gave a Core i7-14700K 5-10% more FPS";

    /// <summary>The settings of <paramref name="t"/> one by one, the one worth more first.</summary>
    public static IEnumerable<GameTweak> Each(GameTweak t)
        => new[] { GameTweak.HotkeyIcons, GameTweak.Animation }.Where(x => t.HasFlag(x));

    public static string Token(GameTweak one) => one == GameTweak.Animation ? AnimationToken : IconsToken;

    /// <summary>The setting a token names, or null.</summary>
    public static GameTweak? OfToken(string token) => token switch
    {
        AnimationToken => GameTweak.Animation,
        IconsToken => GameTweak.HotkeyIcons,
        _ => null,
    };

    /// <summary>"hotkey icons hidden", "animation quality Very low", or both; "" for none.</summary>
    public static string Words(GameTweak t)
        => string.Join(", ", Each(t).Select(x => x == GameTweak.Animation ? "animation quality Very low" : "hotkey icons hidden"));

    /// <summary>"hotkey icons", "animation quality", or "hotkey icons and animation quality".</summary>
    public static string Names(GameTweak t)
        => string.Join(" and ", Each(t).Select(x => x == GameTweak.Animation ? "animation quality" : "hotkey icons"));

    /// <summary>Why a setting changes nothing for a player whose game has <paramref name="now"/>: "your hotkey icons are hidden already".</summary>
    public static string WhyNothing(GameTweak one, GameTweakState now)
        => one == GameTweak.Animation ? "your animation quality is Very low already"
            : now.Hotkeys == 0 ? "you have no hotkeys set up, so there are no icons to hide" : "your hotkey icons are hidden already";

    /// <summary>A level's name as the game has it ("Medium").</summary>
    public static string LevelName(int quality) => quality switch
    {
        0 => "Very low",
        1 => "Low",
        2 => "Medium",
        3 => "High",
        4 => "Ultra",
        _ => quality.ToString(CultureInfo.InvariantCulture),
    };

    public static GameTweakState Read(RegistryTxtDocument doc)
    {
        int quality = int.TryParse(doc.Get(GameSettingsKeys.AnimationQuality)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int q) ? q : AnimationDefault;
        int total = 0, shown = 0;
        if (doc.Get(GameSettingsKeys.CustomHotkeyDefinitions) is string list)
            (_, shown, total) = GameSettingsKeys.SetHotkeyAppearance(list, GameSettingsKeys.HotkeyHidden);
        return new GameTweakState(quality, total, shown);
    }

    /// <summary>
    /// Sets <paramref name="tweaks"/> in <paramref name="doc"/>. Returns what changed, as the reports list it (nothing for a
    /// setting that is that way already).
    /// </summary>
    public static List<string> Apply(RegistryTxtDocument doc, GameTweak tweaks)
    {
        var before = Read(doc);
        var changes = new List<string>();
        if (tweaks.HasFlag(GameTweak.HotkeyIcons) && before.IconsShown > 0)
        {
            var (value, _, _) = GameSettingsKeys.SetHotkeyAppearance(doc.Get(GameSettingsKeys.CustomHotkeyDefinitions)!, GameSettingsKeys.HotkeyHidden);
            doc.Set(GameSettingsKeys.CustomHotkeyDefinitions, value);
            changes.Add($"registry.txt hotkey icons: {before.IconsShown} of {before.Hotkeys} hidden (the hotkeys keep working)");
        }
        if (tweaks.HasFlag(GameTweak.Animation) && before.AnimationQuality != AnimationVeryLow)
        {
            doc.Set(GameSettingsKeys.AnimationQuality, AnimationVeryLow.ToString(CultureInfo.InvariantCulture));
            changes.Add($"registry.txt animation quality: {LevelName(before.AnimationQuality)} -> {LevelName(AnimationVeryLow)}");
        }
        return changes;
    }

    /// <summary>
    /// Undoes <see cref="Apply"/> in <paramref name="doc"/>, from the file as it was before the tool first changed it
    /// (<paramref name="original"/>). What the player chose in the game since then stays: a quality other than Very low, and
    /// hotkeys set up or changed. Returns what changed.
    /// </summary>
    public static List<string> Restore(RegistryTxtDocument doc, RegistryTxtDocument original)
    {
        var (now, before) = (Read(doc), Read(original));
        var changes = new List<string>();
        if (doc.Get(GameSettingsKeys.CustomHotkeyDefinitions) is { } list && original.Get(GameSettingsKeys.CustomHotkeyDefinitions) is { } old &&
            GameSettingsKeys.RestoreHotkeyAppearance(list, old) is (var value, > 0 and var shown))
        {
            doc.Set(GameSettingsKeys.CustomHotkeyDefinitions, value);
            changes.Add($"registry.txt: {shown} hotkey icon{(shown == 1 ? "" : "s")} shown again");
        }
        if (now.AnimationQuality == AnimationVeryLow && before.AnimationQuality != AnimationVeryLow)
        {
            if (original.Get(GameSettingsKeys.AnimationQuality) is { } was) doc.Set(GameSettingsKeys.AnimationQuality, was);
            else doc.Remove(GameSettingsKeys.AnimationQuality);
            changes.Add($"registry.txt: animation quality back to {LevelName(before.AnimationQuality)}");
        }
        return changes;
    }
}
