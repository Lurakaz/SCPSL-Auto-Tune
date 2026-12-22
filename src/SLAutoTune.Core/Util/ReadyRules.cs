using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Util;

/// <summary>One line of the check before a session: fine (or taken care of by the tool), or something to do first.</summary>
public sealed record ReadyItem(bool Ok, string Label, string Text);

/// <summary>What the check before a session says about each thing that could spoil its runs (see the app's ReadyCheck).</summary>
public static class ReadyRules
{
    /// <summary>The game's own VSync and FPS limiter: the runs switch them off, so they are never a problem, only news.</summary>
    /// <param name="limits">Null when the game has no settings file yet: its defaults then (VSync on).</param>
    public static ReadyItem Limits(FrameLimits? limits)
    {
        limits ??= FrameLimits.Read((byte[]?)null);
        if (!limits.Any) return new ReadyItem(true, "Frame limits", "None on in your game");
        bool both = limits is { VSync: true, Fps: not null };
        return new ReadyItem(true, "Frame limits", $"{UiText.Cap(limits.Words)} {(both ? "are" : "is")} on in your game: off during the runs, back on afterwards");
    }

    /// <summary>A limit in NVIDIA's driver, or null without one: the tool only reads it.</summary>
    public static ReadyItem? Driver(string? driverLimit)
        => driverLimit == null ? null
            : new ReadyItem(false, "Driver limit", $"NVIDIA's driver holds the game back: {driverLimit}. Turn it off for the session, or it hides what the settings gain");

    public static ReadyItem? Power(bool? onBattery, bool? batterySaver)
        => onBattery == null && batterySaver == null ? null
            : onBattery == true ? new ReadyItem(false, "Power", "On battery" + (batterySaver == true ? " with battery saver on" : "") +
                                                               ": the CPU and GPU run slower than when you play plugged in. Plug the PC in for the session")
            : batterySaver == true ? new ReadyItem(false, "Power", "Battery saver is on, which slows the CPU and GPU down. Turn it off for the session")
            : new ReadyItem(true, "Power", "Mains power");

    /// <summary>What other programs use of the CPU before the session, against the limit a run waits for (cores).</summary>
    public static ReadyItem? Background(double? cores, string top, double limit)
        => cores is not double c ? null
            : c <= limit ? new ReadyItem(true, "Other programs", string.Create(CultureInfo.InvariantCulture, $"Quiet: they use {c:0.0} CPU cores"))
            : new ReadyItem(false, "Other programs", string.Create(CultureInfo.InvariantCulture, $"They use {c:0.0} CPU cores") +
                                                     (top.Length > 0 ? $" ({top})" : "") + ". Close what you don't need, for steadier results");

    /// <summary>
    /// A game that runs DirectX 11 in exclusive full screen, for the tests that measure it as it is (a tune and the graphics API
    /// test ask about it themselves). Null otherwise.
    /// </summary>
    public static ReadyItem? Screen(ScreenMode? mode, GraphicsApi? api)
        => mode == ScreenMode.Exclusive && (api ?? GraphicsApi.DX11) == GraphicsApi.DX11
            ? new ReadyItem(false, "Screen mode", $"Exclusive full screen. In users' tunes it cost DirectX 11 about 10% of the FPS on {PriorRules.Evidence.ExclusivePcs} PCs. " +
                                                  "A quick tune (menu 1) measures borderless full screen and sets the faster one")
            : null;

    /// <summary>A monitor left below its highest refresh rate: nothing for the runs, but most of a high frame rate stays unseen. Null when it is fine or unknown.</summary>
    public static ReadyItem? Monitor(MonitorInfo? m)
        => m is { BelowMax: true }
            ? new ReadyItem(false, "Monitor", $"It runs at {m.Hz} Hz but can do {m.MaxHz} Hz, so you see at most {m.Hz} FPS. Raise it in Windows: {MonitorInfo.Where}")
            : null;
}
