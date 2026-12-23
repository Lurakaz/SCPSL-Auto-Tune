using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;

namespace SLAutoTune.Tests;

/// <summary>
/// The settings that rarely matter: graphics-jobs sync, job batching, background workers and the spin wait only with
/// --extras all (1.7), and job batching off as the DirectX 11 start.
/// </summary>
public static class LadderTests
{
    /// <summary>Reference truth plus planted effects (multipliers on avg, 1% and 0.1% lows) of a config's values.</summary>
    private static Func<TuneConfig, (double, double, double)> Planted(Func<TuneConfig, double> effect)
        => c =>
        {
            var (a, l, l01) = SimulationTests.ReferenceTruth(c);
            if (c.IsStock) return (a, l, l01);
            double m = effect(c);
            return (a * m, l * m, l01 * m);
        };

    private static TuneOptions Opts(TuneMode mode, ApiChoice api, ExtrasSelection? extras = null) => new()
    {
        Mode = mode,
        Api = api,
        CurrentApi = GraphicsApi.Vulkan,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off,
        PriorityCheck = false,
        Extras = extras ?? ExtrasSelection.Default,
    };

    private static (TuneResult Result, TuneState State) Run(TuneOptions o, SimExecutor e, SystemProfile? p = null)
    {
        var s = new TuneState { SessionId = "sim", Profile = p ?? ProfileTests.Ryzen7600X() };
        var r = new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        return (r, s);
    }

    public static void All()
    {
        T.Section("settings that rarely matter: sync, background workers, spin wait, job batching");

        T.Run("a default tune measures no sync, background-worker or spin-wait value; the report says how to (--extras all)", () =>
        {
            foreach (var (mode, api) in new[] { (TuneMode.Quick, ApiChoice.DX11), (TuneMode.Full, ApiChoice.Auto), (TuneMode.Quick, ApiChoice.Vulkan) })
            {
                var (_, s) = Run(Opts(mode, api), new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 2100 + (int)mode));
                T.True(s.Comparisons.All(c => c.Phase is not ("sync" or "bg" or "spin" or "bg-screen" or "spin-screen")), $"{mode} {api}: no phase of their own");
                foreach (var id in new[] { "sync", "bg", "spin" })
                {
                    var r = s.ExtraResults.Single(x => x.Id == id);
                    T.Eq(ExtraOutcome.Skipped, r.Outcome, $"{id} not measured by default");
                    T.True(r.Note.Contains("--extras all", StringComparison.Ordinal), $"{id}: the report says how to measure it");
                }
                T.True(s.Final!.BackgroundWorkers == 2 && s.Final.SpinTimeNs == 500000 || s.Final.IsStock, "their starting values are kept");
            }
        });

