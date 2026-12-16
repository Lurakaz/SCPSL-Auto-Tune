using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// params (menu 10, "What gets tested"): how a tune decides, the settings each tune measures, what is checked after
/// it, the other tests and the fine-tuning checks, in short. With --all: the fine-tuning checks in full and every
/// boot.config key this game build reads, with what the tool does with each.
/// </summary>
public static class ParamsCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        bool all = app.Args.Has("all");
        GameInstall? game = null;
        try { game = GameInstall.Locate(app.Args.Get("game-dir")); } catch { }
        HashSet<string>? keys = null;
        try { if (game != null) keys = UnityKeyScanner.Scan(game, app.Tool); } catch { }

        ui.Title("what gets tested", "SCPSL Auto-Tune " + App.Version);

        // ---- 1. how a tune decides ---------------------------------------------------------------
        ui.Card("How a tune decides", Tone.Info, new[]
        {
            Row("Runs      ", "each run is the same 2-minute walk through the game on a local server; a setting and the best so far take turns, " +
                              "so the PC warming up or slowing down hits both alike"),
            Row("Kept if   ", "clearly faster: at least +1.5% average FPS and faster in every round, or 1% lows at least 4% better. On a quiet PC " +
                              "the bar drops (to +0.9%); on a noisy one it rises, so noise is never taken for a gain"),
            Row("Close     ", "a close call gets a third round; just under the bar and faster in both rounds: two more"),
            Row("Hopeless  ", "a setting whose first round is far slower (at least 3%) or far less smooth (1% lows at least 10% worse) gets no " +
                              "more rounds"),
            Row("Retried   ", "a crashed or failed run is retried; a run you interrupt by using the PC is measured again and never held against " +
                              "the setting"),
            Row("At the end", "the result against Northwood's stock boot.config, and against your settings before the tune when your " +
                              "boot.config has settings of its own: they are only replaced by something clearly faster than them"),
            Row("Your files", "restored after every run; the result is applied at the end, and Restore (menu 11) undoes everything"),
        });

        // ---- 2. the settings --------------------------------------------------------------------------
        ui.Heading("The settings");
        var rows = new List<IReadOnlyList<Span>>
        {
            Setting("Graphics API", "registry.txt", "picked, or yours vs DX11", "Vulkan, DX12, DX11"),
            Setting("Job workers", ManagedKeys.JobWorkerCount, "1 up, 1 down", "2 up, 2 down"),
            Setting("Threading mode", ManagedKeys.GfxThreadingMode, "3 vs 6", "3, 6, 2"),
            Setting("Job batching", ManagedKeys.JobBatching, "quick round first", "quick round first"),
            Setting("Graphics-jobs sync", ManagedKeys.GfxJobsSync, "quick round first", "quick round first"),
            Setting("Final check", "-", "vs stock and yours", "vs stock and yours"),
        };
        ui.Table(new[] { "setting", "boot.config key", "quick tune", "full tune" }, rows);
        Explain(ui, "Graphics API", $"DirectX 11 was the fastest or tied in {PriorRules.Evidence.ApiDx11FastestOrTied} of the " +
                                    $"{PriorRules.Evidence.ApiTunes} tunes users sent in that compared them, and on NVIDIA GPUs Vulkan's 1% lows " +
                                    $"were worse in {PriorRules.Evidence.VulkanNvidiaWorseLows} of {PriorRules.Evidence.VulkanNvidiaTunes}. But " +
                                    "Vulkan won on the reference PC and DirectX 12 on another, so it is measured, not assumed.");
        Explain(ui, "Job workers", "threads that run Unity's jobs (animation, physics, culling). Too few and work waits; too many and they take cores " +
                                   "from the main and render threads. A step that wins is followed further in the same direction.");
        Explain(ui, "Threading mode", "Vulkan and DX12 only: how rendering is spread over threads. 3 = legacy graphics jobs (the start on DX12, " +
                                      "where it beat 6 by about 3% in two tunes on one PC), 6 = split graphics jobs (the start on Vulkan with " +
                                      "DDR5-6000 or faster), 2 = one render thread (only with graphics jobs off).");
        Explain(ui, "Job batching", $"off starts jobs at once instead of in batches. On DirectX 11 it was faster in all {PriorRules.Evidence.BatchingDx11Full} " +
                                    $"full comparisons in the tunes users sent in ({PriorRules.Evidence.BatchingDx11Range}), so off is the start there " +
                                    "and the check tries on; elsewhere it tries off.");
        Explain(ui, "Graphics-jobs sync", "when graphics jobs wait for the game's scripts: Unity's default (the start), or after LateUpdate. It made " +
                                          $"no clear difference in {PriorRules.Evidence.SyncNoDifference} of {PriorRules.Evidence.SyncComparisons} comparisons, " +
                                          "and the two that differed went to Unity's default, so late-update gets a quick round only.");
        Explain(ui, "Final check", "your settings before the tune are measured when your boot.config had settings of its own (an earlier tune, a " +
                                   "guide) or the game used another graphics API: they are only replaced by something clearly faster than them.");
        ui.Wrapped("    ", "'Quick round first': one round; only what looks faster or smoother gets a full comparison.", Dim);
        ui.Wrapped("    ", $"Left out: background workers (2) and the worker spin wait (0.5 ms), no other value faster in any of the " +
                           $"{PriorRules.Evidence.BgSpinTunes} tunes users sent in that measured them ({PriorRules.Evidence.BgSpinPcs} PCs); the DX11 " +
                           $"flip model, never faster in the {PriorRules.Evidence.FlipTunes} DirectX 11 tunes that checked it. '--extras all' measures " +
                           "them too.", Dim);
        ui.Wrapped("    ", $"Always: {ManagedKeys.GfxEnableGfxJobs}=1 (0 only with threading mode 2); " +
                           string.Join("; ", ManagedKeys.InertRemoved.Select(x => $"{x.Key} removed ({x.Reason})")) +
                           ". Every other line of boot.config, build-guid included, stays as it is.", Dim);

        // ---- 3. checked after the tune ------------------------------------------------------------------
        ui.Heading("Checked after the tune (information: boot.config cannot set these)");
        ui.Bullet("CPU affinity, on CPUs with two kinds of cores (P- and E-cores, two CCDs, AMD's full-size and compact cores): every CPU vs the " +
                  "game kept on all its best cores (the P-cores, the whole V-Cache CCD). Other CPUs: the CPU affinity test (menu 4), or --affinity-check.");
        ui.Bullet($"High priority, in every tune (one quick round; a full comparison only when it looks faster): Windows' default vs " +
                  $"{GamePriority.Words}. It was faster on 2 of the 5 PCs that could measure it (+3% and +4%, both AMD APUs), and matters most " +
                  "when other programs are busy while you play, which the benchmark leaves out.");
        ui.Wrapped("    ", "Faster CPUs or high priority: Game priority (menu 7) sets them each time the game starts.", Dim);

        // ---- 4. the other tests ---------------------------------------------------------------------------
        ui.Heading("The other tests");
        ui.Bullet("Graphics API test (menu 3): Vulkan, DX12 and DX11, each with the settings that suit it on your PC.");
        ui.Bullet("CPU affinity & priority test (menu 4): every CPU vs the game kept on the best cores, on every core but the first, on one " +
                  "thread of each core (with SMT/Hyper-Threading), and on only 4 or only 3 cores with job workers sized to them. Those job " +
                  "workers also run on every CPU, so what the cores themselves add shows. A quick round first, 3 rounds for what looks " +
                  "faster, and a second comparison before a set counts; then normal vs high priority.");

        // ---- 5. after a tune ---------------------------------------------------------------------------------
        ui.Heading("After a tune");
        ui.Bullet("Game priority (menu 7): high priority, and the CPUs a test found faster, each time the game starts.");
        ui.Bullet("Keep boot.config: a game update (or Steam's Verify integrity) puts the game's own boot.config back; with this on, your tuned " +
                  "lines are set again within seconds (not after an update to a new Unity version: tune again then).");
        ui.Bullet("Before each session, programs that hook into the game (RivaTuner, OBS, Overwolf, Medal...) are named; closing them for the " +
                  "session makes crashes less likely.");

        // ---- 6. the fine-tuning checks in full (--all) -----------------------------------------------------------
        if (all)
        {
            ui.Heading("Fine-tuning checks in full");
            foreach (var p in ExtraParameters.All)
            {
                var own = p.Keys.Where(k => !ManagedKeys.All.Contains(k)).ToList();
                bool missing = keys != null && own.Count > 0 && !keys.Contains(own[0]);
                ui.Line(S("    " + ui.G.Arrow + " ", Accent), S(Cap(p.Title), Strong),
                    S($"   ({(p.Apis != null ? string.Join("/", p.Apis.Select(x => x.DisplayName())) + " only" : "every API")})", Dim),
                    S(missing ? "   [not in your UnityPlayer.dll: skipped]" : "", Neutral));
                ui.Wrapped("      ", p.What, Text);
                ui.Wrapped("      ", $"Keys: {string.Join(", ", p.Keys)}. Default: {p.Default}. Tested: {p.Tested}.", Dim);
                ui.Wrapped("      ", "Why: " + p.Why, Dim);
            }
        }

        // ---- 7. examples ------------------------------------------------------------------------------------------
        ui.Heading("Examples");
        var examples = new[]
        {
            ("scpsl-auto-tune tune --quick --api dx11", "quick tune on DirectX 11"),
            ("scpsl-auto-tune tune --full", "all three graphics APIs, a wider search"),
            ("scpsl-auto-tune tune --full --extras all", "also the DX11 flip model, background workers and the spin wait"),
            ("scpsl-auto-tune affinity", "the CPU affinity and priority test"),
            ("scpsl-auto-tune affinity 4-6", "every CPU vs CPUs 4-6 only"),
            ("scpsl-auto-tune bench current \"current,nobatch\"", "A/B of one setting on top of your file"),
            ("scpsl-auto-tune priority on --keep-boot-config", "Game priority with Keep boot.config"),
        };
        int cw = examples.Max(e => e.Item1.Length) + 3;
        bool oneLine = examples.All(e => 4 + cw + e.Item2.Length <= ui.Width);
        foreach (var (cmd, what) in examples)
        {
            if (oneLine) ui.Line(S("    " + cmd.PadRight(cw), Strong), S(what, Dim));
            else { ui.Line(S("    " + cmd, Strong)); ui.Line(S("      " + what, Dim)); }
        }

        if (all)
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
            ui.Info($"  'scpsl-auto-tune params --all' adds the fine-tuning checks in full (keys, defaults, why) and all {BootKeys.All.Count} " +
                    "keys the game reads.");
        }
        app.JsonResult = new
        {
            fineTuning = ExtraParameters.All.Select(p => new
            {
                p.Id, p.Title, p.Category, p.Keys, p.Default, p.Tested, apis = p.ApiText, p.What, p.Why,
                presentInUnityPlayer = keys == null ? (bool?)null : p.Keys.Where(k => !ManagedKeys.All.Contains(k)).All(keys.Contains),
            }),
            alwaysRemoved = ManagedKeys.InertRemoved.Select(x => new { key = x.Key, reason = x.Reason }),
            reference = all ? BootKeys.All.Concat(BootKeys.NoConsumer) : null,
        };
        return 0;
    }

    private static Span[] Row(string label, string text) => new[] { S(label + "  ", Dim), S(text, Text) };

    private static IReadOnlyList<Span> Setting(string name, string key, string quick, string full)
        => new[] { S(name, Strong), S(key, Dim), S(quick, quick == "-" ? Dim : Good), S(full, Good) };

    /// <summary>"Job workers: threads that run ..." under the table, the name in bold.</summary>
    private static void Explain(ConsoleUi ui, string name, string text)
        => ui.Wrapped("    " + ui.G.Bullet + " ", "      ", name + ": " + text, Text);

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
