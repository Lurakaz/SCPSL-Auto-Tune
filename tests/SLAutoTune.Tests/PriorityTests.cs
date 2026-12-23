using System.Globalization;
using System.Xml;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>
/// High priority: configs and specs, the tune's priority check and the affinity and priority test, Game priority's
/// settings, task definition and the parsing of other programs' rules, the CPU clock analysis, and AMD's core types.
/// </summary>
public static class PriorityTests
{
    private static (int, byte)[] Cores(int count, int threads, byte eff = 0) => Enumerable.Repeat((threads, eff), count).ToArray();

    /// <summary>A Ryzen AI 9 HX 370 whose Zen 5 cores Windows reports as a higher efficiency class than its Zen 5c cores.</summary>
    public static CpuInfo StrixPointClasses() => ProfileTests.Cpu("AMD Ryzen AI 9 HX 370 w/ Radeon 890M", CpuVendor.Amd,
        Cores(4, 2, 1).Concat(Cores(8, 2, 0)).ToArray(), new[] { (0, 4, 16), (4, 8, 8) });

    /// <summary>A Ryzen 5 8500G: 2 Zen 4 and 4 Zen 4c cores in one complex (one L3).</summary>
    public static CpuInfo Phoenix2() => ProfileTests.Cpu("AMD Ryzen 5 8500G w/ Radeon 740M Graphics", CpuVendor.Amd,
        Cores(2, 2, 1).Concat(Cores(4, 2, 0)).ToArray(), new[] { (0, 6, 16) });

    private static TuneState NewState(SystemProfile p) => new() { SessionId = "sim", Profile = p };

    private static TuneOptions Opts(TuneMode mode = TuneMode.Quick, bool priority = true) => new()
    {
        Mode = mode,
        Api = mode == TuneMode.Quick ? ApiChoice.DX11 : ApiChoice.Auto,
        CurrentApi = GraphicsApi.DX11,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off,
        PriorityCheck = priority,
    };

    /// <summary>The reference truth, with the game <paramref name="factor"/> times as fast at high priority.</summary>
    public static Func<TuneConfig, (double, double, double)> WithPriority(double factor) => c =>
    {
        var (a, l, l01) = SimulationTests.ReferenceTruth(c);
        return c.HighPriority ? (a * factor, l * factor, l01 * factor) : (a, l, l01);
    };

    private static TuneResult Run(TuneOptions o, TuneState s, SimExecutor e, SilentUi? ui = null)
        => new Tuner(o, s, e, ui ?? new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static int PriorityLaunches(SimExecutor e) => e.Launched.Count(x => x.Config.HighPriority);

    public static void All()
    {
        T.Section("high priority");

        T.Run("configs: canonical form and hash unchanged without it, prio=high with it", () =>
        {
            var c = new TuneConfig();
            T.Eq("api=dx11;mode=3;w=2;bg=2;sync=-;gfxjobs=1;spin=500000;batch=1", c.Canonical, "no priority: as before");
            var h = c with { HighPriority = true };
            T.True(h.Canonical.EndsWith(";prio=high", StringComparison.Ordinal) && h.Hash != c.Hash, "high priority: its own hash");
            T.Eq("dx11 w2 m3 prio=high", h.ShortName, "short name");
            var both = c with { AffinityMask = 0xFFC, HighPriority = true };
            T.True(both.Canonical.EndsWith(";aff=FFC;prio=high", StringComparison.Ordinal) && both.ShortName.EndsWith("aff=FFC prio=high", StringComparison.Ordinal), "with CPUs too");
            var back = Json.Deserialize<TuneConfig>(Json.Serialize(h))!;
            T.True(back.HighPriority && back.Hash == h.Hash, "JSON round trip");
            T.True(!Json.Serialize(c).Contains("highPriority", StringComparison.Ordinal), "not written when off (older sessions read the same)");
        });

        T.Run("specs: prio=high, prio=normal, high-priority; anything else is refused", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var boot = System.Text.Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1\ngfx-threading-mode=6\n");
            T.True(ConfigSpec.Parse("current prio=high", p, boot, GraphicsApi.DX11).HighPriority, "prio=high");
            T.True(ConfigSpec.Parse("current,high-priority", p, boot, GraphicsApi.DX11).HighPriority, "high-priority");
            T.True(!ConfigSpec.Parse("current prio=normal", p, boot, GraphicsApi.DX11).HighPriority, "prio=normal");
            T.True(ConfigSpec.Parse("dx11 w2 m3 cpus=2-11 prio=high", p, boot, GraphicsApi.DX11) is { HighPriority: true, AffinityMask: 0xFFC }, "with CPUs");
            T.Throws<FormatException>(() => ConfigSpec.Parse("current prio=fast", p, boot, GraphicsApi.DX11), "prio=fast");
        });

        T.Run("words: what high priority changes", () =>
        {
            var b = new TuneConfig();
            var h = b with { HighPriority = true };
            T.Eq("the game at high priority (CPU, GPU and I/O priority High, priority boost on)", ConfigText.Change(b, h), "change");
            T.Eq("high priority", ConfigText.Change(b, h, brief: true), "brief");
            T.Eq("normal priority", ConfigText.Change(h, b, brief: true), "back to normal");
            T.True(ConfigText.Describe(h).EndsWith(", the game at high priority (CPU, GPU and I/O priority High, priority boost on)", StringComparison.Ordinal), "describe");
            T.Eq("only CPUs 2-11, high priority", ConfigText.Change(b, h with { AffinityMask = 0xFFC }, brief: true), "CPUs and priority");
        });

        T.Run("what differs from high priority or from Windows' defaults", () =>
        {
            var high = new GamePriority.Snapshot(GamePriority.HighClass, false, GamePriority.IoHigh, GamePriority.GpuHigh);
            var normal = new GamePriority.Snapshot(GamePriority.NormalClass, false, GamePriority.IoNormal, GamePriority.GpuNormal);
            T.True(GamePriority.Differences(high, high: true).Count == 0 && GamePriority.Differences(normal, high: false).Count == 0, "as asked: nothing");
            T.True(GamePriority.Differences(normal, high: true).SequenceEqual(new[] { "CPU priority Normal", "I/O priority Normal", "GPU priority Normal" }), "normal vs high");
            T.True(GamePriority.Differences(high with { BoostDisabled = true }, high: true).SequenceEqual(new[] { "priority boost off" }), "boost off");
            T.True(GamePriority.Differences(new GamePriority.Snapshot(GamePriority.HighClass, null, null, null), high: false).SequenceEqual(new[] { "CPU priority High" }),
                "unread parts are not compared");
            T.Eq("CPU High, I/O High, GPU High, boost on", high.Text, "text");
        });

        T.Run("the tune's check: really faster at high priority is found, informational", () =>
        {
            int faster = 0, n = 20;
            for (int i = 0; i < n; i++)
            {
                var state = NewState(ProfileTests.Ryzen7600X());
                var e = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5000 + i);
                var res = Run(Opts(), state, e);
                T.True(!res.Final.HighPriority && state.Final is { HighPriority: false }, "the result never has it (boot.config cannot set it)");
                T.True(state.Priority is { Kind: GamePriority.KindPriority }, "the check ran");
                if (state.Priority!.Outcome == AffinityOutcome.Faster) faster++;
            }
            T.True(faster >= n * 0.85, $"faster in {faster}/{n}");
        });

