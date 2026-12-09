using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>CPU affinity: topology masks, the CPUs each kind of CPU is measured on, configs and specs, and the tuner's check.</summary>
public static class AffinityTests
{
    private static (int, byte)[] Cores(int count, int threads, byte eff = 0) => Enumerable.Repeat((threads, eff), count).ToArray();

    public static CpuInfo R7950X3D() => ProfileTests.Cpu("AMD Ryzen 9 7950X3D 16-Core Processor", CpuVendor.Amd, Cores(16, 2), new[] { (0, 8, 96), (8, 8, 32) });
    public static CpuInfo R7950X() => ProfileTests.Cpu("AMD Ryzen 9 7950X 16-Core Processor", CpuVendor.Amd, Cores(16, 2), new[] { (0, 8, 32), (8, 8, 32) });
    public static CpuInfo R5800X3D() => ProfileTests.Cpu("AMD Ryzen 7 5800X3D 8-Core Processor", CpuVendor.Amd, Cores(8, 2), new[] { (0, 8, 96) });
    public static CpuInfo R3600() => ProfileTests.Cpu("AMD Ryzen 5 3600 6-Core Processor", CpuVendor.Amd, Cores(6, 2), new[] { (0, 3, 16), (3, 3, 16) });
    public static CpuInfo I13900K(int pThreads = 2) => ProfileTests.Cpu("13th Gen Intel(R) Core(TM) i9-13900K", CpuVendor.Intel,
        Cores(8, pThreads, 1).Concat(Cores(16, 1, 0)).ToArray(), new[] { (0, 24, 36) });
    public static CpuInfo I12400() => ProfileTests.Cpu("12th Gen Intel(R) Core(TM) i5-12400F", CpuVendor.Intel, Cores(6, 2), new[] { (0, 6, 18) });
    public static CpuInfo I12100() => ProfileTests.Cpu("12th Gen Intel(R) Core(TM) i3-12100F", CpuVendor.Intel, Cores(4, 2), new[] { (0, 4, 12) });

    public static SystemProfile Prof(CpuInfo cpu)
    {
        var p = ProfileTests.Ryzen7600X();
        p.Cpu = cpu;
        return p;
    }

    private static TuneState NewState(SystemProfile p) => new() { SessionId = "sim", Profile = p };

    private static TuneOptions Opts(TuneMode mode, AffinityCheck check = AffinityCheck.Auto) => new()
    {
        Mode = mode,
        Api = mode == TuneMode.Quick ? ApiChoice.DX11 : ApiChoice.Auto,
        CurrentApi = GraphicsApi.DX11,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
        AffinityCheck = check,
    };

    /// <summary>The reference truth, with the game <paramref name="factor"/> times as fast on any CPUs of its own.</summary>
    public static Func<TuneConfig, (double, double, double)> WithAffinity(double factor) => c =>
    {
        var (a, l, l01) = SimulationTests.ReferenceTruth(c);
        return c.AffinityMask == 0 ? (a, l, l01) : (a * factor, l * factor, l01 * factor);
    };

