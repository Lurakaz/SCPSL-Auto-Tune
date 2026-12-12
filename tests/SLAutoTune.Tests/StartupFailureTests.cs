using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>
/// Launches that fail before the benchmark starts (the game closes while loading the map, or does not join in time).
/// Three real tunes of version 1.1.0: 8 of 54 launches closed at the same point of the map load on one PC, 8 of 49 and
/// 3 of 74 did not join on two others, in spells (5 in a row) and one by one. With two tries per candidate that dropped
/// settings which had already measured fine, and three failed baseline launches in a row stopped a tune.
/// </summary>
public static class StartupFailureTests
{
    /// <summary>
    /// The end of the Player.log of a launch that closed while loading the map (a real one, run 11 of the 8 Dec tune):
    /// connected, map load started, then nothing.
    /// </summary>
    private static readonly string[] ClosedWhileLoading =
    {
        "Initialize engine version: 6000.0.43f1 (97272b72f107)",
        "Game version: 14.2.9",
        "[DEBUG_SDAUTH] <color=#00FF00FF>Authentication session established.</color>",
        "Connecting to 127.0.0.1!",
        "Connection IP set to 127.0.0.1, port: 7790",
        "Successfully registered 36 spawnable prefabs for 64 items.",
        "Loading cmd bindings...",
        "Unloading 6 Unused Serialized files (Serialized files now loaded: 0)",
        "UnloadTime: 10.685700 ms",
    };

    private static readonly string[] MapLoaded = ClosedWhileLoading.Concat(new[]
    {
        "Noise reducer enabled",
        "SceneLoaded 2. Facility",
        "Scene Manager: Loaded scene 'Facility' [Assets/_Scenes/Facility.unity]",
        "Received authentication request from the Game Server.",
        "[DEBUG_SDAUTH] Requesting signature from central servers...",
    }).ToArray();

    private static readonly string[] Joined = MapLoaded.Concat(new[]
    {
        "[DEBUG_SDAUTH] <color=#00FF00FF>Signature obtained from central servers</color>",
        "[FROM SERVER] Hi Aerondight! You have been authenticated on this server.",
    }).ToArray();

    private static TuneState NewState(SystemProfile? p = null) => new() { SessionId = "s", Profile = p ?? ProfileTests.Ryzen7600X() };