        T.Run("the tune's check: no effect costs one quick round most of the time", () =>
        {
            int fullComparisons = 0, wins = 0, slower = 0, n = 40;
            for (int i = 0; i < n; i++)
            {
                var state = NewState(ProfileTests.Ryzen7600X());
                var e = new SimExecutor(WithPriority(1.0), SimulationTests.Gauss1, 5100 + i);
                Run(Opts(), state, e);
                if (state.Comparisons.Any(c => c.Phase == "priority")) fullComparisons++;
                if (state.Priority!.Outcome == AffinityOutcome.Faster) wins++;
                if (state.Priority.Outcome == AffinityOutcome.Slower) slower++;
                T.True(PriorityLaunches(e) >= 1, "measured");
            }
            T.True(wins <= 2, $"no false wins ({wins}/{n})");
            T.True(slower <= 3, $"nor called slower by chance, which would advise against Game priority ({slower}/{n})");
            T.True(fullComparisons <= n * 0.7, $"a full comparison in {fullComparisons}/{n}");
        });

        T.Run("turned off, or another program sets the priority: not measured", () =>
        {
            var off = NewState(ProfileTests.Ryzen7600X());
            var e1 = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5200);
            Run(Opts(priority: false), off, e1);
            T.True(off.Priority is { Outcome: AffinityOutcome.Skipped } && PriorityLaunches(e1) == 0, "--no-priority-check: never");
            T.True(TuneSummary.Steps(off).Single(r => r.Step == "High priority") is { Result: "not tested" }, "the report says so");

            var lasso = NewState(ProfileTests.Ryzen7600X());
            var e2 = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5201) { PriorityOther = "CPU priority High" };
            Run(Opts(), lasso, e2);
            T.True(lasso.Priority is { Outcome: AffinityOutcome.NotMeasured } p && p.Note.Contains("Process Lasso", StringComparison.Ordinal) &&
                   p.Note.Contains("CPU priority High", StringComparison.Ordinal), "the runs at normal priority were not: not measured");
            T.True(lasso.Runs.Where(r => r.Counted && !r.Config.HighPriority).All(r => r.PriorityOther == "CPU priority High"), "the runs record it");

