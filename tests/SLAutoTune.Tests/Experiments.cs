using System.Globalization;
using SLAutoTune.Core.Config;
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

    public static void Run(string[] args)
    {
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
