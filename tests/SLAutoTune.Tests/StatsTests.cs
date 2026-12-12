using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Tests;

public static class StatsTests
{
    private static RoundDelta D(double avg, double low = 0, double low01 = 0) => new() { DAvgPct = avg, DLow1Pct = low, DLow01Pct = low01 };

    public static void All()
    {
        T.Section("frame metrics");
        T.Run("avg, 1%/0.1% lows, p99, max, >50 ms", () =>
        {
            var ft = Enumerable.Repeat(5.0, 990).Concat(Enumerable.Repeat(20.0, 9)).Concat(new[] { 60.0 }).ToList();
            var s = FrameStats.Compute(ft);
            T.Eq(1000, s.Frames, "frames");
            T.Near(1000.0 / ((990 * 5 + 9 * 20 + 60) / 1000.0), s.AvgFps, 1e-9, "avg");
            T.Near(1000.0 / ((9 * 20 + 60) / 10.0), s.Low1Fps, 1e-9, "1% low = mean of 10 slowest");
            T.Near(1000.0 / 60.0, s.Low01Fps, 1e-9, "0.1% low = slowest frame");
            T.Near(5.0, s.P99Ms, 1e-9, "p99 (nearest rank: 990 of 1000 frames are 5 ms)");
            var s2 = FrameStats.Compute(Enumerable.Repeat(5.0, 980).Concat(Enumerable.Repeat(20.0, 20)).ToList());
            T.Near(20.0, s2.P99Ms, 1e-9, "p99 when 2% of frames are slow");
            T.Near(60.0, s.MaxMs, 1e-9, "max");
            T.Eq(1, s.Over50Ms, ">50ms");
        });

        T.Run("frame times inside the measurement window", () =>
        {
            var presents = new List<double> { 0.0, 0.01, 0.02, 0.03, 0.05, 0.06 };
            var ft = FrameMath.FrameTimesInWindow(presents, 0.015, 0.055);
            T.Eq(2, ft.Count, "two deltas inside");
            T.Near(10.0, ft[0], 1e-9, "first");
            T.Near(20.0, ft[1], 1e-9, "second");
        });

        T.Run("capped frame rate is detected, uncapped is not", () =>
        {
            var rng = new Random(1);
            var capped = Enumerable.Range(0, 5000).Select(_ => 1000.0 / 144 * (1 + (rng.NextDouble() - 0.5) * 0.01)).ToList();
            T.True(FrameMath.LooksCapped(capped, out var cap) && cap == 144, "144 cap");
            var free = Enumerable.Range(0, 5000).Select(_ => 1000.0 / 133 * (0.7 + rng.NextDouble() * 0.6)).ToList();
            T.True(!FrameMath.LooksCapped(free, out _), "uncapped");
            var rtss = Enumerable.Range(0, 5000).Select(_ => 1000.0 / 141 * (1 + (rng.NextDouble() - 0.5) * 0.02)).ToList();
            T.True(FrameMath.LooksCapped(rtss, out var c2) && c2 == 141, "a 141 FPS cap (G-SYNC/RTSS style) is not a common refresh rate but is caught");
            // Like a real uncapped run: about 15% of frames within 3% of the median.
            var real = Enumerable.Range(0, 7000).Select(_ => 1000.0 / 118 * Math.Exp(0.18 * Gauss(rng))).ToList();
            T.True(!FrameMath.LooksCapped(real, out _), "a real-looking uncapped run");
            var smooth = Enumerable.Range(0, 7000).Select(_ => 1000.0 / 118 * (1 + 0.03 * Gauss(rng))).ToList();
            T.True(!FrameMath.LooksCapped(smooth, out _), "even a very smooth uncapped run (3% variation) is not a cap");
        });

        T.Section("interpolation and decision rule (spec section 6)");
        T.Run("linear interpolation between surrounding baselines", () =>
        {
            var b = new List<BaselinePoint> { new(0, 100, 50, 30), new(240, 106, 53, 33), new(480, 112, 56, 36) };
            var d = Interpolation.Delta(2, 120, 103 * 1.02, 51.5, 31.5, b);
            T.Near(103, d.BaseAvgFps, 1e-9, "interpolated avg");
            T.Near(2.0, d.DAvgPct, 1e-9, "delta");
            T.Eq("interp", d.Basis, "basis");
            var onlyBefore = Interpolation.Delta(3, 600, 112, 56, 36, b);
            T.Eq("before", onlyBefore.Basis, "extrapolation uses the nearest");
        });

        var strict = new DecisionOptions { ConfirmMarginalWins = false };

        T.Run("win: faster in both rounds, mean >= 1.5%, 1% low not worse than -2% (spec rule)", () =>
        {
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(2.0, -1), D(1.6, -1.5) }, strict).Verdict, "win");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(2.0, -3), D(1.6, -2.5) }, strict).Verdict, "lows too bad");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(1.4, 0), D(1.5, 0) }, strict).Verdict, "mean below 1.5");
        });

        T.Run("lows win: 1% low >= +4% in both rounds with avg >= -1% (spec rule)", () =>
        {
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(-0.5, 6), D(0.3, 5) }, strict).Verdict, "mode 6 style win");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(-1.5, 6), D(-1.2, 5) }, strict).Verdict, "avg below -1%");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(0, 6), D(0, 3) }, strict).Verdict, "only one round >= 4%");
        });

        T.Run("marginal wins get one confirming round (default); clear wins do not", () =>
        {
            T.Eq(Verdict.NeedExtraRound, DecisionRule.Decide(new[] { D(2.0, -1), D(1.6, -1.5) }).Verdict, "marginal avg win");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }).Verdict, "clear avg win (mean 2.7%)");
            T.Eq(Verdict.NeedExtraRound, DecisionRule.Decide(new[] { D(-0.5, 6), D(0.3, 5) }).Verdict, "marginal lows win (mean 5.5%)");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(0.1, 7), D(0.2, 6.5) }).Verdict, "clear lows win");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(2.0, -1), D(1.6, -1.5), D(1.8, 0) }).Verdict, "confirmed by the third round");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(2.0, -1), D(1.6, -1.5), D(-0.6, 0) }).Verdict, "rejected by the third round");
        });

        T.Run("disagreeing rounds with mean 1.5...3% earn exactly one extra round", () =>
        {
            T.Eq(Verdict.NeedExtraRound, DecisionRule.Decide(new[] { D(4.5, 0), D(-0.5, 0) }).Verdict, "extra");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(8, 0), D(-0.5, 0) }).Verdict, "mean above band: stop");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(4.5, 0), D(-0.5, 0), D(2.0, 0) }).Verdict, "third round decides (2 of 3 faster, mean 2%)");
            T.Eq(Verdict.NeedExtraRound, DecisionRule.Decide(new[] { D(4.5, 0), D(-0.5, 0) }, strict).Verdict, "spec rule also asks for the extra round");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(4.5, 0), D(-0.5, 0), D(-1.0, 0) }).Verdict, "third round loses");
        });

        T.Run("clear loss is reported as loss", () =>
        {
            var r = DecisionRule.Decide(new[] { D(-12.0, -9), D(-13.0, -10) });
            T.Eq(Verdict.Loss, r.Verdict, "loss");
            T.Near(-12.5, r.MeanAvgPct, 1e-9, "mean");
        });

        T.Section("run-to-run noise of a session");
        T.Run("thresholds scale with the measured noise above 1%, never below", () =>
        {
            var quiet = new DecisionOptions { NoiseAvgPct = 0.6, NoiseLow1Pct = 1.5 };
            var normal = new DecisionOptions { NoiseAvgPct = 1.0, NoiseLow1Pct = 2.0 };
            var noisy = new DecisionOptions { NoiseAvgPct = 2.0, NoiseLow1Pct = 5.1 };
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }, quiet).Verdict, "quiet PC: same as the fixed rule");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }, normal).Verdict, "1% noise: same as the fixed rule");
            var t2 = DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }, noisy with { EscalateNearMisses = false });
            T.Eq(Verdict.Tie, t2.Verdict, "2% noise: +2.7% in both rounds is within the noise (needs +3.0%, twice the 1.5%)");
            T.True(t2.Reason.Contains("run-to-run noise") && t2.Reason.Contains("2.0%"), t2.Reason);
            var r = DecisionRule.Decide(new[] { D(4.0, 0), D(3.6, 0) }, noisy);
            T.Eq(Verdict.NeedExtraRound, r.Verdict, "2% noise: +3.8% is checked once more (below +5.0%)");
            T.True(r.Reason.Contains("vary by about 2.0%"), r.Reason);
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(6.0, 0), D(5.5, 0) }, noisy).Verdict, "2% noise: +5.8% in both rounds wins");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(4.0, 0), D(3.6, 0), D(1.0, 0) }, noisy).Verdict, "2% noise: +2.9% over 3 rounds is not enough");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(4.0, 0), D(3.6, 0), D(1.0, 0) }, normal).Verdict, "the same rounds win at 1% noise");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(0.1, 7), D(0.2, 6.5) }, noisy).Verdict, "lows: +6.8% is not clear at 5.1% lows noise");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }, noisy with { ConfirmMarginalWins = false }).Verdict,
                "--strict-spec-rule keeps the fixed thresholds");
        });

        T.Run("a near miss gets two more rounds, and four rounds need less", () =>
        {
            var noisy = new DecisionOptions { NoiseAvgPct = 2.0, NoiseLow1Pct = 5.1 };
            var close = DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }, noisy);
            T.Eq(Verdict.NeedExtraRound, close.Verdict, "2% noise: +2.7% in both rounds is close to the +3.0% it needs");
            T.Eq(2, close.ExtraRounds, "two more rounds at once");
            T.True(close.Reason.StartsWith("close", StringComparison.Ordinal) && close.Reason.Contains("+2.3%"), close.Reason);
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(1.6, 0), D(1.4, 0) }, noisy).Verdict, "+1.5% is not close at 2% noise (needs +1.8%)");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(3.0, 0), D(-0.4, 0) }, noisy).Verdict, "a slower round: not a near miss");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, -10) }, noisy).Verdict, "1% lows 5% worse (4% allowed at this noise): not a near miss");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0) }, noisy with { MaxRounds = 3 }).Verdict, "no room for two more rounds");
            T.Eq(Verdict.NeedExtraRound, DecisionRule.Decide(new[] { D(1.4, 0), D(1.3, 0) }).Verdict, "1% noise: +1.35% is close to +1.5%");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(1.4, 0), D(1.3, 0) }, new DecisionOptions { ConfirmMarginalWins = false }).Verdict,
                "--strict-spec-rule: no more rounds");
            // Four rounds: the threshold is x0.76 (+2.3% at 2% noise), faster in 3 of 4.
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0), D(2.6, 0), D(2.5, 0) }, noisy).Verdict, "+2.6% over 4 rounds wins");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0), D(4.5, 0), D(-0.3, 0) }, noisy).Verdict, "3 of 4 faster, +2.4%");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0), D(1.5, 0), D(1.6, 0) }, noisy).Verdict, "+2.1% over 4 rounds: not enough");
            T.Eq(Verdict.Tie, DecisionRule.Decide(new[] { D(3.0, 0), D(2.4, 0), D(-0.5, 0), D(-0.2, 0) }, noisy).Verdict, "2 of 4 faster");
            // The PC from the report: 3 job workers vs 5 at about 1.1% noise, +1.3, +1.5, +1.6, +1.5%.
            var pc = new DecisionOptions { NoiseAvgPct = 1.07, NoiseLow1Pct = 1.5 };
            T.Eq(Verdict.NeedExtraRound, DecisionRule.Decide(new[] { D(1.6, 0.2), D(1.5, 2.2) }, pc).Verdict, "+1.55% vs the +1.6% needed: close");
            T.Eq(Verdict.Win, DecisionRule.Decide(new[] { D(1.6, 0.2), D(1.5, 2.2), D(1.3, 1.0), D(1.5, 1.2) }, pc).Verdict, "four rounds of +1.5% win");
        });

        T.Run("noise estimate: interpolated baselines and candidate spreads with exact weights", () =>
        {
            // A straight-line drift is no noise at all.
            var line = Enumerable.Range(0, 5).Select(i => new BaselinePoint(i * 240, 100 + 2 * i, 60 + i, 30)).ToList();
            T.True(SessionNoise.FromBaselines(line).All(o => o.AvgSq < 1e-12 && o.LowSq < 1e-12), "linear drift cancels");
            // B C B C B: both candidate deltas share the middle baseline run, so (n - 1) + sum w^2 - sum (sum w)^2 / n = 1.25.
            var b3 = new List<BaselinePoint> { new(0, 100, 60, 30), new(240, 100, 60, 30), new(480, 100, 60, 30) };
            var d1 = Interpolation.Delta(2, 120, 102, 60, 30, b3);
            var d2 = Interpolation.Delta(4, 360, 98, 60, 30, b3);
            var one = SessionNoise.FromCandidate(new[] { d1, d2 }, b3).ToList();
            T.Eq(1, one.Count, "two rounds: one observation");
            T.Near(Math.Pow(2 - -2, 2) / 2 / 1.25, one[0].AvgSq, 1e-9, "scaled by the shared-baseline factor 1.25");
            // Two candidates in turns: no shared baseline run, factor 1.5.
            var b5 = Enumerable.Range(0, 5).Select(i => new BaselinePoint(i * 240, 100, 60, 30)).ToList();
            var e1 = Interpolation.Delta(2, 120, 102, 60, 30, b5);
            var e2 = Interpolation.Delta(6, 600, 98, 60, 30, b5);
            T.Near(8.0 / 1.5, SessionNoise.FromCandidate(new[] { e1, e2 }, b5).Single().AvgSq, 1e-9, "factor 1.5 without a shared run");
        });

        T.Run("noise estimate: finds the real level, starts from 1%, caps one broken run", () =>
        {
            var rng = new Random(7);
            var obs = Enumerable.Range(0, 400).Select(_ => new SessionNoise.Observation(Math.Pow(2.0 * Gauss(rng), 2), Math.Pow(4.0 * Gauss(rng), 2))).ToList();
            var e = SessionNoise.Estimate(obs);
            T.Near(2.0, e.AvgPct, 0.15, "2% per run");
            T.Near(4.0, e.Low1Pct, 0.3, "4% per run for the 1% low");
            T.Eq("moderate", new NoiseEstimate(1.6, 3, 20).Level, "1.6% is moderate");
            T.Eq("high", new NoiseEstimate(2.5, 3, 20).Level, "2.5% is high");
            var none = SessionNoise.Estimate(new List<SessionNoise.Observation>());
            T.Near(SessionNoise.PriorAvgPct, none.AvgPct, 1e-12, "no runs yet: the assumed 1%");
            T.Eq("low", none.Level, "1% is low");
            var calm = Enumerable.Range(0, 12).Select(_ => new SessionNoise.Observation(Math.Pow(Gauss(rng), 2), 4)).ToList();
            var withOutlier = calm.Append(new SessionNoise.Observation(400, 4)).ToList();   // one run 20% off
            T.True(SessionNoise.Estimate(withOutlier).AvgPct < 1.9, $"one broken run is capped ({SessionNoise.Estimate(withOutlier).AvgPct:0.00}%)");
        });
    }

    /// <summary>Standard normal sample.</summary>
    public static double Gauss(Random rng)
    {
        double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }
}