            // This version sets the priority back within a second: a change that did not come back is noted, the result counts.
            var setBack = NewState(ProfileTests.Ryzen7600X());
            var e4 = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5203)
                { PriorityOther = "CPU priority High, I/O priority High, GPU priority High", PriorityBy = "Process Lasso (running)", PriorityResets = 0 };
            Run(Opts(), setBack, e4);
            T.True(setBack.Priority is { Outcome: not AffinityOutcome.NotMeasured } sb && sb.Note.Contains("set by Process Lasso (running)", StringComparison.Ordinal) &&
                   sb.Note.Contains("set its own priority back", StringComparison.Ordinal), $"set back once at the start: measured, with a note: {setBack.Priority?.Note}");
            var fought = NewState(ProfileTests.Ryzen7600X());
            var e5 = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5204)
                { PriorityOther = "CPU priority High", PriorityBy = "Process Lasso (running)", PriorityResets = 7 };
            Run(Opts(), fought, e5);
            T.True(fought.Priority is { Outcome: AffinityOutcome.NotMeasured } fp && fp.Note.Contains("set back 7 times", StringComparison.Ordinal) &&
                   fp.Note.Contains("set by Process Lasso", StringComparison.Ordinal), $"changed again and again: not measured: {fought.Priority?.Note}");
            T.True(fought.Runs.First(r => r.PriorityOther != null).PriorityContested && !setBack.Runs.First(r => r.PriorityOther != null).PriorityContested,
                "contested from 3 resets on");

            var partial = NewState(ProfileTests.Ryzen7600X());
            var e3 = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5202) { PriorityPartial = "GPU priority Normal" };
            Run(Opts(), partial, e3);
            T.True(partial.Priority!.Note.Contains("Windows did not keep all of high priority: GPU priority Normal", StringComparison.Ordinal),
                $"a part Windows did not keep is said: {partial.Priority.Note}");
        });

        T.Run("a failure in the priority check never stops the tune; a resume runs only the check again", () =>
        {
            var rejected = NewState(ProfileTests.Ryzen7600X());
            var e1 = new SimExecutor(WithPriority(1.05), SimulationTests.Gauss1, 5300) { RejectWhen = c => c.HighPriority };
            var r1 = Run(Opts(), rejected, e1);
            T.True(rejected.Finished && r1.Final != null, "finished");
            T.True(rejected.Priority is { Outcome: AffinityOutcome.Failed } a && a.Note.StartsWith("could not be measured at high priority", StringComparison.Ordinal), "failed, with the reason");
            T.True(TuneSummary.Steps(rejected).Single(r => r.Step == "High priority") is { Tone: Tone.Bad }, "the report shows it");

            var truth = WithPriority(1.05);
            var first = new SimExecutor(truth, SimulationTests.Gauss1, 5301);
            Run(Opts(), NewState(ProfileTests.Ryzen7600X()), first);
            int before = first.Launched.FindIndex(x => x.Config.HighPriority);
            T.True(before > 0, "the check launched");
            var state = NewState(ProfileTests.Ryzen7600X());
            var crashing = new SimExecutor(truth, SimulationTests.Gauss1, 5301) { ThrowAfterRuns = before };
            T.Throws<OperationCanceledException>(() => Run(Opts(), state, crashing), "stopped at the run at high priority");
            T.True(!state.Finished && state.Final != null && state.Priority is { Outcome: AffinityOutcome.Pending }, "stopped after the final check");
            var restored = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            var resumed = new SimExecutor(truth, SimulationTests.Gauss1, 5302);
            Run(Opts(), restored, resumed);
            T.True(restored.Finished && restored.Priority!.Outcome != AffinityOutcome.Pending, "finished, with an outcome");
            T.True(resumed.MeasuredRuns <= 9, $"only the priority check ran again ({resumed.MeasuredRuns} measured runs)");
        });

        T.Run("report: the step, the result, Game priority and JSON", () =>
        {
            var state = NewState(ProfileTests.Ryzen7600X());
            Run(Opts(), state, new SimExecutor(WithPriority(1.06), SimulationTests.Gauss1, 5400));
            T.Eq(AffinityOutcome.Faster, state.Priority!.Outcome, "faster");
            var row = TuneSummary.Steps(state).Single(r => r.Step == "High priority");
            T.True(row.Tone == Tone.Good && row.Result.StartsWith("faster at high priority", StringComparison.Ordinal) && row.Details.Contains("Game priority (menu 8)", StringComparison.Ordinal),
                $"step row: {row.Result} / {row.Details}");
            string text = ReportBuilder.Text(state);
            string flat = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            T.True(flat.Contains("Priority The game at high priority (CPU, GPU and I/O priority High, priority boost on): faster", StringComparison.Ordinal) &&
                   flat.Contains("Game priority (menu 8) sets it each time the game starts", StringComparison.Ordinal), "text report: the finding and Game priority");
            T.True(text.Contains("High priority (quick check)", StringComparison.Ordinal), "text report: the comparisons");
            T.True(ReportBuilder.Html(state).Contains("<div>Priority</div>", StringComparison.Ordinal), "html report");
            var back = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            T.True(back.Priority is { Outcome: AffinityOutcome.Faster, Kind: GamePriority.KindPriority }, "JSON round trip");
            var older = Json.Deserialize<TuneState>(Json.Serialize(state).Replace("\"priority\"", "\"unknownField\"", StringComparison.Ordinal))!;
            T.True(older.Priority == null && TuneSummary.Steps(older).All(r => r.Step != "High priority"), "older sessions: no priority row");

            var m = PriorityMeasurement.FromState(state, "quick tune")!;
            T.True(m.Outcome == AffinityOutcome.Faster && m.AvgPct > 3 && m.Words().Contains("faster (quick tune", StringComparison.Ordinal), m.Words());
        });

        T.Run("the affinity and priority test: high priority measured after the sets, in its own comparison", () =>
        {
            var state = AffinityTests.AffinityTestState(AffinityTests.R7700());
            var e = new SimExecutor(c =>
            {
                var (a, l, l01) = SimulationTests.ReferenceTruth(c);
                double f = c.HighPriority ? 1.04 : 1.0;
                return (a * f, l * f, l01 * f);
            }, SimulationTests.Gauss1, 5500);
            var sets = CpuAffinity.TestOptions(state.Profile.Cpu, out _);
            var o = new TuneOptions { Rounds = 3, ShaderCacheWarm = true, AssumeYes = true, RetryCooldownSeconds = 0, CurrentApi = GraphicsApi.DX11 };
            var config = PriorRules.For(GraphicsApi.DX11, state.Profile).Config;
            state.Prior = config;
            var tuner = new Tuner(o, state, e, new SilentUi(), new NullStore());
            tuner.AffinityTestAsync(config, sets, CancellationToken.None, runsAfter: 6).GetAwaiter().GetResult();
            int afterSets = e.MeasuredRuns;
            tuner.PriorityTestAsync(config, CancellationToken.None).GetAwaiter().GetResult();
            state.Finished = true;
            T.Eq(6, e.MeasuredRuns - afterSets, "6 more runs: the last run on every CPU is its first baseline");
            T.True(state.Priority is { Outcome: AffinityOutcome.Faster, Rounds: 3 }, $"faster ({state.Priority!.Outcome})");
            T.Eq("CPU affinity and priority test", TuneSummary.Title(state), "title");
            var (head, tone) = TuneSummary.Headline(state);
            T.True(tone == Tone.Good && head.StartsWith("the game is faster at high priority: +", StringComparison.Ordinal), head);
            T.True(TuneSummary.PriorityTest(state) is { Verdict: "FASTER", AvgFps: > 0 }, "its row");
            string flat = string.Join(" ", ReportBuilder.Text(state).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            T.True(flat.Contains("High priority (CPU, GPU and I/O priority High, priority boost on), on every CPU", StringComparison.Ordinal) &&
                   flat.Contains("vs normal priority: +", StringComparison.Ordinal) && flat.Contains("High priority test", StringComparison.Ordinal), "text report");
            T.True(ReportBuilder.Html(state).Contains("<h2>Sets of CPUs and priority</h2>", StringComparison.Ordinal), "html report");

            // Without priority: the 1.3.0 test as it was.
            var plain = AffinityTests.AffinityTestState(AffinityTests.R7700());
            AffinityTests.RunAffinityTest(plain, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 5501), out _);
            T.Eq("CPU affinity test", TuneSummary.Title(plain), "no priority: the old title");
        });

        T.Section("Game priority");

        T.Run("settings: validation, paths and words", () =>
        {
            var s = new GamePrioritySettings { GameExe = @"C:\Program Files (x86)\Steam\steamapps\common\SCP Secret Laboratory\SCPSL.exe", HighPriority = true, Cpus = "FFFC" };
            T.True(s.Problem() == null, "valid");
            T.Eq(0xFFFCUL, s.CpuMask, "mask");
            T.Eq("high priority (CPU, GPU and I/O priority High, priority boost on), the game kept on CPUs 2-15", s.Words, "words");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe" }.Problem() == "nothing to set", "nothing to set");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\LocalAdmin.exe", HighPriority = true }.Problem() != null, "not SCPSL.exe");
            T.True(new GamePrioritySettings { GameExe = "SCPSL.exe", HighPriority = true }.Problem() != null, "not a full path");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe", Cpus = "zz" }.Problem() != null, "bad CPUs");
            T.True(new GamePrioritySettings { GameExe = @"\\server\share\SCPSL.exe", HighPriority = true }.Problem() == null, "a network path is a full path");
            T.True(GamePrioritySettings.SamePath(@"C:\Games\SCPSL\SCPSL.exe", "c:/games/scpsl/scpsl.exe"), "same file, other spelling");
            T.True(!GamePrioritySettings.SamePath(@"C:\Games\SCPSL\SCPSL.exe", @"C:\Server\SCPSL.exe"), "the dedicated server is another file");
            var back = Json.Deserialize<GamePrioritySettings>(Json.Serialize(s))!;
            T.True(back.SameAs(s) && !back.SameAs(new GamePrioritySettings { GameExe = s.GameExe, HighPriority = true }), "JSON round trip, SameAs");
        });

        T.Run("Keep boot.config: the tuned lines set again on a reset file, every other line kept", () =>
        {
            static byte[] B(string x) => System.Text.Encoding.UTF8.GetBytes(x);
            const string stock = "gfx-enable-gfx-jobs=1\ngfx-threading-mode=3\nwait-for-native-debugger=0\nhdr-display-enabled=0\nbuild-guid=aa\ngc-max-time-slice=3\n";
            const string tuned = "gfx-enable-gfx-jobs=1\ngfx-threading-mode=6\nwait-for-native-debugger=0\nhdr-display-enabled=0\nbuild-guid=aa\n" +
                                 "job-worker-count=3\n";
            var lines = KeptBootConfig.FromDocument(BootConfigDocument.Parse(B(tuned)));
            T.True(KeptBootConfig.Problem(lines) == null, "the lines of a tuned file can be kept");
            T.True(lines.Single(l => l.Key == "job-worker-count").Value == "3" && lines.Single(l => l.Key == "gfx-threading-mode").Value == "6", "tuned values");
            T.True(lines.All(l => l.Key != "build-guid" && l.Key != "hdr-display-enabled"), "lines it does not tune are not kept");

            // A game update: the game's own file, with a new build-guid and a line it did not have before.
            var reset = BootConfigDocument.Parse(B(stock.Replace("build-guid=aa", "build-guid=bb", StringComparison.Ordinal) + "new-unity-line=1\n"));
            var changes = KeptBootConfig.Apply(reset, lines);
            T.True(changes.SequenceEqual(new[] { "gfx-threading-mode: 3 -> 6", "job-worker-count: (absent) -> 3", "gc-max-time-slice: 3 -> (removed)" }),
                string.Join("; ", changes));
            T.Eq("3", reset.Get("job-worker-count"), "job workers set again");
            T.Eq("6", reset.Get("gfx-threading-mode"), "threading mode set again");
            T.Eq("bb", reset.Get("build-guid"), "the new build-guid stays");
            T.Eq("1", reset.Get("new-unity-line"), "a line the update added stays");
            T.True(UnityBootReader.Problem(reset.ToBytesForGame()) == null, "the game reads the result");
            T.True(KeptBootConfig.Apply(reset, lines).Count == 0, "nothing to do the second time");

            // A tuned file that removed a line: the line is removed again.
            var removed = KeptBootConfig.WithLine(lines, "job-worker-count", null);
            var again = BootConfigDocument.Parse(B(tuned));
            T.True(KeptBootConfig.Apply(again, removed).SequenceEqual(new[] { "job-worker-count: 3 -> (removed)" }), "a removed line goes again");

            T.True(KeptBootConfig.Problem(new[] { new BootLine("build-guid", "x") }) != null, "never a key it does not tune");
            T.True(KeptBootConfig.Problem(new[] { new BootLine("job-worker-count", "3\nbuild-guid=x") }) != null, "never a value with a line break");
            T.True(KeptBootConfig.Problem(new[] { new BootLine("job-worker-count", "3 ") }) != null, "never a value with spaces");

            var settings = new GamePrioritySettings { GameExe = @"D:\SteamLibrary\steamapps\common\SCP Secret Laboratory\SCPSL.exe", BootConfig = lines, BootConfigEngine = "6000.0.43f1 (97272b72f107)" };
            T.True(settings.Problem() == null && settings.DoesAnything && settings.KeepsBootConfig, "Keep boot.config alone is something to set");
            T.Eq(@"D:\SteamLibrary\steamapps\common\SCP Secret Laboratory\SCPSL_Data\boot.config", settings.BootConfigPath, "the game's boot.config");
            T.Eq("your tuned boot.config kept after game updates", settings.Words, "words");
            var back = Json.Deserialize<GamePrioritySettings>(Json.Serialize(settings))!;
            T.True(back.SameAs(settings) && back.BootConfig!.SequenceEqual(lines), "JSON round trip");
            T.True(!back.SameAs(new GamePrioritySettings { GameExe = settings.GameExe, BootConfig = lines }), "another engine is other settings");
            T.True(new GamePrioritySettings { GameExe = settings.GameExe, BootConfig = new() { new BootLine("build-guid", "x") } }.Problem() != null, "bad lines are refused");
            T.True(new GamePrioritySettings { GameExe = settings.GameExe, BootConfig = lines, BootConfigEngine = "6000\u0007" }.Problem() != null, "an odd engine text is refused");
        });

        T.Run("Game priority: a set of few cores keeps its job workers, and the count to put back", () =>
        {
            var s = new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe", Cpus = "F0", CpusWorkers = 2, WorkersBefore = "3" };
            T.True(s.Problem() == null, "valid");
            T.Eq("the game kept on CPUs 4-7 (with 2 job workers)", s.Words, "words");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe", HighPriority = true, CpusWorkers = 2 }.Problem() != null, "workers without CPUs");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe", Cpus = "F0", CpusWorkers = 1 }.Problem() != null, "fewer than 2 workers");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe", Cpus = "F0", CpusWorkers = 2, WorkersBefore = "3;x" }.Problem() != null, "an odd count to put back");
            T.True(new GamePrioritySettings { GameExe = @"C:\x\SCPSL.exe", Cpus = "F0", CpusWorkers = 2, WorkersBefore = "" }.Problem() == null, "no line before: fine");
            var back = Json.Deserialize<GamePrioritySettings>(Json.Serialize(s))!;
            T.True(back.SameAs(s) && !back.SameAs(new GamePrioritySettings { GameExe = s.GameExe, Cpus = "F0" }), "JSON round trip, SameAs");
        });

        T.Run("the scheduled task: SYSTEM, at startup and sign-in, no time limit, the agent argument", () =>
        {
            string xml = GamePriorityTask.Xml(@"C:\Program Files\SCPSL Auto-Tune\scpsl-auto-tune.exe", @"C:\Program Files\SCPSL Auto-Tune");
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var ns = new XmlNamespaceManager(doc.NameTable);
            ns.AddNamespace("t", "http://schemas.microsoft.com/windows/2004/02/mit/task");
            string V(string path) => doc.SelectSingleNode(path, ns)?.InnerText ?? "";
            T.Eq("S-1-5-18", V("/t:Task/t:Principals/t:Principal/t:UserId"), "SYSTEM");
            T.Eq("HighestAvailable", V("/t:Task/t:Principals/t:Principal/t:RunLevel"), "highest");
            T.True(doc.SelectSingleNode("/t:Task/t:Triggers/t:BootTrigger", ns) != null && doc.SelectSingleNode("/t:Task/t:Triggers/t:LogonTrigger", ns) != null, "boot and logon");
            T.Eq("PT0S", V("/t:Task/t:Settings/t:ExecutionTimeLimit"), "no time limit");
            T.Eq("IgnoreNew", V("/t:Task/t:Settings/t:MultipleInstancesPolicy"), "one at a time");
            T.Eq("false", V("/t:Task/t:Settings/t:DisallowStartIfOnBatteries"), "on battery too");
            T.Eq("5", V("/t:Task/t:Settings/t:Priority"), "normal priority");
            T.Eq("\"C:\\Program Files\\SCPSL Auto-Tune\\scpsl-auto-tune.exe\"", V("/t:Task/t:Actions/t:Exec/t:Command"), "quoted exe");
            T.Eq("priority-agent", V("/t:Task/t:Actions/t:Exec/t:Arguments"), "the agent");
            T.True(xml.StartsWith("<?xml version=\"1.0\" encoding=\"utf-16\"?>", StringComparison.OrdinalIgnoreCase), "declares UTF-16 (written so)");
            string odd = GamePriorityTask.Xml(@"C:\A&B <x>\scpsl-auto-tune.exe", @"C:\A&B <x>");
            var doc2 = new XmlDocument();
            doc2.LoadXml(odd);
            T.True(doc2.InnerXml.Contains("A&amp;B &lt;x&gt;", StringComparison.Ordinal), "a path with & and < is escaped");
        });

        T.Run("Game priority's task knows a benchmark run by its command line", () =>
        {
            T.True(GamePriority.IsBenchmarkLaunch("\"C:\\Games\\SCPSL.exe\" -logFile C:\\x\\runs\\004-dx11\\player.log -force-d3d11 +connect 127.0.0.1:7779"),
                "a benchmark launch");
            T.True(!GamePriority.IsBenchmarkLaunch("\"C:\\Games\\SCPSL.exe\" -steam"), "a normal launch from Steam");
            T.True(!GamePriority.IsBenchmarkLaunch("\"C:\\Games\\SCPSL.exe\" +connect 203.0.113.2:7777"), "joining a server from a link");
            T.True(!GamePriority.IsBenchmarkLaunch(null), "unknown");
        });

        T.Run("Process Lasso rules for SCPSL.exe", () =>
        {
            string ini = string.Join("\n",
                "[ProcessDefaults]",
                "DefaultPriorities=dwm.exe,high,scpsl.exe,above normal,explorer.exe,high",
                "DefaultIOPriorities=discovery.exe,3,SCPSL.exe,3",
                "DefaultAffinitiesEx=discord.exe,0,12-15,scpsl.exe,0,1-7",
                "ThreadPriorityBoosts=scpsl.exe;1",
                "DefaultGPUPriorities=scpsl*,high",
                "DefaultMemoryPriorities=",
                "# DefaultPriorities=scpsl.exe,idle",
                "SomethingElse=scpsl.exe,1");
            var rules = ForeignPriorityRules.ProcessLasso(ini);
            T.True(rules.Any(r => r is { Setting: "CPU priority", Value: "above normal", Priority: true }), "CPU priority");
            T.True(rules.Any(r => r is { Setting: "I/O priority", Value: "3" }), "I/O priority, case-insensitive name");
            T.True(rules.Any(r => r is { Setting: "CPU affinity", Value: "0,1-7", Cpus: true }), "affinity: the values up to the next program");
            T.True(rules.Any(r => r is { Setting: "priority boost", Value: "1" }), "';' separators");
            T.True(rules.Any(r => r is { Setting: "GPU priority", Value: "high" }), "a wildcard matches");
            T.Eq(5, rules.Count, "comments and other keys ignored");
            T.True(ForeignPriorityRules.ProcessLasso("DefaultPriorities=scpsl-launcher.exe,high,*.exe,normal").Single() is { Value: "normal" }, "*.exe matches, a longer name does not");
            T.True(ForeignPriorityRules.Matches(@"C:\Games\SCPSL.exe", "scpsl.exe") && !ForeignPriorityRules.Matches("scp?l.ex", "scpsl.exe"), "paths and wildcards");
            // In words, as Game priority's conflicts show them.
            T.Eq("CPU priority Above normal", ForeignPriorityRules.Words(rules.First(r => r.Setting == "CPU priority")), "words: CPU priority");
            T.Eq("I/O priority High", ForeignPriorityRules.Words(rules.First(r => r.Setting == "I/O priority")), "words: I/O priority 3 is High");
            T.Eq("CPUs 1-7", ForeignPriorityRules.Words(rules.First(r => r.Setting == "CPU affinity")), "words: group 0 left out");
            T.Eq("CPUs 1-7 (group 1)", ForeignPriorityRules.Words(new ForeignPriorityRules.Rule("CPU affinity", "k", "1,1-7", false, true)), "words: another group named");
            T.Eq("priority boost 1", ForeignPriorityRules.Words(rules.First(r => r.Setting == "priority boost")), "words: other settings as they are");

            // Rules that set what Game priority sets do not conflict.
            ForeignPriorityRules.Rule R(string setting, string value) => new(setting, "k", value, setting != "CPU affinity", setting == "CPU affinity");
            T.True(!ForeignPriorityRules.Differs(R("CPU priority", "High"), true, 0) && ForeignPriorityRules.Differs(R("CPU priority", "above normal"), true, 0),
                "CPU priority High is the same");
            T.True(ForeignPriorityRules.Differs(R("CPU priority", "high"), false, 0xFE), "with high priority off, a High rule differs");
            T.True(!ForeignPriorityRules.Differs(R("I/O priority", "3"), true, 0) && ForeignPriorityRules.Differs(R("I/O priority", "2"), true, 0), "I/O 3 is High");
            T.True(!ForeignPriorityRules.Differs(R("GPU priority", "high"), true, 0), "GPU priority High is the same");
            T.True(!ForeignPriorityRules.Differs(R("CPU affinity", "0,1-7"), true, 0xFE) && ForeignPriorityRules.Differs(R("CPU affinity", "0,1-7"), true, 0xFC) &&
                   ForeignPriorityRules.Differs(R("CPU affinity", "1,1-7"), true, 0xFE), "the same CPUs in group 0 are the same");
            T.True(ForeignPriorityRules.Differs(R("priority boost", "1"), true, 0) && ForeignPriorityRules.Differs(R("efficiency mode", "1"), true, 0),
                "boost and efficiency mode rules always count");
        });

        T.Run("Steam launch options with Windows' start command", () =>
        {
            var a = ForeignPriorityRules.LaunchOption(@"C:\Windows\System32\cmd.exe /c start """" /affinity FFFC %command%");
            T.True(a.AffinityMask == 0xFFFC && a.Priority == null, "affinity");
            var b = ForeignPriorityRules.LaunchOption(@"cmd /c start ""SCP"" /HIGH /Affinity fe %command% -window-mode exclusive");
            T.True(b.AffinityMask == 0xFE && b.Priority == "high", "priority and affinity, any case");
            var c = ForeignPriorityRules.LaunchOption("-force-d3d11 -window-mode exclusive");
            T.True(!c.Any, "no start command: nothing");
            var d = ForeignPriorityRules.LaunchOption(@"cmd /c start """" /low %command% /high");
            T.True(d.Priority == "low", "options after %command% belong to the game");
            T.True(!ForeignPriorityRules.LaunchOption(null).Any && !ForeignPriorityRules.LaunchOption("  ").Any, "empty");
            T.Eq("Below normal", ForeignPriorityRules.StartPriorityName("belownormal"), "names");
        });

        T.Run("Image File Execution Options against high priority", () =>
        {
            T.True(ForeignPriorityRules.IfeoAgainstHigh(3, 2, 5).Count == 0, "High, normal I/O, normal memory: no conflict");
            T.True(ForeignPriorityRules.IfeoAgainstHigh(5, null, null).SequenceEqual(new[] { "CPU priority Below normal" }), "below normal");
            T.True(ForeignPriorityRules.IfeoAgainstHigh(null, 1, 3).SequenceEqual(new[] { "I/O priority Low", "memory priority 3 (normal is 5)" }), "low I/O, low memory");
            T.True(ForeignPriorityRules.IfeoAgainstHigh(null, 3, null).Count == 0, "I/O 3 (Windows ignores it there) is no conflict");
        });

        T.Run("the last measurements: high priority and CPUs", () =>
        {
            var state = NewState(ProfileTests.Ryzen7600X());
            Run(Opts() with { AffinityCheck = AffinityCheck.On }, state, new SimExecutor(c =>
            {
                var (a, l, l01) = SimulationTests.ReferenceTruth(c);
                return c.AffinityMask != 0 ? (a * 1.05, l * 1.05, l01 * 1.05) : (a, l, l01);
            }, SimulationTests.Gauss1, 5600));
            var cpus = CpuMeasurement.FromState(state, "quick tune")!;
            T.True(cpus.Faster && cpus.MaskValue == 0xFFC && cpus.Cpus == "2-11", $"the faster CPUs ({cpus.Cpus})");
            var none = NewState(ProfileTests.Ryzen7600X());
            Run(Opts() with { AffinityCheck = AffinityCheck.On }, none, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 5601));
            T.True(CpuMeasurement.FromState(none, "quick tune") is { Faster: false }, "none faster: recorded as such");
            T.True(CpuMeasurement.FromState(NewState(ProfileTests.Ryzen7600X()), "x") == null && PriorityMeasurement.FromState(NewState(ProfileTests.Ryzen7600X()), "x") == null,
                "nothing measured: nothing");
        });

        T.Section("CPU clock");

        T.Run("the clock follows the frame rate: the noise is the CPU's boost", () =>
        {
            var state = NewState(ProfileTests.Ryzen7600X());
            // The frame rate follows the clock less than one to one: a 2% lower clock costs about 1% (fps ~ sqrt(clock)).
            var e = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 5700) { ClockOnLaunch = (_, fps) => 5000 * Math.Pow(fps / 200, 2) };
            Run(Opts(priority: false) with { Rounds = 3 }, state, e);
            var c = TuneSummary.Clock(state)!;
            T.True(c.Tone == Tone.Neutral && c.Correlation > 0.95 && c.Text.Contains("boosts less", StringComparison.Ordinal), $"{c.Text} (r {c.Correlation:0.00})");
            T.True(ReportBuilder.Text(state).Contains("GHz", StringComparison.Ordinal), "the runs table shows the clock");

            var steady = NewState(ProfileTests.Ryzen7600X());
            Run(Opts(priority: false) with { Rounds = 3 }, steady, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 5701) { ClockOnLaunch = (_, _) => 5050 });
            T.True(TuneSummary.Clock(steady) is { Tone: Tone.Info } s && s.Text.Contains("steady (5.05-5.05 GHz)", StringComparison.Ordinal), "a steady clock");

            T.True(TuneSummary.Clock(NewState(ProfileTests.Ryzen7600X())) == null, "no readings: nothing");
            T.Near(1.0, TuneSummary.Correlation(new[] { 1.0, 2, 3 }, new[] { 2.0, 4, 6 }), 1e-9, "correlation");
            T.Eq(0.0, TuneSummary.Correlation(new[] { 1.0, 1, 1 }, new[] { 2.0, 4, 6 }), "no spread: 0");
        });

        T.Run("the clock while busy: idle cores' low clocks barely count", () =>
        {
            // Two busy cores at 125% of the base clock, six idle ones at 60%: Task Manager's average says 76%.
            var perf = new Dictionary<string, double> { ["_Total"] = 76, ["0,_Total"] = 76 };
            var busy = new Dictionary<string, double> { ["_Total"] = 27, ["0,_Total"] = 27 };
            for (int i = 0; i < 8; i++)
            {
                perf[$"0,{i}"] = i < 2 ? 125 : 60;
                busy[$"0,{i}"] = i < 2 ? 100 : 2;
            }
            T.Near(125 * 200.0 / 212 + 60 * 12.0 / 212, CpuClock.BusyWeighted(perf, busy)!.Value, 1e-9, "weighted by busy time");
            var idle = perf.Keys.ToDictionary(k => k, k => k.Contains("_Total", StringComparison.Ordinal) ? 0.5 : 0.05);
            T.Eq(76.0, CpuClock.BusyWeighted(perf, idle), "almost idle: the total");
            T.True(CpuClock.BusyWeighted(new Dictionary<string, double>(), new Dictionary<string, double>()) == null, "no data: null");
        });

        T.Section("core types (the E-cores question)");

        T.Run("Intel's P- and E-cores, AMD's full-size and compact cores, two CCDs, one kind of core", () =>
        {
            T.True(CpuAffinity.CoreTypesWords(AffinityTests.I13900K()).StartsWith("8 P-cores (CPUs 0-15) and 16 E-cores (CPUs 16-31)", StringComparison.Ordinal), "13900K");
            T.True(CpuAffinity.CoreTypesWords(AffinityTests.I13900K(pThreads: 1)).StartsWith("8 P-cores (CPUs 0-7) and 16 E-cores (CPUs 8-23)", StringComparison.Ordinal),
                "13900K with Hyper-Threading off: the P-cores are CPUs 0-7, so 1-7 is the P-cores but the first");
            T.True(CpuAffinity.CoreTypesWords(StrixPointClasses()).StartsWith("4 full-size cores (CPUs 0-7) and 8 compact Zen c cores (CPUs 8-23)", StringComparison.Ordinal), "HX 370 with classes");
            T.True(CpuAffinity.CoreTypesWords(AffinityTests.StrixPoint()).StartsWith("two core complexes: 4 cores with 16 MB L3", StringComparison.Ordinal), "HX 370 by its caches");
            T.True(CpuAffinity.CoreTypesWords(AffinityTests.R7950X3D()).StartsWith("two CCDs: 8 cores with 96 MB L3 (3D V-Cache)", StringComparison.Ordinal), "7950X3D");
            T.True(CpuAffinity.CoreTypesWords(AffinityTests.R7800X3D()).StartsWith("8 cores of one kind: no E-cores", StringComparison.Ordinal), "7800X3D");
        });

        T.Run("the test keeps the game on AMD's full-size cores, with 3 cores enough", () =>
        {
            var strix = CpuAffinity.TestOptions(StrixPointClasses(), out _);
            T.True(strix.Any(o => o.Kind == CpuAffinity.KindPCores && o.Title == "the full-size cores" && o.Mask == 0xFF),
                "HX 370: its 4 Zen 5 cores (CPUs 0-7)");
            T.True(strix.Count(o => o.Mask == 0xFF) == 1, "once (its larger-L3 complex is the same CPUs)");
            var byCache = CpuAffinity.TestOptions(AffinityTests.StrixPoint(), out _);
            T.True(byCache.Any(o => o.Mask == 0xFF && o.Kind == CpuAffinity.KindCcd && o.Title == "the cores with the larger L3 cache" &&
                                    o.Why.Contains("Zen 5c", StringComparison.Ordinal)), "without efficiency classes: by the larger L3");
            T.True(CpuAffinity.Plan(StrixPointClasses(), false, out _) is { Kind: CpuAffinity.KindPCores, Mask: 0xFFUL }, "a tune keeps the game on its 4 full-size cores");
            var p2 = CpuAffinity.TestOptions(Phoenix2(), out _);
            T.True(p2.All(o => o.Kind != CpuAffinity.KindPCores), "8500G: 2 full-size cores, fewer than 3: not tested on their own");
            var amdHybrid = ProfileTests.Cpu("AMD Ryzen hybrid", CpuVendor.Amd, Cores(6, 2, 1).Concat(Cores(4, 2, 0)).ToArray(), new[] { (0, 10, 16) });
            var full = CpuAffinity.TestOptions(amdHybrid, out _).Single(o => o.Kind == CpuAffinity.KindPCores);
            T.True(full.Title == "the full-size cores" && full.Why.Contains("Intel's E-cores", StringComparison.Ordinal) && full.Mask == 0xFFF, "AMD full-size cores (not P-cores)");
            T.Eq("full-size cores", TuneSummary.ShortTitle(new AffinityResult { Kind = CpuAffinity.KindPCores, Title = full.Title }), "short title");
        });
    }
}
