using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>
/// Exclusive vs borderless full screen: the game's display mode setting, and the tune's screen mode step for a game set to
/// exclusive full screen, which holds DirectX 11 back.
/// </summary>
public static class ScreenModeTests
{
    /// <summary>
    /// The reference truth with DirectX 11 <paramref name="gain"/> faster in borderless full screen (1% lows by half of that)
    /// and an optional factor for DirectX 12. Vulkan always runs borderless.
    /// </summary>
    private static Func<TuneConfig, (double, double, double)> Truth(double gain, double dx12 = 1.0) => c =>
    {
        var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Borderless = false });
        if (c.Api == GraphicsApi.Vulkan) return (a * 0.8, l * 0.8, l01 * 0.8);   // out of the way: this is about DirectX 11 and 12
        if (c.Api == GraphicsApi.DX12) return (a * dx12, l * dx12, l01 * dx12);
        return c.Borderless ? (a * gain, l * (1 + (gain - 1) / 2), l01 * (1 + (gain - 1) / 2)) : (a, l, l01);
    };

    private static TuneOptions Opts(TuneMode mode, ApiChoice api, GraphicsApi? current = null, bool borderless = true) => new()
    {
        Mode = mode, Api = api, CurrentApi = current, ShaderCacheWarm = true, AssumeYes = true, RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off, PriorityCheck = false, TryBorderless = borderless,
    };

    private static SystemProfile Profile()
    {
        var p = ProfileTests.Ryzen7600X();
        p.Game = new GameInfo { Screen = ScreenMode.Exclusive };
        p.Monitor = new MonitorInfo(2560, 1440, 144, 144);
        return p;
    }

    private static (TuneResult Result, TuneState State) Run(TuneOptions o, SimExecutor e, SystemProfile? p = null)
    {
        var s = new TuneState { SessionId = "sim", Profile = p ?? Profile(), CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        var r = new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        return (r, s);
    }

    /// <summary>
    /// A finished session of a game set to exclusive full screen on an i7-14700K-like truth (DirectX 11 10% faster borderless,
    /// DirectX 12 in between), with courses: a full tune, or the graphics API test ('--write-session &lt;dir&gt; screen').
    /// </summary>
    public static TuneState Session(bool apitest)
    {
        double dx11 = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.DX11, Workers = 2, ThreadingMode = 3, JobBatching = 0 }).Item1;
        double dx12 = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.DX12, Workers = 4, ThreadingMode = 3 }).Item1;
        var e = new SimExecutor(Truth(1.105, 1.07 * dx11 / dx12), Experiments.Gauss(0.7), 77) { ScreenOf = LogScreen, Traces = true, ServerCores = 0.6, GameCores = 2.6 };
        var p = Profile();
        p.Game!.Limits = new FrameLimits(true, null);
        var s = new TuneState { SessionId = "screen", Profile = p, ToolVersion = "1.9.0", SceneVersion = BenchScene.Version, CreatedUtc = DateTime.UtcNow };
        var o = Opts(TuneMode.Full, ApiChoice.Auto) with { PriorityCheck = true };
        var tuner = new Tuner(o, s, e, new SilentUi(), new NullStore());
        if (!apitest)
        {
            tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            s.Applied = true;
            s.AppliedChanges = new() { "boot.config job-worker-count: (absent) -> 2", "registry.txt display mode: exclusive full screen -> borderless full screen" };
            return s;
        }
        s.Kind = "apitest";
        s.TryBorderless = true;
        var first = s.Prior = tuner.ScreenPhaseAsync(PriorRules.For(GraphicsApi.DX11, p).Config, CancellationToken.None).GetAwaiter().GetResult();
        tuner.CompareAsync("apitest", "graphics API", first, new[] { GraphicsApi.Vulkan, GraphicsApi.DX12 }.Select(a => PriorRules.For(a, p).Config).ToList(), CancellationToken.None,
            tolerateCandidateFailures: true).GetAwaiter().GetResult();
        s.Finished = true;
        return s;
    }

    private static string LogScreen(TuneConfig c) => c.Borderless || c.Api == GraphicsApi.Vulkan ? ScreenModes.LogBorderless : ScreenModes.LogExclusive;

    public static void All()
    {
        T.Section("screen mode: exclusive vs borderless full screen");

        T.Run("the display mode setting: read, set and named as the game writes it", () =>
        {
            T.Eq("07UserSettings_0A50_2000", ScreenModes.Key, "the registry.txt key (from users' files and the game's code)");
            RegistryTxtDocument Doc(string? v) => RegistryTxtDocument.Parse(System.Text.Encoding.UTF8.GetBytes("a" + RegistryTxtDocument.Separator + "b\r\n" +
                (v == null ? "" : ScreenModes.Key + RegistryTxtDocument.Separator + v + "\r\n")));
            T.Eq(ScreenMode.Exclusive, ScreenModes.Read(Doc(null)), "no line: the game's default");
            T.Eq(ScreenMode.Exclusive, ScreenModes.Read((byte[]?)null), "no file");
            T.Eq(ScreenMode.Exclusive, ScreenModes.Read(Doc("0")), "0");
            T.Eq(ScreenMode.Borderless, ScreenModes.Read(Doc("1")), "1");
            T.Eq(ScreenMode.Borderless, ScreenModes.Read(Doc("2")), "2 (maximized: the same on Windows)");
            T.Eq(ScreenMode.Windowed, ScreenModes.Read(Doc("3")), "3");
            T.Eq(ScreenMode.Exclusive, ScreenModes.Read(Doc("abc")), "unreadable: the game's default");
            foreach (var v in new[] { null, "0" })
            {
                var d = Doc(v);
                T.True(ScreenModes.SetBorderless(d) && d.Get(ScreenModes.Key) == "1" && d.Get("a") == "b", $"{v ?? "(absent)"} becomes 1, the rest stays");
                T.True(!ScreenModes.SetBorderless(d), "nothing to do the second time");
            }
            T.True(!ScreenModes.SetBorderless(Doc("2")), "2 is borderless already");
            var set = GameVideoSettings.Identify(ScreenModes.Key)!;
            T.Eq("exclusive full screen", GameVideoSettings.ValueWords(set, null), "the settings test names the default");
            T.Eq("borderless full screen", GameVideoSettings.ValueWords(set, "1"), "and borderless");
        });

        T.Run("the game's log: its screen mode and resolution, and what a run's log says of the mode it was meant to have", () =>
        {
            var log = PlayerLogParser.Parse(new[]
            {
                "Failed to change display to ExclusiveFullscreen...reverting to FullscreenWindow", "SceneLoaded 2. Loader",
                "Resolution: 2560x1440", "FPS Limit: 60", "Fullscreen: FullScreenWindow", "CPU: Intel(R) Core(TM) i7-14700K",
            });
            T.Eq("FullScreenWindow", log.Screen, "screen");
            T.True(log.Resolution == (2560, 1440), "resolution");
            var none = PlayerLogParser.Parse(new[] { "Fullscreen: maybe", "Resolution: huge", "[Info] Fullscreen: FullScreenWindow is on" });
            T.True(none.Screen == "" && none.Resolution == null, "only the game's own lines count");
            T.Eq(ScreenModes.LogCheck.Fine, ScreenModes.Check(ScreenMode.Borderless, GraphicsApi.DX11, "FullScreenWindow"), "borderless as meant");
            T.Eq(ScreenModes.LogCheck.NotBorderless, ScreenModes.Check(ScreenMode.Borderless, GraphicsApi.DX11, "ExclusiveFullScreen"), "not borderless");
            T.Eq(ScreenModes.LogCheck.Fine, ScreenModes.Check(ScreenMode.Exclusive, GraphicsApi.DX11, "ExclusiveFullScreen"), "exclusive as meant");
            T.Eq(ScreenModes.LogCheck.FellBack, ScreenModes.Check(ScreenMode.Exclusive, GraphicsApi.DX11, "FullScreenWindow"), "DirectX 11 fell back to borderless");
            T.Eq(ScreenModes.LogCheck.Fine, ScreenModes.Check(ScreenMode.Exclusive, GraphicsApi.Vulkan, "FullScreenWindow"), "Vulkan always runs borderless");
            T.Eq(ScreenModes.LogCheck.Fine, ScreenModes.Check(ScreenMode.Exclusive, GraphicsApi.DX12, "FullScreenWindow"), "DirectX 12 runs the same in both");
            T.Eq(ScreenModes.LogCheck.Fine, ScreenModes.Check(ScreenMode.Exclusive, GraphicsApi.DX11, ""), "a log that does not say");
            T.Eq("exclusive full screen", ScreenModes.LogWords("ExclusiveFullScreen"), "words");
        });

        T.Run("a config in borderless full screen: its own name, hash and A/B spec; every other config as before", () =>
        {
            var p = Profile();
            var a = PriorRules.For(GraphicsApi.DX11, p).Config;
            var b = a with { Borderless = true };
            T.True(!a.Canonical.Contains("screen", StringComparison.Ordinal), "a config without it keeps its canonical form (old sessions' hashes)");
            T.True(a.Hash != b.Hash, "another config");
            T.Eq(a.ShortName + " borderless", b.ShortName, "name");
            T.True(ConfigText.Describe(b).EndsWith(", borderless full screen", StringComparison.Ordinal), "description");
            T.Eq("borderless full screen", ConfigText.Change(a, b, brief: true), "what it changes");
            T.Eq("exclusive full screen", ConfigText.Kept(a, b), "what stays when it loses");
            T.Eq(b.Hash, ConfigSpec.Parse(b.ShortName, p, null, GraphicsApi.DX11).Hash, "its name parses back");
            T.True(ConfigSpec.Parse("stock borderless", p, null, null) is { IsStock: true, Borderless: true }, "stock, borderless");
            T.Eq(b.Hash, Json.Deserialize<TuneConfig>(Json.Serialize(b))!.Hash, "JSON");
            T.True(!Json.Serialize(a).Contains("orderless", StringComparison.Ordinal), "not in the JSON of other configs");
            var vk = PriorRules.For(GraphicsApi.Vulkan, p).Config;
            T.True(!ConfigText.Change(b, vk).Contains("exclusive", StringComparison.Ordinal), "Vulkan always runs borderless: nothing said about exclusive");
            T.Eq("DirectX 11, borderless full screen", ConfigText.Change(vk, b, brief: true), "another API in borderless full screen");
            T.True(ConfigText.Describe(TuneConfig.Stock(GraphicsApi.DX11) with { Borderless = true }).Contains("borderless", StringComparison.Ordinal), "stock too");
        });

        T.Run("a quick DirectX 11 tune: +10% borderless is decided after one round, tuned on, and beats stock and your settings in exclusive", () =>
        {
            int n = 100, one = 0, won = 0;
            for (int i = 0; i < n; i++)
            {
                var e = new SimExecutor(Truth(1.10), SimulationTests.Gauss1, 7100 + i) { ScreenOf = LogScreen };
                var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), e);
                var rec = s.Comparisons.First();
                T.Eq(Tuner.ScreenPhase, rec.Phase, "the first comparison");
                T.True(!rec.Baseline.Borderless && rec.Candidates.Single().Config.Borderless, "exclusive is the baseline, borderless the candidate");
                if (r.Final.Borderless) won++;
                if (rec.Candidates[0].Rounds.Count != 1) continue;
                one++;
                T.Eq(3, rec.RunIndexes.Count, "one round: three runs");
                var order = rec.RunIndexes.Select(k => s.Runs[k - 1]).ToList();
                T.True(order[0].Config.Borderless && !order[1].Config.Borderless && order[2].Config.Borderless, "borderless, exclusive, borderless");
                T.True(order[0].Role == "candidate" && order[1].Role == "baseline", "roles as in every comparison");
                T.True(ConfigText.IsEarlyWin(rec.Candidates[0].Decision), "said so");
                T.Near(10, rec.Candidates[0].Decision.MeanAvgPct, 6, "about +10%");
                T.True(rec.Candidates[0].Rounds[0].AvgFps > rec.Candidates[0].Rounds[0].BaseAvgFps, "the candidate's frame rate is the candidate's");
                T.Eq(order[2].Index, s.Comparisons[1].RunIndexes[0], "the next step starts from the last borderless run");
                if (!r.Final.Borderless) continue;
                var confirm = s.Comparisons.Last(c => c.Phase == "confirm");
                T.True(confirm.Baseline.Borderless && confirm.Candidates.All(c => !c.Config.Borderless || !c.Config.IsStock), "stock runs in your own screen mode");
                T.True(s.Runs.Where(x => x.Counted && x.Phase is "workers").All(x => x.Config.Borderless), "every step after it is tuned borderless");
                T.True(s.FinalVsStockPct is > 10 and < 24, $"stock (6% behind) in exclusive full screen: {s.FinalVsStockPct:0.0}%");
            }
            Console.WriteLine($"        decided after one round in {one}/{n}, borderless in the result in {won}/{n}");
            T.True(one >= n * 0.95 && won >= n * 0.98, "nearly always");
        });

        T.Run("no difference: exclusive full screen stays; borderless clearly slower: one round, exclusive stays", () =>
        {
            int n = 400, changed = 0, early = 0;
            double runs = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), new SimExecutor(Truth(1.0), SimulationTests.Gauss1, 7300 + i));
                if (r.Final.Borderless) changed++;
                runs += s.Comparisons[0].RunIndexes.Count;
                if (s.Comparisons[0].Candidates[0].Rounds.Count == 1) early++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        identical in both: switched in {100.0 * changed / n:0.0}% of tunes, {runs / n:0.0} runs on average, decided after one round in {early}/{n}"));
            T.True(changed <= n * 0.05, "rarely switched without a gain, as rare as in every other comparison");
            T.Eq(0, early, "one round never decides between identical settings here");
            int kept = 0, oneRound = 0;
            for (int i = 0; i < 60; i++)
            {
                var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), new SimExecutor(Truth(0.90), SimulationTests.Gauss1, 7800 + i));
                if (!r.Final.Borderless) kept++;
                if (s.Comparisons[0] is { } c && c.Candidates[0].Rounds.Count == 1 && c.Candidates[0].Decision.Verdict == Verdict.Loss) oneRound++;
                T.True(s.Runs.Where(x => x.Counted && x.Phase == "workers").All(x => !x.Config.Borderless), "tuned in exclusive full screen");
            }
            T.True(kept == 60 && oneRound >= 55, $"kept {kept}/60, decided after one round {oneRound}/60");
        });

        T.Run("a small real gain (+3%) still gets its two rounds and is found", () =>
        {
            int n = 60, won = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), new SimExecutor(Truth(1.03), SimulationTests.Gauss1, 7900 + i));
                if (r.Final.Borderless) won++;
                T.True(s.Comparisons[0].Candidates[0].Rounds.Count >= 2 || ConfigText.IsEarlyWin(s.Comparisons[0].Candidates[0].Decision), "two rounds unless the first was clear");
            }
            Console.WriteLine($"        +3% found in {won}/{n}");
            T.True(won >= n * 0.8, "in most tunes");
        });

        T.Run("not agreed, or an API it does not matter for: no run in borderless full screen", () =>
        {
            foreach (var o in new[]
                     {
                         Opts(TuneMode.Quick, ApiChoice.DX11, borderless: false), Opts(TuneMode.Full, ApiChoice.Auto, borderless: false),
                         Opts(TuneMode.Quick, ApiChoice.Vulkan), Opts(TuneMode.Quick, ApiChoice.DX12),
                     })
            {
                var (r, s) = Run(o, new SimExecutor(Truth(1.10), SimulationTests.Gauss1, 8000));
                T.True(!r.Final.Borderless && s.Runs.All(x => !x.Config.Borderless) && s.Comparisons.All(c => c.Phase != Tuner.ScreenPhase), $"{o.Mode} {o.Api} {o.TryBorderless}");
            }
        });

        T.Run("full tune on DirectX 11: DirectX 12 beats it only in exclusive full screen (the i7-14700K); measured borderless, DirectX 11 stays", () =>
        {
            // DirectX 12 here: 8% faster than DirectX 11 in exclusive full screen, 2-3% slower than it borderless.
            double dx11 = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.DX11, Workers = 2, ThreadingMode = 3, JobBatching = 0 }).Item1;
            double dx12 = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.DX12, Workers = 4, ThreadingMode = 3 }).Item1;
            var truth = Truth(1.11, 1.08 * dx11 / dx12);
            int n = 60, dx12Before = 0, dx11Now = 0;
            for (int i = 0; i < n; i++)
            {
                if (Run(Opts(TuneMode.Full, ApiChoice.Auto, borderless: false), new SimExecutor(truth, SimulationTests.Gauss1, 8100 + i)).Result.Final.Api == GraphicsApi.DX12) dx12Before++;
                var (r, s) = Run(Opts(TuneMode.Full, ApiChoice.Auto), new SimExecutor(truth, SimulationTests.Gauss1, 8100 + i) { ScreenOf = LogScreen });
                if (r.Final is { Api: GraphicsApi.DX11, Borderless: true }) dx11Now++;
                var api = s.Comparisons.Single(c => c.Phase == "api");
                T.True(api.Baseline is { Api: GraphicsApi.DX11, Borderless: true } && api.Candidates.All(c => !c.Config.Borderless), "DirectX 11 borderless is the baseline of the API step");
                var m = ApiMeasurement.FromState(s, "full tune")!;
                T.True(m.Dx11Borderless == true && m.HoldsFor(true), "the measurement says how DirectX 11 ran");
            }
            Console.WriteLine($"        exclusive only: DirectX 12 in {dx12Before}/{n}; with the screen mode step: DirectX 11 borderless in {dx11Now}/{n}");
            T.True(dx12Before >= n * 0.9 && dx11Now >= n * 0.9, "the step changes the API result");
        });

        T.Run("a game on DirectX 12: DirectX 11 enters the comparison borderless, without a step of its own", () =>
        {
            double dx11 = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.DX11, Workers = 2, ThreadingMode = 3, JobBatching = 0 }).Item1;
            double dx12 = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.DX12, Workers = 4, ThreadingMode = 3 }).Item1;
            var truth = Truth(1.13, 1.05 * dx11 / dx12);
            foreach (var mode in new[] { TuneMode.Quick, TuneMode.Full })
            {
                var (r, s) = Run(Opts(mode, ApiChoice.Auto, GraphicsApi.DX12), new SimExecutor(truth, SimulationTests.Gauss1, 8300 + (int)mode));
                T.True(s.Comparisons.All(c => c.Phase != Tuner.ScreenPhase), $"{mode}: no step");
                var api = s.Comparisons.Single(c => c.Phase == "api");
                T.True(api.Candidates.Single(c => c.Config.Api == GraphicsApi.DX11).Config.Borderless && api.Baseline is { Api: GraphicsApi.DX12, Borderless: false }, $"{mode}: DirectX 11 borderless");
                T.True(r.Final is { Api: GraphicsApi.DX11, Borderless: true }, $"{mode}: it wins");
                T.True(TuneSummary.Steps(s).First(x => x.Step == "Graphics API").Result.Contains("borderless", StringComparison.Ordinal), $"{mode}: the result says so");
            }
        });

        T.Run("borderless full screen that the game can't run (or runs in exclusive) is dropped, and the tune goes on in exclusive", () =>
        {
            foreach (bool rejected in new[] { true, false })
            {
                var e = rejected ? new SimExecutor(Truth(1.1), SimulationTests.Gauss1, 8400) { RejectWhen = c => c.Borderless }
                    : new SimExecutor(Truth(1.1), SimulationTests.Gauss1, 8401) { FailWhen = c => c.Borderless };
                var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), e);
                T.True(s.Finished && !r.Final.Borderless, "finished in exclusive full screen");
                var rec = s.Comparisons.First(c => c.Phase == Tuner.ScreenPhase);
                T.True(rec.Candidates[0].FailReason != null && rec.Winner == null, "dropped");
                T.True(TuneSummary.Steps(s).Any(x => x.Step == "Screen mode"), "in the steps");
            }
        });

        T.Run("a DirectX 11 run that fell back from exclusive to borderless is measured again (at most twice), never the reason of a win", () =>
        {
            var e = new SimExecutor(Truth(1.0), SimulationTests.Gauss1, 8500) { FellBackOnLaunch = (n, c) => !c.Borderless && n is 3 or 5 };
            var (_, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), e);
            var again = s.Runs.Where(x => x.Disturbed && x.FailReason!.Contains("could not switch to exclusive full screen", StringComparison.Ordinal)).ToList();
            T.True(again.Count >= 1 && again.All(x => !x.Counted), $"{again.Count} not counted");
            // A PC on which it always falls back: every run counted after two repeats, and the tune finishes.
            var ui = new SilentUi();
            var always = new SimExecutor(Truth(1.0), SimulationTests.Gauss1, 8501) { FellBackOnLaunch = (_, c) => !c.Borderless };
            var st = new TuneState { SessionId = "x", Profile = Profile() };
            new Tuner(Opts(TuneMode.Quick, ApiChoice.DX11), st, always, ui, new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(st.Finished, "never stops the tune");
            T.Eq(2, st.Runs.Count(x => x.Disturbed), "two repeats in the whole session, not two for every run");
            T.True(st.Notes.Any(x => x.Contains("could not switch to exclusive full screen 3 times in a row", StringComparison.Ordinal)), "and a note");
        });

        T.Run("a resumed tune keeps the screen mode step's result and does not measure it again", () =>
        {
            var state = new TuneState { SessionId = "sim", Profile = Profile() };
            var o = Opts(TuneMode.Quick, ApiChoice.DX11);
            T.Throws<OperationCanceledException>(() => new Tuner(o, state, new SimExecutor(Truth(1.10), SimulationTests.Gauss1, 8601) { ThrowAfterRuns = 5 }, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult(), "stopped after the step");
            T.Eq(Tuner.ScreenPhase, state.Comparisons.Single().Phase, "the step was done");
            var back = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            T.True(back.TryBorderless && back.Comparisons[0].CandidateAround, "kept in the session file");
            int before = back.Runs.Count;
            var res = new Tuner(o with { TryBorderless = back.TryBorderless }, back, new SimExecutor(Truth(1.10), SimulationTests.Gauss1, 8602), new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(res.Final.Borderless, "goes on borderless");
            T.True(back.Runs.Skip(before).All(r => r.ComparisonId != back.Comparisons[0].Id), "not measured again");
        });

        T.Run("when one round settles it: 6% and four times the noise, with 1% lows that agree", () =>
        {
            var o = new DecisionOptions();
            RoundDelta D(double avg, double low) => new() { DAvgPct = avg, DLow1Pct = low };
            var quiet = new NoiseEstimate(0.6, 1.5, 6);
            T.Eq(Verdict.Win, Tuner.SettledBy(D(9.6, 5.2), quiet, o)!.Value.Verdict, "+9.6%");
            T.Eq(Verdict.Win, Tuner.SettledBy(D(6.1, -1.9), quiet, o)!.Value.Verdict, "+6.1%, lows within the allowed loss");
            T.True(Tuner.SettledBy(D(5.9, 5), quiet, o) == null, "+5.9%: a second round");
            T.True(Tuner.SettledBy(D(9, -3), quiet, o) == null, "worse 1% lows: a second round");
            T.Eq(Verdict.Loss, Tuner.SettledBy(D(-6.2, 0), quiet, o)!.Value.Verdict, "-6.2%");
            T.True(Tuner.SettledBy(D(-6.2, 6), quiet, o) == null, "slower but smoother: a second round");
            T.True(Tuner.SettledBy(D(9, 5), new NoiseEstimate(2.0, 4, 6), o) == null, "+9% at 2% noise: a second round");
            T.Eq(Verdict.Win, Tuner.SettledBy(D(10.5, 5), new NoiseEstimate(2.0, 4, 6), o)!.Value.Verdict, "+10.5% at 2% noise");
        });

        T.Run("identical settings with the candidate around the baseline: false winners as rare as in every comparison", () =>
        {
            foreach (var noise in new[] { SimulationTests.Gauss1, Experiments.Gauss(2.0) })
            {
                int n = 3000, wins = 0, usual = 0, early = 0;
                for (int i = 0; i < n; i++)
                {
                    var p = Profile();
                    var a = PriorRules.For(GraphicsApi.DX11, p).Config;
                    ComparisonRecord Compare(bool step) => new Tuner(Opts(TuneMode.Quick, ApiChoice.DX11), new TuneState { SessionId = "aa", Profile = p },
                            new SimExecutor(_ => (116.7, 64, 40), noise, 90000 + i), new SilentUi(), new NullStore())
                        .CompareAsync(Tuner.ScreenPhase, "A/A", a, new[] { a with { Borderless = true } }, CancellationToken.None, candidateAround: step, settleEarly: step)
                        .GetAwaiter().GetResult();
                    var rec = Compare(true);
                    if (rec.Candidates[0].Decision.Verdict == Verdict.Win) wins++;
                    if (rec.Candidates[0].Rounds.Count == 1) early++;
                    if (Compare(false).Candidates[0].Decision.Verdict == Verdict.Win) usual++;
                }
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        first comparison of a session, {noise.Name}: false winners {100.0 * wins / n:0.00}% (the usual order: {100.0 * usual / n:0.00}%), decided after one round {100.0 * early / n:0.00}%"));
                T.True(wins <= usual + 0.015 * n && 100.0 * early / n <= 2.0, "no more than in the usual order");
            }
        });

        T.Run("the candidate around the baseline gives the same difference and margin as the usual order", () =>
        {
            // The same truth without noise: +10% either way round, and both frame rates where they belong.
            var p = Profile();
            var a = PriorRules.For(GraphicsApi.DX11, p).Config;
            var none = Experiments.Gauss(0.0001);
            var usual = new Tuner(Opts(TuneMode.Quick, ApiChoice.DX11), new TuneState { SessionId = "u", Profile = p }, new SimExecutor(Truth(1.10), none, 1), new SilentUi(), new NullStore())
                .CompareAsync("x", "x", a, new[] { a with { Borderless = true } }, CancellationToken.None).GetAwaiter().GetResult();
            var state = new TuneState { SessionId = "r", Profile = p };
            var around = new Tuner(Opts(TuneMode.Quick, ApiChoice.DX11), state, new SimExecutor(Truth(1.10), none, 1), new SilentUi(), new NullStore())
                .CompareAsync("x", "x", a, new[] { a with { Borderless = true } }, CancellationToken.None, candidateAround: true).GetAwaiter().GetResult();
            var (cu, ca) = (usual.Candidates[0], around.Candidates[0]);
            T.Eq(5, around.RunIndexes.Count, "A B A B A");
            T.Near(cu.Decision.MeanAvgPct, ca.Decision.MeanAvgPct, 0.05, "average");
            T.Near(cu.Decision.MeanLow1Pct, ca.Decision.MeanLow1Pct, 0.05, "1% lows");
            T.Near(cu.Rounds[0].AvgFps, ca.Rounds[0].AvgFps, 0.1, "the candidate's frame rate");
            T.Near(cu.Rounds[0].BaseAvgFps, ca.Rounds[0].BaseAvgFps, 0.1, "the baseline's");
            T.Near(cu.MarginAvgPct!.Value, ca.MarginAvgPct!.Value, 0.15, "margin");
            T.Eq(Verdict.Win, ca.Decision.Verdict, "win");
            T.True(Tuner.MeasureNoise(state).Samples >= 2, "its runs teach the session's noise too");
        });

        T.Run("the reports: a screen mode step, stock and your settings in exclusive full screen, what borderless needs, and the setting that changed", () =>
        {
            var p = Profile();
            p.Monitor = new MonitorInfo(2560, 1440, 60, 165);
            var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), new SimExecutor(Truth(1.10), SimulationTests.Gauss1, 8701) { ScreenOf = LogScreen }, p);
            T.True(r.Final.Borderless, "borderless won");
            string txt = ReportBuilder.Text(s), html = ReportBuilder.Html(s);
            string flat = string.Join(" ", txt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            T.True(TuneSummary.Headline(s).Text.Contains("Northwood's stock settings", StringComparison.Ordinal), "the gain is over all of stock, not its boot.config alone");
            var step = TuneSummary.Steps(s).Single(x => x.Step == "Screen mode");
            T.True(step.Result == "borderless full screen (was exclusive full screen)" && step.Tone == Tone.Good, step.Result);
            T.True(flat.Contains(ScreenModes.Key + " = 1", StringComparison.Ordinal), "the setting in the text report");
            T.True(flat.Contains("60 Hz now, although your monitor can do 165 Hz", StringComparison.Ordinal), "Windows' refresh rate");
            T.True(flat.Contains("G-SYNC", StringComparison.Ordinal), "G-SYNC on an NVIDIA GPU");
            T.True(flat.Contains("One round is enough there", StringComparison.Ordinal), "how the step works");
            T.True(html.Contains("registry.txt display mode", StringComparison.Ordinal) && html.Contains("compared with exclusive full screen", StringComparison.Ordinal), "HTML");
            // Without the step nothing of it shows.
            var (_, plain) = Run(Opts(TuneMode.Quick, ApiChoice.DX11, borderless: false), new SimExecutor(Truth(1.10), SimulationTests.Gauss1, 8702) { ScreenOf = LogScreen, MainThreadPct = 90, GpuPct = 41 });
            string other = ReportBuilder.Text(plain);
            T.True(TuneSummary.Steps(plain).All(x => x.Step != "Screen mode") && !other.Contains("One round is enough there", StringComparison.Ordinal), "no row, no note");
            // DirectX 11 waited in every frame and nobody measured borderless: said, with what the wait costs.
            var hint = MoreFps.Of(plain).Single(m => m.Title == "Screen mode");
            T.True(hint.Text.Contains("waited 0.", StringComparison.Ordinal) && hint.Text.Contains("if you say yes to borderless full screen", StringComparison.Ordinal), hint.Text);
            T.True(MoreFps.Of(s).All(m => m.Title != "Screen mode"), "measured: nothing more to say about it");
            T.True(TuneSummary.Headline(plain).Text.Contains("stock boot.config", StringComparison.Ordinal) || plain.Final!.IsStock || plain.FinalVsStockPct == null, "the usual headline");
            T.True(TuneSummary.Bottleneck(plain)!.Value.Text.StartsWith("exclusive full screen: DirectX 11 waited about 0.9 ms in every frame", StringComparison.Ordinal) ||
                   TuneSummary.Bottleneck(plain)!.Value.Text.Contains("waited about", StringComparison.Ordinal), TuneSummary.Bottleneck(plain)!.Value.Text);
            T.True(!TuneSummary.Bottleneck(s)!.Value.Text.Contains("waited", StringComparison.Ordinal), "no wait at 98.5% busy");
        });

        T.Run("a measured graphics API only counts for the screen mode DirectX 11 ran in", () =>
        {
            ApiMeasurement M(GraphicsApi fastest, bool borderless) => new() { Fastest = fastest, Clear = true, Dx11Borderless = borderless };
            T.True(M(GraphicsApi.DX11, false).HoldsFor(true) && M(GraphicsApi.DX11, false).HoldsFor(false), "DirectX 11 fastest even in exclusive: always");
            T.True(!M(GraphicsApi.DX12, false).HoldsFor(true), "DirectX 12 beat a DirectX 11 in exclusive full screen: nothing about borderless");
            T.True(M(GraphicsApi.DX12, false).HoldsFor(false), "but it holds for a game that stays in exclusive");
            T.True(M(GraphicsApi.DX12, true).HoldsFor(true) && !M(GraphicsApi.DX12, true).HoldsFor(false), "measured borderless");
            var old = Json.Deserialize<ApiMeasurement>("{\"fastest\":\"DX12\",\"clear\":true}")!;
            T.True(old.Dx11Borderless == null && !old.HoldsFor(true) && old.HoldsFor(false), "an older version's record counts as exclusive");
            // A game set to borderless by its player: the runs' logs say so.
            var (_, s) = Run(Opts(TuneMode.Full, ApiChoice.Auto, borderless: false), new SimExecutor(Truth(1.0), SimulationTests.Gauss1, 8801) { ScreenOf = _ => ScreenModes.LogBorderless });
            T.True(ApiMeasurement.FromState(s, "full tune")!.Dx11Borderless == true, "from the logs");
            var (_, x) = Run(Opts(TuneMode.Full, ApiChoice.Auto, borderless: false), new SimExecutor(Truth(1.0), SimulationTests.Gauss1, 8802) { ScreenOf = LogScreen });
            T.True(ApiMeasurement.FromState(x, "full tune")!.Dx11Borderless == false, "exclusive, from the logs");
            var (_, u) = Run(Opts(TuneMode.Full, ApiChoice.Auto, borderless: false), new SimExecutor(Truth(1.0), SimulationTests.Gauss1, 8803));
            T.True(ApiMeasurement.FromState(u, "full tune")!.Dx11Borderless == null, "not said");
        });

        T.Run("the graphics API test: DirectX 11 borderless is the result when nothing beats it", () =>
        {
            var p = Profile();
            var o = Opts(TuneMode.Quick, ApiChoice.Auto);
            var s = new TuneState { Kind = "apitest", SessionId = "api", Profile = p, TryBorderless = true };
            var tuner = new Tuner(o, s, new SimExecutor(Truth(1.10, 0.95), SimulationTests.Gauss1, 8901) { ScreenOf = LogScreen }, new SilentUi(), new NullStore());
            var dx11 = tuner.ScreenPhaseAsync(PriorRules.For(GraphicsApi.DX11, p).Config, CancellationToken.None).GetAwaiter().GetResult();
            T.True(dx11.Borderless, "the step's winner");
            tuner.CompareAsync("apitest", "graphics API", dx11, new[] { PriorRules.For(GraphicsApi.DX12, p).Config }, CancellationToken.None, tolerateCandidateFailures: true).GetAwaiter().GetResult();
            s.Finished = true;
            T.True(TuneSummary.Headline(s).Text.Contains("DirectX 11 in borderless full screen", StringComparison.Ordinal), TuneSummary.Headline(s).Text);
            T.True(TuneSummary.ScreenResult(s)!.StartsWith("DirectX 11 in borderless vs exclusive full screen: clearly faster in the first round", StringComparison.Ordinal), TuneSummary.ScreenResult(s)!);
            var figures = ResultNumbers.Of(s)!;
            T.True(figures.BeforeName == "Exclusive full screen" && figures.AfterName == "Borderless full screen" && figures.Avg.Pct > 5, "the figures are the step's");
            T.True(ReportBuilder.Text(s).Contains("borderless vs exclusive", StringComparison.Ordinal) && ReportBuilder.Html(s).Contains("borderless vs exclusive", StringComparison.Ordinal), "in the reports");
        });

        T.Run("the ready check of the other tests mentions exclusive full screen with DirectX 11 only", () =>
        {
            T.True(ReadyRules.Screen(ScreenMode.Exclusive, null) is { Ok: false, Label: "Screen mode" } && ReadyRules.Screen(ScreenMode.Exclusive, GraphicsApi.DX11) != null, "DirectX 11, also as the default");
            T.True(ReadyRules.Screen(ScreenMode.Exclusive, GraphicsApi.DX12) == null && ReadyRules.Screen(ScreenMode.Borderless, GraphicsApi.DX11) == null &&
                   ReadyRules.Screen(null, null) == null, "nothing else");
        });

        T.Run("another shape than the desktop's gets black bars in borderless full screen", () =>
        {
            var m = new MonitorInfo(1920, 1080, 144, 144);
            T.True(m.OtherShape(1280, 960) && m.OtherShape(1440, 1080) && m.OtherShape(1680, 1050) && m.OtherShape(2560, 1080), "4:3, 16:10 and 21:9 on 16:9");
            T.True(!m.OtherShape(1280, 720) && !m.OtherShape(1366, 768) && !m.OtherShape(2560, 1440) && !m.OtherShape(0, 0), "16:9 at any size");
        });
    }
}
