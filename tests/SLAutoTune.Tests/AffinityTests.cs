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
    public static CpuInfo R7700(int threads = 2) => ProfileTests.Cpu("AMD Ryzen 7 7700 8-Core Processor", CpuVendor.Amd, Cores(8, threads), new[] { (0, 8, 32) });
    public static CpuInfo R7800X3D(int threads = 1) => ProfileTests.Cpu("AMD Ryzen 7 7800X3D 8-Core Processor", CpuVendor.Amd, Cores(8, threads), new[] { (0, 8, 96) });
    public static CpuInfo I7400() => ProfileTests.Cpu("Intel(R) Core(TM) i5-7400 CPU @ 3.00GHz", CpuVendor.Intel, Cores(4, 1), new[] { (0, 4, 6) });
    public static CpuInfo G7400() => ProfileTests.Cpu("Intel(R) Pentium(R) Gold G7400", CpuVendor.Intel, Cores(2, 2), new[] { (0, 2, 6) });
    public static CpuInfo StrixPoint() => ProfileTests.Cpu("AMD Ryzen AI 9 HX 370 w/ Radeon 890M", CpuVendor.Amd, Cores(12, 2), new[] { (0, 4, 16), (4, 8, 8) });

    /// <summary>Every CPU the tests build, for the checks that hold on all of them.</summary>
    public static IEnumerable<(string Name, CpuInfo Cpu)> AllCpus() => new[]
    {
        ("7600X", ProfileTests.Ryzen7600X().Cpu), ("7950X3D", R7950X3D()), ("7950X", R7950X()), ("5800X3D", R5800X3D()), ("3600", R3600()),
        ("13900K", I13900K()), ("13900K HT off", I13900K(pThreads: 1)), ("12400F", I12400()), ("12100F", I12100()), ("7700", R7700()),
        ("7700 SMT off", R7700(1)), ("7800X3D SMT off", R7800X3D()), ("7800X3D", R7800X3D(2)), ("i5-7400", I7400()), ("G7400", G7400()),
        ("HX 370", StrixPoint()),
    };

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

    /// <summary>The reference truth, with the game as many times as fast on the CPUs of each mask (others: unchanged).</summary>
    public static Func<TuneConfig, (double, double, double)> PerMask(Dictionary<ulong, (double Avg, double Low1, double Low01)> factors) => c =>
    {
        var (a, l, l01) = SimulationTests.ReferenceTruth(c);
        return factors.TryGetValue(c.AffinityMask, out var f) ? (a * f.Avg, l * f.Low1, l01 * f.Low01) : (a, l, l01);
    };

    public static Func<TuneConfig, (double, double, double)> PerMask(params (ulong Mask, double Factor)[] factors)
        => PerMask(factors.ToDictionary(f => f.Mask, f => (f.Factor, f.Factor, f.Factor)));

    /// <summary>A session of the CPU affinity test (scpsl-auto-tune affinity) on <paramref name="cpu"/>.</summary>
    public static TuneState AffinityTestState(CpuInfo cpu) => new() { Kind = "affinity", SessionId = "sim-affinity", Profile = Prof(cpu), Rounds = 3 };

    /// <summary>Runs the CPU affinity test with the sets of this CPU (or <paramref name="sets"/>), as the command does, on the rule-based DX11 config.</summary>
    public static SLAutoTune.Core.Search.ComparisonRecord RunAffinityTest(TuneState state, SimExecutor e, out List<AffinityOption> sets, List<AffinityOption>? given = null, SilentUi? ui = null)
    {
        sets = given ?? CpuAffinity.TestOptions(state.Profile.Cpu, out _);
        var o = new TuneOptions { Rounds = state.Rounds, ShaderCacheWarm = true, AssumeYes = true, RetryCooldownSeconds = 0, CurrentApi = GraphicsApi.DX11 };
        var config = PriorRules.For(GraphicsApi.DX11, state.Profile).Config;
        state.Prior = config;
        var rec = new Tuner(o, state, e, ui ?? new SilentUi(), new NullStore()).AffinityTestAsync(config, sets, CancellationToken.None).GetAwaiter().GetResult();
        state.Finished = true;
        return rec;
    }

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
            T.True(r.CoreMasks.SequenceEqual(new[] { 0x3UL, 0xCUL, 0x30UL, 0xC0UL, 0x300UL, 0xC00UL }), "7600X: each core's two CPUs, in order");
            T.True(k.CoreMasks.Count == 24 && k.CoreMasks[0] == 0x3 && k.CoreMasks[7] == 0xC000 && k.CoreMasks[8] == 0x10000 && k.CoreMasks[23] == 0x80000000,
                "13900K: 8 P-cores with two CPUs, then 16 E-cores with one");
            T.Eq(0x1UL, R7700(1).FirstCoreMask, "SMT off: the first core is CPU 0 alone");
        });

        T.Run("3D V-Cache: the larger L3 of an X3D, not of a laptop chip with two kinds of cores", () =>
        {
            var x3d = R7950X3D();
            T.True(x3d.IsX3D && x3d.L3Domains[0].IsX3D && !x3d.L3Domains[1].IsX3D, "7950X3D: the 96 MB CCD");
            var strix = StrixPoint();
            T.True(strix.IsMultiCcd && !strix.IsX3D && strix.L3Domains.All(d => !d.IsX3D), "Ryzen AI 9 HX 370 (16 MB and 8 MB L3): no V-Cache");
            var unnamed = ProfileTests.Cpu("AMD Engineering Sample", CpuVendor.Amd, Cores(16, 2), new[] { (0, 8, 96), (8, 8, 32) });
            T.True(unnamed.L3Domains[0].IsX3D, "a 96 MB L3 is V-Cache even without X3D in the name");
        });

        T.Run("plan: the CPUs the tune measures on each kind of CPU (whole groups: the first core stays in)", () =>
        {
            var x3d = CpuAffinity.Plan(R7950X3D(), false, out _)!;
            T.True(x3d.Kind == CpuAffinity.KindCcd && x3d.Title == "the 3D V-Cache CCD" && x3d.Mask == 0xFFFF && x3d.Cpus == "0-15",
                $"7950X3D: {x3d.Title} {x3d.Cpus}");
            var x = CpuAffinity.Plan(R7950X(), false, out _)!;
            T.True(x.Title == "the first CCD" && x.Mask == 0xFFFF, "7950X: the first CCD");
            var k = CpuAffinity.Plan(I13900K(), false, out _)!;
            T.True(k.Kind == CpuAffinity.KindPCores && k.Title == "the P-cores" && k.Mask == 0xFFFF && k.Cpus == "0-15", "13900K: the P-cores");
            T.Eq(0xFFUL, CpuAffinity.Plan(I13900K(pThreads: 1), false, out _)!.Mask, "13900KS with hyper-threading off: CPUs 0-7");

            // Cores all of one kind: tunes measure nothing by default (never faster so far), --affinity-check every core but the first.
            T.True(CpuAffinity.Plan(ProfileTests.Ryzen7600X().Cpu, false, out var uniform) == null && uniform.Contains("all of one kind", StringComparison.Ordinal) &&
                   uniform.Contains("menu 5", StringComparison.Ordinal), "7600X: nothing in a tune (" + uniform + ")");
            var r = CpuAffinity.Plan(ProfileTests.Ryzen7600X().Cpu, true, out _)!;
            T.True(r.Kind == CpuAffinity.KindReserve && r.Mask == 0xFFC && r.Cpus == "2-11" && r.Hex == "FFC", "7600X, --affinity-check: every core but the first");
            T.Eq(@"C:\Windows\System32\cmd.exe /c start """" /affinity FFC %command%", r.LaunchOption, "launch option");
            T.True(CpuAffinity.Plan(R5800X3D(), false, out _) == null && CpuAffinity.Plan(R7700(1), false, out _) == null && CpuAffinity.Plan(I12400(), false, out _) == null,
                "5800X3D, 7700 with SMT off, 12400F: nothing by default");
            T.Eq(0xFFFCUL, CpuAffinity.Plan(R5800X3D(), true, out _)!.Mask, "5800X3D (one CCD), --affinity-check: every core but the first");
            T.Eq(0xFFFCUL, CpuAffinity.Plan(R7700(), true, out _)!.Mask, "7700: CPUs 2-15");
            T.Eq(0xFEUL, CpuAffinity.Plan(R7700(1), true, out _)!.Mask, "7700 with SMT off: CPUs 1-7");
            T.Eq(0xFFCUL, CpuAffinity.Plan(I12400(), true, out _)!.Mask, "12400F (no E-cores): every core but the first");
            T.Eq(0xFFCUL, CpuAffinity.Plan(R3600(), true, out _)!.Mask, "3600: a CCX of 3 cores is too small, so every core but the first");
            T.True(CpuAffinity.Plan(StrixPoint(), false, out _) is { Kind: CpuAffinity.KindCcd, Mask: 0xFFUL, Title: "the cores with the larger L3 cache" },
                "HX 370: its 4 full-size Zen 5 cores (the larger L3)");
            T.True(CpuAffinity.Plan(I12100(), false, out var small) == null && small.Contains("all of one kind", StringComparison.Ordinal), "4 cores: nothing (" + small + ")");
            T.Eq(0xFCUL, CpuAffinity.Plan(I12100(), true, out _)!.Mask, "4 cores with --affinity-check: CPUs 2-7");
            T.Eq(0xEUL, CpuAffinity.Plan(I7400(), true, out _)!.Mask, "4 cores without hyper-threading, --affinity-check: CPUs 1-3");
            T.True(CpuAffinity.Plan(G7400(), true, out var two) == null && two.Contains("at least 4 cores", StringComparison.Ordinal), "2 cores: never (" + two + ")");
            var groups = ProfileTests.Ryzen7600X().Cpu;
            groups.ProcessorGroups = 2;
            T.True(CpuAffinity.Plan(groups, true, out var g) == null && g.Contains("processor groups"), "several processor groups: nothing");
            T.True(CpuAffinity.Plan(new CpuInfo { Name = "older session" }, true, out var unknown) == null && unknown.Contains("not known"), "unknown layout: nothing");
            var older = ProfileTests.Ryzen7600X().Cpu;
            older.CoreMasks.Clear();
            T.True(CpuAffinity.Plan(older, false, out var o) == null && o.Contains("not known"), "a 1.2.0 session without core masks: nothing");
        });

        T.Run("never empty, never every CPU: every plan and every test set on every CPU", () =>
        {
            foreach (var (name, cpu) in AllCpus())
            {
                var sets = CpuAffinity.TestOptions(cpu, out _);
                foreach (bool closer in new[] { false, true })
                    if (CpuAffinity.Plan(cpu, closer, out _) is { } plan) sets.Add(plan);
                foreach (var o in sets)
                {
                    T.True(o.Mask != 0 && o.Mask != cpu.AllMask, $"{name}: {o.Title} is some of the CPUs ({o.Cpus})");
                    if (o.Kind is CpuAffinity.KindReserve or CpuAffinity.KindCompact)
                        T.True((o.Mask & cpu.FirstCoreMask) == 0, $"{name}: {o.Title} is off the first core ({o.Cpus})");
                    T.True((o.Mask & ~cpu.AllMask) == 0 && CpuAffinity.Problem(o.Mask, cpu) == null, $"{name}: {o.Title} names only CPUs it has");
                    T.True(CpuAffinity.CoresIn(cpu, o.Mask) >= CpuAffinity.MinCoresForTest && CpuAffinity.TestProblem(o.Mask, cpu) == null,
                        $"{name}: {o.Title} keeps at least {CpuAffinity.MinCoresForTest} cores");
                }
            }
        });

        T.Run("test sets: what the CPU affinity test measures on each kind of CPU", () =>
        {
            string Sets(CpuInfo cpu) => string.Join(" | ", CpuAffinity.TestOptions(cpu, out _).Select(o => $"{o.Kind} {o.Hex}"));
            T.Eq("reserve FFFC | one-per-core 5555 | compact FF00 | compact FC00", Sets(R7700()),
                "7700: all but the first core, one thread of each core, only cores 4-7, only cores 5-7");
            T.Eq("reserve FE | compact F0 | compact E0", Sets(R7700(1)), "7700 with SMT off: no one-thread-per-core set");
            T.Eq("reserve FE | compact F0 | compact E0", Sets(R7800X3D()), "7800X3D with SMT off: CPUs 4-7 and 5-7 among them");
            T.Eq("reserve FFC | one-per-core 555 | compact FF0 | compact FC0", Sets(ProfileTests.Ryzen7600X().Cpu), "6 cores");
            T.Eq("ccd FFFF | reserve FFFFFFFC | one-per-core 55555555 | compact FF00 | compact FC00", Sets(R7950X3D()),
                "7950X3D: the whole V-Cache CCD first; the smaller sets on it");
            T.Eq("p-cores FFFF | reserve FFFFFFFC | one-per-core FFFF5555 | compact FF00 | compact FC00", Sets(I13900K()),
                "13900K: all the P-cores first; one thread of each P-core plus the E-cores; the smaller sets on P-cores");
            T.Eq("reserve FC | one-per-core 55", Sets(I12100()), "4 cores with hyper-threading");
            T.Eq("reserve E", Sets(I7400()), "4 cores without hyper-threading");
            T.Eq("ccd 3F | reserve FFC | one-per-core 555 | compact FF0 | compact FC0", Sets(R3600()),
                "3600: the first CCX (3 cores); the smaller sets over both CCXs, which are alike (3 cores = the second CCX)");
            T.Eq("ccd FF | reserve FFFFFC | one-per-core 555555", Sets(StrixPoint()), "HX 370: the full-size cores; no smaller sets on the compact ones");
            T.True(CpuAffinity.TestOptions(G7400(), out var why).Count == 0 && why.Contains("fewer than 3", StringComparison.Ordinal), "2 cores: nothing (" + why + ")");
            var all = CpuAffinity.TestOptions(R7700(), out _);
            T.True(all.All(o => o.Why.Length > 0 && o.Title.Length > 0 && o.LaunchOption.EndsWith($"/affinity {o.Hex} %command%", StringComparison.Ordinal)), "titles, reasons, launch options");
            T.True(all.Where(o => o.Kind == CpuAffinity.KindCompact).Select(o => o.Workers).SequenceEqual(new int?[] { 2, 2 }) &&
                   all.Where(o => o.Kind != CpuAffinity.KindCompact).All(o => o.Workers == null), "the smaller sets size the job workers to their cores");
            T.Eq("only 4 cores (CPUs 8-15) with 2 job workers", all.First(o => o.Kind == CpuAffinity.KindCompact).Label, "label");
        });

        T.Run("sets someone names: parsed, and refused with a reason when they can't be tested", () =>
        {
            T.True(CpuAffinity.TryParseSet("2-15", out var m) && m == 0xFFFC, "2-15");
            T.True(CpuAffinity.TryParseSet("cpus=2-15", out m) && m == 0xFFFC, "cpus=2-15");
            T.True(CpuAffinity.TryParseSet("0xFFFC", out m) && m == 0xFFFC, "0xFFFC");
            T.True(CpuAffinity.TryParseSet("aff=fffc", out m) && m == 0xFFFC, "aff=fffc");
            T.True(CpuAffinity.TryParseSet("2,4,6", out m) && m == 0x54, "2,4,6");
            T.True(CpuAffinity.TryParseSet(" 2-7+10-15 ", out m) && m == 0xFCFC, "2-7+10-15");
            foreach (var bad in new[] { "", "abc", "0x0", "aff=", "15-2", "cpus=" })
                T.True(!CpuAffinity.TryParseSet(bad, out _), $"'{bad}' refused");
            var cpu = ProfileTests.Ryzen7600X().Cpu;
            T.Eq<string?>(null, CpuAffinity.TestProblem(0xFFC, cpu), "CPUs 2-11: fine");
            T.Eq<string?>(null, CpuAffinity.TestProblem(0x554, cpu), "one thread of 5 cores: fine");
            T.Eq<string?>(null, CpuAffinity.TestProblem(0x3F, cpu), "CPUs 0-5, the first core among them: fine");
            T.Eq("it names every CPU, which is what the test compares the sets with", CpuAffinity.TestProblem(0xFFF, cpu), "every CPU refused");
            T.Eq("it keeps the game on 1 core; the game needs at least 3", CpuAffinity.TestProblem(0x2, cpu), "CPU 1 alone refused");
            T.Eq("this PC has CPUs 0-11, not CPU 12", CpuAffinity.TestProblem(0x1000, cpu), "a CPU it does not have");
            T.Eq("it keeps the game on 1 core; the game needs at least 3", CpuAffinity.TestProblem(0x30, cpu), "one core");
            T.Eq("it keeps the game on 2 cores; the game needs at least 3", CpuAffinity.TestProblem(0x3C, cpu), "two cores");
            T.Eq("it names no CPU", CpuAffinity.TestProblem(0, cpu), "nothing");
            T.True(CpuAffinity.Custom(0xFFC) is { Kind: CpuAffinity.KindCustom, Title: "CPUs 2-11", Why: "the CPUs you chose" }, "a named set");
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
                T.True(state.Affinity is { Kind: CpuAffinity.KindPCores, Mask: "FFFF", Cpus: "0-15" }, "all the P-cores were measured");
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
                T.True(state.Affinity is { Kind: CpuAffinity.KindCcd, Cpus: "0-15" }, "the whole V-Cache CCD");
                if (state.Affinity!.Outcome == AffinityOutcome.Slower && AffinityLaunches(e) == 1) slower++;
            }
            T.True(slower >= n * 0.95, $"slower after one round in {slower}/{n}");
        });

        T.Run("which tunes measure it: CPUs with kinds of cores always, cores of one kind with --affinity-check, never when turned off", () =>
        {
            var uniform = NewState(ProfileTests.Ryzen7600X());
            var e0 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3699);
            Run(Opts(TuneMode.Quick), uniform, e0);
            T.True(uniform.Affinity is { Outcome: AffinityOutcome.Skipped } u && u.Note.Contains("all of one kind", StringComparison.Ordinal) && AffinityLaunches(e0) == 0,
                "quick tune, 6 cores of one kind: left to the CPU affinity test");
            var quick = NewState(ProfileTests.Ryzen7600X());
            var e1 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3700);
            Run(Opts(TuneMode.Quick, AffinityCheck.On), quick, e1);
            T.True(quick.Affinity is { Kind: CpuAffinity.KindReserve, Mask: "FFC", Outcome: AffinityOutcome.Faster } &&
                   e1.Launched.Where(x => x.Config.AffinityMask != 0).All(x => x.Config.AffinityMask == 0xFFC),
                "quick tune, 6 cores, --affinity-check: every core but the first is measured");

            var four = NewState(Prof(I12100()));
            var e2 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3701);
            Run(Opts(TuneMode.Quick), four, e2);
            T.True(four.Affinity is { Outcome: AffinityOutcome.Skipped } && AffinityLaunches(e2) == 0,
                "quick tune, 4 cores: skipped, nothing launched on other CPUs");
            T.True(TuneSummary.Steps(four).Single(r => r.Step == "CPU affinity") is { Result: "not tested" }, "the report says so");

            var forced = NewState(Prof(I12100()));
            var e3 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3702);
            Run(Opts(TuneMode.Quick, AffinityCheck.On), forced, e3);
            T.True(forced.Affinity is { Kind: CpuAffinity.KindReserve, Mask: "FC", Outcome: AffinityOutcome.Faster } && e3.Launched.Any(x => x.Config.AffinityMask == 0xFC),
                "--affinity-check: 4 cores measured too (CPUs 2-7)");

            var full = NewState(Prof(R7950X3D()));
            var e4 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3703);
            Run(Opts(TuneMode.Full), full, e4);
            T.True(full.Affinity is { Kind: CpuAffinity.KindCcd, Outcome: AffinityOutcome.Faster }, "full tune, two CCDs: measured");

            var off = NewState(ProfileTests.Ryzen7600X());
            var e5 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3704);
            Run(Opts(TuneMode.Full, AffinityCheck.Off), off, e5);
            T.True(off.Affinity is { Outcome: AffinityOutcome.Skipped } && off.Affinity.Note.Contains("--no-affinity-check") && AffinityLaunches(e5) == 0,
                "--no-affinity-check: never");

            var hybrid = NewState(Prof(I13900K()));
            var e6 = new SimExecutor(WithAffinity(1.0), SimulationTests.Gauss1, 3705);
            Run(Opts(TuneMode.Quick), hybrid, e6);
            T.True(AffinityLaunches(e6) >= 1 && e6.Launched.Where(x => x.Config.AffinityMask != 0).All(x => x.Config.AffinityMask == 0xFFFF), "hybrid, quick tune: all the P-cores");
        });

        T.Run("a failure in the CPU affinity check never stops the tune", () =>
        {
            var rejected = NewState(Prof(I13900K()));
            var e1 = new SimExecutor(WithAffinity(1.04), SimulationTests.Gauss1, 3800) { RejectWhen = c => c.AffinityMask != 0 };
            var r1 = Run(Opts(TuneMode.Quick), rejected, e1);
            T.True(rejected.Finished && r1.Final.AffinityMask == 0, "finished");
            T.True(rejected.Affinity is { Outcome: AffinityOutcome.Failed } a && a.Note.Contains("simulated", StringComparison.Ordinal), "failed, with the reason");
            T.True(TuneSummary.Steps(rejected).Single(r => r.Step == "CPU affinity") is { Tone: Tone.Bad }, "the report shows it");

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
            var row = TuneSummary.Steps(state).Single(r => r.Step == "CPU affinity");
            T.True(row.Tone == Tone.Good && row.Tried == "the P-cores (CPUs 0-15)" && row.Details.Contains("/affinity FFFF", StringComparison.Ordinal),
                $"step row: {row.Result} / {row.Details}");
            string text = ReportBuilder.Text(state);
            string flatText = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            T.True(text.Contains("CPU affinity", StringComparison.Ordinal) && text.Split('\n').Any(l => l.Trim() == @"C:\Windows\System32\cmd.exe /c start """" /affinity FFFF %command%") &&
                   flatText.Contains("Launch Options", StringComparison.Ordinal) && flatText.Contains("Game priority (menu 8) keeps the game on these CPUs", StringComparison.Ordinal),
                "text report: the launch option and where it goes, and Game priority");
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

        T.Run("the tune's check: smoother in every round but not decided points to the CPU affinity test", () =>
        {
            // Lows 6% and 0.1% lows 40% better on the chosen CPUs, the average the same, on a PC whose 1% lows vary a lot.
            int hinted = 0, n = 20;
            for (int i = 0; i < n; i++)
            {
                var state = NewState(Prof(R7700()));
                var e = new SimExecutor(PerMask(new Dictionary<ulong, (double, double, double)> { [0xFFFC] = (1.0, 1.06, 1.4) }),
                    new NoiseModel("lows noisy", 0.006, 0.05, 0.10, false, _ => 1.0), 4600 + i);
                Run(Opts(TuneMode.Quick, AffinityCheck.On), state, e);
                var row = TuneSummary.Steps(state).Single(r => r.Step == "CPU affinity");
                T.True(state.Affinity!.Kind == CpuAffinity.KindReserve, "every core but the first");
                if (row.Details.Contains("the CPU affinity and priority test (menu 5)", StringComparison.Ordinal)) hinted++;
                if (state.Affinity!.ConfirmLow01Pct is not null) T.True(row.Details.Contains("0.1% lows", StringComparison.Ordinal), "the 0.1% lows are in the numbers");
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        smoother on CPUs 2-15, avg unchanged: pointed to the test in {hinted}/{n} tunes"));
            T.True(hinted >= 1, $"hinted in {hinted}/{n}");
        });

        T.Run("the CPU affinity test: a set that is really faster is found, confirmed and recommended", () =>
        {
            int n = 60, best = 0, confirmations = 0;
            for (int i = 0; i < n; i++)
            {
                var state = AffinityTestState(R7700());
                var e = new SimExecutor(PerMask((0xFFFCUL, 1.03)), SimulationTests.Gauss1, 4200 + i);
                RunAffinityTest(state, e, out var sets);
                T.True(sets.Count == 4 && state.AffinityResults.Count == 5 && state.AffinityResults.Count(r => r.Best) <= 1,
                    "four sets (and the smaller sets' workers on every CPU), one recommendation at most");
                T.True(e.Launched.Where(x => x.Config.AffinityMask is not (0 or 0x5555)).All(x => (x.Config.AffinityMask & 0x3) == 0),
                    "off the first core, but for one thread of each core");
                T.True(e.Launched.All(x => x.Config.AffinityMask == 0 || sets.Any(o => o.Mask == x.Config.AffinityMask)), "only the sets");
                if (state.AffinityResults.FirstOrDefault(r => r.Best) is { Mask: "FFFC", Outcome: AffinityOutcome.Faster } b && b.Rounds == 6) best++;
                if (state.Comparisons.Any(c => c.Phase == "affinity-confirm")) confirmations++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        +3% on CPUs 2-15: recommended in {best}/{n} tests ({confirmations} needed a second comparison)"));
            T.True(best >= n * 0.9, $"recommended in {best}/{n}");
        });

        T.Run("the CPU affinity test: no effect, no recommendation (the second comparison stops chance winners)", () =>
        {
            int n = 120, recommended = 0, second = 0;
            for (int i = 0; i < n; i++)
            {
                var state = AffinityTestState(R7700());
                var e = new SimExecutor(PerMask(), SimulationTests.Gauss1, 4300 + i);
                RunAffinityTest(state, e, out _);
                if (state.AffinityResults.Any(r => r.Best)) recommended++;
                if (state.Comparisons.Any(c => c.Phase == "affinity-confirm")) second++;
                T.True(state.AffinityResults.All(r => r.Outcome is AffinityOutcome.NoGain or AffinityOutcome.Slower or AffinityOutcome.NotConfirmed or AffinityOutcome.Faster),
                    "every set measured");
                T.True(TuneSummary.Headline(state).Tone != Tone.Bad, "not a failure");
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        no effect: a set won the first comparison in {second}/{n} tests, recommended in {recommended}/{n}"));
            T.True(recommended <= n * 0.02, $"false recommendation in {recommended}/{n}");
        });

        T.Run("the CPU affinity test: a few cores faster only through their job workers are not recommended", () =>
        {
            // 2 job workers are 4% faster on any CPUs; the CPUs themselves change nothing.
            Func<TuneConfig, (double, double, double)> truth = c =>
            {
                var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Workers = 4, AffinityMask = 0 });
                double f = c.Workers == 2 ? 1.04 : 1.0;
                return (a * f, l * f, l01 * f);
            };
            int n = 40, recommended = 0, workersSeen = 0;
            for (int i = 0; i < n; i++)
            {
                var state = AffinityTestState(R7700());
                RunAffinityTest(state, new SimExecutor(truth, SimulationTests.Gauss1, 4600 + i), out _);
                if (state.AffinityResults.Any(r => r.Best)) recommended++;
                T.True(state.AffinityResults.Where(r => r.Kind == CpuAffinity.KindWorkers).All(r => !r.Best && r.Outcome is AffinityOutcome.NoGain or AffinityOutcome.Slower),
                    "the job workers on every CPU are information, never a set of CPUs");
                if (state.AffinityResults.Any(r => r.Kind == CpuAffinity.KindWorkers && r.Note.Contains("not the CPUs", StringComparison.Ordinal))) workersSeen++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"        2 job workers +4% on any CPUs: a few cores recommended in {recommended}/{n}; the workers named as the reason in {workersSeen}/{n}"));
            T.True(recommended <= n / 20, $"recommended in {recommended}/{n}");
        });

        T.Run("the CPU affinity test: a few cores faster beyond their job workers are recommended", () =>
        {
            // CPUs 8-15 (4 cores) +4%, whatever the job workers.
            Func<TuneConfig, (double, double, double)> truth = c =>
            {
                var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Workers = 4, AffinityMask = 0 });
                double f = c.AffinityMask == 0xFF00 ? 1.04 : 1.0;
                return (a * f, l * f, l01 * f);
            };
            int n = 40, found = 0;
            for (int i = 0; i < n; i++)
            {
                var state = AffinityTestState(R7700());
                RunAffinityTest(state, new SimExecutor(truth, SimulationTests.Gauss1, 4700 + i), out _);
                if (state.AffinityResults.FirstOrDefault(r => r.Best) is { Mask: "FF00", Outcome: AffinityOutcome.Faster, Workers: 2 }) found++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        4 cores +4% beyond their job workers: recommended in {found}/{n}"));
            T.True(found >= n * 0.8, $"recommended in {found}/{n}");
        });

        T.Run("the CPU affinity test: slower sets, a set the game fails with, and another program limiting the CPUs", () =>
        {
            var state = AffinityTestState(R7700());
            RunAffinityTest(state, new SimExecutor(PerMask((0xFFFCUL, 0.95), (0x5555UL, 0.92), (0xFF00UL, 0.90), (0xFC00UL, 0.88)),
                SimulationTests.Gauss1, 4400), out _);
            T.True(state.AffinityResults.Where(r => r.Kind != CpuAffinity.KindWorkers).All(r => r.Outcome == AffinityOutcome.Slower), "all slower");
            T.True(TuneSummary.Headline(state).Text.Contains("slower on every set", StringComparison.Ordinal), TuneSummary.Headline(state).Text);
            T.True(!state.Comparisons.Any(c => c.Phase == "affinity-confirm"), "nothing to confirm");

            var failing = AffinityTestState(R7700());
            RunAffinityTest(failing, new SimExecutor(PerMask(), SimulationTests.Gauss1, 4401) { RejectWhen = c => c.AffinityMask == 0x5555 }, out _);
            T.True(failing.AffinityResults.Single(r => r.Mask == "5555").Outcome == AffinityOutcome.Failed, "the failing set: failed");
            T.True(failing.AffinityResults.Where(r => r.Mask != "5555").All(r => r.Outcome != AffinityOutcome.Failed && r.Rounds >= 1), "the others: measured");
            T.True(TuneSummary.AffinityTest(failing).Single(r => r.Result.Mask == "5555") is { Verdict: "FAILED", Tone: Tone.Bad }, "the report row");

            var lasso = AffinityTestState(R7700());
            RunAffinityTest(lasso, new SimExecutor(PerMask((0xFFFCUL, 1.05)), SimulationTests.Gauss1, 4402) { CpuLimit = "0-7" }, out _);
            T.True(lasso.AffinityResults.All(r => r.Outcome == AffinityOutcome.NotMeasured && r.Note.Contains("Process Lasso", StringComparison.Ordinal) && !r.Best),
                "another program limits the game: nothing measured, nothing recommended");
            var (text, tone) = TuneSummary.Headline(lasso);
            T.True(tone == Tone.Bad && text.Contains("Process Lasso", StringComparison.Ordinal), text);
        });

        T.Run("the CPU affinity test: sets someone names, and the report", () =>
        {
            var state = AffinityTestState(R7700());
            var named = new List<AffinityOption> { CpuAffinity.Custom(0xFFFC), CpuAffinity.Custom(0xFFF0) };
            RunAffinityTest(state, new SimExecutor(PerMask((0xFFF0UL, 1.04)), SimulationTests.Gauss1, 4500), out _, named);
            T.True(state.AffinityResults.Select(r => r.Title).SequenceEqual(new[] { "CPUs 2-15", "CPUs 4-15" }), "the named sets, in order");
            var best = state.AffinityResults.Single(r => r.Best);
            T.True(best.Mask == "FFF0" && best.LaunchOption.EndsWith("/affinity FFF0 %command%", StringComparison.Ordinal), "CPUs 4-15 recommended");
            var (head, tone) = TuneSummary.Headline(state);
            T.True(tone == Tone.Good && head.StartsWith("the game is faster kept on CPUs 4-15: +", StringComparison.Ordinal) && head.EndsWith("in two comparisons", StringComparison.Ordinal), head);
            T.Eq("CPU affinity test", TuneSummary.Title(state), "title");
            var rows = TuneSummary.AffinityTest(state);
            T.True(rows.Single(x => x.Result.Best) is { Verdict: "FASTEST", Tone: Tone.Good } top && top.Reason.StartsWith("faster in both comparisons", StringComparison.Ordinal) && top.AvgFps > 0,
                "the recommended row");
            T.True(TuneSummary.AffinityTestBaseline(state) is { AvgFps: > 0, Low1Fps: > 0 }, "the baseline's frame rates");

            string text = ReportBuilder.Text(state);
            // Wrapped lines joined again (the launch option itself is never wrapped: it has a line of its own).
            string flat = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            foreach (var part in new[] { "CPU affinity test report", "Every CPU (as Windows schedules the game)", "2. CPUs 4-15 <- recommended",
                                         "Match recording, menu 7" })
                T.True(flat.Contains(part, StringComparison.Ordinal), "text report: " + part);
            T.True(text.Split('\n').Any(l => l.Trim() == @"C:\Windows\System32\cmd.exe /c start """" /affinity FFF0 %command%"), "text report: the launch option on a line of its own");
            T.True(!text.Contains("WHAT WAS TESTED", StringComparison.Ordinal) && !text.Contains("boot.config KEYS AFTER", StringComparison.Ordinal), "no tune sections");
            T.True(text.Contains("CPU affinity test (second comparison)", StringComparison.Ordinal), "the second comparison is in the details");
            string html = ReportBuilder.Html(state);
            T.True(html.Contains("<h2>Sets of CPUs</h2>", StringComparison.Ordinal) && html.Contains(">Baseline</span>", StringComparison.Ordinal) && html.Contains(" Fastest</span>", StringComparison.Ordinal) &&
                   html.Contains("/affinity FFF0 %command%", StringComparison.Ordinal), "html report");

            var back = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            T.True(back.AffinityResults.Count == 2 && back.AffinityResults.Single(x => x.Best).Mask == "FFF0", "JSON round trip");
            back.Kind = "";
            T.Eq("affinity", TuneSummary.KindOf(back), "a session without a kind is recognised by its results");
        });
    }
}
