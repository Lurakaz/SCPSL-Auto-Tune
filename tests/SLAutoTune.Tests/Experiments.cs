using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Tests;

/// <summary>
/// Calibration runs for the decision rule (not part of the test suite): 'dotnet run -- --experiment [k zc zw]'.
/// Prints false-winner rates (A/A) and detection rates for real gains at several per-run noise levels.
/// </summary>
public static class Experiments
{
    public static NoiseModel Gauss(double sdPct) =>
        new($"gauss {sdPct:0.00}%", sdPct / 100, 0.025 * sdPct, 0.06 * Math.Max(1, sdPct), false, _ => 1.0);

    private static NoiseEstimate? _oracle;
    private static TuneOptions Opts(DecisionOptions d) => new() { RetryCooldownSeconds = 0, ShaderCacheWarm = true, Decision = d, FixedNoise = _oracle };

    /// <summary>Verdict of the last of <paramref name="before"/> + 1 comparisons of identical configs (truth x gain for the candidate).</summary>
    public static Verdict Trial(NoiseModel noise, DecisionOptions d, double gain, int before, int seed)
    {
        var p = ProfileTests.Ryzen7600X();
        var a = PriorRules.For(GraphicsApi.DX11, p).Config;
        var exec = new SimExecutor(c => c.BackgroundWorkers == 3 ? (116.7 * gain, 64 * gain, 40) : (116.7, 64, 40), noise, seed);
        var tuner = new Tuner(Opts(d), new TuneState { SessionId = "x", Profile = p }, exec, new SilentUi(), new NullStore());
        Verdict v = Verdict.Tie;
        for (int i = 0; i <= before; i++)
        {
            // Earlier comparisons: identical configs with other hashes (they only teach the noise level).
            var cand = i < before ? a with { SpinTimeNs = 400000 + i } : a with { BackgroundWorkers = 3 };
            var baseCfg = i < before ? a with { SpinTimeNs = 300000 + i } : a;
            var rec = tuner.CompareAsync("x" + i, "x", baseCfg, new[] { cand }, CancellationToken.None).GetAwaiter().GetResult();
            v = rec.Candidates[0].Decision.Verdict;
        }
        return v;
    }

    private static double Rate(NoiseModel noise, DecisionOptions d, double gain, int before, int trials, int seed0)
    {
        int wins = 0;
        for (int i = 0; i < trials; i++)
            if (Trial(noise, d, gain, before, seed0 + i) == Verdict.Win) wins++;
        return 100.0 * wins / trials;
    }

