using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Commands;

/// <summary>
/// The game settings step of a tune (<see cref="GameTweaks"/>): whether to measure animation quality Very low and hidden
/// hotkey icons, which change what the player sees.
/// </summary>
public static class GameSettingsStep
{
    /// <summary>
    /// Asks which of the two the tune may measure, and keep when faster; None without asking when the game has both already.
    /// --game-settings and --no-game-settings answer it. Never yes by itself: with --yes, or without anyone to ask, the
    /// player's settings stay.
    /// </summary>
    public static GameTweak Ask(App app, SystemProfile profile)
    {
        if (profile.Game?.Tweaks is not { Open: not GameTweak.None } now || app.Args.Has("no-game-settings")) return GameTweak.None;
        if (app.Args.Has("game-settings")) return now.Open;
        if (app.Args.Has("yes") || Console.IsInputRedirected) return GameTweak.None;
        var (question, detail, options) = Words(now);
        return options[app.Ui.Choose(question, options.Select(o => (o.Label, o.Note)).ToArray(), 0, detail, allowBack: true)].Tweaks;
    }

    /// <summary>The question, the line under it and the answers, for a player whose game has the settings <paramref name="now"/>.</summary>
    public static (string Question, string Detail, IReadOnlyList<(string Label, string Note, GameTweak Tweaks)> Options) Words(GameTweakState now)
    {
        string icons = $"The {(now.IconsShown == 1 ? "icon" : now.IconsShown + " icons")} on your HUD hidden; the hotkeys keep working";
        string animation = $"{GameTweaks.LevelName(now.AnimationQuality)} to Very low: players far away move less smoothly";
        const string no = "No, keep mine", noNote = "Your game settings stay as they are";
        string seen = $"Between two tunes of the same PC, {string.Join(", and ", GameTweaks.Each(now.Open).Select(GameTweaks.SeenGain))}.";
        if (now.Open is GameTweak.HotkeyIcons or GameTweak.Animation)
        {
            bool isIcons = now.Open == GameTweak.HotkeyIcons;
            return (isIcons ? "Measure hidden hotkey icons too?" : "Measure a lower animation quality too?",
                $"{(isIcons ? icons : animation)}. {seen} It is kept only if it is faster on this PC.",
                new[] { ("Yes, use it if it is faster", "About 5 minutes more", now.Open), (no, noNote, GameTweak.None) });
        }
        return ("Measure two game settings too? They can be worth more than all of boot.config", $"They change what you see. {seen} Each is kept only if it is faster on this PC.", new[]
        {
            ("Yes, both", "About 10 minutes more", now.Open),
            ("Only hotkey icons", icons, GameTweak.HotkeyIcons),
            ("Only animation quality", animation, GameTweak.Animation),
            (no, noNote, GameTweak.None),
        });
    }
}