    /// <summary>One comparison (2 rounds): the Vulkan prior against one more job worker.</summary>
    private static (TuneState State, ComparisonRecord Rec, SilentUi Ui) Compare(SimExecutor exec, TuneState? state = null)
    {
        state ??= NewState();
        var a = PriorRules.For(GraphicsApi.Vulkan, state.Profile).Config;
        var ui = new SilentUi();
        var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true }, state, exec, ui, new NullStore());
        var rec = tuner.CompareAsync("workers", "x", a, new[] { a with { Workers = a.Workers + 1 } }, CancellationToken.None, tolerateCandidateFailures: true)
                       .GetAwaiter().GetResult();
        return (state, rec, ui);
    }

    public static void All()
    {
        T.Section("Launches that fail before the benchmark starts");

        T.Run("Player.log tells how far the client got: starting, loading the map, logging in, joined", () =>
        {
            T.Eq(JoinStage.Starting, PlayerLogParser.Parse(ClosedWhileLoading.Take(3)).Stage, "no connection yet");
            T.Eq(JoinStage.LoadingMap, PlayerLogParser.Parse(ClosedWhileLoading).Stage, "the real failed launch: connected, map not loaded");
            T.Eq(JoinStage.LoggingIn, PlayerLogParser.Parse(MapLoaded).Stage, "map loaded, login pending");
            T.Eq(JoinStage.Joined, PlayerLogParser.Parse(Joined).Stage, "let in");
            T.Eq("while loading the map", PlayerLogParser.StageText(JoinStage.LoadingMap), "in words");
            T.Eq("14.2.9", PlayerLogParser.Parse(ClosedWhileLoading).GameVersion, "game version of the run");
            T.Eq("6000.0.43f1", PlayerLogParser.Parse(ClosedWhileLoading).UnityVersion, "Unity version of the run");
        });

        T.Run("exit codes in words", () =>
        {
            T.Eq("exit code 0xC0000005, an access violation", PlayerLogParser.ExitCodeText(unchecked((int)0xC0000005)), "crash");
            T.Eq("exit code 0xC0000409, a fail-fast: a fatal error check in the game or a driver stopped it", PlayerLogParser.ExitCodeText(unchecked((int)0xC0000409)), "fail-fast");
            T.Eq("exit code 0, the game ended itself", PlayerLogParser.ExitCodeText(0), "clean exit");
            T.Eq("exit code 7", PlayerLogParser.ExitCodeText(7), "small codes in decimal");
            T.Eq("exit code 0x12345678", PlayerLogParser.ExitCodeText(0x12345678), "unknown codes in hex");
        });

        T.Run("a spell of failed launches does not drop a setting: the check launch fails too, so it is retried", () =>
        {
            // Launches: 1 warm-up, 2 baseline, 3+4 candidate (fail), 5 check launch of the baseline (fails), 6 candidate...
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 41) { StartupFailOnLaunch = n => n is >= 3 and <= 5 };
            var (state, rec, ui) = Compare(exec);
            T.True(rec.Candidates[0].FailReason == null, "the candidate is measured, not dropped");
            T.Eq(1, state.Runs.Count(r => r.Role == "control"), "one check launch");
            T.True(state.Runs.Single(r => r.Role == "control").StartupFailure, "which failed to start too");
            T.Eq(3, state.Runs.Count(r => r.StartupFailure), "three failed launches");
            T.True(state.Runs.Where(r => r.StartupFailure).All(r => !r.Counted && !r.Valid), "none counted");
            T.True(rec.RunIndexes.All(i => state.Runs[i - 1].Valid), "the comparison uses valid runs only");
            T.True(ui.Warnings.Any(w => w.Contains("doesn't count against the setting", StringComparison.Ordinal)), "the console says why");
            T.True(ReportBuilder.Text(state).Contains("check launch FAILED: the game closed while loading the map", StringComparison.Ordinal), "the run table shows the check launch");
            T.True(ReportBuilder.Html(state).Contains("check launch FAILED", StringComparison.Ordinal), "html too");
        });

        T.Run("a setting that already ran is retried without a check launch (the 1.1.0 report: dropped after measuring fine)", () =>
        {
            // Launches: 1 warm-up, 2 baseline, 3 candidate (ok), 4 baseline, 5+6 candidate round 2 (fail), 7 candidate.
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 42) { StartupFailOnLaunch = n => n is 5 or 6 };
            var (state, rec, _) = Compare(exec);
            T.True(rec.Candidates[0].FailReason == null, "measured");
            T.Eq(2, rec.Candidates[0].Rounds.Count, "both rounds");
            T.Eq(0, state.Runs.Count(r => r.Role == "control"), "no check launch needed: the setting itself ran before");
        });

        T.Run("a setting the game cannot start with is still dropped: the game starts without it, and a last try fails too", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            int w = PriorRules.For(GraphicsApi.Vulkan, p).Config.Workers + 1;
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 43) { FailWhen = c => c.Workers == w };
            var (state, rec, ui) = Compare(exec, NewState(p));
            var c = rec.Candidates[0];
            T.True(c.FailReason != null && !c.EnvironmentFailure, "dropped as the setting's failure");
            T.Eq(3, exec.Launched.Count(l => l.Config.Workers == w), "two tries, the check launch, one last try");
            T.Eq(1, state.Runs.Count(r => r.Role == "control" && r.FailReason == null), "the check launch started fine");
            T.True(ui.Warnings.Any(x => x.Contains("but started fine without it", StringComparison.Ordinal)), "the drop says so");
            T.True(ReportBuilder.Text(state).Contains("check launch: the game started (not counted)", StringComparison.Ordinal), "the run table shows it");
            T.Eq("FAILED", ConfigText.Verdict(rec, c).Word, "verdict");
        });

        T.Run("a long spell: the setting is 'not measured', never 'the game could not run it'", () =>
        {
            // 3+4 candidate, 5 check launch, 6-9 four retries: all fail; then the spell is over.
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 44) { StartupFailOnLaunch = n => n is >= 3 and <= 9 };
            var (state, rec, _) = Compare(exec);
            var c = rec.Candidates[0];
            T.True(c.FailReason != null && c.EnvironmentFailure, "not measured, the environment's");
            T.True(c.FailReason!.StartsWith("the game failed to start 6 times in a row", StringComparison.Ordinal), "reason: " + c.FailReason);
            T.True(c.Decision.Reason.StartsWith("not measured: ", StringComparison.Ordinal), "rule: " + c.Decision.Reason);
            T.Eq(2 + Tuner.MaxStartupRetries, exec.Launched.Count(l => l.Config.Workers == c.Config.Workers), "two tries and four retries");
            T.Eq("NOT MEASURED", ConfigText.Verdict(rec, c).Word, "verdict");
            var text = ReportBuilder.Text(state);
            T.True(!text.Contains("could not run it", StringComparison.Ordinal), "the report does not blame the setting");
            T.True(!text.Contains("not measured: not measured", StringComparison.Ordinal) && !text.Contains("NOT MEASURED: not measured", StringComparison.Ordinal), "said once");
        });

        T.Run("a baseline that ran fine and then keeps failing to start: 3 tries and 4 retries, then the tune stops with a resume hint", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 45) { StartupFailOnLaunch = n => n >= 4 };
            var state = NewState();
            var a = PriorRules.For(GraphicsApi.Vulkan, state.Profile).Config;
            var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true }, state, exec, new SilentUi(), new NullStore());
            // Launches: 1 warm-up, 2 baseline, 3 candidate (ok), 4 baseline: fails from here on.
            string? message = null;
            try
            {
                tuner.CompareAsync("workers", "x", a, new[] { a with { Workers = a.Workers + 1 } }, CancellationToken.None, tolerateCandidateFailures: true)
                     .GetAwaiter().GetResult();
            }
            catch (TuneAbortedException ex) { message = ex.Message; }
            T.True(message != null, "the tune stops");
            T.True(message!.Contains("7 times in a row", StringComparison.Ordinal), message);
            T.True(message.Contains("option R resumes", StringComparison.Ordinal), "resume hint");
            T.Eq(3 + Tuner.MaxStartupRetries, state.Runs.Count(r => r.StartupFailure), "seven failed launches of the baseline");
        });

        T.Run("random startup failures (15% of launches, as on the Dec 8 PC): no tune stopped, settings almost never dropped, results as without failures", () =>
        {
            // The same 40 quick tunes three times: no failures, failures with the rules of 1.1.0, failures now.
            int n = 40;
            var ok = new int[3];
            var dropped = new int[3];
            var stopped = new int[3];
            int failedLaunches = 0, launches = 0;
            for (int i = 0; i < n; i++)
            {
                for (int v = 0; v < 3; v++)
                {
                    var rng = new Random(9100 + i);
                    var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 9200 + i)
                    {
                        StartupFailOnLaunch = v == 0 ? null : _ => rng.NextDouble() < 0.15,
                        MarkStartupFailures = v == 2,
                    };
                    var state = NewState();
                    try
                    {
                        var res = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true },
                            state, exec, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                        if (res.Final.ShortName == "vulkan w4 m6") ok[v]++;
                    }
                    catch (TuneAbortedException) { stopped[v]++; }
                    dropped[v] += state.Comparisons.Sum(c => c.Candidates.Count(x => x.FailReason != null));
                    if (v != 2) continue;
                    failedLaunches += state.Runs.Count(r => r.StartupFailure);
                    launches += exec.Launches;
                }
            }
            Console.WriteLine($"        {failedLaunches} of {launches} launches failed. Now: {dropped[2]} settings dropped, {stopped[2]} tunes stopped, " +
                              $"known best in {ok[2]}/{n}. Rules of 1.1.0: {dropped[1]} dropped, {stopped[1]} stopped, known best in {ok[1]}/{n}. " +
                              $"Without failures: known best in {ok[0]}/{n}");
            T.Eq(0, stopped[2], "no tune stopped");
            T.True(dropped[2] <= 2, $"at most two settings dropped in {n} tunes ({dropped[2]})");
            T.True(ok[2] >= ok[0] - 3, $"known best in {ok[2]}/{n}, without failures {ok[0]}/{n}");
            T.True(dropped[2] < dropped[1] && stopped[2] <= stopped[1], "better than the rules of 1.1.0");
        });

        T.Run("spells of failed launches (3 to 6 in a row, as on the 5800X3D): no tune stopped, settings almost never dropped", () =>
        {
            int n = 160;
            var ok = new int[2];
            var dropped = new int[2];
            var stopped = new int[2];
            for (int i = 0; i < n; i++)
            {
                for (int v = 0; v < 2; v++)
                {
                    var rng = new Random(9300 + i);
                    int left = 0;
                    bool Spell(int launch)
                    {
                        if (left == 0 && rng.NextDouble() < 0.03) left = 3 + rng.Next(4);
                        if (left == 0) return false;
                        left--;
                        return true;
                    }
                    var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 9400 + i) { StartupFailOnLaunch = Spell, MarkStartupFailures = v == 1 };
                    var state = NewState();
                    try
                    {
                        var res = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true },
                            state, exec, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                        if (res.Final.ShortName == "vulkan w4 m6") ok[v]++;
                    }
                    catch (TuneAbortedException) { stopped[v]++; }
                    dropped[v] += state.Comparisons.Sum(c => c.Candidates.Count(x => x.FailReason != null && !x.EnvironmentFailure));
                }
            }
            Console.WriteLine($"        now: {dropped[1]} settings dropped as failing, {stopped[1]} tunes stopped, known best in {ok[1]}/{n}; " +
                              $"rules of 1.1.0: {dropped[0]} dropped, {stopped[0]} stopped, known best in {ok[0]}/{n}");
            T.True(stopped[1] <= n / 40, $"at most one tune in 40 stopped ({stopped[1]} of {n})");
            T.True(dropped[1] <= n / 20, $"at most one setting in 20 tunes dropped as failing ({dropped[1]} of {n} tunes)");
            T.True(dropped[1] < dropped[0] && stopped[1] <= stopped[0], "better than the rules of 1.1.0");
        });

        T.Run("the report shows the game and Unity versions the benchmark ran, not those of an older Player.log", () =>
        {
            var state = NewState();
            state.Profile.Game = new GameInfo { BuildId = "26308644", GameVersion = "15.0.0", UnityVersion = "6000.4.11f1" };
            Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 46) { GameVersion = "14.2.9" }, state);
            T.Eq("14.2.9", state.Profile.Game.GameVersion, "from the runs");
            T.Eq("6000.4.11f1", state.Profile.Game.UnityVersion, "kept when the runs don't say");
        });

        T.Run("DirectX 11 starting worker count: a third of the cores with SMT, half without (P-cores minus 3 on hybrids)", () =>
        {
            SystemProfile Prof(string name, int cores, int perCore) => new()
            {
                Cpu = ProfileTests.Cpu(name, CpuVendor.Amd, Enumerable.Repeat((perCore, (byte)0), cores).ToArray(), new[] { (0, cores, 96) }),
                Ram = ProfileTests.Ryzen7600X().Ram,
            };
            T.Eq(4, PriorRules.For(GraphicsApi.DX11, Prof("AMD Ryzen 7 7800X3D 8-Core Processor", 8, 1)).Config.Workers, "8 cores, SMT off: half");
            T.Eq(3, PriorRules.For(GraphicsApi.DX11, Prof("AMD Ryzen 7 5800X3D 8-Core Processor", 8, 2)).Config.Workers, "8 cores with SMT");
            T.Eq(2, PriorRules.For(GraphicsApi.DX11, ProfileTests.Ryzen7600X()).Config.Workers, "the reference PC: 6 cores with SMT");
            T.Eq(3, PriorRules.For(GraphicsApi.DX11, Prof("AMD Ryzen 5 7600 6-Core Processor", 6, 1)).Config.Workers, "6 cores, SMT off");
            T.Eq(2, PriorRules.For(GraphicsApi.DX11, Prof("Intel(R) Core(TM) i5-6500 CPU", 4, 1)).Config.Workers, "4 cores, no SMT: at least 2");
            SystemProfile Hybrid(int pThreads) => new()
            {
                Cpu = ProfileTests.Cpu("13th Gen Intel(R) Core(TM) i9-13900KS", CpuVendor.Intel,
                    Enumerable.Repeat((pThreads, (byte)1), 8).Concat(Enumerable.Repeat((1, (byte)0), 16)).ToArray(), new[] { (0, 24, 36) }),
                Ram = ProfileTests.Ryzen7600X().Ram,
            };
            T.Eq(5, PriorRules.For(GraphicsApi.DX11, Hybrid(1)).Config.Workers, "i9-13900KS with hyper-threading off: sized to the 8 P-cores");
            T.Eq(3, PriorRules.For(GraphicsApi.DX11, Hybrid(2)).Config.Workers, "the same CPU with hyper-threading on");
            T.Eq(6, PriorRules.For(GraphicsApi.Vulkan, Prof("AMD Ryzen 7 7800X3D 8-Core Processor", 8, 1)).Config.Workers, "Vulkan unchanged (cores minus 2)");
            T.True(PriorRules.For(GraphicsApi.DX11, Prof("AMD Ryzen 7 7800X3D 8-Core Processor", 8, 1)).Reasons.Any(r => r.Contains("without SMT", StringComparison.Ordinal)), "the reason says why");
            T.Eq(6, PriorRules.For(GraphicsApi.DX11, Prof("AMD Ryzen 9 7900 12-Core Processor", 12, 1)).Config.Workers, "12 cores on one L3, SMT off: 6");
        });
    }
}
