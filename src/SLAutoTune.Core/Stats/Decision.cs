using System.Globalization;
using System.Text.Json.Serialization;

namespace SLAutoTune.Core.Stats;

[JsonConverter(typeof(JsonStringEnumConverter<Verdict>))]
public enum Verdict
{
    Win,
    Tie,
    Loss,
    NeedExtraRound,
}

/// <summary>A measured point used for interpolation: session time (s) and metric values.</summary>
public readonly record struct BaselinePoint(double TimeSec, double AvgFps, double Low1Fps, double Low01Fps);

/// <summary>One candidate run compared with the interpolated baseline around it.</summary>
public sealed record RoundDelta
{
    public int RunIndex { get; init; }
    public double TimeSec { get; init; }
    public double AvgFps { get; init; }
    public double Low1Fps { get; init; }
    public double Low01Fps { get; init; }
    public double BaseAvgFps { get; init; }
    public double BaseLow1Fps { get; init; }
    public double BaseLow01Fps { get; init; }
    public double DAvgPct { get; init; }
    public double DLow1Pct { get; init; }
    public double DLow01Pct { get; init; }
    /// <summary>"interp" (baseline before and after), "before" or "after" (one side only).</summary>
    public string Basis { get; init; } = "interp";
}

public static class Interpolation
{
    /// <summary>Linear interpolation between the nearest baseline points before and after <paramref name="t"/>.</summary>
    public static (BaselinePoint Value, string Basis)? At(IReadOnlyList<BaselinePoint> baselines, double t)
    {
        BaselinePoint? before = null, after = null;
        foreach (var b in baselines)
        {
            if (b.TimeSec <= t && (before is null || b.TimeSec > before.Value.TimeSec)) before = b;
            if (b.TimeSec >= t && (after is null || b.TimeSec < after.Value.TimeSec)) after = b;
        }
        if (before is null && after is null) return null;
        if (before is null) return (after!.Value, "after");
        if (after is null) return (before.Value, "before");
        var b1 = before.Value;
        var b2 = after.Value;
        double span = b2.TimeSec - b1.TimeSec;
        if (span <= 1e-9) return (b1, "interp");
        double f = (t - b1.TimeSec) / span;
        return (new BaselinePoint(t,
            b1.AvgFps + (b2.AvgFps - b1.AvgFps) * f,
            b1.Low1Fps + (b2.Low1Fps - b1.Low1Fps) * f,
            b1.Low01Fps + (b2.Low01Fps - b1.Low01Fps) * f), "interp");
    }

    /// <summary>
    /// The weights <see cref="At"/> gives the baseline points at <paramref name="t"/>: (index, weight) of the nearest
    /// point before and after, or one point with weight 1.
    /// </summary>
    public static List<(int Index, double Weight)> Weights(IReadOnlyList<BaselinePoint> baselines, double t)
    {
        int before = -1, after = -1;
        for (int i = 0; i < baselines.Count; i++)
        {
            var b = baselines[i];
            if (b.TimeSec <= t && (before < 0 || b.TimeSec > baselines[before].TimeSec)) before = i;
            if (b.TimeSec >= t && (after < 0 || b.TimeSec < baselines[after].TimeSec)) after = i;
        }
        if (before < 0 && after < 0) return new();
        if (before < 0) return new() { (after, 1.0) };
        if (after < 0) return new() { (before, 1.0) };
        double span = baselines[after].TimeSec - baselines[before].TimeSec;
        if (span <= 1e-9 || before == after) return new() { (before, 1.0) };
        double f = (t - baselines[before].TimeSec) / span;
        return new() { (before, 1 - f), (after, f) };
    }

    public static double Pct(double value, double reference) => reference > 0 ? (value - reference) / reference * 100.0 : 0;