        T.Run("the sync check (--extras) keeps Unity's default sync on DirectX 11 where it is faster", () =>
        {
            // The reference truth has late-update sync +1.9% on DX11; here Unity's default is +5% instead.
            var truth = Planted(c => c.Api == GraphicsApi.DX11 && c.JobsSync == null ? 1.019 * 1.05 : 1.0);
            int n = 60, found = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, _) = Run(Opts(TuneMode.Quick, ApiChoice.DX11, ExtrasSelection.Parse("sync")), new SimExecutor(truth, SimulationTests.Gauss1, 2200 + i));
                if (!r.Final.IsStock && r.Final.JobsSync == null) found++;
            }
            Console.WriteLine($"        Unity's default sync (+5%) adopted in {found}/{n} quick tunes");
            T.True(found >= n * 0.85, "found in >= 85%");
        });

        T.Run("--extras all measures background workers and the spin wait and finds planted gains", () =>
        {
            var truth = Planted(c => (c.BackgroundWorkers == 4 ? 1.05 : 1.0) * (c.SpinTimeNs == 2_000_000 ? 1.05 : 1.0));
            int n = 50, bg = 0, spin = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, s) = Run(Opts(TuneMode.Quick, ApiChoice.Vulkan, ExtrasSelection.AllParams), new SimExecutor(truth, SimulationTests.Gauss1, 2300 + i));
                T.True(s.ExtraResults.Single(x => x.Id == "bg").Outcome != ExtraOutcome.Skipped, "bg measured");
                if (r.Final.BackgroundWorkers == 4) bg++;
                if (r.Final.SpinTimeNs == 2_000_000) spin++;
            }
            Console.WriteLine($"        --extras all: 4 background workers (+5%) adopted in {bg}/{n}, spin wait 2 ms (+5%) in {spin}/{n}");
            T.True(bg >= n * 0.8 && spin >= n * 0.8, "both found in >= 80%");
        });

        T.Run("no effect: the default checks rarely change anything, and --extras all rarely adopts a value without a gain", () =>
        {
            int n = 400;
            int Changed(SLAutoTune.Core.Stats.DecisionOptions d) => Enumerable.Range(0, n).Count(i =>
            {
                var (r, _) = Run(Opts(TuneMode.Quick, i % 2 == 0 ? ApiChoice.DX11 : ApiChoice.Vulkan, ExtrasSelection.AllParams) with { Decision = d },
                    new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 2400 + i));
                return !r.Final.IsStock && (r.Final.BackgroundWorkers != 2 || r.Final.SpinTimeNs != 500000);
            });
            int before = Changed(SLAutoTune.Core.Stats.DecisionOptions.Before), changed = Changed(new());
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        a value without a gain adopted in {100.0 * changed / n:0.0}% of tunes (without the small but certain gains: {100.0 * before / n:0.0}%)"));
            T.True(changed <= n * 0.09, "rarely adopted");
        });

        T.Run("job batching: off is the DirectX 11 start and the check (--extras) tries on; elsewhere on is the start and it tries off", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            T.Eq(0, PriorRules.For(GraphicsApi.DX11, p).Config.JobBatching, "DX11 starts with job batching off");
            T.Eq(1, PriorRules.For(GraphicsApi.DX12, p).Config.JobBatching, "DX12 starts with it on");
            T.Eq(1, PriorRules.For(GraphicsApi.Vulkan, p).Config.JobBatching, "Vulkan starts with it on");
            T.True(PriorRules.For(GraphicsApi.DX11, p).Reasons.Any(r => r.StartsWith("job-batching 0", StringComparison.Ordinal)), "the reason is given");
            var batching = ExtraParameters.ById["batching"];
            var ctx = new ExtraContext();
            var dx11 = batching.Build(PriorRules.For(GraphicsApi.DX11, p).Config, ctx).Candidates;
            T.Eq("batch", string.Join(",", dx11.Select(c => c.Option.Token)), "DX11: tries on");
            T.Eq(1, dx11.Single().Config.JobBatching, "on");
            var vk = batching.Build(PriorRules.For(GraphicsApi.Vulkan, p).Config, ctx).Candidates;
            T.Eq("nobatch", string.Join(",", vk.Select(c => c.Option.Token)), "Vulkan: tries off");

            // Turning it back on wins where it is faster.
            var truth = Planted(c => c.Api == GraphicsApi.DX11 && c.JobBatching == 1 ? 1.05 : 1.0);
            int n = 40, on = 0;
            for (int i = 0; i < n; i++)
                if (Run(Opts(TuneMode.Quick, ApiChoice.DX11, ExtrasSelection.Parse("batching")), new SimExecutor(truth, SimulationTests.Gauss1, 2500 + i)).Result.Final.JobBatching == 1) on++;
            Console.WriteLine($"        job batching on (+5% on DX11) adopted in {on}/{n}");
            T.True(on >= n * 0.85, "found in >= 85%");
        });

        T.Run("job workers: a full tune follows a win, and checks two more and two fewer in a quick round when neither neighbour wins", () =>
        {
            // The DX11 start on this CPU is 2 workers. Here 3 is +1.2%, too little to win for certain, 4 and more are +4% (the
            // reference PC's own worker curve flattened out).
            Func<TuneConfig, (double, double, double)> truth = c =>
            {
                if (c.IsStock) return SimulationTests.ReferenceTruth(c);
                var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Workers = 2 });
                double m = c.Workers >= 4 ? 1.04 : c.Workers == 3 ? 1.012 : 1.0;
                return (a * m, l * m, l01 * m);
            };
            int n = 60, four = 0, screened = 0, threeWon = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, s) = Run(Opts(TuneMode.Full, ApiChoice.DX11), new SimExecutor(truth, SimulationTests.Gauss1, 2600 + i));
                if (r.Final.Workers == 4) four++;
                if (s.Comparisons.Any(c => c.Phase == "workers-screen" && c.Candidates.Any(k => k.Config.Workers == 4))) screened++;
                else if (s.Comparisons.First(c => c.Phase == "workers").Winner?.Workers == 3) threeWon++;
                T.True(s.Comparisons.Where(c => c.Phase == "workers-screen").All(c => c.Candidates.All(k => k.Config.Workers == 4)), "only 4 in the quick round (1 is below the minimum)");
            }
            Console.WriteLine($"        4 workers (+4%, 3 +1.2%) found in {four}/{n} full tunes; quick round in {screened}/{n}, 3 won first in {threeWon}/{n}");
            T.True(four >= n * 0.8, "found in >= 80%");
            T.True(screened + threeWon >= n * 0.85, "via the quick round, or by following 3 when it won");
            T.True(screened >= n * 0.3, "often via the quick round");
            // A quick tune only compares the neighbours.
            var (_, q) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), new SimExecutor(truth, SimulationTests.Gauss1, 2700));
            T.True(!q.Comparisons.Any(c => c.Phase == "workers-screen"), "no quick round in a quick tune");
            var steps = q.Comparisons.Where(c => c.Phase == "workers").ToList();
            T.True(steps[0].Candidates.All(k => k.Config.Workers == 3) &&
                   steps.Skip(1).Select((c, i) => (c, Before: steps[i])).All(x => x.Before.Winner?.Workers == x.c.Baseline.Workers && x.c.Candidates.Single().Config.Workers == x.c.Baseline.Workers + 1),
                "3, and one more only after the one before it won");
        });

        T.Run("job workers: a side whose next count was slower gets no quick round for the count behind it", () =>
        {
            // An 8-core CPU without SMT starts with 4 workers on DirectX 11. Fewer are clearly slower, 5 is a little faster than 4
            // (not enough to win), so only 6 is looked at.
            var p = ProfileTests.Ryzen7600X();
            p.Cpu.PhysicalCores = p.Cpu.PerformanceCores = p.Cpu.Threads = 8;
            p.Cpu.L3Domains[0] = new L3Domain { Index = 0, SizeBytes = 32L * 1024 * 1024, Cores = 8, Threads = 8, Mask = 0xFF };
            T.Eq(4, PriorRules.For(GraphicsApi.DX11, p).Config.Workers, "the start");
            Func<TuneConfig, (double, double, double)> truth = c => c.IsStock ? (100, 60, 40)
                : (110 * (c.Workers switch { 5 => 1.009, 6 => 1.005, 3 => 0.985, _ => c.Workers < 4 ? 0.97 : 1.0 }), 66, 44);
            int n = 60, six = 0, two = 0;
            for (int i = 0; i < n; i++)
            {
                var (_, s) = Run(Opts(TuneMode.Full, ApiChoice.DX11) with { CurrentApi = GraphicsApi.DX11 }, new SimExecutor(truth, Experiments.Gauss(0.6), 2800 + i), p);
                var screened = s.Comparisons.Where(c => c.Phase == "workers-screen").SelectMany(c => c.Candidates).Select(c => c.Config.Workers).ToHashSet();
                if (screened.Contains(6)) six++;
                if (screened.Contains(2)) two++;
            }
            Console.WriteLine($"        6 (5 no slower) looked at in {six}/{n} tunes, 2 (3 slower) in {two}/{n}");
            T.True(two <= n * 0.12, "the count behind a slower one is left out");
            T.True(six >= n * 0.6, "the count behind one that is no slower is looked at");
        });

        T.Run("the sync check: the other value only, skipped without graphics jobs or without the key", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var sync = ExtraParameters.ById["sync"];
            var ctx = new ExtraContext();
            var dx11 = PriorRules.For(GraphicsApi.DX11, p).Config;
            T.Eq(null, dx11.JobsSync, "DX11 starts with Unity's default sync (1.6)");
            var c1 = sync.Build(dx11, ctx).Candidates;
            T.True(c1.Count == 1 && c1[0].Config.JobsSync == ManagedKeys.LateUpdateSync, "DX11: tries late-update");
            var c0 = sync.Build(dx11 with { JobsSync = ManagedKeys.LateUpdateSync }, ctx).Candidates;
            T.True(c0.Count == 1 && c0[0].Config.JobsSync == null, "a start with late-update tries Unity's default");
            var vk = PriorRules.For(GraphicsApi.Vulkan, p).Config;
            var c2 = sync.Build(vk, ctx).Candidates;
            T.True(c2.Count == 1 && c2[0].Config.JobsSync == ManagedKeys.LateUpdateSync, "Vulkan: tries late-update");
            T.True(sync.SkipWhen!(vk with { GfxJobs = 0 }) != null, "skipped with graphics jobs off");
            T.True(sync.SkipWhen!(vk) == null, "not skipped with graphics jobs on");

            var keys = ManagedKeys.All.Where(k => k != ManagedKeys.GfxJobsSync).ToHashSet();
            var (_, s) = Run(Opts(TuneMode.Quick, ApiChoice.Vulkan) with { SupportedKeys = keys }, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 2600));
            T.Eq(ExtraOutcome.Skipped, s.ExtraResults.Single(x => x.Id == "sync").Outcome, "a game that doesn't read the key skips it");
            T.True(s.Runs.All(r => r.Config.JobsSync == null || r.Config.IsStock), "never written");
        });
    }
}
