using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// params (menu 12, "What gets tested"): how a tune decides, the settings each tune measures, what is checked after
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
        try { game = app.LocateGame(); } catch { }
        HashSet<string>? keys = null;
        try { if (game != null) keys = UnityKeyScanner.Scan(game, app.Tool); } catch { }

        ui.Title("what gets tested", "SCPSL Auto-Tune " + App.Version);
        ui.Line(S("  " + ui.G.Ok + " ", Good), S(PriorRules.Evidence.Slogan + ". Every rule below comes from them.", Accent));

        // ---- 1. the settings a tune changes -----------------------------------------------------------------
        ui.Heading("What a tune changes");
        ui.Table(new[] { "Setting", "Quick tune", "Full tune" }, new List<IReadOnlyList<Span>>
        {
            Setting("Screen mode", "Borderless vs exclusive", "Borderless vs exclusive"),
            Setting("Hotkey icons", "Hidden vs shown", "Hidden vs shown"),
            Setting("Animation quality", "Very low vs yours", "Very low vs yours"),
            Setting("Graphics API", "Yours, or yours vs DX11", "Vulkan, DX12 and DX11"),
            Setting("Job workers", "1 more and 1 fewer", "Also 2 more and 2 fewer"),
            Setting("Threading mode", "3 vs 6 (Vulkan, DX12)", "3 vs 6 (Vulkan, DX12)"),
        });
        Term(ui, "Screen mode", $"For a game in exclusive full screen, its default. In users' tunes it cost DirectX 11 about 10% of the FPS on {PriorRules.Evidence.ExclusivePcs} PCs. " +
                                "The tune asks before it measures borderless full screen.");
        Term(ui, "Hotkey icons", $"The icons of your item hotkeys on the HUD. Between two tunes of the same PC, {GameTweaks.SeenGain(GameTweak.HotkeyIcons)}. " +
                                 "The hotkeys keep working. The tune asks first, since it changes what you see.");
        Term(ui, "Animations", $"How often other players' animations update. Between two tunes of the same PC, {GameTweaks.SeenGain(GameTweak.Animation)}. The tune asks first.");
        Term(ui, "Graphics API", $"How the game draws. DirectX 11 was the fastest or tied in {PriorRules.Evidence.ApiDx11FastestOrTied} of " +
                                 $"{PriorRules.Evidence.ApiTunes} tunes users sent in, and in all {PriorRules.Evidence.BorderlessApiTunes} that ran it borderless.");
        Term(ui, "Job workers", "Threads for Unity's jobs (physics, animation). Too few and work waits; too many take cores from the game.");
        Term(ui, "Threading mode", "How drawing is spread over threads (Vulkan and DirectX 12 only).");

        // ---- 2. after the search -----------------------------------------------------------------------------
        ui.Heading("After the search");
        Term(ui, "Final check", "The result vs Northwood's stock settings, and vs yours if you had your own. Yours stay unless the " +
                                "result is clearly faster.");
        Term(ui, "High priority", $"One quick round (faster on {PriorityPcsText()}). Game priority (menu 8) sets it when you play.");
        Term(ui, "CPU cores", "On CPUs with P- and E-cores or two CCDs: one quick round with the game kept on its best cores. If that " +
                              "is faster, the result says how to keep it there. Other CPUs: the CPU affinity test (menu 5).");

        // ---- 3. how a setting wins ---------------------------------------------------------------------------
        ui.Heading("How a setting wins");
        ui.Bullet($"Every run is the same scripted fight, {BenchScene.MeasureSec} seconds of it measured, with VSync and FPS limits off. A setting " +
                  "and the best so far take turns, so a PC that warms up or slows down affects both alike.");
        ui.Bullet("To win, it must be faster in (nearly) every round and +1.5% average FPS overall, or +4% in the 1% lows. The bar " +
                  "is higher on a PC whose runs vary a lot, lower on a steady one.");
        ui.Bullet("A small gain counts too when it is certain: better in every round, by more than chance can explain.");
        ui.Bullet("Not faster in its first round: dropped, since a win needs nearly every round. A close call: more rounds (up to 6).");
        ui.Bullet("A run another program slowed down is measured again. A setting the game keeps failing with is dropped, never applied.");

        // ---- 4. left out -------------------------------------------------------------------------------------
        var leftOut = ExtraParameters.All.Where(p => p.Tier == ExtraTier.All).Select(p => p.Title).ToList();
        ui.Heading("Left out");
        Term(ui, "Settings", Cap(string.Join(", ", leftOut)) + ".");
        Term(ui, "Why", "None was ever faster in the tunes users sent in.");
        Term(ui, "To test them", "scpsl-auto-tune tune --extras all");

        // ---- 5. the other tests and fixes ----------------------------------------------------------------------
        ui.Heading("Other tests and fixes");
        Term(ui, "Settings test", "Menu 4: what an in-game setting costs on your PC. You change it in the game, then your old and new " +
                                  "settings take turns in the benchmark.");
        Term(ui, "Windows fixes", "Menu 9: the game on the fast GPU of a PC with two, the power plan, Game DVR and more. Each asks " +
                                  "first and can be undone.");

        ui.Line();
        ui.Wrapped("  ", "Your files are put back after every tune and test, and Restore (menu 13) undoes everything.", Dim);
        if (!all) ui.Wrapped("  ", "Every boot.config key the game reads: scpsl-auto-tune params --all", Dim);

        // ---- 6. the fine-tuning checks in full (--all) -----------------------------------------------------------
        if (all)
        {
            ui.Heading("Always");
            ui.Wrapped("    ", $"{ManagedKeys.GfxEnableGfxJobs}=1 (0 only with threading mode 2); " +
                               string.Join("; ", ManagedKeys.InertRemoved.Select(x => $"{x.Key} removed ({x.Reason})")) +
                               ". Every other line of boot.config, build-guid included, stays as it is.", Text);
            ui.Heading("Fine-tuning checks (--extras all)");
            foreach (var p in ExtraParameters.All)
            {
                var own = p.Keys.Where(k => !ManagedKeys.All.Contains(k)).ToList();
                bool missing = keys != null && own.Count > 0 && !keys.Contains(own[0]);
                ui.Line(S("    " + ui.G.Arrow + " ", Accent), S(Cap(p.Title), Strong),
                    S($"   ({(p.Apis != null ? string.Join("/", p.Apis.Select(x => x.DisplayName())) + " only" : "every API")})", Dim),
                    S(missing ? "   [Not in your UnityPlayer.dll: skipped]" : "", Neutral));
                ui.Wrapped("      ", Cap(p.What), Text);
                ui.Wrapped("      ", $"Keys: {string.Join(", ", p.Keys)}. Default: {p.Default}. Tested: {p.Tested}.", Dim);
                ui.Wrapped("      ", "Why: " + p.Why, Dim);
            }
        }

        // ---- 7. examples (--all) -----------------------------------------------------------------------------------
        if (all) ui.Heading("Examples");
        var examples = new[]
        {
            ("scpsl-auto-tune tune --quick --api dx11", "quick tune on DirectX 11"),
            ("scpsl-auto-tune tune --full", "all three graphics APIs, a wider search"),
            ("scpsl-auto-tune tune --full --extras all", "also job batching, sync, the DX11 flip model, background workers, spin wait"),
            ("scpsl-auto-tune affinity", "the CPU affinity and priority test"),
            ("scpsl-auto-tune affinity 4-6", "every CPU vs CPUs 4-6 only"),
            ("scpsl-auto-tune bench current \"current,nobatch\"", "A/B of one setting on top of your file"),
            ("scpsl-auto-tune priority on --keep-boot-config", "Game priority with Keep boot.config"),
        };
        int cw = examples.Max(e => e.Item1.Length) + 3;
        bool oneLine = examples.All(e => 4 + cw + e.Item2.Length <= ui.Width);
        foreach (var (cmd, what) in all ? examples : Array.Empty<(string, string)>())
        {
            if (oneLine) ui.Line(S("    " + cmd.PadRight(cw), Strong), S(Cap(what), Dim));
            else { ui.Line(S("    " + cmd, Strong)); ui.Line(S("      " + Cap(what), Dim)); }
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
                    ui.Line(S("    " + k.Key.PadRight(52), Strong), S(Cap(RoleText(k.Role)).PadRight(11), RoleColor(k.Role)), S($"{Cap(k.Type.ToString())}, default {k.Default}", Dim));
                    ui.Wrapped("      ", (notFound ? "(Not found in your UnityPlayer.dll) " : "") + SLAutoTune.Core.Util.UiText.Cap(k.Note), Dim);
                }
            }
            ui.Heading("Not read by this build");
            foreach (var k in BootKeys.NoConsumer)
            {
                ui.Line(S("    " + k.Key.PadRight(52), Strong), S(Cap(RoleText(k.Role)), RoleColor(k.Role)));
                ui.Wrapped("      ", SLAutoTune.Core.Util.UiText.Cap(k.Note), Dim);
            }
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

    private static IReadOnlyList<Span> Setting(string name, string quick, string full)
        => new[] { S(name, Strong), S(quick, Good), S(full, Good) };

    private static void Term(ConsoleUi ui, string term, string text) => ui.Term(term, text);

    /// <summary>"3 of the 13 PCs that measured it" from the tunes users sent in.</summary>
    private static string PriorityPcsText() => $"{PriorRules.Evidence.PriorityFaster} of the {PriorRules.Evidence.PriorityPcs} PCs that measured it";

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