    public static RoundDelta Delta(int runIndex, double timeSec, double avg, double low1, double low01, IReadOnlyList<BaselinePoint> baselines)
    {
        var at = At(baselines, timeSec) ?? throw new InvalidOperationException("No baseline run to compare with.");
        var b = at.Value;
        return new RoundDelta
        {
            RunIndex = runIndex,
            TimeSec = timeSec,
            AvgFps = avg,
            Low1Fps = low1,
            Low01Fps = low01,
            BaseAvgFps = b.AvgFps,
            BaseLow1Fps = b.Low1Fps,
            BaseLow01Fps = b.Low01Fps,
            DAvgPct = Pct(avg, b.AvgFps),
            DLow1Pct = Pct(low1, b.Low1Fps),
            DLow01Pct = Pct(low01, b.Low01Fps),
            Basis = at.Basis,
        };
    }
}

public sealed record DecisionOptions
{
    /// <summary>Mean average-FPS gain needed to win (percent).</summary>
    public double MinGainPct { get; init; } = LeastGainPct;
    public const double LeastGainPct = 1.5;
    /// <summary>The 1% low may not be worse than this (percent, positive number).</summary>
    public double MaxLow1LossPct { get; init; } = 2.0;
    /// <summary>Alternative win: 1% low better by at least this in every round...</summary>
    public double LowsWinPct { get; init; } = 4.0;
    /// <summary>...with the average not worse than this (percent, negative number).</summary>
    public double LowsWinAvgFloorPct { get; init; } = -1.0;
    /// <summary>Two disagreeing rounds with a mean gain inside this band earn one extra round.</summary>
    public double ExtraRoundLowPct { get; init; } = 1.5;
    public double ExtraRoundHighPct { get; init; } = 3.0;

    /// <summary>
    /// A 2-round win whose evidence is marginal gets one confirming round before it counts. With the spec's rule
    /// alone an A/A test (identical configs) produced a false winner in 6.3% of trials at 1% per-run noise and
    /// 9.4% at uniform +/-2% noise, failing acceptance criterion 3 (no winner in >= 95% of trials). With the
    /// confirming round: 2.8% and 4.6%. Thresholds are unchanged. Disable with --strict-spec-rule.
    /// </summary>
    public bool ConfirmMarginalWins { get; init; } = true;
    /// <summary>Average-FPS wins below this mean gain are marginal.</summary>
    public double ConfirmBelowPct { get; init; } = 2.5;
    /// <summary>Lows-rule wins below this mean 1% low gain are marginal.</summary>
    public double LowsConfirmBelowPct { get; init; } = 6.0;

    /// <summary>
    /// A setting faster in every round but just short of the average-FPS threshold gets more rounds instead of being
    /// kept as a tie, one at a time up to <see cref="MaxRounds"/>; from 4 rounds on the threshold is lower (the mean of
    /// more rounds varies less, see <see cref="RoundsExponent"/>), so a real gain of about the threshold is decided
    /// instead of left to whichever value the search started from. On one PC 3 job workers beat 5 in all four rounds of
    /// two full tunes (+1.3, +1.5, +1.6, +1.5%) and stayed a tie each time, just under the +1.6% its noise needed.
    /// Calibrated with 'dotnet run -- --experiment close' and '--experiment workers': see <see cref="NearMissFraction"/>.
    /// </summary>
    public bool EscalateNearMisses { get; init; } = true;
    /// <summary>The most rounds a comparison gets (the session's rounds plus two; set by the tuner).</summary>
    public int MaxRounds { get; init; } = 4;
    /// <summary>
    /// A near miss: faster in every round with a mean gain of at least this share of the threshold. Simulated with
    /// <see cref="RoundsExponent"/> 0.4 (Gaussian noise, a job worker step as the 4th comparison of a session, 2000
    /// trials): at 1% per-run noise a real +1.25% gain is found in 42% of comparisons instead of 32%, +1.5% in 54% instead
    /// of 43%, a -0.5% loss adopted in 0.8% instead of 0.7%, and identical configs pick a winner in 4.7% instead of 3.2%
    /// (which costs nothing); at 1.5% noise +1.5% in 35% instead of 28%, -0.5% in 3.9% instead of 3.1%. About 0.3 more
    /// runs per comparison. Full DX11 tunes on an 8-core CPU where 5 job workers are 1.5% faster than the start (4):
    /// regret 0.79% -> 0.57% at 1% noise, 1.15% -> 0.90% at 1.5%, for 3-4 more runs per tune.
    /// </summary>
    public double NearMissFraction { get; init; } = 0.6;
    /// <summary>From 4 rounds on the average-FPS threshold is scaled by (2 / 4) to this power (x0.76).</summary>
    public double RoundsExponent { get; init; } = 0.4;

