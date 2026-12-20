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
            int n = 150, changed = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, _) = Run(Opts(TuneMode.Quick, i % 2 == 0 ? ApiChoice.DX11 : ApiChoice.Vulkan, ExtrasSelection.AllParams),
                    new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 2400 + i));
                if (r.Final.IsStock) continue;
                if (r.Final.BackgroundWorkers != 2 || r.Final.SpinTimeNs != 500000) changed++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        a value without a gain adopted in {100.0 * changed / n:0.0}% of tunes"));
            T.True(changed <= n * 0.08, "rarely adopted");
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
            // The DX11 start on this CPU is 2 workers. Here 3 is no faster, 4 and more are +4% (the reference PC's own worker
            // curve flattened out).
            Func<TuneConfig, (double, double, double)> truth = c =>
            {
                if (c.IsStock) return SimulationTests.ReferenceTruth(c);
                var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Workers = 2 });
                double m = c.Workers >= 4 ? 1.04 : c.Workers == 3 ? 1.005 : 1.0;
                return (a * m, l * m, l01 * m);
            };
            int n = 60, four = 0, screened = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, s) = Run(Opts(TuneMode.Full, ApiChoice.DX11), new SimExecutor(truth, SimulationTests.Gauss1, 2600 + i));
                if (r.Final.Workers == 4) four++;
                if (s.Comparisons.Any(c => c.Phase == "workers-screen" && c.Candidates.Any(k => k.Config.Workers == 4))) screened++;
                T.True(s.Comparisons.Where(c => c.Phase == "workers-screen").All(c => c.Candidates.All(k => k.Config.Workers == 4)), "only 4 in the quick round (1 is below the minimum)");
            }
            Console.WriteLine($"        4 workers (+4%, 3 no faster) found in {four}/{n} full tunes; quick round in {screened}/{n}");
            T.True(four >= n * 0.8, "found in >= 80%");
            T.True(screened >= n * 0.8, "via the quick round");
            // A quick tune only compares the neighbours.
            var (_, q) = Run(Opts(TuneMode.Quick, ApiChoice.DX11), new SimExecutor(truth, SimulationTests.Gauss1, 2700));
            T.True(!q.Comparisons.Any(c => c.Phase == "workers-screen"), "no quick round in a quick tune");
            T.True(q.Comparisons.Where(c => c.Phase == "workers").SelectMany(c => c.Candidates).All(k => k.Config.Workers is 3 or 4), "3, and 4 only after 3 won");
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
