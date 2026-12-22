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
/// affinity: the CPU affinity and priority test. The game with the settings it has now, on every CPU as Windows
/// schedules it, vs kept on several sets of CPUs (or on the sets named on the command line), in one interleaved
/// comparison; then the same settings at normal vs at high priority
/// (<see cref="GamePriority"/>). It changes nothing on the PC: when something is clearly faster, the result says how to
/// keep it when you play (Game priority, or a Steam launch option for the CPUs), and Game priority is offered.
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
        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game) || BenchSession.RefuseIf15(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;

        var profile = Detector.Detect(game, app.Tool);
        var files = new GameFiles(game);
        var keys = UnityKeyScanner.Scan(game, app.Tool);
        var current = files.CurrentApi();
        int rounds = Math.Max(2, a.GetInt("rounds", DefaultRounds));
        bool priorityOnly = a.Has("priority-only");
        bool priority = priorityOnly || !a.Has("no-priority");

        ui.Title(priority ? $"CPU affinity and priority test {ui.G.Dot} every CPU vs some, normal vs high priority"
                          : $"CPU affinity test {ui.G.Dot} every CPU vs some", "SCPSL Auto-Tune " + App.Version);
        ui.Info("  " + profile.OneLine());

        // The sets: the ones named on the command line, else the ones that suit this CPU.
        var sets = new List<AffinityOption>();
        string noSets = "";
        if (priorityOnly)
        {
            if (a.Positionals.Count > 0)
            {
                ui.Error("--priority-only measures high priority alone: leave out the CPUs.");
                return 1;
            }
        }
        else if (a.Positionals.Count > 0)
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
                if (!priority)
                {
                    ui.Error("The CPU affinity test can't run on this PC: " + skip + ".");
                    return 1;
                }
                noSets = skip;
                ui.Info($"  No set of CPUs to test on this PC ({skip}): the test measures high priority only.");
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
        ShowPlan(ui, profile, sets, settings, rounds, warmup, named: a.Positionals.Count > 0, priority, doc.Get(ManagedKeys.JobWorkerCount));
        await ReadyCheck.RunAsync(app, game, profile, ct);
        ui.ConfirmStart(priority ? "start the CPU affinity and priority test" : "start the CPU affinity test");
        app.ClosedForSession = HookCheck.BeforeSession(app, game);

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
        (state.MeasureSec, state.WarmupSec) = BenchSession.ScenarioFor(a);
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
                try
                {
                    if (sets.Count > 0)
                    {
                        ui.Phase("CPU affinity test", $"{settings}: every CPU vs {string.Join("; ", sets.Select(o => o.Label))}");
                        rec = await tuner.AffinityTestAsync(config, sets, token, runsAfter: priority ? 2 * rounds : 0,
                            currentWorkers: int.TryParse(doc.Get(ManagedKeys.JobWorkerCount), System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out int cw) ? cw : null);
                    }
                    if (priority)
                    {
                        ui.Phase("High priority test", $"{settings}, on every CPU: Windows' default priorities vs high priority ({GamePriority.Words}). " +
                                                       GamePriority.Why + ".");
                        rec = await tuner.PriorityTestAsync(config, token);
                    }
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
                noSets = noSets.Length > 0 ? noSets : null,
                priority = state.Priority is { } p
                    ? new { outcome = p.Outcome.ToString(), avgPct = p.ConfirmAvgPct, low1Pct = p.ConfirmLow1Pct, low01Pct = p.ConfirmLow01Pct, p.Rounds, p.Note }
                    : null,
            };
        }
        app.Tool.RecordLaunchMeasurements(state, TuneSummary.Title(state));
        if (state.Finished && rc == 0) Priority.GamePriorityOffer.AfterTuning(app, game, state);
        return rc;
    }

    /// <summary>The plan card: the settings, the sets, high priority, the runs and what happens to the game.</summary>
    public static void ShowPlan(ConsoleUi ui, SystemProfile profile, IReadOnlyList<AffinityOption> sets, string settings, int rounds, bool warmup,
        bool named, bool priority = true, string? currentWorkers = null)
    {
        // A set of only a few cores brings its job workers on every CPU along (unless your settings have that count).
        int? fileWorkers = int.TryParse(currentWorkers, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
            out int fw) ? fw : null;
        int controls = sets.Where(s => s.Kind == CpuAffinity.KindCompact && s.Workers != null && s.Workers != fileWorkers)
                           .Select(s => s.Workers).Distinct().Count();
        int candidates = sets.Count + controls;
        // With several, a quick round first; then 3 rounds for those that look faster (all of them at most). The priority
        // comparison reuses the last run on every CPU as its first baseline run when it follows the sets.
        int screenRuns = candidates > 1 ? 1 + 2 * candidates : 0;
        int fullRuns = candidates > 0 ? 1 + 2 * rounds * candidates : 0;
        int priorityRuns = priority ? 2 * rounds + (candidates > 0 ? 0 : 1) : 0;
        int runsMin = (candidates > 1 ? screenRuns : fullRuns) + priorityRuns;
        int runsMax = screenRuns + fullRuns + priorityRuns;
        var rows = new List<Span[]>
        {
            new[] { S("Settings  ", Dim), S(settings, Strong), S("  (as they are now; nothing is changed)", Dim) },
            new[] { S("Baseline  ", Dim), S($"every CPU ({CpuAffinity.CpuList(profile.Cpu.AllMask)}), as Windows schedules the game, at normal priority", Text) },
        };
        for (int i = 0; i < sets.Count; i++)
            rows.Add(new[] { S(i == 0 ? "Sets      " : "          ", Dim), S($"{i + 1}. {Cap(sets[i].Label)}", Text) });
        if (controls > 0)
            rows.Add(new[] { S("          ", Dim), S("+ the smaller sets' job workers on every CPU, so what the cores themselves add shows", Dim) });
        if (priority)
            rows.Add(new[] { S("Priority  ", Dim), S($"{(sets.Count > 0 ? $"{sets.Count + 1}. " : "")}High priority ({GamePriority.Words}), on every CPU", Text) });
        string turns = sets.Count > 0 ? "every CPU between each set" + (priority ? " and high priority" : "") : "normal priority between each high priority run";
        string runsText = candidates > 1
            ? $"a quick round of every set first ({screenRuns} runs); {rounds} rounds for each set that looks faster or smoother" +
              (priority ? $", then high priority ({priorityRuns} runs)" : "") + $": {runsMin}-{runsMax} measured runs in turns, {turns} " +
              $"({Minutes(runsMin, warmup, runsMax)})"
            : $"{runsMin} measured runs in turns: {turns}, {rounds} rounds ({Minutes(runsMin, warmup)})";
        rows.Add(new[] { S("Runs      ", Dim), S((warmup ? "Vulkan shader warm-up (~8 min), " : "") + "one unmeasured launch, then " + runsText, Text) });
        if (sets.Count > 0)
            rows.Add(new[] { S("Winner    ", Dim), S($"A set of CPUs that wins is measured once more on fresh runs ({2 * rounds}-{2 * rounds + 1} runs, " +
                                                     $"about {(int)Math.Round((2 * rounds + 1) * BenchScene.RunMinutes)} minutes) and counts only if it wins again", Text) });
        rows.Add(new[] { S("Files     ", Dim), S("Your files are put back when the test ends; the CPUs and priorities are only set for the test's " +
                                                 "runs. If something is faster, the result says how to keep it when you play", Text) });
        ui.Card("Plan", Tone.Info, rows);
        if (!named && sets.Count > 0)
        {
            // The best cores are measured whole, the first one included: keeping the game off it never measured faster.
            string whole = sets.FirstOrDefault(o => o.Kind is CpuAffinity.KindPCores or CpuAffinity.KindCcd) is { } w
                ? char.ToUpperInvariant(w.Title[0]) + w.Title[1..] + (w.Title.EndsWith("CCD", StringComparison.Ordinal) || w.Title.EndsWith("CCX", StringComparison.Ordinal) ? " is" : " are") +
                  " measured whole, the first core included" + (w.Title.Contains("V-Cache", StringComparison.Ordinal) ? ", as AMD's own driver keeps games on it. " : ". ")
                : "";
            ui.Wrapped("    ", whole + "To test other sets: scpsl-auto-tune affinity 2-15 4-15 (CPU numbers as Task Manager shows them).", Dim);
        }
    }

    /// <summary>
    /// "about 30-40 minutes": <see cref="BenchScene.RunMinutes"/> or so per run, the unmeasured launch, and the shader warm-up; from
    /// <paramref name="runs"/> to <paramref name="runsMax"/> runs when how many depends on the results.
    /// </summary>
    internal static string Minutes(int runs, bool warmup, int? runsMax = null)
    {
        int min = (int)Math.Round((runs + 1) * BenchScene.RunMinutes * 0.95) + (warmup ? 8 : 0);
        int max = (int)Math.Round(((runsMax ?? runs) + 1) * BenchScene.RunMinutes * 1.1) + 3 + (warmup ? 8 : 0);
        return $"about {min}-{max} minutes";
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
