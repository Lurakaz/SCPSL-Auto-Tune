using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;

namespace SLAutoTune.Tests;

/// <summary>background-job-worker-count and job-system-wait-spin-time-ns: the value ladders and the search over them.</summary>
public static class LadderTests
{
    private static string J(IEnumerable<long> v) => string.Join(",", v.Select(x => x.ToString(CultureInfo.InvariantCulture)));

    private static SystemProfile WithThreads(int cores, int threadsPerCore)
    {
        var p = ProfileTests.Ryzen7600X();
        p.Cpu = ProfileTests.Cpu($"Test CPU {cores}C", CpuVendor.Amd, Enumerable.Repeat((threadsPerCore, (byte)0), cores).ToArray(), new[] { (0, cores, 32) });
        return p;
    }

    /// <summary>Reference truth plus planted effects of the two settings (multipliers on avg, 1% and 0.1% lows).</summary>
    private static Func<TuneConfig, (double, double, double)> Planted(Dictionary<int, double> bg, Dictionary<long, double> spin)
        => c =>
        {
            var (a, l, l01) = SimulationTests.ReferenceTruth(c);
            if (c.IsStock) return (a, l, l01);
            double m = bg.GetValueOrDefault(c.BackgroundWorkers, 1.0) * spin.GetValueOrDefault(c.SpinTimeNs, 1.0);
            return (a * m, l * m, l01 * m);
        };

    private static TuneOptions Opts(TuneMode mode, ApiChoice api) => new()
    {
        Mode = mode,
        Api = api,
        CurrentApi = GraphicsApi.Vulkan,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
    };

    private static TuneResult Run(TuneOptions o, SimExecutor e, SystemProfile? p = null)
        => new Tuner(o, new TuneState { SessionId = "sim", Profile = p ?? ProfileTests.Ryzen7600X() }, e, new SilentUi(), new NullStore())
            .RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    public static void All()
    {
        T.Section("background workers and worker spin wait");

        T.Run("ladders: coarse steps in the quick tune, fine steps in the full tune, quick values are full values", () =>
        {
            var p6 = ProfileTests.Ryzen7600X();                 // 12 threads: at most 6 background workers
            T.Eq("1,2,4", J(Tuner.BackgroundLadder(TuneMode.Quick, p6)), "quick, 12 threads");
            T.Eq("1,2,3,4,5,6", J(Tuner.BackgroundLadder(TuneMode.Full, p6)), "full, 12 threads");
            var p8 = WithThreads(8, 2);                         // 16 threads: at most 8
            T.Eq("1,2,4,8", J(Tuner.BackgroundLadder(TuneMode.Quick, p8)), "quick, 16 threads");
            T.Eq("1,2,3,4,5,6,7,8", J(Tuner.BackgroundLadder(TuneMode.Full, p8)), "full, 16 threads");
            var p16 = WithThreads(16, 2);                       // 32 threads: still at most 8
            T.Eq("1,2,3,4,5,6,7,8", J(Tuner.BackgroundLadder(TuneMode.Full, p16)), "full, 32 threads");
            var p4 = WithThreads(4, 1);                         // 4 threads: 1 or 2
            T.Eq("1,2", J(Tuner.BackgroundLadder(TuneMode.Quick, p4)), "quick, 4 threads");
            T.Eq("1,2", J(Tuner.BackgroundLadder(TuneMode.Full, p4)), "full, 4 threads");
            T.Eq("0,125000,500000,2000000", J(Tuner.SpinLadder(TuneMode.Quick)), "quick spin: x4 steps");
            T.Eq("0,62500,125000,250000,500000,1000000,2000000,4000000", J(Tuner.SpinLadder(TuneMode.Full)), "full spin: x2 steps");
            foreach (var p in new[] { p4, p6, p8, p16 })
                T.True(Tuner.BackgroundLadder(TuneMode.Quick, p).All(Tuner.BackgroundLadder(TuneMode.Full, p).Contains), "quick bg values are on the full ladder");
            T.True(Tuner.SpinLadder(TuneMode.Quick).All(Tuner.SpinLadder(TuneMode.Full).Contains), "quick spin values are on the full ladder");
            foreach (var mode in new[] { TuneMode.Quick, TuneMode.Full })
            {
                T.True(Tuner.BackgroundLadder(mode, p6).Contains(new TuneConfig().BackgroundWorkers), "the starting value 2 is on the bg ladder");
                T.True(Tuner.SpinLadder(mode).Contains(new TuneConfig().SpinTimeNs), "the starting value 0.5 ms is on the spin ladder");
            }
        });

        T.Run("first comparison: one step each side in the quick tune, two in the full tune; values set by hand get the values around them", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            T.Eq("1,4", J(Tuner.Neighbours(Tuner.BackgroundLadder(TuneMode.Quick, p), 2, 1)), "quick bg");
            T.Eq("1,3,4", J(Tuner.Neighbours(Tuner.BackgroundLadder(TuneMode.Full, p), 2, 2)), "full bg");
            T.Eq("125000,2000000", J(Tuner.Neighbours(Tuner.SpinLadder(TuneMode.Quick), 500000, 1)), "quick spin");
            T.Eq("125000,250000,1000000,2000000", J(Tuner.Neighbours(Tuner.SpinLadder(TuneMode.Full), 500000, 2)), "full spin");
            T.Eq("2,4", J(Tuner.Neighbours(Tuner.BackgroundLadder(TuneMode.Quick, p), 3, 1)), "bg 3 in a quick tune");
            T.Eq("4", J(Tuner.Neighbours(Tuner.BackgroundLadder(TuneMode.Quick, p), 12, 1)), "bg above the ladder");
            T.Eq("2000000", J(Tuner.Neighbours(Tuner.SpinLadder(TuneMode.Quick), 9_000_000, 1)), "spin above the ladder");
            T.Eq("62500", J(Tuner.Neighbours(Tuner.SpinLadder(TuneMode.Full), 0, 1)), "spin at the bottom");
            T.Eq("", J(Tuner.Neighbours(new long[] { 2 }, 2, 2)), "nothing to compare on a one-value ladder");
        });