    public static (double Best, double Regret, double Minutes) QuickTunes(NoiseModel noise, DecisionOptions d, int n, int seed0)
    {
        int best = 0;
        double regret = 0, minutes = 0;
        double bestAvg = SimulationTests.ReferenceTruth(new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 4 }).Item1;
        for (int i = 0; i < n; i++)
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, noise, seed0 + i);
            var state = new TuneState { SessionId = "q", Profile = ProfileTests.Ryzen7600X() };
            var res = new Tuner(Opts(d) with { Api = ApiChoice.Vulkan, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            double got = SimulationTests.ReferenceTruth(res.Final).Item1;
            if (got >= bestAvg - 1e-9) best++;
            regret += (1 - got / bestAvg) * 100;
            minutes += exec.ElapsedMinutes;
        }
        return (100.0 * best / n, regret / n, minutes / n);
    }

    /// <summary>
    /// Quiet-PC thresholds ('--experiment quiet [trials]'): false winners and detection of small real gains at low noise,
    /// with the average-FPS thresholds lowered from earlier comparisons' noise (MinAvgScale 0.6) or not (1.0).
    /// </summary>
    public static void Quiet(int trials)
    {
        var off = new DecisionOptions { MinAvgScale = 1.0 };
        var on = new DecisionOptions();
        Console.WriteLine($"{trials} trials per cell; 'off' = thresholds never lowered, 'on' = lowered on a quiet PC (floor {on.MinAvgScale})");
        Console.WriteLine("noise  | A/A 4th cmp off/on | A/A 8th cmp off/on | +1.0% found (8th) | +1.25% found (8th) | +1.5% found (8th)");
        foreach (var sd in new[] { 0.4, 0.5, 0.75, 1.0, 1.25 })
        {
            var noise = Gauss(sd);
            double a4o = Rate(noise, off, 1.0, 3, trials, 70000), a4n = Rate(noise, on, 1.0, 3, trials, 70000);
            double a8o = Rate(noise, off, 1.0, 7, trials, 71000), a8n = Rate(noise, on, 1.0, 7, trials, 71000);
            double g1o = Rate(noise, off, 1.010, 7, trials / 2, 72000), g1n = Rate(noise, on, 1.010, 7, trials / 2, 72000);
            double g2o = Rate(noise, off, 1.0125, 7, trials / 2, 73000), g2n = Rate(noise, on, 1.0125, 7, trials / 2, 73000);
            double g3o = Rate(noise, off, 1.015, 7, trials / 2, 74000), g3n = Rate(noise, on, 1.015, 7, trials / 2, 74000);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{sd,5:0.00}% | {a4o,6:0.0} -> {a4n,5:0.0}    | {a8o,6:0.0} -> {a8n,5:0.0}    | {g1o,6:0.0} -> {g1n,5:0.0}    | {g2o,6:0.0} -> {g2n,5:0.0}     | {g3o,6:0.0} -> {g3n,5:0.0}"));
        }
        Console.WriteLine();
        Console.WriteLine("quick Vulkan tunes with two small real gains planted (background workers 4: +1.2%, spin 2 ms: +1.0%):");
        Console.WriteLine("noise  | both found off/on | bg4 found off/on | spin2ms found off/on | a no-gain value adopted off/on | runs off/on");
        foreach (var sd in new[] { 0.5, 0.75, 1.0 })
        {
            var noise = Gauss(sd);
            var r0 = PlantedTunes(noise, off, trials / 8, 80000);
            var r1 = PlantedTunes(noise, on, trials / 8, 80000);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{sd,5:0.00}% | {r0.Both,6:0.0} -> {r1.Both,5:0.0}   | {r0.Bg,6:0.0} -> {r1.Bg,5:0.0}  | {r0.Spin,6:0.0} -> {r1.Spin,5:0.0}      | {r0.Wrong,6:0.0} -> {r1.Wrong,5:0.0}                 | {r0.Runs:0} -> {r1.Runs:0}"));
        }
    }

    /// <summary>The reference PC with two small real gains: 4 background workers +1.2%, 2 ms spin wait +1.0%.</summary>
    public static (double, double, double) PlantedTruth(TuneConfig c)
    {
        var (a, l, l01) = SimulationTests.ReferenceTruth(c);
        double g = (c.BackgroundWorkers == 4 ? 1.012 : 1.0) * (c.SpinTimeNs == 2_000_000 ? 1.010 : 1.0);
        return (a * g, l * g, l01 * g);
    }

    /// <summary>Percent of full tunes that adopted the planted gains, or a value without a gain; mean measured runs.</summary>
    public static (double Both, double Bg, double Spin, double Wrong, double Runs) PlantedTunes(NoiseModel noise, DecisionOptions d, int n, int seed0)
    {
        int both = 0, bg = 0, spin = 0, wrong = 0;
        double runs = 0;
        var prior = PriorRules.For(GraphicsApi.Vulkan, ProfileTests.Ryzen7600X()).Config;
        for (int i = 0; i < n; i++)
        {
            var exec = new SimExecutor(PlantedTruth, noise, seed0 + i);
            var state = new TuneState { SessionId = "p", Profile = ProfileTests.Ryzen7600X() };
            // Full tunes: the quick tune leaves background workers and the spin wait out.
            var res = new Tuner(Opts(d) with { Api = ApiChoice.Vulkan, Mode = TuneMode.Full, AssumeYes = true, AffinityCheck = AffinityCheck.Off, PriorityCheck = false },
                state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            var f = res.Final;
            bool b = f.BackgroundWorkers == 4, s = f.SpinTimeNs == 2_000_000;
            if (b) bg++;
            if (s) spin++;
            if (b && s) both++;
            // Anything else that differs from the rule-based config has no real gain (or a loss) in this truth.
            bool other = f.Api != prior.Api || f.Workers != prior.Workers || f.ThreadingMode != prior.ThreadingMode || f.GfxJobs != prior.GfxJobs ||
                         f.JobsSync != prior.JobsSync || (f.BackgroundWorkers != 4 && f.BackgroundWorkers != prior.BackgroundWorkers) ||
                         (f.SpinTimeNs != 2_000_000 && f.SpinTimeNs != prior.SpinTimeNs) || f.Extras != prior.Extras;
            if (other) wrong++;
            runs += exec.MeasuredRuns;
        }
        return (100.0 * both / n, 100.0 * bg / n, 100.0 * spin / n, 100.0 * wrong / n, runs / n);
    }

    /// <summary>Verdict and measured runs of the last of <paramref name="before"/> + 1 comparisons (see <see cref="Trial"/>).</summary>
    public static (Verdict Verdict, int Runs) TrialRuns(NoiseModel noise, DecisionOptions d, double gain, int before, int seed)
    {
        var p = ProfileTests.Ryzen7600X();
        var a = PriorRules.For(GraphicsApi.DX11, p).Config;
        var exec = new SimExecutor(c => c.BackgroundWorkers == 3 ? (116.7 * gain, 64 * gain, 40) : (116.7, 64, 40), noise, seed);
        var tuner = new Tuner(Opts(d), new TuneState { SessionId = "x", Profile = p }, exec, new SilentUi(), new NullStore());
        Verdict v = Verdict.Tie;
        int runs = 0;
        for (int i = 0; i <= before; i++)
        {
            var cand = i < before ? a with { SpinTimeNs = 400000 + i } : a with { BackgroundWorkers = 3 };
            var baseCfg = i < before ? a with { SpinTimeNs = 300000 + i } : a;
            int r0 = exec.MeasuredRuns;
            // The last comparison is a job worker step, so near misses get more rounds (see Tuner.NearMissPhases).
            var rec = tuner.CompareAsync(i < before ? "x" + i : "workers", "x", baseCfg, new[] { cand }, CancellationToken.None).GetAwaiter().GetResult();
            v = rec.Candidates[0].Decision.Verdict;
            runs = exec.MeasuredRuns - r0;
        }
        return (v, runs);
    }

    /// <summary>
    /// Near misses ('--experiment close [trials] [fraction...]'): false winners, real gains found and runs per comparison
    /// (the 4th of a session) without and with more rounds for near misses, for each near-miss fraction.
    /// </summary>
    public static void Close(int trials, (double Fraction, double Exponent)[] variants)
    {
        var off = new DecisionOptions { EscalateNearMisses = false };
        Console.WriteLine($"{trials} trials per cell, the 4th comparison of a session; 'off' = no extra rounds for near misses");
        foreach (var sd in new[] { 0.75, 1.0, 1.25, 1.5, 2.0 })
        {
            var noise = Gauss(sd);
            var cells = new List<string>();
            foreach (var (name, d) in new[] { ("off", off) }.Concat(variants.Select(v => (string.Create(CultureInfo.InvariantCulture, $"f{v.Fraction:0.00} e{v.Exponent:0.00}"),
                         new DecisionOptions { NearMissFraction = v.Fraction, RoundsExponent = v.Exponent }))))
            {
                double aa = 0, aaRuns = 0;
                var found = new Dictionary<double, double>();
                double gainRuns = 0;
                for (int i = 0; i < trials; i++)
                {
                    var (v, r) = TrialRuns(noise, d, 1.0, 3, 90000 + i);
                    if (v == Verdict.Win) aa++;
                    aaRuns += r;
                }
                foreach (var g in new[] { 0.99, 0.995, 1.010, 1.0125, 1.015, 1.02 })
                {
                    double w = 0;
                    for (int i = 0; i < trials / 2; i++)
                    {
                        var (v, r) = TrialRuns(noise, d, g, 3, 91000 + i);
                        if (v == Verdict.Win) w++;
                        gainRuns += r;
                    }
                    found[g] = 100.0 * w / (trials / 2);
                }
                cells.Add(string.Create(CultureInfo.InvariantCulture,
                    $"{name}: -1.0 {found[0.99],4:0.0} -0.5 {found[0.995],4:0.0} | A/A {100.0 * aa / trials,4:0.0}% ({aaRuns / trials:0.0} runs) | +1.0 {found[1.010],4:0} +1.25 {found[1.0125],4:0} +1.5 {found[1.015],4:0} +2.0 {found[1.02],4:0}"));
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"noise {sd:0.00}%"));
            foreach (var c in cells) Console.WriteLine("   " + c);
        }
    }

    /// <summary>
    /// An 8-core CPU with SMT off on DirectX 11 where 3 and 4 job workers are about 1.5% faster than 5 (as measured on a
    /// Ryzen 7 7800X3D): 2 -1.5%, 3 +-0, 4 +0.3%, 5 -1.5%, 6 -4.5%, 7 -3.5%; the other settings make no difference.
    /// </summary>
    public static (double, double, double) X3dTruth(TuneConfig c)
    {
        double avg = 220, low = 117, low01 = 82;
        if (c.IsStock) return (avg / 1.04, low / 1.04, low01 / 1.04);
        double w = c.Workers switch { 2 => 0.985, 3 => 1.0, 4 => 1.003, 5 => 0.985, 6 => 0.955, 7 => 0.965, _ => 0.95 };
        if (c.ThreadingMode != 3) w *= 0.97;
        if (c.SpinTimeNs == 0) w *= 0.96;
        return (avg * w, low * w, low01 * w);
    }

    /// <summary>
    /// Full DirectX 11 tunes on <see cref="X3dTruth"/> ('--experiment workers [tunes]'): the job worker counts they end
    /// with, the mean regret and the measured runs, without and with more rounds for near misses.
    /// </summary>
    /// <summary>Like <see cref="X3dTruth"/> but 5 job workers are best: 3 -3%, 4 -1.5%, 5 +-0, 6 -0.3%, 7 -1.5%.</summary>
    public static (double, double, double) FiveBestTruth(TuneConfig c)
    {
        double avg = 220, low = 117, low01 = 82;
        if (c.IsStock) return (avg / 1.04, low / 1.04, low01 / 1.04);
        double w = c.Workers switch { 2 => 0.95, 3 => 0.97, 4 => 0.985, 5 => 1.0, 6 => 0.997, 7 => 0.985, _ => 0.95 };
        if (c.ThreadingMode != 3) w *= 0.97;
        if (c.SpinTimeNs == 0) w *= 0.96;
        return (avg * w, low * w, low01 * w);
    }

    public static void Workers(int tunes)
    {
        Workers(tunes, "3 and 4 best (7800X3D-like)", X3dTruth, 4);
        Workers(tunes, "5 best", FiveBestTruth, 5);
    }

    public static void Workers(int tunes, string truthName, Func<TuneConfig, (double, double, double)> truth, int bestWorkers)
    {
        var profile = AffinityTests.Prof(AffinityTests.R7800X3D());
        int start = PriorRules.For(GraphicsApi.DX11, profile).Config.Workers;
        double best = truth(new TuneConfig { Api = GraphicsApi.DX11, ThreadingMode = 3, Workers = bestWorkers, SpinTimeNs = 500000 }).Item1;
        Console.WriteLine($"{tunes} full DX11 tunes per cell; the rule-based start is {start} workers; truth: {truthName}");
        foreach (var sd in new[] { 1.0, 1.25, 1.5 })
        {
            foreach (var (name, d) in new[] { ("off", new DecisionOptions { EscalateNearMisses = false }), ("on", new DecisionOptions()) })
            {
                var counts = new SortedDictionary<int, int>();
                double regret = 0, runs = 0;
                for (int i = 0; i < tunes; i++)
                {
                    var exec = new SimExecutor(truth, Gauss(sd), 120000 + i);
                    var state = new TuneState { SessionId = "w", Profile = profile };
                    var res = new Tuner(Opts(d) with { Api = ApiChoice.DX11, Mode = TuneMode.Full, AssumeYes = true, AffinityCheck = AffinityCheck.Off, PriorityCheck = false },
                        state, exec, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                    counts[res.Final.Workers] = counts.GetValueOrDefault(res.Final.Workers) + 1;
                    regret += (1 - truth(res.Final).Item1 / best) * 100;
                    runs += exec.MeasuredRuns;
                }
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"noise {sd:0.00}% {name,3}: workers {string.Join(", ", counts.Select(kv => $"{kv.Key}: {100.0 * kv.Value / tunes:0}%"))} | regret {regret / tunes:0.00}% | runs {runs / tunes:0}"));
            }
        }
    }

    /// <summary>
    /// Simulated tune lengths ('--experiment durations [n]'): quick and full tunes with the default checks on several
    /// CPUs, 1% noise, 2 minutes a run (real sessions: 1.9-2.2 minutes a run, throwaway launches included).
    /// </summary>
    public static void Durations(int n)
    {
        var cpus = new (string Name, CpuInfo Cpu)[]
        {
            ("7600X 6C/12T", ProfileTests.Ryzen7600X().Cpu), ("7800X3D SMT off", AffinityTests.R7800X3D()), ("9800X3D 8C/16T", AffinityTests.R7800X3D(2)),
            ("7950X3D", AffinityTests.R7950X3D()), ("13900K", AffinityTests.I13900K()), ("12400F", AffinityTests.I12400()),
        };
        foreach (var (name, cpu) in cpus)
        {
            var p = AffinityTests.Prof(cpu);
            foreach (var (label, mode, api, priority) in new[]
                     {
                         ("quick DX11", TuneMode.Quick, ApiChoice.DX11, false), ("quick Vulkan", TuneMode.Quick, ApiChoice.Vulkan, false),
                         ("full", TuneMode.Full, ApiChoice.Auto, true),
                     })
            {
                var mins = new List<double>();
                var runs = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    var exec = new SimExecutor(SimulationTests.ReferenceTruth, Gauss(1.0), 90000 + i);
                    var state = new TuneState { SessionId = "d", Profile = p };
                    new Tuner(Opts(new DecisionOptions()) with { Api = api, Mode = mode, AssumeYes = true, PriorityCheck = priority }, state, exec,
                            new SilentUi(), new NullStore())
                        .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                    mins.Add(exec.ElapsedMinutes);
                    runs.Add(exec.Launches);
                }
                mins.Sort();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{name,-16} {label,-13} launches median {runs.OrderBy(x => x).ElementAt(n / 2),3}  minutes 10th {mins[n / 10],4:0}  median {mins[n / 2],4:0}  90th {mins[n * 9 / 10],4:0}  max {mins[^1],4:0}"));
            }
            // The CPU affinity and priority test (menu 4): no set faster (the usual finding), 3 rounds, then priority.
            {
                var mins = new List<double>();
                var runs = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    var exec = new SimExecutor(SimulationTests.ReferenceTruth, Gauss(1.0), 95000 + i);
                    var state = AffinityTests.AffinityTestState(cpu);
                    AffinityTests.RunAffinityTest(state, exec, out _);
                    var o = new TuneOptions { Rounds = state.Rounds, ShaderCacheWarm = true, AssumeYes = true, RetryCooldownSeconds = 0, CurrentApi = GraphicsApi.DX11 };
                    new Tuner(o, state, exec, new SilentUi(), new NullStore()).PriorityTestAsync(state.Prior!, CancellationToken.None).GetAwaiter().GetResult();
                    mins.Add(exec.ElapsedMinutes);
                    runs.Add(exec.Launches);
                }
                mins.Sort();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{name,-16} {"affinity test",-13} launches median {runs.OrderBy(x => x).ElementAt(n / 2),3}  minutes 10th {mins[n / 10],4:0}  median {mins[n / 2],4:0}  90th {mins[n * 9 / 10],4:0}  max {mins[^1],4:0}" +
                    $"  ({CpuAffinity.TestOptions(cpu, out _).Count} sets)"));
            }
        }
    }

    public static void Run(string[] args)
    {
        if (args.Length > 1 && args[1] == "durations")
        {
            Durations(args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 40);
            return;
        }
        if (args.Length > 1 && args[1] == "workers")
        {
            Workers(args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 200);
            return;
        }
        if (args.Length > 1 && args[1] == "quiet")
        {
            Quiet(args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 2000);
            return;
        }
        if (args.Length > 1 && args[1] == "close")
        {
            int n = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 2000;
            // variants as fraction:exponent, e.g. 0.6:0.4 0.5:0.5
            var fr = args.Length > 3
                ? args.Skip(3).Select(x => x.Split(':')).Select(p => (double.Parse(p[0], CultureInfo.InvariantCulture), double.Parse(p[1], CultureInfo.InvariantCulture))).ToArray()
                : new[] { (0.6, 0.4) };
            Close(n, fr);
            return;
        }
        double k = args.Length > 1 ? double.Parse(args[1], CultureInfo.InvariantCulture) : SessionNoise.PriorWeight;
        double zc = args.Length > 2 ? double.Parse(args[2], CultureInfo.InvariantCulture) : new DecisionOptions().NoiseReferenceAvgPct;
        double zw = args.Length > 3 ? double.Parse(args[3], CultureInfo.InvariantCulture) : new DecisionOptions().NoiseReferenceLow1Pct;
        int trials = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 2000;
        bool tunes = !args.Contains("--no-tunes");
        var old = new DecisionOptions { NoiseReferenceAvgPct = 1e9, NoiseReferenceLow1Pct = 1e9 };
        var neu = new DecisionOptions { NoisePriorWeight = k, NoiseReferenceAvgPct = zc, NoiseReferenceLow1Pct = zw };
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"prior weight {k}, reference noise {zc}% avg, {zw}% 1% low, {trials} trials"));
        Console.WriteLine("noise   | A/A first cmp: 2.1 -> new | A/A 4th cmp: 2.1 -> new | +2% found: 2.1 -> new | +3% found: 2.1 -> new | quick tunes best% / regret% / min: 2.1 -> new");
        bool oracle = args.Contains("--oracle");
        bool fixedLows = args.Contains("--fixed-lows");
        foreach (var sd in new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 2.5, 3.0 })
        {
            var noise = fixedLows ? Gauss(sd) with { LowSd = 0.025 } : Gauss(sd);
            double lowTotal = Math.Sqrt(0.25 * sd * sd + Math.Pow(noise.LowSd * 100, 2));
            _oracle = oracle ? new NoiseEstimate(sd, lowTotal, 100) : null;
            double aa1o = Rate(noise, old, 1.0, 0, trials, 10000), aa1n = Rate(noise, neu, 1.0, 0, trials, 10000);
            double aa4o = Rate(noise, old, 1.0, 3, trials / 2, 20000), aa4n = Rate(noise, neu, 1.0, 3, trials / 2, 20000);
            double p2o = Rate(noise, old, 1.02, 3, trials / 2, 30000), p2n = Rate(noise, neu, 1.02, 3, trials / 2, 30000);
            double p3o = Rate(noise, old, 1.03, 3, trials / 2, 40000), p3n = Rate(noise, neu, 1.03, 3, trials / 2, 40000);
            string q = "";
            if (tunes)
            {
                var qo = QuickTunes(noise, old, 150, 50000);
                var qn = QuickTunes(noise, neu, 150, 50000);
                q = string.Create(CultureInfo.InvariantCulture, $"{qo.Best,5:0.0} / {qo.Regret:0.00} / {qo.Minutes:0} -> {qn.Best,5:0.0} / {qn.Regret:0.00} / {qn.Minutes:0}");
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{sd,5:0.00}%  |     {aa1o,5:0.0} -> {aa1n,5:0.0}          |    {aa4o,5:0.0} -> {aa4n,5:0.0}          |   {p2o,5:0.0} -> {p2n,5:0.0}        |   {p3o,5:0.0} -> {p3n,5:0.0}        | {q}"));
        }
    }
}
