using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Util;
using SLAutoTune.UI;

namespace SLAutoTune.Commands;

/// <summary>
/// Borderless full screen in a tune and in the graphics API test: whether to measure it (a game set to exclusive full screen
/// only, see <see cref="ScreenModes"/>), and which earlier graphics API results still hold.
/// </summary>
public static class ScreenModeStep
{
    /// <summary>
    /// Asks a player whose game runs in exclusive full screen whether DirectX 11 may be measured in borderless full screen too,
    /// and stay in it when that is faster. False without asking when the game runs in another mode. --borderless and
    /// --no-borderless answer it.
    /// </summary>
    /// <param name="extraTime">What the yes costs ("About 5-10 minutes more"), or null when nothing.</param>
    public static bool Ask(App app, SystemProfile profile, string? extraTime)
    {
        if (profile.Game?.Screen != ScreenMode.Exclusive || app.Args.Has("no-borderless")) return false;
        if (app.Args.Has("borderless")) return true;
        var (text, yesNote, defaultYes) = Words(profile, extraTime);
        int answer = app.Ui.Choose("Your game runs in exclusive full screen. Measure borderless full screen too?", new[]
        {
            ("Yes, use the faster one", yesNote),
            ("No, keep exclusive full screen", "DirectX 11 is measured the way your game runs now"),
        }, defaultYes ? 0 : 1, text, allowBack: true);
        return answer == 0;
    }

    /// <summary>The question's explanation, the note beside "Yes" and its default, for this PC.</summary>
    public static (string Text, string YesNote, bool DefaultYes) Words(SystemProfile p, string? extraTime)
    {
        string text = $"In users' tunes, exclusive full screen made DirectX 11 wait in every frame on {PriorRules.Evidence.ExclusivePcs} PCs, which cost about 10% of the FPS.";
        if (p.Gpu.Vendor != GpuVendor.Nvidia) text += " They all have NVIDIA GPUs; this shows whether yours does it too.";
        if (p.Monitor is { BelowMax: true } m)
            text += $" Borderless full screen uses the refresh rate Windows is set to: {m.Hz} Hz now, and your monitor can do {m.MaxHz} Hz ({MonitorInfo.Where}).";
        // Another shape than the desktop's (4:3 on a 16:9 monitor): borderless shows it with black bars.
        if (p.Game is { LastLogWidth: int w, LastLogHeight: int h } && p.Monitor is { } mon && mon.OtherShape(w, h))
            return (text, $"Your game draws in {w} x {h}, which borderless full screen shows with black bars", false);
        return (text, (extraTime == null ? "" : extraTime + ". ") + "It looks the same, and Alt+Tab is instant", true);
    }

    /// <summary>
    /// The last graphics API comparison on this PC. One from a version that did not record how DirectX 11 ran is completed from
    /// its session's logs, when they are still there.
    /// </summary>
    public static ApiMeasurement? Last(App app)
    {
        var m = app.Tool.LastApiMeasurement;
        if (m is not { Dx11Borderless: null } || m.SessionDir.Length == 0) return m;
        try
        {
            string runs = Path.Combine(m.SessionDir, "runs");
            foreach (var dir in Directory.Exists(runs) ? Directory.GetDirectories(runs, "*-dx11-*") : Array.Empty<string>())
            {
                string screen = PlayerLogParser.ParseFile(Path.Combine(dir, "player.log")).Screen;
                if (screen.Length == 0) continue;
                m.Dx11Borderless = screen == ScreenModes.LogBorderless;
                app.Tool.Save();
                break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return m;
    }

    /// <summary>
    /// The last graphics API comparison on this PC when it still says something about the way DirectX 11 runs in this session
    /// (see <see cref="ApiMeasurement.HoldsFor"/>), else null.
    /// </summary>
    public static ApiMeasurement? Usable(App app, SystemProfile profile)
        => Last(app) is { } m && m.HoldsFor(Dx11Borderless(app, profile)) ? m : null;

    /// <summary>Why the last comparison is not used, or null when it is (or there is none).</summary>
    public static string? NotUsed(App app, SystemProfile profile)
        => Last(app) is { } m && !m.HoldsFor(Dx11Borderless(app, profile))
            ? m.Dx11Borderless == true
                ? $"Your {m.Source} on {m.When} measured DirectX 11 in borderless full screen, and your game runs in exclusive full screen now, so its result is not used."
                : $"Your {m.Source} on {m.When} measured DirectX 11 in exclusive full screen, which holds it back, so its result is not used."
            : null;

    /// <summary>DirectX 11 runs, or will be measured, in borderless full screen.</summary>
    private static bool Dx11Borderless(App app, SystemProfile profile) => profile.Game?.Screen switch
    {
        ScreenMode.Borderless => true,
        ScreenMode.Exclusive => !app.Args.Has("no-borderless"),
        _ => false,
    };
}
