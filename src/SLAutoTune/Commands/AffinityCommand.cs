using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// affinity: the CPU affinity test. The game with the settings it has now, on every CPU as Windows schedules it, vs
/// kept on several sets of CPUs that each leave the first core free (or on the sets named on the command line), in one
/// interleaved session. It changes nothing on the PC: when a set is clearly faster, the result shows the Steam launch
/// option that keeps the game there.
/// </summary>
public static class AffinityCommand
{
    /// <summary>
    /// Rounds per set: one more than a tune's comparisons, since the differences are small and the test is what someone
    /// runs to know for sure.
    /// </summary>
    public const int DefaultRounds = 3;

    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        var a = app.Args;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game)) return 1;

        var profile = Detector.Detect(game, app.Tool);
        var files = new GameFiles(game);
        var keys = UnityKeyScanner.Scan(game, app.Tool);
        var current = files.CurrentApi();
        int rounds = Math.Max(2, a.GetInt("rounds", DefaultRounds));

        ui.Title($"CPU affinity test {ui.G.Dot} every CPU vs some", "SL Auto-Tune " + App.Version);
        ui.Info("  " + profile.OneLine());

        // The sets: the ones named on the command line, else the ones that suit this CPU. Every one leaves the first core free.
        var sets = new List<AffinityOption>();
        if (a.Positionals.Count > 0)
        {
            foreach (var p in a.Positionals)
            {
                if (!CpuAffinity.TryParseSet(p, out ulong mask))
                {
                    ui.Error($"'{p}': give the CPUs as Task Manager numbers them, e.g. 2-15, 2,4,6,8 or 2-7+10-15 (or a mask in hexadecimal: 0xFFFC).");
                    return 1;
                }
                if (CpuAffinity.TestProblem(mask, profile.Cpu) is string problem)
                {
                    ui.Error($"'{p}' ({CpuAffinity.Words(mask)}): {problem}.");
                    return 1;
                }
                if (sets.All(o => o.Mask != mask)) sets.Add(CpuAffinity.Custom(mask));
            }
        }
        else
        {
            sets = CpuAffinity.TestOptions(profile.Cpu, out string skip);
            if (sets.Count == 0)
            {
                ui.Error("The CPU affinity test can't run on this PC: " + skip + ".");
                return 1;
            }
        }

        var boot = files.ReadBoot();
        TuneConfig config;
        try
        {
            config = ConfigSpec.Parse("current", profile, boot, current, keys);
        }
        catch (FormatException fe)
        {
            ui.Error(fe.Message);
            return 1;
        }
        var doc = BootConfigDocument.Parse(boot);
        string settings = (config.Api.DisplayName() + (current == null ? " (the game's default)" : "")) + ", " +
                          (TuneConfig.FromFile(doc, config.Api).IsStock ? "Northwood's stock boot.config" : Entry.BootSummary(doc));
        bool skipWarmup = a.Has("skip-shader-warmup");
        bool warm = BenchSession.ShaderCacheWarm(app, profile, game, ExtraKeys.PipelineKey(doc));
        bool warmup = config.Api == GraphicsApi.Vulkan && !warm && !skipWarmup;
        ShowPlan(ui, profile, sets, settings, rounds, warmup, named: a.Positionals.Count > 0);
        BenchSession.WarnAboutHooks(ui);
        ui.ConfirmStart("start the CPU affinity test");

        // ---- nothing was written before this point ----
        string dir = BenchSession.NewSessionDir("affinity");
        var state = new TuneState
        {
            Kind = "affinity",
            SessionId = Path.GetFileName(dir),
            SessionDir = dir,
            CreatedUtc = DateTime.UtcNow,
            Profile = profile,
            Rounds = rounds,
            Prior = config,
            GameApi = current,
            ToolVersion = App.Version,
            SceneVersion = BenchScene.Version,
        };
        var store = new FileSessionStore(dir);
        app.Tool.RememberSession(dir);
        var options = new TuneOptions
        {
            Rounds = rounds,
            CurrentApi = current,
            SupportedKeys = keys,
            AssumeYes = a.Has("yes"),
            ShaderCacheWarm = warm,
            SkipShaderWarmup = skipWarmup,
            Decision = new DecisionOptions { ConfirmMarginalWins = !a.Has("strict-spec-rule") },
        };
        var session = new BenchSession { App = app, Game = game, Profile = profile, SessionDir = dir };
        ComparisonRecord? rec = null;
        int rc;
        try
        {
            rc = await session.RunAsync("affinity", async (ctx, runner, token) =>
            {
                var tuner = new Tuner(options, state, runner, ui, store);
                ui.Phase("CPU affinity test", $"{settings}: every CPU vs {string.Join("; ", sets.Select(o => o.Label))}");
                try
                {
                    rec = await tuner.AffinityTestAsync(config, sets, token);
                    state.Finished = true;
                    return 0;
                }
                catch (TuneAbortedException ex)
                {
                    state.Aborted = true;
                    state.AbortReason = ex.Message;
                    ui.Error(ex.Message);
                    return 1;
                }
            }, afterRestore: null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Setup problems (Steam not running, server install...): the files are already restored.
            ui.Error(ex.Message);
            if (!state.Finished)
            {
                state.Aborted = true;
                state.AbortReason = ex.Message;
            }
            rc = 1;
        }
        finally
        {
            store.Save(state);
            SessionFiles.WriteReports(state, dir, html: true);
        }
        if (rec != null || (state.Aborted && state.Runs.Any(r => r.Counted)))
            ResultView.AffinityTest(ui, state, dir);
        if (rec != null)
        {
            app.JsonResult = new
            {
                session = dir,
                headline = TuneSummary.Headline(state).Text,
                sets = state.AffinityResults.Select(r => new
                {
                    r.Title, r.Cpus, r.Mask, outcome = r.Outcome.ToString(), r.Best, avgPct = r.ConfirmAvgPct, low1Pct = r.ConfirmLow1Pct,
                    low01Pct = r.ConfirmLow01Pct, r.Rounds, r.Note, r.LaunchOption,
                }),
            };
        }
        return rc;
    }

    /// <summary>The plan card: the settings, the sets, the runs and what happens to the game.</summary>
    public static void ShowPlan(ConsoleUi ui, SystemProfile profile, IReadOnlyList<AffinityOption> sets, string settings, int rounds, bool warmup, bool named)
    {
        int runs = 1 + 2 * rounds * sets.Count;
        var rows = new List<Span[]>
        {
            new[] { S("Settings  ", Dim), S(settings, Strong), S("  (as they are now; nothing is changed)", Dim) },
            new[] { S("Baseline  ", Dim), S($"every CPU ({CpuAffinity.CpuList(profile.Cpu.AllMask)}), as Windows schedules the game", Text) },
        };
        for (int i = 0; i < sets.Count; i++)
            rows.Add(new[] { S(i == 0 ? "Sets      " : "          ", Dim), S($"{i + 1}. {Cap(sets[i].Label)}", Text) });
        rows.Add(new[] { S("Runs      ", Dim), S((warmup ? "Vulkan shader warm-up (~8 min), " : "") + "one unmeasured launch, then " +
                                                 $"{runs} measured runs in turns: every CPU between each set, {rounds} rounds ({Minutes(runs, warmup)})", Text) });
        rows.Add(new[] { S("A winner  ", Dim), S($"is measured once more on fresh runs ({2 * rounds}-{2 * rounds + 1} runs, about {(int)Math.Round((2 * rounds + 1) * 2.2)} " +
                                                 "minutes) and counts only if it wins again", Text) });
        rows.Add(new[] { S("Your game ", Dim), S("boot.config is restored after every run and the CPUs are only set for the test's runs; if a set is " +
                                                 "faster, the result shows a Steam launch option that keeps the game there", Text) });
        ui.Card("Plan", Tone.Info, rows);
        if (!named)
            ui.Wrapped("    ", "Each set leaves the first core (CPU 0, and its second thread with SMT/Hyper-Threading) free for Windows. " +
                               "To test other sets: slauto-tune affinity 2-15 4-15 (CPU numbers as Task Manager shows them).", Dim);
    }

    /// <summary>"about 40-50 minutes": two minutes or so per run, the unmeasured launch, and the shader warm-up.</summary>
    internal static string Minutes(int runs, bool warmup)
    {
        int min = (int)Math.Round((runs + 1) * 2.1) + (warmup ? 8 : 0);
        int max = (int)Math.Round((runs + 1) * 2.5) + 3 + (warmup ? 8 : 0);
        return $"about {min}-{max} minutes";
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