    /// <summary>
    /// Per-run noise of this session in percent (see <see cref="SessionNoise"/>), or null for the fixed thresholds
    /// only. The fixed thresholds were set for about 1% noise (the reference PC), where identical configs produce a
    /// false winner in under 3% of comparisons; at 2% noise the same thresholds let 16% through, at 3% noise 22%.
    /// So with <see cref="ConfirmMarginalWins"/> every threshold is scaled by the measured noise once it is above
    /// <see cref="NoiseReferenceAvgPct"/> (1% lows: <see cref="NoiseReferenceLow1Pct"/>), and a noisy PC needs a
    /// correspondingly clearer difference. Simulated (Gaussian noise, the 4th comparison of a session): false winners
    /// 16% -> 7% at 2% noise and 22% -> 7% at 3%; quick tunes found the known best in 97% instead of 91% (2%) and 95%
    /// instead of 85% (3%). Below the reference noise the average-FPS thresholds go down instead, from the earlier
    /// comparisons only (see <see cref="QuietAvgPct"/> and <see cref="MinAvgScale"/>).
    /// </summary>
    public double? NoiseAvgPct { get; init; }
    public double? NoiseLow1Pct { get; init; }
    public double NoiseReferenceAvgPct { get; init; } = 1.0;
    /// <summary>The simulated 1% low noise at 1% average-FPS noise (0.5 x 1% shared plus 2.5% of its own).</summary>
    public double NoiseReferenceLow1Pct { get; init; } = 2.55;
    /// <summary>How many observations the assumed 1% noise is worth in the session estimate.</summary>
    public double NoisePriorWeight { get; init; } = SessionNoise.PriorWeight;

    /// <summary>
    /// The session's per-run noise (average FPS, percent) measured on the comparisons BEFORE this one, or null when
    /// they rest on too few observations. Only this lowers the thresholds (see <see cref="MinAvgScale"/>): the
    /// comparison's own runs can only raise them, since a comparison that happens to look consistent must not lower the
    /// bar it is judged by.
    /// </summary>
    public double? QuietAvgPct { get; init; }

    /// <summary>
    /// The lowest the average-FPS thresholds go on a PC whose runs vary less than <see cref="NoiseReferenceAvgPct"/>
    /// (1 = never lowered). Scaling them with the measured noise keeps the false-winner rate at or below where it is at
    /// the reference noise, so on a quiet PC smaller real differences are decided instead of kept as ties. Measured on
    /// a real tune with its one disturbed run left out: 0.5% per run. Simulated at 0.5% noise (8th comparison of a
    /// session): a real +1.25% gain found in 69% of comparisons instead of 20%, +1.5% in 87% instead of 41%, identical
    /// configs a winner in 0.9% instead of 0.0%; quick tunes with two planted gains of +1.0% and +1.2% found each in
    /// 47-62% instead of 8-14% and adopted no value without a gain. At 1% noise almost nothing changes (false winners
    /// 2.5% -> 3.1%).
    /// </summary>
    public double MinAvgScale { get; init; } = 0.6;