        T.Run("the full tune finds planted gains and follows them to the fine steps; the quick tune leaves them out", () =>
        {
            // Clear steps, so this checks the search path rather than the decision rule's power (tested elsewhere):
            // bg: 4 is +4%, 5 and 6 are +8%. spin: 1 ms +2%, 2 ms +4%, 4 ms +8%.
            var truth = Planted(new() { [4] = 1.04, [5] = 1.08, [6] = 1.08 }, new() { [1_000_000] = 1.02, [2_000_000] = 1.04, [4_000_000] = 1.08 });
            int n = 100, qBg = 0, qSpin = 0, fBg = 0, fSpin = 0;
            for (int i = 0; i < n; i++)
            {
                var q = Run(Opts(TuneMode.Quick, ApiChoice.Vulkan), new SimExecutor(truth, SimulationTests.Gauss1, 1100 + i)).Final;
                if (q.BackgroundWorkers == 2) qBg++;          // the quick tune leaves both out (no gain on any PC so far)
                if (q.SpinTimeNs == 500_000) qSpin++;
                var f = Run(Opts(TuneMode.Full, ApiChoice.Auto), new SimExecutor(truth, SimulationTests.Gauss1, 1300 + i)).Final;
                if (f.BackgroundWorkers == 5) fBg++;          // quick round 1 and 4; 4 wins; its neighbours 3 and 5: 5 (+4% more); 6 ties
                if (f.SpinTimeNs == 4_000_000) fSpin++;       // quick round 125 us and 2 ms; 2 ms wins; its neighbours: 4 ms (+4% more)
            }
            Console.WriteLine($"        quick: bg 2 in {qBg}/{n}, spin 0.5 ms in {qSpin}/{n}; full: bg 5 in {fBg}/{n}, spin 4 ms in {fSpin}/{n}");
            T.True(qBg == n && qSpin == n, "the quick tune leaves both as they are");
            T.True(fBg >= n * 0.85 && fSpin >= n * 0.85, "the full tune steps on to the better values");
        });

        T.Run("no effect (the reference PC): values are rarely changed, and never to no spin (-4%)", () =>
        {
            int n = 300, changed = 0, noSpin = 0;
            for (int i = 0; i < n; i++)
            {
                var mode = i % 3 == 0 ? TuneMode.Full : TuneMode.Quick;
                var api = mode == TuneMode.Full ? ApiChoice.Auto : i % 3 == 1 ? ApiChoice.Vulkan : ApiChoice.DX11;
                var f = Run(Opts(mode, api), new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 1500 + i)).Final;
                if (f.IsStock) continue;
                if (f.BackgroundWorkers != 2 || f.SpinTimeNs != 500000) changed++;
                if (f.SpinTimeNs == 0) noSpin++;
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        a no-effect value kept in {100.0 * changed / n:0.0}% of tunes, no spin in {noSpin}/{n}"));
            T.True(changed <= n * 0.09, "no-effect values rarely adopted");
            T.Eq(0, noSpin, "no spin adopted");
        });

        T.Run("a game that doesn't read the keys skips both phases", () =>
        {
            var keys = ManagedKeys.All.Where(k => k != ManagedKeys.BackgroundJobWorkerCount && k != ManagedKeys.JobSystemWaitSpinTimeNs).ToHashSet();
            var e = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 1900);
            var s = new TuneState { SessionId = "sim", Profile = ProfileTests.Ryzen7600X() };
            new Tuner(Opts(TuneMode.Quick, ApiChoice.Vulkan) with { SupportedKeys = keys }, s, e, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(s.Comparisons.All(c => c.Phase is not ("bg" or "spin")), "no bg or spin comparison");
            T.True(s.Final != null && s.Final.BackgroundWorkers == 2 && s.Final.SpinTimeNs == 500000, "starting values kept");
        });
    }
}
