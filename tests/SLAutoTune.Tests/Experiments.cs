using SLAutoTune.Core.Report;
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
            // Full tunes with --extras all: a tune measures background workers and the spin wait only then (1.5).
            var res = new Tuner(Opts(d) with { Api = ApiChoice.Vulkan, Mode = TuneMode.Full, AssumeYes = true, AffinityCheck = AffinityCheck.Off, PriorityCheck = false,
                    Extras = ExtrasSelection.AllParams },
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
    /// A PC from users' tunes as a simulation: what each setting measured there (percent of average FPS and of the 1% lows
    /// against the values in the middle, the means over its rounds) and its noise per run.
    /// </summary>
    public sealed record PlayerPc(string Name, CpuInfo Cpu, GraphicsApi Api, NoiseModel Noise, Dictionary<int, (double Avg, double Low)> Workers,
        (double Avg, double Low) Stock, (double Avg, double Low) OtherApis)
    {
        /// <summary>The settings' real difference against the best worker count's reference, in percent.</summary>
        public (double Avg, double Low) Effect(TuneConfig c, Dictionary<string, string?>? had = null)
        {
            if (c.IsStock) return Stock;
            if (c.IsCurrent) return had == null ? Stock : Workers[int.Parse(had[ManagedKeys.JobWorkerCount]!, CultureInfo.InvariantCulture)];
            var w = Workers.TryGetValue(c.Workers, out var x) ? x : (-3.0, -2.0);
            // Split graphics jobs and the render thread alone were slower on every PC that measured them with DirectX 12.
            var m = c.ThreadingMode == 6 ? (-4.2, 1.5) : c.GfxJobs == 0 ? (-7.0, -5.0) : (0.0, 0.0);
            var a = c.Api == Api ? (0.0, 0.0) : OtherApis;
            return (w.Item1 + m.Item1 + a.Item1, w.Item2 + m.Item2 + a.Item2);
        }

        public (double, double, double) Truth(TuneConfig c, Dictionary<string, string?>? had = null)
        {
            var (a, l) = Effect(c, had);
            return (120 * (1 + a / 100), 76 * (1 + l / 100), 60 * (1 + l / 100));
        }
    }

    /// <summary>Noise of <paramref name="avg"/>% per run, 1% lows of about <paramref name="low"/>% that move with it in part.</summary>
    private static NoiseModel Real(double avg, double low) =>
        new(string.Create(CultureInfo.InvariantCulture, $"{avg:0.0}/{low:0.0}%"), avg / 100, Math.Sqrt(Math.Max(0, low * low - 0.25 * avg * avg)) / 100, 0.05, false, _ => 1.0);

    public static PlayerPc[] PlayerPcs() => new[]
    {
        // Two tunes, 21 rounds: fewer workers than the start of 1.8 (6) are better.
        new PlayerPc("i7-14700K, DX12", AffinityTests.I13900K(), GraphicsApi.DX12, Real(0.5, 1.6),
            new() { [2] = (-1.5, -1), [3] = (0.5, 2.0), [4] = (0.8, 3.0), [5] = (0.6, 2.7), [6] = (0, 0), [7] = (-0.9, 0), [8] = (-2.3, -0.4) }, (-11, -5.5), (-10, -5)),
        new PlayerPc("7800X3D, DX11", AffinityTests.R7800X3D(2), GraphicsApi.DX11, Real(1.2, 1.6),
            new() { [2] = (-0.4, -0.4), [3] = (0, 0), [4] = (-1.0, -1.1), [5] = (-1.1, -1.5), [6] = (-3, -3) }, (-8, -7), (-6.5, -7)),
        new PlayerPc("7700 no SMT, DX11", AffinityTests.R7700(1), GraphicsApi.DX11, Real(0.8, 1.1),
            new() { [2] = (-1.2, -0.8), [3] = (0.1, -0.3), [4] = (0, 0), [5] = (-0.3, -0.6), [6] = (0.3, -0.6), [7] = (-1.5, -1.5) }, (-2.3, -1.3), (-3, -5)),
        new PlayerPc("5600X, DX11", ProfileTests.Cpu("AMD Ryzen 5 5600X 6-Core Processor", CpuVendor.Amd, Enumerable.Repeat((2, (byte)0), 6).ToArray(), new[] { (0, 6, 32) }),
            GraphicsApi.DX11, Real(0.8, 1.9), new() { [2] = (0, 0), [3] = (0.8, 1.5), [4] = (0.3, 0.8), [5] = (-0.5, -0.5) }, (-5, -5), (-1.5, -5)),
        new PlayerPc("13900KS no HT, DX11", AffinityTests.I13900K(1), GraphicsApi.DX11, Real(0.55, 0.9),
            new() { [2] = (-4.2, -4.5), [3] = (-3.4, -3.2), [4] = (-1.6, -1.1), [5] = (0, 0), [6] = (-0.3, 0.2), [7] = (-1, -1) }, (-2, -2), (-2, -8)),
    };

    /// <summary>
    /// Whole tunes on <see cref="PlayerPcs"/> ('--experiment players [n]'), with the rule as it was and as it is: what they end
    /// with, how far that is from the best (average FPS and 1% lows), and the runs they take; on a game that was never tuned,
    /// and on one with an earlier tune's result (the start of 1.8).
    /// </summary>
    public static void Players(int n)
    {
        foreach (var pc in PlayerPcs())
        {
            var profile = AffinityTests.Prof(pc.Cpu);
            var best = pc.Workers.Values.MaxBy(v => v.Avg + 0.25 * v.Low);
            foreach (var had in new[] { false, true })
            {
                var start = PriorRules.For(pc.Api, profile).Config;
                int hadWorkers = pc.Api == GraphicsApi.DX12 ? 6 : start.Workers;
                var values = had
                    ? KeepTests.File((ManagedKeys.GfxEnableGfxJobs, "1"), (ManagedKeys.GfxThreadingMode, "3"), (ManagedKeys.JobWorkerCount, hadWorkers.ToString(CultureInfo.InvariantCulture)),
                        (ManagedKeys.BackgroundJobWorkerCount, "2"), (ManagedKeys.JobSystemWaitSpinTimeNs, "500000"), (ManagedKeys.JobBatching, start.JobBatching.ToString(CultureInfo.InvariantCulture)))
                    : KeepTests.StockFile();
                foreach (var (name, d) in new[] { ("before", DecisionOptions.Before), ("now", new DecisionOptions()) })
                foreach (var mode in new[] { TuneMode.Quick, TuneMode.Full })
                {
                    var counts = new SortedDictionary<string, int>();
                    double avg = 0, low = 0, runs = 0;
                    for (int i = 0; i < n; i++)
                    {
                        var exec = new SimExecutor(c => pc.Truth(c, had ? values : null), pc.Noise, 130000 + i);
                        var state = new TuneState { SessionId = "pc", Profile = profile };
                        var res = new Tuner(Opts(d) with
                        {
                            Api = mode == TuneMode.Full ? ApiChoice.Auto : QuickApi.ToChoice(pc.Api), CurrentApi = pc.Api, Mode = mode, AssumeYes = true, CurrentValues = values, BaseExtraValues = values,
                        }, state, exec, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                        var f = res.Final;
                        string what = f.IsStock ? "stock" : f.IsCurrent ? $"kept {hadWorkers}" : $"w{f.Workers}" + (f.Api != pc.Api ? " " + f.Api.Id() : "") + (f.ThreadingMode != 3 ? " m" + f.ThreadingMode : "");
                        counts[what] = counts.GetValueOrDefault(what) + 1;
                        var (a, l) = pc.Effect(f, had ? values : null);
                        avg += best.Avg - a;
                        low += best.Low - l;
                        runs += exec.MeasuredRuns;
                    }
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{pc.Name,-20} {(had ? "tuned before" : "stock before"),-12} {mode,-5} {name,-6} behind the best {avg / n:0.00}% avg {low / n:0.00}% lows | runs {runs / n,4:0.0} | ") +
                        string.Join(", ", counts.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key} {100.0 * kv.Value / n:0}%")));
                }
            }
        }
    }

    /// <summary>
    /// Simulated tune lengths ('--experiment durations [n]'): the default tunes (CPU affinity check where the CPU gets
    /// one, high priority check in the full tune; rows ending in "-": without them) on several CPUs, 1% noise,
    /// <see cref="SLAutoTune.Core.Util.BenchScene.RunMinutes"/> a launch, on the reference PC's truth and on one where
    /// nothing beats the rule-based start.
    /// </summary>
    public static void Durations(int n)
    {
        var cpus = new (string Name, CpuInfo Cpu)[]
        {
            ("7600X 6C/12T", ProfileTests.Ryzen7600X().Cpu), ("7800X3D SMT off", AffinityTests.R7800X3D()), ("9800X3D 8C/16T", AffinityTests.R7800X3D(2)),
            ("7950X3D", AffinityTests.R7950X3D()), ("13900K", AffinityTests.I13900K()), ("12400F", AffinityTests.I12400()),
        };
        var truths = new (string Name, Func<TuneConfig, (double, double, double)> Truth)[]
        {
            // Borderless full screen (the rows with "+b"): 10% faster with DirectX 11 here, the same in the other truth. The two
            // game settings (the rows with "+g"): 7% each here, nothing in the other truth.
            ("reference PC", c =>
            {
                var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Tweaks = GameTweak.None });
                double g = Math.Pow(1.07, GameTweaks.Each(c.Tweaks).Count()), b = c.Borderless ? 1.10 : 1;
                return (a * g * b, l * g * (1 + (b - 1) / 2), l01 * g * (1 + (b - 1) / 2));
            }),
            ("nothing wins", c => c.IsStock ? (97.0, 58.0, 40.0) : (100.0, 60.0, 40.0)),
        };
        var all = new Dictionary<string, List<double>>();
        foreach (var (truthName, truth) in truths)
        foreach (var (name, cpu) in cpus)
        {
            var p = AffinityTests.Prof(cpu);
            foreach (var (label, mode, api, current, checks, extras) in new (string, TuneMode, ApiChoice, GraphicsApi?, bool, bool)[]
                     {
                         ("quick DX11", TuneMode.Quick, ApiChoice.DX11, null, true, false),
                         ("quick VK v DX11", TuneMode.Quick, ApiChoice.Auto, GraphicsApi.Vulkan, true, false),
                         ("quick Vulkan", TuneMode.Quick, ApiChoice.Vulkan, GraphicsApi.Vulkan, true, false),
                         ("full", TuneMode.Full, ApiChoice.Auto, GraphicsApi.Vulkan, true, false),
                         ("full on DX11", TuneMode.Full, ApiChoice.Auto, null, true, false),
                         ("quick DX11 +b", TuneMode.Quick, ApiChoice.DX11, null, true, false),
                         ("full on DX11 +b", TuneMode.Full, ApiChoice.Auto, null, true, false),
                         ("quick DX11 +g", TuneMode.Quick, ApiChoice.DX11, null, true, false),
                         ("full on DX11 +g", TuneMode.Full, ApiChoice.Auto, null, true, false),
                         ("quick DX11 -", TuneMode.Quick, ApiChoice.DX11, null, false, false),
                         ("quick VKvDX11 -", TuneMode.Quick, ApiChoice.Auto, GraphicsApi.Vulkan, false, false),
                         ("quick Vulkan -", TuneMode.Quick, ApiChoice.Vulkan, GraphicsApi.Vulkan, false, false),
                         ("full -", TuneMode.Full, ApiChoice.Auto, GraphicsApi.Vulkan, false, false),
                         // --extras all: what the fine-tuning checks add.
                         ("quick DX11 -x", TuneMode.Quick, ApiChoice.DX11, null, false, true),
                         ("quick Vulkan -x", TuneMode.Quick, ApiChoice.Vulkan, GraphicsApi.Vulkan, false, true),
                         ("full -x", TuneMode.Full, ApiChoice.Auto, GraphicsApi.Vulkan, false, true),
                     })
            {
                var mins = new List<double>();
                var runs = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    var exec = new SimExecutor(truth, Gauss(1.0), 90000 + i) { RunMinutes = SLAutoTune.Core.Util.BenchScene.RunMinutes };
                    var state = new TuneState { SessionId = "d", Profile = p };
                    new Tuner(new TuneOptions
                            {
                                RetryCooldownSeconds = 0, ShaderCacheWarm = true, Api = api, Mode = mode, CurrentApi = current, AssumeYes = true,
                                // The defaults: the high priority check in the full tune only (--priority-check adds it to a quick tune).
                                AffinityCheck = checks ? AffinityCheck.Auto : AffinityCheck.Off, PriorityCheck = checks,
                                Extras = extras ? ExtrasSelection.AllParams : ExtrasSelection.Default,
                                TryBorderless = label.EndsWith("+b", StringComparison.Ordinal),
                                TryTweaks = label.EndsWith("+g", StringComparison.Ordinal) ? GameTweak.Animation | GameTweak.HotkeyIcons : GameTweak.None,
                            },
                            state, exec, new SilentUi(), new NullStore())
                        .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                    mins.Add(exec.ElapsedMinutes);
                    runs.Add(exec.Launches);
                }
                mins.Sort();
                if (!all.TryGetValue(label, out var l)) all[label] = l = new List<double>();
                l.AddRange(mins);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{truthName,-12} {name,-16} {label,-15} launches median {runs.OrderBy(x => x).ElementAt(n / 2),3}  minutes 10th {mins[n / 10],4:0}  median {mins[n / 2],4:0}  90th {mins[n * 9 / 10],4:0}  max {mins[^1],4:0}"));
            }
        }
        Console.WriteLine();
        foreach (var (label, l) in all)
        {
            l.Sort();
            int m = l.Count;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"all          {label,-15} minutes 10th {l[m / 10],4:0}  25th {l[m / 4],4:0}  median {l[m / 2],4:0}  75th {l[m * 3 / 4],4:0}  90th {l[m * 9 / 10],4:0}  max {l[^1],4:0}"));
        }
    }

    /// <summary>
    /// The text report of a simulated quick tune on Vulkan that measures it against DirectX 11, with a run that lost focus
    /// and a program that keeps setting the game's priority ('--experiment report'): to read what 1.5's reports say.
    /// </summary>
    /// <summary>A simulated quick tune's text report; with <paramref name="htmlPath"/> also its HTML report there.</summary>
    public static void Report(string? htmlPath = null)
    {
        int lost = 0;
        var exec = new SimExecutor(SimulationTests.ReferenceTruth, Gauss(1.0), 4242)
        {
            FocusLostOnLaunch = (_, c) => !c.IsStock && c.Workers == 5 && lost++ < 1,
            PriorityLeft = "CPU priority High, I/O priority High, GPU priority High, priority boost off",
        };
        var state = new TuneState { SessionId = "report-demo", Profile = ProfileTests.Ryzen7600X(), CreatedUtc = new DateTime(2026, 12, 15, 9, 0, 0, DateTimeKind.Utc) };
        new Tuner(new TuneOptions
                {
                    RetryCooldownSeconds = 0, ShaderCacheWarm = true, Mode = TuneMode.Quick, Api = ApiChoice.Auto, CurrentApi = GraphicsApi.DX12, AssumeYes = true,
                    PriorityCheck = true,
                },
                state, exec, new SilentUi(), new NullStore())
            .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        Console.WriteLine(ReportBuilder.Text(state));
        if (htmlPath != null) File.WriteAllText(htmlPath, ReportBuilder.Html(state));
    }

    public static void Run(string[] args)
    {
        if (args.Length > 1 && args[1] == "report")
        {
            Report(args.Length > 2 ? args[2] : null);
            return;
        }
        if (args.Length > 1 && args[1] == "durations")
        {
            Durations(args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 40);
            return;
        }
        if (args.Length > 1 && args[1] == "players")
        {
            Players(args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 300);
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