    /// <summary>
    /// How much the average-FPS thresholds are scaled for this noise: above 1 on a noisy PC (from every run so far,
    /// <see cref="NoiseAvgPct"/>), below 1 on a quiet one (from earlier comparisons only, <see cref="QuietAvgPct"/>,
    /// and never below what this comparison's own runs show), else 1.
    /// </summary>
    public double AvgScale
    {
        get
        {
            if (!ConfirmMarginalWins || NoiseReferenceAvgPct <= 0) return 1.0;
            if (NoiseAvgPct is double a && a > NoiseReferenceAvgPct) return a / NoiseReferenceAvgPct;
            if (QuietAvgPct is not double q || q <= 0 || q >= NoiseReferenceAvgPct) return 1.0;
            double sigma = Math.Max(q, NoiseAvgPct ?? 0);
            return Math.Clamp(sigma / NoiseReferenceAvgPct, Math.Min(1.0, MinAvgScale), 1.0);
        }
    }
    /// <summary>How much the 1% low thresholds are raised for this noise (1 = not at all).</summary>
    public double LowScale => ConfirmMarginalWins && NoiseLow1Pct is double l && l > NoiseReferenceLow1Pct ? l / NoiseReferenceLow1Pct : 1.0;

    /// <summary>
    /// The 95% margins of this comparison's mean differences (see <see cref="SessionNoise.Margin95"/>; set by the tuner), or
    /// null: without them a gain below the thresholds never counts. With them, one that is small but certain does, from
    /// <see cref="CertainRounds"/> rounds on: more than chance can explain, with the average FPS and the 1% lows judged
    /// together (<see cref="CertainTogether"/>), or one of them alone (<see cref="CertainAlone"/>).
    /// <para>
    /// On an i7-14700K, 4 job workers were faster than 6 in all five rounds of a tune (+0.8% average, +3.1% 1% lows, margins
    /// 0.7% and 2.2%), and stayed a tie: the bar was 1.1%, because the session had not shown yet how quiet the PC is.
    /// Simulated on a PC like that one (0.5% noise per run, 1% lows 1.6%): a real gain like it is found in 57-62% of
    /// comparisons instead of 20-22%, +1.25% in 72-75% instead of 51%, and identical settings pick a winner in 0.6% instead of
    /// 0.1%. At 1% noise: +1.25% in 45% instead of 39%, +2% in 79% instead of 74%, identical settings 4.0% instead of 3.1%. Of
    /// the 282 comparisons in users' tunes, it changes that one decision.
    /// </para>
    /// </summary>
    public double? MarginAvgPct { get; init; }
    public double? MarginLow1Pct { get; init; }
    /// <summary>The fewest rounds a small gain must hold in to count (see <see cref="MarginAvgPct"/>).</summary>
    public int CertainRounds { get; init; } = 3;
    /// <summary>
    /// Both figures better: their means, each in units of its margin, add up to at least this. One run's average and 1% lows
    /// vary together in part (a correlation of 0.4 over users' tunes, up to 0.9 on some PCs), so this is worth 2.5 standard
    /// deviations, not more (about 1 in 160 by chance).
    /// </summary>
    public double CertainTogether { get; init; } = 2.2;
    /// <summary>
    /// One figure alone: better by at least this many times its margin (2.6 standard deviations), with the other one at most
    /// half as much worse as a clear win may have it.
    /// </summary>
    public double CertainAlone { get; init; } = 1.33;
    /// <summary>
    /// Faster in every round and nearly certain, by the average alone or by both figures together: two more rounds show which,
    /// up to <see cref="MaxCertainRounds"/>.
    /// </summary>
    public double NearlyCertain { get; init; } = 0.7;
    public double NearlyTogether { get; init; } = 1.25;
    /// <summary>The most rounds a gain gets that is nearly certain (0: no more than <see cref="MaxRounds"/>; set by the tuner).</summary>
    public int MaxCertainRounds { get; init; }
    /// <summary>A setting of the search that was not faster in its first round gets no more (see Tuner.Futile).</summary>
    public bool StopNotFaster { get; init; } = true;

    /// <summary>The rule without what 1.9 added at the end (small but certain gains, one round for what starts slower): for comparisons in the tests.</summary>
    public static DecisionOptions Before => new()
        { CertainRounds = int.MaxValue, NearlyCertain = double.PositiveInfinity, NearlyTogether = double.PositiveInfinity, StopNotFaster = false };
}

