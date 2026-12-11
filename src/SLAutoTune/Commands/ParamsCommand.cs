using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// params: what the tuner tests and why. With --all: every boot.config key this game build reads and what the tool
/// does with each.
/// </summary>
public static class ParamsCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        GameInstall? game = null;
        try { game = GameInstall.Locate(app.Args.Get("game-dir")); } catch { }
        HashSet<string>? keys = null;
        try { if (game != null) keys = UnityKeyScanner.Scan(game, app.Tool); } catch { }

        ui.Title("what the tuner tests", "SL Auto-Tune " + App.Version);
        ui.Line();
        ui.Table(new[] { "step", "key", "tried", "quick tune", "full tune" }, new IReadOnlyList<Span>[]
        {
            Row("Graphics API", "registry.txt", "Vulkan, DX11, DX12", "you pick one", "all three"),
            Row("Job workers", ManagedKeys.JobWorkerCount, "start, then up/down", "+/-1", "+/-2"),
            Row("Threading mode", ManagedKeys.GfxThreadingMode, "6 vs 3 (full: 2 too)", "Vulkan/DX12", "Vulkan/DX12"),
            Row("Gfx-jobs sync", ManagedKeys.GfxJobsSync, "default vs late-update", "DX11", "every API"),
            Row("Background workers", ManagedKeys.BackgroundJobWorkerCount, "2, then up/down", "1, 2, 4, 8", "1, 2, 3, ..."),
            Row("Worker spin wait", ManagedKeys.JobSystemWaitSpinTimeNs, "0.5 ms, then up/down", "x4 steps", "x2 steps"),
            Row("Job batching", ManagedKeys.JobBatching, "on vs off", "yes", "yes"),
            Row("DX11 flip model", ExtraKeys.D3D11FlipMode, "game's choice vs flip", "DX11", "if DX11 wins"),
            Row("Final check", "-", "tuned vs stock", "yes", "yes"),
            Row("CPU affinity", "Game priority", "every CPU vs some", "6+ cores", "6+ cores"),
            Row("High priority", "Game priority", "normal vs high", "yes", "yes"),
        }, new[] { false, false, false, false, false });
        ui.Wrapped("    ", "A new value is kept only if it is clearly faster (at least 1.5% on average and faster in both rounds) or clearly " +
                           "smoother (1% lows at least 4% better); close calls get a third round. On a PC whose runs vary by more than " +
                           "about 1% these thresholds grow in proportion, so noise is not mistaken for a gain; on a quieter PC they " +
                           "shrink (to as little as +0.9%), so smaller real gains count. The final check keeps a " +
                           "safer config if the result does not beat Northwood's stock config.", Dim);
        ui.Wrapped("    ", "Threading mode 2 (render thread) only runs with graphics jobs off: with gfx-enable-gfx-jobs=1 Unity runs it as " +
                           "mode 3. The full tune therefore tests 2 with graphics jobs off.", Dim);
        ui.Wrapped("    ", "Background workers: threads for background work such as async loading (Unity's default is 16). The quick tune " +
                           "compares 2 with 1 and 4 and doubles further (8) while that keeps winning; the full tune compares 2 with 1, 3 " +
                           "and 4 and goes on in single steps. Both stop at half your CPU's threads (of the P-cores on Intel hybrid CPUs, of " +
                           "one CCD on multi-CCD AMD), at most 8.", Dim);
        ui.Wrapped("    ", "Worker spin wait (job-system-wait-spin-time-ns): how long an idle job worker keeps spinning for new work before " +
                           "it sleeps. Spinning reacts faster to the next job; sleeping frees the core. The quick tune compares 0.5 ms " +
                           "(Unity's default) with 125 µs and 2 ms (steps of x4) and goes on to no spin when 125 µs wins; the full tune " +
                           "compares it with 125 µs, 250 µs, 1 ms and 2 ms (steps of x2) and goes on down to 62.5 µs and no spin, or up " +
                           "to 4 ms.", Dim);
        ui.Wrapped("    ", "A setting the game cannot run is dropped and the tune goes on; a crashed run is retried and never counted.", Dim);
        ui.Wrapped("    ", "CPU affinity (after the final check of both tunes, for information): the result on every CPU, as Windows " +
                           "schedules it, vs the game kept off the first core (CPU 0, and its second thread with SMT/Hyper-Threading), " +
                           "which Windows uses most for its own work and for device interrupts: on Intel CPUs with E-cores the rest of " +
                           "the P-cores, on AMD chips with two kinds of cores the rest of the full-size cores, on AMD CPUs with two CCDs " +
                           "the rest of the one with the 3D V-Cache (else the first), on other CPUs with 6 or more cores every core but " +
                           "the first. A quick round first, a full comparison if it looks faster or smoother. boot.config cannot set " +
                           "this, so it never changes the result: if it is faster, Game priority (menu 7) can keep the game there when " +
                           "you play, or a Steam launch option. --affinity-check runs it on CPUs with 4 or 5 cores too, " +
                           "--no-affinity-check skips it. The CPU affinity and priority test (menu 4, 'slauto-tune affinity') measures " +
                           "several sets of CPUs with more rounds.", Dim);
        ui.Wrapped("    ", "E-cores and AMD: Intel's E-cores are slower cores a game's threads can land on; keeping the game on the " +
                           "P-cores avoids them (8 P-cores with Hyper-Threading off: CPUs 1-7, the first core left free). Desktop " +
                           "Ryzen CPUs have no E-cores: every core is the same kind, so the closest thing is keeping the game off the " +
                           "first core. Ryzen CPUs with two CCDs (7900X, 7950X, 9950X3D...) have a second CCD that is slower to share " +
                           "data with (and, on X3D models, has no V-Cache); Ryzen AI and some Ryzen 8000 chips have compact Zen 4c/5c " +
                           "cores, the closest thing to E-cores. 'Detect my PC' (menu 8) shows which kinds your CPU has.", Dim);
        ui.Wrapped("    ", $"High priority (after the CPU affinity check, for information): the result at Windows' default priorities " +
                           $"vs at high priority ({GamePriority.Words}): {GamePriority.Why}. A quick round first, a full comparison " +
                           "if it looks faster or smoother; --no-priority-check skips it (the local benchmark server gets the same priority " +
                           "in those runs: a real match's server is not on your PC). It matters most when other programs are busy while " +
                           "you play, which the benchmark leaves out. Game priority (menu 7) sets it each time the game starts.", Dim);

        ui.Heading("Always");
        ui.Wrapped("    ", $"Fixed: {ManagedKeys.GfxEnableGfxJobs}=1 (0 only with threading mode 2, which needs graphics jobs off).", Text);
        foreach (var (k, why) in ManagedKeys.InertRemoved)
            ui.Wrapped("    ", $"Removed: {k} ({why}).", Text);
        ui.Wrapped("    ", "Every other line of boot.config, build-guid included, is kept. Your files are restored after every run; " +
                           "a tune applies its result at the end, 'slauto-tune restore' undoes everything.", Text);

        ui.Heading("Fine-tuning checks");
        ui.Wrapped("    ", "After the main steps, each check gets a one-round quick check; anything promising gets a full comparison, " +
                           "and when something is adopted, everything adopted is measured together once more.", Dim);
        foreach (var p in ExtraParameters.All)
        {
            var own = p.Keys.Where(k => !ManagedKeys.All.Contains(k)).ToList();
            bool missing = keys != null && own.Count > 0 && !keys.Contains(own[0]);
            ui.Line();
            ui.Line(S("    " + ui.G.Arrow + " ", Accent), S(Cap(p.Title), Strong), S($"   ({(p.Apis != null ? string.Join("/", p.Apis.Select(a => a.DisplayName())) + " only" : "every API")})", Dim),
                S(missing ? "   [not in your UnityPlayer.dll: skipped]" : "", Neutral));
            ui.Wrapped("      ", $"Keys: {string.Join(", ", p.Keys)}. Default: {p.Default}. Tested: {p.Tested}.", Dim);
            ui.Wrapped("      ", p.What, Text);
            ui.Wrapped("      ", "Why: " + p.Why, Text);
        }

        ui.Heading("Examples");
        var examples = new[]
        {
            ("slauto-tune tune --quick --api dx11", "quick tune on DirectX 11 (asks for the API without --api)"),
            ("slauto-tune tune --full", "everything, all three graphics APIs"),
            ("slauto-tune apitest", "Vulkan shader warm-up if needed, then Vulkan, DX12 and DX11 compared"),
            ("slauto-tune bench current \"current,nobatch\"", "A/B of one setting on top of your file"),
            ("slauto-tune bench \"dx11 w2 m3 late\" \"dx11 w2 m3 late flip\"", "A/B of the DX11 flip model"),
            ("slauto-tune bench current \"current cpus=2-11\"", "A/B of keeping the game on CPUs 2-11"),
            ("slauto-tune affinity", "every CPU vs several sets that leave the first core free, then high priority"),
            ("slauto-tune affinity 2-15 4-15", "every CPU vs CPUs 2-15 and vs CPUs 4-15, then high priority"),
            ("slauto-tune affinity --priority-only", "normal vs high priority only"),
            ("slauto-tune bench current \"current prio=high\"", "A/B of high priority"),
            ("slauto-tune priority on --cpus 2-15", "Game priority: high priority and CPUs 2-15 each time the game starts"),
        };
        int cw = examples.Max(e => e.Item1.Length) + 3;
        bool oneLine = examples.All(e => 4 + cw + e.Item2.Length <= ui.Width);
        foreach (var (cmd, what) in examples)
        {
            if (oneLine) ui.Line(S("    " + cmd.PadRight(cw), Strong), S(what, Dim));
            else { ui.Line(S("    " + cmd, Strong)); ui.Line(S("      " + what, Dim)); }
        }

        if (app.Args.Has("all"))
        {
            ui.Title($"every key this game build reads (Unity {BootKeys.ReferenceUnityVersion})");
            foreach (var g in BootKeys.All.GroupBy(k => k.Group))
            {
                ui.Heading(g.Key);
                foreach (var k in g)
                {
                    bool notFound = keys != null && !keys.Contains(k.Key);
                    ui.Line(S("    " + k.Key.PadRight(52), Strong), S(RoleText(k.Role).PadRight(11), RoleColor(k.Role)), S($"{k.Type}, default {k.Default}", Dim));
                    ui.Wrapped("      ", (notFound ? "(not found in your UnityPlayer.dll) " : "") + k.Note, Dim);
                }
            }
            ui.Heading("not read by this build");
            foreach (var k in BootKeys.NoConsumer)
            {
                ui.Line(S("    " + k.Key.PadRight(52), Strong), S(RoleText(k.Role), RoleColor(k.Role)));
                ui.Wrapped("      ", k.Note, Dim);
            }
        }
        else
        {
            ui.Line();
            ui.Info($"  'slauto-tune params --all' lists all {BootKeys.All.Count} keys the game reads and what the tool does with each.");
        }
        app.JsonResult = new
        {
            fineTuning = ExtraParameters.All.Select(p => new
            {
                p.Id, p.Title, p.Category, p.Keys, p.Default, p.Tested, apis = p.ApiText, p.What, p.Why,
                presentInUnityPlayer = keys == null ? (bool?)null : p.Keys.Where(k => !ManagedKeys.All.Contains(k)).All(keys.Contains),
            }),
            alwaysRemoved = ManagedKeys.InertRemoved.Select(x => new { key = x.Key, reason = x.Reason }),
            reference = app.Args.Has("all") ? BootKeys.All.Concat(BootKeys.NoConsumer) : null,
        };
        return 0;
    }

    private static IReadOnlyList<Span> Row(string step, string key, string values, string quick, string full)
        => new[] { S(step, Strong), S(key, Dim), S(values), S(quick, quick == "-" ? Dim : Good), S(full, Good) };

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static string RoleText(KeyRole r) => r switch
    {
        KeyRole.Core => "tuned",
        KeyRole.Extra => "fine-tune",
        KeyRole.NotTested => "left out",
        KeyRole.Blocked => "never",
        KeyRole.NoEffect => "no effect",
        _ => r.ToString(),
    };

    private static ConsoleColor RoleColor(KeyRole r) => r switch
    {
        KeyRole.Core or KeyRole.Extra => Good,
        KeyRole.Blocked => Bad,
        KeyRole.NoEffect => Dim,
        _ => Neutral,
    };
}
