using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>
/// What the tunes users sent back showed (1.5): runs interrupted by using the PC, a program that keeps setting the game's
/// priority, candidates that cannot win after one round, the quick tune's graphics API, and what the reports say.
/// </summary>
public static class RobustnessTests
{
    private static TuneOptions Opts(TuneMode mode, ApiChoice api, GraphicsApi? current = GraphicsApi.Vulkan) => new()
    {
        Mode = mode,
        Api = api,
        CurrentApi = current,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off,
        PriorityCheck = false,
    };

    private static TuneState NewState() => new() { SessionId = "sim", Profile = ProfileTests.Ryzen7600X(), CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

    private static TuneResult Run(TuneOptions o, TuneState s, SimExecutor e)
        => new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static RoundDelta D(double avg, double low) => new() { DAvgPct = avg, DLow1Pct = low, Basis = "interp" };

    public static void All()
    {
        T.Section("runs interrupted by using the PC");

        T.Run("a run that loses focus is measured again, after the PC is left alone, and never held against the setting", () =>
        {
            // 1.4 counted these as the setting's failures: twice in a row dropped "spin wait 2 ms" as one "the game could not run".
            int lost = 0;
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3100)
            {
                FocusLostOnLaunch = (_, c) => !c.IsStock && c.Workers == 5 && lost++ < 4,
            };
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.Vulkan), state, exec);
            T.True(state.Finished, "the tune finished");
            var w5 = state.Comparisons.First(c => c.Phase == "workers").Candidates.Single(c => c.Config.Workers == 5);
            T.True(w5.FailReason == null && w5.Rounds.Count >= 2, "the setting was measured, not dropped");
            T.Eq(4, state.Runs.Count(r => r.FocusLost), "four runs lost focus");
            T.True(state.Runs.Where(r => r.FocusLost).All(r => !r.Counted && r.FocusLostTo == "Discord"), "not counted; who took the front is kept");
            T.Eq(4, exec.IdleWaits, "it waited for the PC to be left alone each time");
            T.True(res.Final.ShortName.Length > 0, "a result");
        });

        T.Run("a PC that keeps being used stops the tune to be resumed later; no setting is dropped for it", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3200) { FocusLostOnLaunch = (_, c) => !c.IsStock && c.Workers == 5 };
            var state = NewState();
            string? message = null;
            try { Run(Opts(TuneMode.Quick, ApiChoice.Vulkan), state, exec); }
            catch (TuneAbortedException ex) { message = ex.Message; }
            T.True(message != null && message.Contains("losing focus", StringComparison.Ordinal) && message.Contains("resume", StringComparison.Ordinal),
                message ?? "it should stop");
            T.Eq(Tuner.MaxFocusLosses + 1, state.Runs.Count(r => r.FocusLost), "it tried as often as allowed");
            T.True(state.Comparisons.All(c => c.Candidates.All(k => k.FailReason == null)), "nothing was dropped as failing");
        });

        T.Section("another program that keeps setting the game's priority");

        T.Run("the runs leave it to that program: the high priority check is not measured, and the report says so", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3300)
            {
                PriorityLeft = "CPU priority High, I/O priority High, GPU priority High, priority boost off",
                PriorityOther = "CPU priority High, I/O priority High, GPU priority High, priority boost off",
                PriorityResets = 0,
            };
            var state = NewState();
            Run(Opts(TuneMode.Quick, ApiChoice.Vulkan) with { PriorityCheck = true }, state, exec);
            T.Eq(AffinityOutcome.NotMeasured, state.Priority!.Outcome, "not measured");
            T.True(state.Priority.Note.Contains("another program kept setting", StringComparison.Ordinal), state.Priority.Note);
            T.True(state.Comparisons.All(c => c.Phase is not ("priority" or "priority-screen")), "no run at high priority");
            var line = TuneSummary.PriorityLeft(state);
            T.True(line != null && line.Contains("CPU priority High", StringComparison.Ordinal), "the report line names what it set");
            T.True(ReportBuilder.Text(state).Contains("Priority Another program kept setting", StringComparison.Ordinal), "in the text report");
            T.True(ReportBuilder.Html(state).Contains("Another program kept setting", StringComparison.Ordinal), "in the HTML report");
            T.True(TuneSummary.PriorityLeft(NewState()) == null, "nothing to say without it");
        });

        T.Section("candidates that cannot win after one round");

        T.Run("the rule: three times one round's variation and at least 3% slower, or 1% lows that much worse and at least 10%", () =>
        {
            var o = new DecisionOptions();
            var n1 = new NoiseEstimate(1.0, 2.55, 20);
            T.True(Tuner.FutileWhy(D(-4.0, 0), n1, o) != null, "4% slower at 1% noise");
            T.True(Tuner.FutileWhy(D(-3.5, 0), n1, o) == null, "3.5% slower at 1% noise: 3.75% needed");
            T.True(Tuner.FutileWhy(D(-3.1, 0), new NoiseEstimate(0.5, 1.5, 20), o) != null, "a quiet PC: the 3% floor");
            T.True(Tuner.FutileWhy(D(-2.9, -2), new NoiseEstimate(0.3, 1.0, 20), o) == null, "never under 3%");
            T.True(Tuner.FutileWhy(D(-5.0, 0), new NoiseEstimate(1.5, 3.0, 20), o) == null, "a noisy PC needs more (5.6%)");
            T.True(Tuner.FutileWhy(D(-6.0, 5.0), n1, o) == null, "much better 1% lows keep the smoother-win rule open");
            // 1% lows at the reference noise (2.55%): 2 x 2% (the most the rule lets 1% lows lose) + 3 x 1.25 x 2.55% = 13.6%.
            T.True(Tuner.FutileWhy(D(0.5, -14.0), n1, o) is string s && s.StartsWith("clearly worse 1% lows", StringComparison.Ordinal), "1% lows 14% worse");
            T.True(Tuner.FutileWhy(D(0.5, -13.0), n1, o) == null, "13% worse at the reference noise: not yet");
            var quiet = new NoiseEstimate(0.6, 1.2, 20);
            T.True(Tuner.FutileWhy(D(0.5, -10.5), quiet, o) != null, "a quiet PC: the 10% floor");
            T.True(Tuner.FutileWhy(D(0.5, -9.0), quiet, o) == null, "never under 10%");
            T.True(Tuner.FutileWhy(D(0.5, -18.0), new NoiseEstimate(1.0, 4.0, 20), o) == null, "noisy 1% lows need more (18.1%)");
        });

        T.Run("the full tune's API step: clearly slower APIs get one round; the report says why", () =>
        {
            // Reference truth: DirectX 12 5% and DirectX 11 13% slower than Vulkan.
            var state = NewState();
            Run(Opts(TuneMode.Full, ApiChoice.Auto, GraphicsApi.Vulkan), state, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3400));
            var api = state.Comparisons.Single(c => c.Phase == "api");
            T.True(api.Candidates.All(c => c.Rounds.Count == 1 && c.Decision.Verdict == Verdict.Loss && ConfigText.IsEarlyStop(c.Decision)), "one round each, stopped");
            T.Eq(5, api.RunIndexes.Count, "5 runs instead of 9");
            T.Eq("SLOWER", ConfigText.Verdict(api, api.Candidates[0]).Word, "verdict");
            T.True(ConfigText.Reason(api, api.Candidates[0]).StartsWith("clearly slower in the first round", StringComparison.Ordinal), "reason");
            T.True(ReportBuilder.Text(state).Contains("Stopped after one round", StringComparison.Ordinal), "explained in HOW TO READ THIS");
        });

        T.Run("never a candidate with a real gain; rarely one without", () =>
        {
            int n = 3000, gainStopped = 0, nullStopped = 0;
            var p = ProfileTests.Ryzen7600X();
            var a = PriorRules.For(GraphicsApi.DX11, p).Config;
            var b = a with { BackgroundWorkers = 3 };
            for (int i = 0; i < n; i++)
            {
                foreach (var (gain, seed) in new[] { (1.02, 40000 + i), (1.0, 50000 + i) })
                {
                    var exec = new SimExecutor(c => c.BackgroundWorkers == 3 ? (116.7 * gain, 64 * gain, 40 * gain) : (116.7, 64, 40), SimulationTests.Gauss1, seed);
                    var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true }, NewState(), exec, new SilentUi(), new NullStore());
                    var rec = tuner.CompareAsync("workers", "early stop", a, new[] { b }, CancellationToken.None).GetAwaiter().GetResult();
                    if (ConfigText.IsEarlyStop(rec.Candidates[0].Decision)) { if (gain > 1) gainStopped++; else nullStopped++; }
                }
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        stopped after one round: +2% gain {gainStopped}/{n}, no effect {nullStopped}/{n}"));
            T.Eq(0, gainStopped, "a real gain is never stopped");
            T.True(nullStopped <= n * 0.005, "a setting without an effect: about 1 in 1000");
        });

        T.Section("the quick tune's graphics API");

        T.Run("left to decide on Vulkan or DirectX 12, it measures that against DirectX 11 only; on DirectX 11 nothing", () =>
        {
            var vk = NewState();
            Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.Vulkan), vk, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3500));
            var api = vk.Comparisons.Single(c => c.Phase == "api");
            T.Eq(GraphicsApi.Vulkan, api.Baseline.Api, "the game's API is the baseline (a tie keeps it)");
            T.True(api.Candidates.Count == 1 && api.Candidates[0].Config.Api == GraphicsApi.DX11, "against DirectX 11 only");
            T.Eq(GraphicsApi.Vulkan, vk.Final!.Api, "Vulkan stays when it is faster (reference truth)");
            T.True(ReportBuilder.Text(vk).Contains("Vulkan and DirectX 11 compared", StringComparison.Ordinal), "the report header says so");

            // DX12 is slower than DX11 here? Reference truth: DX12 = Vulkan - 5%, DX11 = Vulkan - 13%: DX12 stays.
            var dx11 = NewState();
            Run(Opts(TuneMode.Quick, ApiChoice.Auto, null), dx11, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3501));
            T.True(dx11.Comparisons.All(c => c.Phase != "api"), "the game on DirectX 11: no API comparison");

            // A truth where DirectX 11 is clearly the fastest: the quick tune switches to it.
            var flipped = NewState();
            var truth = new Func<TuneConfig, (double, double, double)>(c =>
            {
                var (x, y, z) = SimulationTests.ReferenceTruth(c);
                return c.Api == GraphicsApi.DX11 ? (x * 1.25, y * 1.25, z * 1.25) : (x, y, z);
            });
            Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX12), flipped, new SimExecutor(truth, SimulationTests.Gauss1, 3502));
            T.Eq(GraphicsApi.DX11, flipped.Final!.Api, "DirectX 11 measured faster: tuned and kept");
        });

        T.Run("the question's default: measure against DirectX 11 when nothing was measured and the game is not on it", () =>
        {
            T.True(QuickApi.CompareWithDx11(GraphicsApi.Vulkan, null), "Vulkan, nothing measured");
            T.True(QuickApi.CompareWithDx11(GraphicsApi.DX12, null), "DX12, nothing measured");
            T.True(!QuickApi.CompareWithDx11(GraphicsApi.DX11, null), "already DX11");
            T.True(!QuickApi.CompareWithDx11(null, null), "not set: the game's default, DX11");
            T.Eq(ApiChoice.Auto, QuickApi.Default(GraphicsApi.Vulkan, null), "--api auto on Vulkan: measure");
            T.Eq(ApiChoice.DX11, QuickApi.Default(null, null), "--api auto on DX11: DX11");
        });

        T.Section("what the reports say");

        T.Run("Player.log: the threading mode the device was created with, not the one DirectX 11 refused", () =>
        {
            var lines = new[]
            {
                "Forcing GfxDevice: Direct3D 11",
                "kGfxThreadingModeSplitJobs is not supported on Direct3D 11. Reverting to kGfxThreadingModeClientWorkerJobs instead.",
                "GfxDevice: creating device client; kGfxThreadingModeClientWorkerJobs",
            };
            var info = PlayerLogParser.Parse(lines);
            T.Eq(3, info.ThreadingMode, "mode 3 (1.4 recorded 6)");
            T.Eq("kGfxThreadingModeClientWorkerJobs", info.ThreadingModeToken, "token");
            T.Eq(3, PlayerLogParser.Parse(lines.Take(2)).ThreadingMode, "the reverting line alone: the mode it reverts to");
            T.Eq(6, PlayerLogParser.Parse(new[] { "Forcing GfxDevice: Vulkan", "GfxDevice: creating device client; kGfxThreadingModeSplitJobs" }).ThreadingMode, "Vulkan split jobs");
            T.Eq(3, PlayerLogParser.Parse(new[] { "kGfxThreadingModeClientWorkerJobs used" }).ThreadingMode, "a lone mention still counts");
        });

        T.Run("how long a session took, pauses left out", () =>
        {
            var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var s = new TuneState { CreatedUtc = t0 };
            void Add(double from, double to, bool counted, string role = "baseline") => s.Runs.Add(new RunRecord
            {
                Index = s.Runs.Count + 1, StartUtc = t0.AddMinutes(from), EndUtc = t0.AddMinutes(to), Counted = counted, Valid = counted, Role = role,
            });
            Add(5, 7, true);
            Add(7.1, 9, false, "candidate");      // not counted (failed): measured again
            Add(60, 62, true);                     // after a 51-minute pause (a stop and a resume)
            T.Eq("11 min: 3 launches, 2 counted, 1 not counted (failed or disturbed)", TuneSummary.Duration(s), "duration");
            s.Runs.Add(new RunRecord { Index = 4, StartUtc = t0.AddMinutes(62.5), EndUtc = t0.AddMinutes(122.5), Counted = true, Role = "baseline" });
            T.Eq("1 h 11 min: 4 launches, 3 counted, 1 not counted (failed or disturbed)", TuneSummary.Duration(s), "over an hour");
            s.Runs.Add(new RunRecord { Index = 5, StartUtc = t0.AddMinutes(123), EndUtc = t0.AddMinutes(124), Counted = false, Role = "throwaway" });
            T.Eq("1 h 13 min: 5 launches, 3 counted, 1 warm-up, 1 not counted (failed or disturbed)", TuneSummary.Duration(s), "a warm-up launch");
            T.True(TuneSummary.Duration(new TuneState()) == null, "nothing without runs");
            T.True(ReportBuilder.Text(s).Contains("Took     1 h 13 min", StringComparison.Ordinal), "in the text report");
        });

        T.Run("reports of older sessions: game-setting gains are not called measured; an unchanged API is not a change", () =>
        {
            T.Eq("hotkey HUD icons: 5 of 5 hidden (+4.6% FPS on the reference PC, not measured in the tune; hotkeys keep working)",
                TuneSummary.ChangeLine("hotkey HUD icons: 5 of 5 hidden (measured +4.6% FPS; hotkeys keep working)"), "hotkey icons");
            T.Eq("AnimationQuality: 4 -> 0 (+10% FPS and +7% 1% lows on the reference PC; not measured in the tune)",
                TuneSummary.ChangeLine("AnimationQuality: 4 -> 0 (measured +10% FPS, +7% lows)"), "animation quality");
            T.Eq("registry.txt graphics API: 3 (Vulkan, as before)", TuneSummary.ChangeLine("registry.txt graphics API: 3 -> 3 (Vulkan)"), "unchanged API");
            T.Eq("registry.txt graphics API: 2 -> 1 (DirectX 11)", TuneSummary.ChangeLine("registry.txt graphics API: 2 -> 1 (DirectX 11)"), "a real change stays");
            T.Eq("registry.txt graphics API: (unset) -> 1 (DirectX 11)", TuneSummary.ChangeLine("registry.txt graphics API: (unset) -> 1 (DirectX 11)"), "from unset");
            T.Eq("boot.config job-worker-count: 4 -> 5", TuneSummary.ChangeLine("boot.config job-worker-count: 4 -> 5"), "boot.config lines stay");
        });

        T.Run("fine-tuning rows say which value was kept; game settings are not called measured", () =>
        {
            var state = NewState();
            Run(Opts(TuneMode.Quick, ApiChoice.DX11, null) with { Extras = ExtrasSelection.Parse("batching,sync") }, state,
                new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3600));
            var rows = TuneSummary.Steps(state);
            var batching = rows.Single(r => r.Step == "Job batching");
            T.True(batching.Result.StartsWith("off (kept: on ", StringComparison.Ordinal), batching.Result);
            T.Eq("on", batching.Tried, "tried on");
            var sync = rows.Single(r => r.Step == "Graphics-jobs sync");
            T.True(sync.Result.StartsWith("Unity's default (kept: late-update ", StringComparison.Ordinal) || sync.Result.StartsWith("late-update", StringComparison.Ordinal),
                sync.Result);
            var left = rows.Single(r => r.Step == "Fine-tuning");
            T.True(left.Result == "not tested" && left.Details.Contains("--extras all", StringComparison.Ordinal) &&
                   left.Details.Contains("background workers", StringComparison.Ordinal) && left.Details.Contains("DX11 flip model", StringComparison.Ordinal),
                "the checks left out: one row, and how to run them (" + left.Details + ")");
            T.True(!rows.Any(r => r.Step == "Background workers"), "not a row each");
            T.True(GameSettingsKeys.AnimationQualityGain.Contains("reference PC", StringComparison.Ordinal) &&
                   GameSettingsKeys.HotkeyIconsGain.Contains("reference PC", StringComparison.Ordinal), "where the game settings' gains come from");
        });
    }
}