public sealed record DecisionResult(Verdict Verdict, string Reason, double MeanAvgPct, double MeanLow1Pct, double MeanLow01Pct)
{
    /// <summary>With <see cref="Verdict.NeedExtraRound"/>: how many more rounds to measure before deciding again.</summary>
    public int ExtraRounds { get; init; } = 1;
}

/// <summary>
/// The spec's decision rule (section 6). With 2 rounds: win if faster than the interpolated baseline in both
/// rounds, mean gain >= 1.5% and the 1% low not worse by more than 2%; or if the 1% low improves >= 4% in both
/// rounds with the average not worse than -1%. Disagreeing rounds with a mean gain of 1.5...3% earn a third
/// round; with 3 rounds the same thresholds apply to the mean and 2 of 3 rounds must agree.
/// Additionally (default on, see <see cref="DecisionOptions.ConfirmMarginalWins"/>) a marginal 2-round win gets one
/// confirming round, which keeps the A/A false-positive rate under 5% at +/-2% per-run noise. And a gain too small for these
/// thresholds wins when it is certain (see <see cref="DecisionOptions.MarginAvgPct"/>): from 3 rounds on, better in every one
/// (all but one from 5 on), by more than chance can explain on average FPS and 1% lows together, or on one of them alone
/// with the other about the same.
/// </summary>
public static class DecisionRule
{
    /// <summary>How the reason of a small but certain win starts (<see cref="DecisionOptions.MarginAvgPct"/>).</summary>
    public const string CertainReason = "small but certain";

    /// <summary>Rounds that must agree on a small gain: every one, all but one from five on.</summary>
    private static int MustAgree(int rounds) => rounds <= 4 ? rounds : rounds - 1;

    /// <summary>
    /// The reason when the rounds show a gain that is certain although it is below the thresholds, else null: carried by both
    /// figures together, by the average FPS alone, or by the 1% lows alone (see <see cref="DecisionOptions.MarginAvgPct"/>).
    /// </summary>
    private static string? Certain(IReadOnlyList<RoundDelta> rounds, DecisionOptions o, double meanAvg, double meanLow, double maxLowLoss, double lowsAvgFloor)
    {
        int n = rounds.Count;
        if (!o.ConfirmMarginalWins || n < o.CertainRounds || o.MarginAvgPct is not double ma || o.MarginLow1Pct is not double ml || !(ma > 0) || !(ml > 0)) return null;
        int faster = rounds.Count(r => r.DAvgPct > 0), smoother = rounds.Count(r => r.DLow1Pct > 0);
        double avg = meanAvg / ma, low = meanLow / ml;
        string Of(int k) => k == n ? $"all {n} rounds" : $"{k} of {n} rounds";
        string numbers = string.Create(CultureInfo.InvariantCulture, $"mean {Fmt(meanAvg)} avg (margin {ma:0.0}%), 1% low {Fmt(meanLow)} (margin {ml:0.0}%)");
        if (faster >= MustAgree(n) && avg > 0 && low >= 0 && avg + low >= o.CertainTogether) return $"{CertainReason}: faster in {Of(faster)}, {numbers}";
        if (faster >= MustAgree(n) && avg >= o.CertainAlone && meanLow >= -maxLowLoss / 2) return $"{CertainReason}: faster in {Of(faster)}, {numbers}";
        if (smoother >= MustAgree(n) && low >= o.CertainAlone && meanAvg >= lowsAvgFloor / 2) return $"{CertainReason}: 1% lows better in {Of(smoother)}, {numbers}";
        return null;
    }

