namespace SLAutoTune.Core.Stats;

/// <summary>Per-run noise of a session in percent (one standard deviation), for average FPS and the 1% low.</summary>
public sealed record NoiseEstimate(double AvgPct, double Low1Pct, int Samples)
{
    /// <summary>"low", "moderate" or "high" for the average-FPS noise.</summary>
    public string Level => AvgPct <= SessionNoise.ModerateFromPct ? "low" : AvgPct <= SessionNoise.HighFromPct ? "moderate" : "high";
}

/// <summary>
/// Estimates how much runs of the same config vary on this PC, from the runs a session already made:
/// <list type="bullet">
/// <item>every baseline run between two other runs of the baseline, against the interpolation of those two;</item>
/// <item>every candidate measured in two or more rounds: the spread of its deltas (its real effect cancels out).</item>
/// </list>
/// Both are scaled to one run's variance with the exact interpolation weights. The result is pooled with a prior of
/// 1.0% (average FPS) and 2.0% (1% low) worth <see cref="PriorWeight"/> observations, so a few early runs cannot
/// swing it far; one broken run is capped at three times the typical scale.
/// </summary>
public static class SessionNoise
{
    /// <summary>
    /// Assumed per-run noise of average FPS before anything is measured. Measured: about 1% on the reference PC and
    /// 1.0% on a Ryzen 5 7600X with an RTX 4070 SUPER (12 interior baseline runs of a full tune).
    /// </summary>
    public const double PriorAvgPct = 1.0;
    /// <summary>The same for the 1% low (measured 1.75% on that PC).</summary>
    public const double PriorLow1Pct = 2.0;
    /// <summary>How many observations the prior is worth (2: the first comparison already moves it noticeably).</summary>
    public const double PriorWeight = 2.0;
    /// <summary>Noise above this is reported as moderate, above <see cref="HighFromPct"/> as high.</summary>
    public const double ModerateFromPct = 1.3;
    public const double HighFromPct = 2.0;

    /// <summary>One squared, standardized residual (percent squared; expectation: the per-run variance).</summary>
    public readonly record struct Observation(double AvgSq, double LowSq);

    /// <summary>Residuals of the baseline runs in the middle against the interpolation of their neighbours.</summary>
    public static IEnumerable<Observation> FromBaselines(IReadOnlyList<BaselinePoint> points)
    {
        var p = points.OrderBy(x => x.TimeSec).ToList();
        for (int i = 1; i + 1 < p.Count; i++)
        {
            double span = p[i + 1].TimeSec - p[i - 1].TimeSec;
            if (span <= 1e-9) continue;
            double w = (p[i].TimeSec - p[i - 1].TimeSec) / span;
            double c = 1 + w * w + (1 - w) * (1 - w);
            double ra = Residual(p[i].AvgFps, p[i - 1].AvgFps, p[i + 1].AvgFps, w);
            double rl = Residual(p[i].Low1Fps, p[i - 1].Low1Fps, p[i + 1].Low1Fps, w);
            if (double.IsFinite(ra) && double.IsFinite(rl)) yield return new Observation(ra * ra / c, rl * rl / c);
        }
    }

    private static double Residual(double x, double before, double after, double w)
    {
        double expected = before * (1 - w) + after * w;
        return expected > 0 ? (x / expected - 1) * 100.0 : double.NaN;
    }

    /// <summary>
    /// The spread of one candidate's deltas over its rounds (n - 1 observations). Deltas that share a baseline run
    /// are correlated; the factor <c>F = (n - 1) + sum w^2 - sum_k (sum_j w_jk)^2 / n</c> accounts for that exactly.
    /// </summary>
    public static IEnumerable<Observation> FromCandidate(IReadOnlyList<RoundDelta> deltas, IReadOnlyList<BaselinePoint> basePoints)
    {
        int n = deltas.Count;
        if (n < 2 || basePoints.Count == 0) yield break;
        var weights = deltas.Select(d => Interpolation.Weights(basePoints, d.TimeSec)).ToList();
        double sumSq = 0;
        var perBase = new double[basePoints.Count];
        foreach (var w in weights)
            foreach (var (k, wk) in w)
            {
                sumSq += wk * wk;
                perBase[k] += wk;
            }
        double f = (n - 1) + sumSq - perBase.Sum(x => x * x) / n;
        if (f <= 1e-9) yield break;
        double meanA = deltas.Average(d => d.DAvgPct), meanL = deltas.Average(d => d.DLow1Pct);
        double qa = deltas.Sum(d => (d.DAvgPct - meanA) * (d.DAvgPct - meanA));
        double ql = deltas.Sum(d => (d.DLow1Pct - meanL) * (d.DLow1Pct - meanL));
        if (!double.IsFinite(qa) || !double.IsFinite(ql)) yield break;
        for (int i = 0; i < n - 1; i++) yield return new Observation(qa / f, ql / f);
    }

    /// <summary>
    /// The 95% margin (percent, plus or minus) of a candidate's mean delta when each run varies by
    /// <paramref name="sigmaPct"/>: the candidate's own runs plus the baseline runs it is interpolated against,
    /// counted with their weights (rounds that share a baseline run are correlated). A B A B A with 1% noise: 1.8%.
    /// </summary>
    public static double Margin95(IReadOnlyList<RoundDelta> deltas, IReadOnlyList<BaselinePoint> basePoints, double sigmaPct)
    {
        int n = deltas.Count;
        if (n == 0 || basePoints.Count == 0 || !(sigmaPct > 0)) return double.NaN;
        var perBase = new double[basePoints.Count];
        foreach (var d in deltas)
            foreach (var (k, w) in Interpolation.Weights(basePoints, d.TimeSec))
                perBase[k] += w;
        double variance = sigmaPct * sigmaPct * (n + perBase.Sum(x => x * x)) / ((double)n * n);
        return 1.96 * Math.Sqrt(variance);
    }

    public static NoiseEstimate Estimate(IReadOnlyList<Observation> obs, double priorWeight = PriorWeight) =>
        new(Pooled(obs.Select(o => o.AvgSq).ToList(), PriorAvgPct, priorWeight),
            Pooled(obs.Select(o => o.LowSq).ToList(), PriorLow1Pct, priorWeight), obs.Count);

    private static double Pooled(List<double> sq, double prior, double priorWeight)
    {
        // A robust scale (median of chi-square with 1 df is 0.455) sets the cap, so one broken run counts as at most
        // a 3-sigma run instead of setting the noise level of the whole session.
        double scale = prior;
        if (sq.Count >= 4)
        {
            var sorted = sq.OrderBy(x => x).ToList();
            double median = sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
            scale = Math.Max(prior, Math.Sqrt(median / 0.455));
        }
        double cap = 9 * scale * scale;
        double sum = sq.Sum(x => Math.Min(x, cap));
        return Math.Sqrt((priorWeight * prior * prior + sum) / (priorWeight + sq.Count));
    }
}
