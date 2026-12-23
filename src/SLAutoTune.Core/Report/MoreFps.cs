using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;

namespace SLAutoTune.Core.Report;

/// <summary>
/// What else would raise the frame rate on this PC, from what the session saw: things a tune cannot change by itself, or did not
/// measure because the player said no. The result and the reports list them; an empty list shows nothing.
/// </summary>
public static class MoreFps
{
    /// <param name="Title">What it is about ("RAM").</param>
    /// <param name="Text">What the session saw and what to do, in two or three short sentences.</param>
    public sealed record Item(string Title, string Text);

    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>The things that apply, the largest first. Only for a tune and the graphics API test, which look for the fastest settings.</summary>
    public static List<Item> Of(TuneState s)
    {
        var items = new List<Item?>();
        if (TuneSummary.KindOf(s) is "tune" or "apitest" && s.Runs.Any(r => r.Counted && r.Valid))
            items.AddRange(new[] { Tweaks(s), Ram(s.Profile), Borderless(s), Integrity(s.Profile) });
        return items.OfType<Item>().ToList();
    }

    /// <summary>Hotkey icons and an animation quality that cost FPS, in a tune that did not measure them.</summary>
    private static Item? Tweaks(TuneState s)
    {
        if (TuneSummary.KindOf(s) != "tune" || s.Profile.Game?.Tweaks is not { } now) return null;
        var measured = s.Comparisons.Where(c => c.Phase == Tuner.GameSettingsPhase).SelectMany(c => c.Candidates).Aggregate(GameTweak.None, (t, c) => t | c.Config.Tweaks);
        var open = now.Open & ~measured;
        if (open == GameTweak.None) return null;
        var each = GameTweaks.Each(open).ToList();
        var parts = each.Select(t => t == GameTweak.Animation
            ? $"animation quality is {GameTweaks.LevelName(now.AnimationQuality)}" : $"{now.IconsShown} hotkey icon{(now.IconsShown == 1 ? " is" : "s are")} shown");
        return new Item("Game settings", $"{Util.UiText.Cap(string.Join(" and ", parts))}. Between two tunes of the same PC, {string.Join(", and ", each.Select(GameTweaks.SeenGain))}. " +
                                         $"This tune did not measure {(each.Count == 1 ? "it" : "them")}: say yes when the next one asks.");
    }

    /// <summary>RAM below the speed its modules are made for (<see cref="RamInfo.BelowRated"/>): XMP or EXPO is off, or the board fell back to its defaults.</summary>
    private static Item? Ram(SystemProfile p)
    {
        if (p.Ram.BelowRated is not int rated) return null;
        string profile = p.Cpu.Vendor == CpuVendor.Amd && p.Ram.IsDdr5 ? "EXPO" : "XMP";
        string type = p.Ram.Type.Length > 0 ? p.Ram.Type + "-" : "";
        // Measured once from DDR5-4800 to 6000; a CPU whose large cache hides much of the RAM gains less.
        string gain = p.Cpu.L3Domains.Any(d => d.IsX3D) ? ", though less on a CPU with 3D V-Cache like yours"
            : p.Ram.IsDdr5 && p.Ram.ConfiguredSpeed <= 4800 ? " (a Ryzen 5 7600X gained 12.7% from 4800 to 6000)" : "";
        return new Item("RAM", $"It runs at {type}{p.Ram.ConfiguredSpeed}" + (rated > 0 ? $", but its sticks are made for {rated}. Turn on {profile} in the BIOS"
                                   : $", which is what a board uses without {profile}. If your sticks have a profile for it (most sold for gaming PCs do), turn it on in the BIOS") +
                               $": this game's FPS follows the RAM's speed{gain}.");
    }

    /// <summary>
    /// DirectX 11 waited in every frame in exclusive full screen, and borderless full screen was not measured. Without the wait
    /// it would run at its frame rate over the share of each frame its main thread works: 141 FPS were predicted that way for a
    /// Ryzen 7 7700, which ran at 141 in borderless full screen later. Left out when that is still clearly behind the result.
    /// </summary>
    private static Item? Borderless(TuneState s)
    {
        if (s.Comparisons.Any(c => c.Phase == Tuner.ScreenPhase) || s.Runs.Any(r => r.Config.Api == GraphicsApi.DX11 && r.Config.Borderless)) return null;
        var runs = s.Runs.Where(r => r is { Counted: true, Valid: true, Stats: not null, MainThreadCpuPct: > 0, GpuBusyPct: > 0 } && r.Config.Api == GraphicsApi.DX11 &&
                                     r.Screen == ScreenModes.LogExclusive).ToList();
        // The DirectX 11 settings that ran the most; other ones differ in more than the wait.
        var group = runs.GroupBy(r => r.ConfigHash).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Average(r => r.Stats!.AvgFps)).FirstOrDefault()?.ToList();
        if (group == null || TuneSummary.WaitMs(group, group.Average(r => r.GpuBusyPct!.Value)) is not double wait) return null;
        double fps = group.Average(r => r.Stats!.AvgFps), without = fps / (group.Average(r => r.MainThreadCpuPct!.Value) / 100);
        var test = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
        var result = s.Final ?? test?.Winner ?? test?.Baseline;
        string text = string.Create(Ci, $"DirectX 11 waited {wait:0.0} ms in every frame in exclusive full screen. Without that wait, in borderless full screen, it would run at about {without:0} FPS instead of {fps:0}");
        if (result != null && result.Api != GraphicsApi.DX11)
        {
            var best = s.Runs.Where(r => r is { Counted: true, Valid: true, Stats: not null } && r.ConfigHash == result.Hash).Select(r => r.Stats!.AvgFps).ToList();
            if (best.Count == 0 || without < best.Average() * 0.97) return null;
            text += string.Create(Ci, $" (your result: {best.Average():0} on {result.Api.DisplayName()})");
        }
        return new Item("Screen mode", text + ". The next tune measures that if you say yes to borderless full screen.");
    }

    /// <summary>
    /// Memory Integrity is on: a trade of security for speed, so it is said and never urged. No number: a Ryzen 5 7600X gained
    /// 4.5% without it, a Ryzen 7 7800X3D nothing.
    /// </summary>
    private static Item? Integrity(SystemProfile p)
        => p.Os.HvciRunning != true ? null
            : new Item("Memory Integrity", "It is on, which takes some CPU time in every game. It also protects Windows from malicious drivers, so leave it on unless every " +
                                           "frame counts for you (Windows fixes, menu 9).");
}