    public static DecisionResult Decide(IReadOnlyList<RoundDelta> rounds, DecisionOptions? options = null)
    {
        var o = options ?? new DecisionOptions();
        int n = rounds.Count;
        if (n == 0)
            return new DecisionResult(Verdict.Tie, "no valid rounds", 0, 0, 0);

        double meanAvg = rounds.Average(r => r.DAvgPct);
        double meanLow = rounds.Average(r => r.DLow1Pct);
        double meanLow01 = rounds.Average(r => r.DLow01Pct);
        int required = n <= 2 ? n : n - 1;

        // The spec's thresholds, scaled in proportion when this PC's runs vary more than ~1% (or less: see DecisionOptions);
        // from 4 rounds on (a near miss that got more rounds) the average-FPS threshold falls with the square root of the rounds.
        double sa = o.AvgScale, sl = o.LowScale;
        // (not further than 4: the fifth and sixth round are there to show that a gain is certain, see Certain).
        double roundsScale = n >= 4 ? Math.Pow(2.0 / 4, o.RoundsExponent) : 1.0;
        double minGain = o.MinGainPct * sa * roundsScale, confirmAvg = o.ConfirmBelowPct * sa;
        double extraLow = o.ExtraRoundLowPct * sa, extraHigh = o.ExtraRoundHighPct * sa;
        double maxLowLoss = o.MaxLow1LossPct * sl, lowsWin = o.LowsWinPct * sl, confirmLow = o.LowsConfirmBelowPct * sl;
        double lowsAvgFloor = o.LowsWinAvgFloorPct * sa;
        string noisy = sa > 1 ? string.Create(CultureInfo.InvariantCulture, $"; runs vary by about {o.NoiseAvgPct:0.0}% on this PC")
            : sa < 1 ? string.Create(CultureInfo.InvariantCulture, $"; runs vary only about {Math.Max(o.QuietAvgPct ?? 0, o.NoiseAvgPct ?? 0):0.0}% on this PC") : "";
        string noisyLow = sl > 1 ? string.Create(CultureInfo.InvariantCulture, $"; 1% lows vary by about {o.NoiseLow1Pct:0.0}% per run on this PC") : "";

        int faster = rounds.Count(r => r.DAvgPct > 0);
        int lowsUp = rounds.Count(r => r.DLow1Pct >= lowsWin);

        if (n < 2)
            return new DecisionResult(Verdict.Tie, "only one round: never decides", meanAvg, meanLow, meanLow01);

        if (faster >= required && meanAvg >= minGain && meanLow >= -maxLowLoss)
        {
            if (n == 2 && o.ConfirmMarginalWins && meanAvg < confirmAvg)
                return new DecisionResult(Verdict.NeedExtraRound,
                    $"marginal win (mean {Fmt(meanAvg)}, below +{confirmAvg:0.0}%{noisy}): one confirming round",
                    meanAvg, meanLow, meanLow01);
            string agree = n == 2 ? "both rounds" : $"{faster} of {n} rounds";
            return new DecisionResult(Verdict.Win,
                $"faster in {agree}, mean {Fmt(meanAvg)} avg (>= +{minGain:0.0}%{noisy}), 1% low {Fmt(meanLow)} (not worse than -{maxLowLoss:0.0}%)",
                meanAvg, meanLow, meanLow01);
        }

        if (lowsUp >= required && meanLow >= lowsWin && meanAvg >= lowsAvgFloor)
        {
            if (n == 2 && o.ConfirmMarginalWins && meanLow < confirmLow)
                return new DecisionResult(Verdict.NeedExtraRound,
                    $"marginal 1% low win (mean {Fmt(meanLow)}, below +{confirmLow:0.0}%{noisyLow}): one confirming round",
                    meanAvg, meanLow, meanLow01);
            string agree = n == 2 ? "both rounds" : $"{lowsUp} of {n} rounds";
            return new DecisionResult(Verdict.Win,
                $"1% low +{lowsWin:0.#}% or better in {agree} (mean {Fmt(meanLow)}{noisyLow}) with avg {Fmt(meanAvg)} (>= {lowsAvgFloor:0.0}%)",
                meanAvg, meanLow, meanLow01);
        }

        if (Certain(rounds, o, meanAvg, meanLow, maxLowLoss, lowsAvgFloor) is string certain)
            return new DecisionResult(Verdict.Win, certain, meanAvg, meanLow, meanLow01);

        bool disagree = faster > 0 && faster < n;
        if (n == 2 && disagree && meanAvg >= extraLow && meanAvg <= extraHigh)
        {
            return new DecisionResult(Verdict.NeedExtraRound,
                $"rounds disagree with mean {Fmt(meanAvg)} (inside +{extraLow:0.0}...+{extraHigh:0.0}%): one extra round",
                meanAvg, meanLow, meanLow01);
        }

        // A near miss: faster in every round of the comparison's own rounds, just short of the threshold. Two more rounds
        // decide it (see EscalateNearMisses), judged once, with all the rounds, so it gets one more look, not two.
        if (o.EscalateNearMisses && o.ConfirmMarginalWins && n + 2 <= o.MaxRounds && n + 2 >= 4 && faster == n && meanAvg < minGain &&
            meanAvg >= o.NearMissFraction * minGain && meanLow >= -maxLowLoss)
        {
            double next = o.MinGainPct * sa * Math.Pow(2.0 / (n + 2), o.RoundsExponent);
            return new DecisionResult(Verdict.NeedExtraRound,
                $"close: faster in {(n == 2 ? "both rounds" : $"all {n} rounds")}, mean {Fmt(meanAvg)}, just under +{minGain:0.0}%{noisy}: " +
                string.Create(CultureInfo.InvariantCulture, $"two more rounds (with {n + 2} rounds it needs +{next:0.0}%)"),
                meanAvg, meanLow, meanLow01) { ExtraRounds = 2 };
        }

        // Faster in every round and nearly beyond chance: two more rounds show whether the gain is certain.
        if (o.EscalateNearMisses && o.ConfirmMarginalWins && n + 2 <= o.MaxCertainRounds && faster >= MustAgree(n) && meanAvg > 0 && meanLow >= 0 &&
            o.MarginAvgPct is double nearAvg && nearAvg > 0 && o.MarginLow1Pct is double nearLow && nearLow > 0 &&
            (meanAvg / nearAvg >= o.NearlyCertain || meanAvg / nearAvg + meanLow / nearLow >= o.NearlyTogether))
            return new DecisionResult(Verdict.NeedExtraRound,
                string.Create(CultureInfo.InvariantCulture, $"close: faster in {(n == 2 ? "both rounds" : $"{(faster == n ? "all" : faster + " of")} {n} rounds")}, mean {Fmt(meanAvg)} avg (margin {nearAvg:0.0}%), ") +
                string.Create(CultureInfo.InvariantCulture, $"1% low {Fmt(meanLow)} (margin {nearLow:0.0}%), nearly beyond chance: two more rounds"),
                meanAvg, meanLow, meanLow01) { ExtraRounds = 2 };

        if (faster == 0 && meanAvg <= -minGain)
            return new DecisionResult(Verdict.Loss, $"slower in every round (mean {Fmt(meanAvg)})", meanAvg, meanLow, meanLow01);

        if (meanAvg >= minGain && meanLow < -maxLowLoss)
            return new DecisionResult(Verdict.Tie, $"faster ({Fmt(meanAvg)}) but 1% low {Fmt(meanLow)} is worse than -{maxLowLoss:0.0}%: keep current", meanAvg, meanLow, meanLow01);

        if (sa > 1 && faster >= required && meanAvg >= o.MinGainPct * roundsScale && meanAvg < minGain)
            return new DecisionResult(Verdict.Tie,
                $"{Fmt(meanAvg)} and faster in {(faster == n ? (n == 2 ? "both rounds" : $"all {n} rounds") : $"{faster} of {n} rounds")}, but within this PC's run-to-run noise " +
                string.Create(CultureInfo.InvariantCulture, $"(runs vary by about {o.NoiseAvgPct:0.0}%; needs +{minGain:0.0}%): keep current"),
                meanAvg, meanLow, meanLow01);

        return new DecisionResult(Verdict.Tie,
            $"no clear win (mean {Fmt(meanAvg)} avg, {Fmt(meanLow)} 1% low, faster in {faster}/{n}): keep current",
            meanAvg, meanLow, meanLow01);
    }

    public static string Fmt(double pct)
    {
        string s = pct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        return s is "0.0" or "-0.0" ? "0.0%" : (pct > 0 ? "+" : "") + s + "%";
    }
}