    private static TuneResult Run(TuneOptions o, TuneState s, SimExecutor e, SilentUi? ui = null)
        => new Tuner(o, s, e, ui ?? new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static int AffinityLaunches(SimExecutor e) => e.Launched.Count(x => x.Config.AffinityMask != 0);

    public static void All()
    {
        T.Section("CPU affinity");

        T.Run("topology masks: one CCD, two CCDs, hybrid with and without hyper-threading", () =>
        {
            var r = ProfileTests.Ryzen7600X().Cpu;
            T.Eq(0xFFFUL, r.AllMask, "7600X: CPUs 0-11");
            T.Eq(0x3UL, r.FirstCoreMask, "7600X: the first core is CPUs 0 and 1");
            T.Eq(0UL, r.PerformanceMask, "not hybrid");
            T.Eq(1, r.ProcessorGroups, "one group");
            T.Eq(0xFFFUL, r.L3Domains[0].Mask, "its L3");
            var x3d = R7950X3D();
            T.Eq(0xFFFFFFFFUL, x3d.AllMask, "7950X3D: CPUs 0-31");
            T.True(x3d.L3Domains[0].IsX3D && x3d.L3Domains[0].Mask == 0xFFFF && x3d.L3Domains[1].Mask == 0xFFFF0000, "the V-Cache CCD is CPUs 0-15");
            var k = I13900K();
            T.Eq(0xFFFFUL, k.PerformanceMask, "13900K: P-cores are CPUs 0-15");
            T.Eq(0xFFFFFFFFUL, k.AllMask, "32 logical processors");
            T.Eq(0xFFUL, I13900K(pThreads: 1).PerformanceMask, "hyper-threading off: P-cores are CPUs 0-7");
            var fallback = ProfileTests.Cpu("Intel hybrid without efficiency classes", CpuVendor.Intel, Cores(8, 2).Concat(Cores(16, 1)).ToArray(), new[] { (0, 24, 36) });
            T.True(fallback.IsHybrid && fallback.HybridSource == "threads - cores", "hybrid from threads - cores");
            T.Eq(0xFFFFUL, fallback.PerformanceMask, "P-cores are the ones with two threads");
        });

        T.Run("plan: the CPUs the tune measures on each kind of CPU", () =>
        {
            var x3d = CpuAffinity.Plan(R7950X3D(), false, out _)!;
            T.True(x3d.Kind == CpuAffinity.KindCcd && x3d.Title == "the 3D V-Cache CCD" && x3d.Mask == 0xFFFF, $"7950X3D: {x3d.Title} {x3d.Cpus}");
            var x = CpuAffinity.Plan(R7950X(), false, out _)!;
            T.True(x.Title == "the first CCD" && x.Mask == 0xFFFF, "7950X: the first CCD");
            var k = CpuAffinity.Plan(I13900K(), false, out _)!;
            T.True(k.Kind == CpuAffinity.KindPCores && k.Mask == 0xFFFF && k.Cpus == "0-15", "13900K: the P-cores");
            T.Eq(0xFFUL, CpuAffinity.Plan(I13900K(pThreads: 1), false, out _)!.Mask, "13900KS with hyper-threading off: CPUs 0-7");

            T.True(CpuAffinity.Plan(ProfileTests.Ryzen7600X().Cpu, false, out var why) == null && why.Contains("full tune"), "7600X, quick tune: not measured (" + why + ")");
            var r = CpuAffinity.Plan(ProfileTests.Ryzen7600X().Cpu, true, out _)!;
            T.True(r.Kind == CpuAffinity.KindReserve && r.Mask == 0xFFC && r.Cpus == "2-11" && r.Hex == "FFC", "7600X, full tune: every core but the first");
            T.Eq(@"C:\Windows\System32\cmd.exe /c start """" /affinity FFC %command%", r.LaunchOption, "launch option");
            T.Eq(0xFFFCUL, CpuAffinity.Plan(R5800X3D(), true, out _)!.Mask, "5800X3D (one CCD): every core but the first");
            T.Eq(0xFFCUL, CpuAffinity.Plan(I12400(), true, out _)!.Mask, "12400F (no E-cores): every core but the first");
            T.Eq(0xFFCUL, CpuAffinity.Plan(R3600(), true, out _)!.Mask, "3600: a CCX of 3 cores is too small, so every core but the first");
            T.True(CpuAffinity.Plan(R3600(), false, out _) == null, "3600, quick tune: nothing");
            T.True(CpuAffinity.Plan(I12100(), true, out var small) == null && small.Contains("6 cores"), "4 cores: nothing (" + small + ")");
            var groups = ProfileTests.Ryzen7600X().Cpu;
            groups.ProcessorGroups = 2;
            T.True(CpuAffinity.Plan(groups, true, out var g) == null && g.Contains("processor groups"), "several processor groups: nothing");
            T.True(CpuAffinity.Plan(new CpuInfo { Name = "older session" }, true, out var unknown) == null && unknown.Contains("not known"), "unknown layout: nothing");
        });

        T.Run("CPU lists, hexadecimal masks and parsing", () =>
        {
            T.Eq("0-7, 16-23", CpuAffinity.CpuList(0xFF00FF), "two ranges");
            T.Eq("0, 2", CpuAffinity.CpuList(0x5), "single CPUs");
            T.Eq("63", CpuAffinity.CpuList(1UL << 63), "the last CPU");
            T.Eq("CPU 3", CpuAffinity.Words(0x8), "one CPU");
            T.Eq("every CPU", CpuAffinity.Words(0), "no mask");
            T.Eq("FFFFFFFFFFFFFFFF", CpuAffinity.Hex(ulong.MaxValue), "64 CPUs");
            T.True(CpuAffinity.TryParseList("0-7+16-23", out var m) && m == 0xFF00FF, "0-7+16-23");
            T.True(CpuAffinity.TryParseList("2-11", out m) && m == 0xFFC, "2-11");
            T.True(CpuAffinity.TryParseList("0,2", out m) && m == 0x5, "0,2");
            foreach (var bad in new[] { "5-2", "64", "a", "", "-3", "1-" })
                T.True(!CpuAffinity.TryParseList(bad, out _), $"'{bad}' refused");
            T.True(CpuAffinity.TryParseHex("0xFFC", out m) && m == 0xFFC, "0xFFC");
            T.True(CpuAffinity.TryParseHex("ffc", out m) && m == 0xFFC, "ffc");
            T.True(!CpuAffinity.TryParseHex("xyz", out _) && !CpuAffinity.TryParseHex("", out _) && !CpuAffinity.TryParseHex("1FFFFFFFFFFFFFFFF", out _), "bad hex refused");
            var cpu = ProfileTests.Ryzen7600X().Cpu;
            T.Eq("this PC has CPUs 0-11, not CPU 12", CpuAffinity.Problem(0x1FFC, cpu), "a CPU the PC does not have");
            T.True(CpuAffinity.Problem(0, cpu) != null && CpuAffinity.Problem(0xFFC, cpu) == null, "empty refused, CPUs 2-11 fine");
        });

        T.Run("configs without CPUs keep their hash; with CPUs the hash, name and JSON change", () =>
        {
            var c = new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 4, BackgroundWorkers = 2, GfxJobs = 1, SpinTimeNs = 500000, JobBatching = 1 };
            T.Eq("43883e7e7b", c.Hash, "hash of an existing config unchanged");
            T.Eq("77f5a2d820", TuneConfig.Stock(GraphicsApi.DX11).Hash, "stock hash unchanged");
            var a = c with { AffinityMask = 0xFFC };
            T.Eq(c.Canonical + ";aff=FFC", a.Canonical, "canonical");
            T.Eq("bc1127e9e4", a.Hash, "hash with CPUs");
            T.Eq("vulkan w4 m6 aff=FFC", a.ShortName, "name");
            T.True(a.ManagedValues().SequenceEqual(c.ManagedValues()), "boot.config keys unchanged: CPUs are not a boot.config key");
            T.True(!Json.Serialize(c).Contains("affinityMask", StringComparison.Ordinal), "JSON without CPUs as before");
            var back = Json.Deserialize<TuneConfig>(Json.Serialize(a))!;
            T.Eq(0xFFCUL, back.AffinityMask, "JSON round trip");
            T.Eq(a.Hash, back.Hash, "same hash after the round trip");
            var doc = BootConfigDocument.Parse(System.Text.Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1\n"));
            var doc2 = BootConfigDocument.Parse(System.Text.Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1\n"));
            c.ApplyTo(doc);
            a.ApplyTo(doc2);
            T.BytesEq(doc.ToBytes(), doc2.ToBytes(), "the same boot.config is written");
        });

        T.Run("bench specs: cpus= and aff=", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            byte[] boot = System.Text.Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1\ngfx-threading-mode=6\n");
            T.Eq(0xFFCUL, ConfigSpec.Parse("current cpus=2-11", p, boot, GraphicsApi.DX11).AffinityMask, "cpus=2-11");
            var w = ConfigSpec.Parse("dx11 w5 m3 aff=FFC", p, boot, null);
            T.True(w.AffinityMask == 0xFFC && w.Workers == 5, "aff=FFC with other settings");
            T.Eq(0xF0FUL, ConfigSpec.Parse("stock cpus=0-3+8-11", p, boot, null).AffinityMask, "ranges joined with +");
            T.Eq(0UL, ConfigSpec.Parse("current", p, boot, null).AffinityMask, "no CPUs given: every CPU");
            T.Throws<FormatException>(() => ConfigSpec.Parse("current cpus=12", p, boot, null), "a CPU this PC does not have");
            T.Throws<FormatException>(() => ConfigSpec.Parse("current aff=zz", p, boot, null), "bad hex");
            T.Throws<FormatException>(() => ConfigSpec.Parse("current cpus=", p, boot, null), "empty list");
            T.True(ConfigSpec.Parse("current cpus=2-11", p, boot, null).Hash != ConfigSpec.Parse("current", p, boot, null).Hash, "A and B differ");
        });

        T.Run("words: what a config with CPUs changes", () =>
        {
            var c = PriorRules.For(GraphicsApi.DX11, ProfileTests.Ryzen7600X()).Config;
            var a = c with { AffinityMask = 0xFFC };
            T.Eq("the game kept on CPUs 2-11", ConfigText.Change(c, a), "change");
            T.Eq("only CPUs 2-11", ConfigText.Change(c, a, brief: true), "run line");
            T.Eq("the game on every CPU", ConfigText.Change(a, c), "back to every CPU");
            T.True(ConfigText.Describe(a).EndsWith(", the game kept on CPUs 2-11", StringComparison.Ordinal), "describe");
            T.Eq(ConfigText.Describe(c), ConfigText.Describe(c with { AffinityMask = 0 }), "unchanged without CPUs");
            var stock = TuneConfig.Stock(GraphicsApi.DX11);
            T.Eq("the game kept on CPUs 2-11", ConfigText.Change(stock, stock with { AffinityMask = 0xFFC }), "stock with CPUs");
            T.Eq("CPU affinity (quick check)", ConfigText.PhaseName("affinity-screen"), "phase name");
        });

        T.Run("a real gain on the chosen CPUs is reported, and never changes the result", () =>
        {
            int n = 60, faster = 0;
            for (int i = 0; i < n; i++)
            {
                var state = NewState(Prof(I13900K()));
                var e = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3100 + i);
                var res = Run(Opts(TuneMode.Quick), state, e);
                T.True(state.Finished && res.Final.AffinityMask == 0 && state.Final!.AffinityMask == 0, "the result never has CPUs");
                T.True(state.Comparisons.All(c => c.Winner == null || c.Winner.AffinityMask == 0), "no comparison switched to CPUs");
                T.True(state.Affinity is { Kind: CpuAffinity.KindPCores, Mask: "FFFF", Cpus: "0-15" }, "the P-cores were measured");
                if (state.Affinity!.Outcome == AffinityOutcome.Faster) faster++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        +4% on the P-cores: reported faster in {faster}/{n} quick tunes"));
            T.True(faster >= n * 0.95, $"found in {faster}/{n}");
        });

        T.Run("no real effect: rarely reported faster", () =>
        {
            int n = 150, faster = 0, full = 0;
            for (int i = 0; i < n; i++)
            {
                var state = NewState(Prof(I13900K()));
                var e = new SimExecutor(WithAffinity(1.0), SimulationTests.Gauss1, 3300 + i);
                Run(Opts(TuneMode.Quick), state, e);
                if (state.Affinity!.Outcome == AffinityOutcome.Faster) faster++;
                if (state.Comparisons.Any(c => c.Phase == "affinity")) full++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        no effect: reported faster in {faster}/{n}, a full comparison in {full}/{n}"));
            T.True(faster <= n * 0.04, $"false 'faster' in {faster}/{n}");
        });

        T.Run("slower on the chosen CPUs: one quick round, then the game stays on every CPU", () =>
        {
            int n = 40, slower = 0;
            for (int i = 0; i < n; i++)
            {
                var state = NewState(Prof(R7950X3D()));
                var e = new SimExecutor(WithAffinity(0.96), SimulationTests.Gauss1, 3500 + i);
                Run(Opts(TuneMode.Quick), state, e);
                T.True(state.Affinity is { Kind: CpuAffinity.KindCcd, Cpus: "0-15" }, "the V-Cache CCD");
                if (state.Affinity!.Outcome == AffinityOutcome.Slower && AffinityLaunches(e) == 1) slower++;
            }
            T.True(slower >= n * 0.95, $"slower after one round in {slower}/{n}");
        });

        T.Run("which tunes measure it: quick on hybrid and two-CCD CPUs, full on every CPU, never when turned off", () =>
        {
            var quick = NewState(ProfileTests.Ryzen7600X());
            var e1 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3700);
            Run(Opts(TuneMode.Quick), quick, e1);
            T.True(quick.Affinity is { Outcome: AffinityOutcome.Skipped } && quick.Affinity.Note.Contains("full tune") && AffinityLaunches(e1) == 0,
                "quick tune, one CCD: skipped, nothing launched on other CPUs");
            T.True(TuneSummary.Steps(quick).Last() is { Step: "CPU affinity", Result: "not tested" }, "the report says so");

            var forced = NewState(ProfileTests.Ryzen7600X());
            var e2 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3701);
            Run(Opts(TuneMode.Quick, AffinityCheck.On), forced, e2);
            T.True(forced.Affinity is { Kind: CpuAffinity.KindReserve, Outcome: AffinityOutcome.Faster } && e2.Launched.Any(x => x.Config.AffinityMask == 0xFFC),
                "--affinity-check: measured in the quick tune too");

            var full = NewState(ProfileTests.Ryzen7600X());
            var e3 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3702);
            Run(Opts(TuneMode.Full), full, e3);
            T.True(full.Affinity is { Kind: CpuAffinity.KindReserve, Outcome: AffinityOutcome.Faster }, "full tune: measured");

            var off = NewState(ProfileTests.Ryzen7600X());
            var e4 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3703);
            Run(Opts(TuneMode.Full, AffinityCheck.Off), off, e4);
            T.True(off.Affinity is { Outcome: AffinityOutcome.Skipped } && off.Affinity.Note.Contains("--no-affinity-check") && AffinityLaunches(e4) == 0,
                "--no-affinity-check: never");

            var hybrid = NewState(Prof(I13900K()));
            var e5 = new SimExecutor(WithAffinity(1.0), SimulationTests.Gauss1, 3704);
            Run(Opts(TuneMode.Quick), hybrid, e5);
            T.True(AffinityLaunches(e5) >= 1 && e5.Launched.Where(x => x.Config.AffinityMask != 0).All(x => x.Config.AffinityMask == 0xFFFF), "hybrid, quick tune: the P-cores");
        });

        T.Run("a failure in the CPU affinity check never stops the tune", () =>
        {
            var rejected = NewState(Prof(I13900K()));
            var e1 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3800) { RejectWhen = c => c.AffinityMask != 0 };
            var r1 = Run(Opts(TuneMode.Quick), rejected, e1);
            T.True(rejected.Finished && r1.Final.AffinityMask == 0, "finished");
            T.True(rejected.Affinity is { Outcome: AffinityOutcome.Failed } a && a.Note.Contains("simulated", StringComparison.Ordinal), "failed, with the reason");
            T.True(TuneSummary.Steps(rejected).Last() is { Step: "CPU affinity", Tone: Tone.Bad }, "the report shows it");

            // The game stops starting right after the run on the chosen CPUs: the baseline runs fail until the check gives up.
            bool seen = false;
            var broken = NewState(Prof(I13900K()));
            var ui = new SilentUi();
            var e2 = new SimExecutor(WithAffinity(1.0), SimulationTests.Gauss1, 3801)
            {
                FailWhen = c =>
                {
                    if (c.AffinityMask != 0) { seen = true; return false; }
                    return seen;
                },
            };
            var r2 = Run(Opts(TuneMode.Quick), broken, e2, ui);
            T.True(broken.Finished && !broken.Aborted && r2.Final != null, "finished, not aborted");
            T.True(broken.Affinity is { Outcome: AffinityOutcome.NotMeasured } b && b.Note.StartsWith("not measured", StringComparison.Ordinal), "not measured");
            T.True(ui.Warnings.Any(w => w.Contains("CPU affinity check stopped", StringComparison.Ordinal)), "the console says the result is complete without it");
        });

        T.Run("another program limiting the game's CPUs: the check is skipped", () =>
        {
            var state = NewState(Prof(I13900K()));
            var e = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3900) { CpuLimit = "0-15" };
            Run(Opts(TuneMode.Quick), state, e);
            T.True(state.Affinity is { Outcome: AffinityOutcome.Skipped } a && a.Note.Contains("Process Lasso", StringComparison.Ordinal) && AffinityLaunches(e) == 0,
                "skipped, nothing launched on other CPUs");
            T.True(state.Runs.Where(r => r.Counted).All(r => r.CpuLimit == "0-15"), "the runs record the limit");
        });

        T.Run("resume after a stop in the CPU affinity check", () =>
        {
            var truth = WithAffinity(1.04);
            var first = new SimExecutor(truth, SimulationTests.Gauss1, 4000);
            Run(Opts(TuneMode.Quick), NewState(Prof(I13900K())), first);
            int before = first.Launched.FindIndex(x => x.Config.AffinityMask != 0);
            T.True(before > 0, "the affinity check launched");

            var state = NewState(Prof(I13900K()));
            var crashing = new SimExecutor(truth, SimulationTests.Gauss1, 4000) { ThrowAfterRuns = before };
            T.Throws<OperationCanceledException>(() => Run(Opts(TuneMode.Quick), state, crashing), "stopped at the run on the chosen CPUs");
            T.True(!state.Finished && state.Final != null && state.Affinity is { Outcome: AffinityOutcome.Pending }, "stopped after the final check");
            var restored = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            var resumed = new SimExecutor(truth, SimulationTests.Gauss1, 4001);
            var res = Run(Opts(TuneMode.Quick), restored, resumed);
            T.True(restored.Finished && res.Final.AffinityMask == 0, "finished");
            T.True(restored.Affinity!.Outcome != AffinityOutcome.Pending, "the check has an outcome");
            T.Eq(restored.Comparisons.Count, restored.Comparisons.Select(c => c.Id).Distinct().Count(), "every comparison once");
            T.True(resumed.MeasuredRuns <= 9, $"only the affinity check ran again ({resumed.MeasuredRuns} measured runs)");
        });

        T.Run("report: the step, the launch option and JSON", () =>
        {
            var state = NewState(Prof(I13900K()));
            Run(Opts(TuneMode.Quick), state, new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 4100));
            T.Eq(AffinityOutcome.Faster, state.Affinity!.Outcome, "faster");
            var row = TuneSummary.Steps(state).Last();
            T.True(row.Step == "CPU affinity" && row.Tone == Tone.Good && row.Tried == "the P-cores (CPUs 0-15)" && row.Details.Contains("/affinity FFFF", StringComparison.Ordinal),
                $"step row: {row.Result} / {row.Details}");
            string text = ReportBuilder.Text(state);
            T.True(text.Contains("CPU affinity", StringComparison.Ordinal) && text.Contains(@"C:\Windows\System32\cmd.exe /c start """" /affinity FFFF %command%", StringComparison.Ordinal) &&
                   text.Contains("Launch Options", StringComparison.Ordinal), "text report: the launch option and where it goes");
            T.True(text.Contains("CPU affinity (quick check)", StringComparison.Ordinal), "text report: the comparisons");
            string html = ReportBuilder.Html(state);
            T.True(html.Contains("/affinity FFFF %command%", StringComparison.Ordinal) && html.Contains("<div>CPU affinity</div>", StringComparison.Ordinal), "html report");
            var back = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            T.True(back.Affinity is { Outcome: AffinityOutcome.Faster, Mask: "FFFF", LaunchOption: @"C:\Windows\System32\cmd.exe /c start """" /affinity FFFF %command%" }, "JSON round trip");
            T.True(ReportBuilder.AffinityAdvice(back)!.Contains("SMT/Hyper-Threading", StringComparison.Ordinal), "advice says when to clear it");

            var older = Json.Deserialize<TuneState>(Json.Serialize(state).Replace("\"affinity\"", "\"unknownField\"", StringComparison.Ordinal))!;
            T.True(older.Affinity == null && TuneSummary.Steps(older).All(r => r.Step != "CPU affinity") && ReportBuilder.AffinityAdvice(older) == null,
                "older sessions: no affinity row, no advice");
        });
    }
}
