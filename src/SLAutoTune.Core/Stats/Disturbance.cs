namespace SLAutoTune.Core.Stats;

/// <summary>A stretch of a run where the frame rate fell clearly below the usual course of the scene.</summary>
/// <param name="StartSec">First second of the stretch, counted from the start of the measurement.</param>
/// <param name="LengthSec">Length of the stretch (3 or 10 s).</param>
/// <param name="DeficitPct">How far below the usual course the stretch was on average (percent, positive).</param>
/// <param name="References">How many earlier runs the run was compared with (of the same settings unless <see cref="OtherSettings"/>).</param>
public sealed record DisturbanceFinding(int StartSec, int LengthSec, double DeficitPct, int References)
{
    /// <summary>The course came from other settings with the same graphics API (the first run of new settings).</summary>
    public bool OtherSettings { get; init; }

    public int EndSec => StartSec + LengthSec;

    /// <summary>True when the two stretches overlap or lie within <paramref name="slackSec"/> seconds of each other.</summary>
    public bool SameMomentAs(DisturbanceFinding other, int slackSec = 3)
        => StartSec <= other.EndSec + slackSec && other.StartSec <= EndSec + slackSec;
}

/// <summary>
/// Finds runs that something outside the game slowed down for a while: a background program, Windows writing a crash
/// report after a crash, an update or a scan. The benchmark scene follows the same timeline in every run, so the frame
/// rate of one config rises and falls the same way second by second; each run's per-second frame counts are compared
/// with the course of earlier runs of the same config, relative to the run's own level. A stretch that is clearly
/// slower than that course says nothing about the config.
/// <para>
/// Calibrated on a real full tune (Ryzen 5 7600X, RTX 4070 SUPER, 25 measured runs): every undisturbed run stayed
/// within 7.7% of the course of its config's earlier runs over any 3 s and within 4.8% over any 10 s, while the one run
/// disturbed a few minutes after a game crash fell 16% below it over 3 s and 8.5% over 10 s. That run alone doubled the
/// session's run-to-run noise (0.5% without it, 1.0% with it) and made a worker count look better than it was.
/// </para>
/// </summary>
public static class Disturbance
{
    /// <summary>Largest drop over any 3 s that still counts as normal, with very many reference runs (percent).</summary>
    public const double ShortLimitPct = 10.0;
    /// <summary>The same over any 10 s.</summary>
    public const double LongLimitPct = 6.0;
    public const int ShortSec = 3, LongSec = 10;
    /// <summary>The most recent runs of a config that make up its usual course.</summary>
    public const int MaxReferences = 6;
    /// <summary>Shorter traces are not checked.</summary>
    public const int MinSeconds = 20;
    /// <summary>
    /// Wider limits when the course comes from other settings with the same graphics API (the first run of new
    /// settings): their course differs a little more. In the real tune those runs stayed within 7.0% over 3 s and 3.3%
    /// over 10 s of other settings' course (a threading-mode change included); the disturbed run was 16.2% below it.
    /// </summary>
    public const double OtherSettingsFactor = 1.25;

    /// <summary>
    /// How much of its limits an ordinary run uses on the reference PC: the median of the undisturbed runs' worst stretch
    /// over the limit (0.28 in the real tune; 90% of them stayed under 0.52).
    /// </summary>
    public const double ReferenceRatio = 0.30;
    /// <summary>Runs a session must have checked before its own wobble widens the limits (see <see cref="Calibration"/>).</summary>
    public const int MinCalibrationRuns = 5;
    /// <summary>The limits never widen more than this.</summary>
    public const double MaxCalibration = 2.0;

    /// <summary>
    /// Self-calibration: on a PC whose frame rate wobbles more from second to second than the reference PC's, every
    /// stretch uses more of its limit, so the limits widen in proportion (median of the counted runs' ratios over
    /// <see cref="ReferenceRatio"/>, between 1 and <see cref="MaxCalibration"/>). Otherwise such a PC would see
    /// ordinary runs measured again.
    /// </summary>
    public static double Calibration(IEnumerable<double> countedRatios)
    {
        var r = countedRatios.Where(double.IsFinite).OrderBy(x => x).ToList();
        if (r.Count < MinCalibrationRuns) return 1.0;
        double median = r.Count % 2 == 1 ? r[r.Count / 2] : (r[r.Count / 2 - 1] + r[r.Count / 2]) / 2.0;
        return Math.Clamp(median / ReferenceRatio, 1.0, MaxCalibration);
    }

    /// <summary>
    /// The limit for a stretch of <paramref name="lengthSec"/> seconds when the course comes from
    /// <paramref name="references"/> runs: the comparison is noisier with fewer of them (one run: x1.41).
    /// </summary>
    public static double LimitPct(int lengthSec, int references)
        => (lengthSec <= ShortSec ? ShortLimitPct : LongLimitPct) * Math.Sqrt(1.0 + 1.0 / Math.Max(1, references));

    /// <summary>
    /// The most significant slow stretch of <paramref name="trace"/> (frames in each second of the measurement), or null
    /// when the run followed the usual course of <paramref name="references"/> (the same config's earlier runs; the
    /// caller passes at most <see cref="MaxReferences"/>). Null as well when there is nothing to compare with.
    /// </summary>
    /// <param name="factor">Widens the limits (<see cref="OtherSettingsFactor"/> when the references are other settings).
    /// The tuner applies the session's <see cref="Calibration"/> on top by comparing <see cref="Assess"/>'s ratio with it.</param>
    public static DisturbanceFinding? Check(IReadOnlyList<int>? trace, IReadOnlyList<IReadOnlyList<int>> references, double factor = 1.0)
        => Assess(trace, references, factor) is { Ratio: > 1.0 } a ? a.Worst : null;

    /// <summary>
    /// The run's worst stretch and how much of its limit it used (above 1 = disturbed), or null when the run can't be
    /// compared. <see cref="Check"/> is this with a verdict.
    /// </summary>
    public static (DisturbanceFinding Worst, double Ratio)? Assess(IReadOnlyList<int>? trace, IReadOnlyList<IReadOnlyList<int>> references, double factor = 1.0)
    {
        var dev = Deviation(trace, references, out int refs);
        if (dev == null) return null;
        DisturbanceFinding? worst = null;
        double worstRatio = double.NegativeInfinity;
        foreach (int len in new[] { ShortSec, LongSec })
        {
            if (dev.Length < len) continue;
            double limit = LimitPct(len, refs) * Math.Max(1.0, factor);
            for (int start = 0; start + len <= dev.Length; start++)
            {
                double sum = 0;
                for (int s = start; s < start + len; s++) sum += dev[s];
                double deficit = -sum / len * 100.0;
                double ratio = deficit / limit;
                if (ratio > worstRatio)
                {
                    worstRatio = ratio;
                    worst = new DisturbanceFinding(start, len, deficit, refs);
                }
            }
        }
        return worst == null ? null : (worst, Math.Max(0.0, worstRatio));
    }

    /// <summary>
    /// Per second: how far the run was above (+) or below (-) the usual course of the references, as a fraction, or null
    /// when the run can't be compared. The course is the per-second median of the references' shapes (each reference
    /// divided by its own mean); the run's level is the median ratio of its frames to that course, so a slow stretch
    /// does not move the level it is measured against.
    /// </summary>
    public static double[]? Deviation(IReadOnlyList<int>? trace, IReadOnlyList<IReadOnlyList<int>> references, out int used)
    {
        used = 0;
        if (trace == null || trace.Count < MinSeconds) return null;
        var refs = references.Where(r => r != null && r.Count >= MinSeconds && r.Take(Math.Min(r.Count, trace.Count)).Sum() > 0).ToList();
        if (refs.Count == 0) return null;
        int n = Math.Min(trace.Count, refs.Min(r => r.Count));
        var shapes = new List<double[]>();
        foreach (var r in refs)
        {
            double mean = 0;
            for (int s = 0; s < n; s++) mean += r[s];
            mean /= n;
            if (mean <= 0) continue;
            var sh = new double[n];
            for (int s = 0; s < n; s++) sh[s] = r[s] / mean;
            shapes.Add(sh);
        }
        if (shapes.Count == 0) return null;
        var course = new double[n];
        var column = new double[shapes.Count];
        for (int s = 0; s < n; s++)
        {
            for (int k = 0; k < shapes.Count; k++) column[k] = shapes[k][s];
            course[s] = Median(column);
        }
        var ratios = new List<double>(n);
        for (int s = 0; s < n; s++)
            if (course[s] > 0) ratios.Add(trace[s] / course[s]);
        if (ratios.Count < MinSeconds) return null;
        double level = Median(ratios.ToArray());
        if (level <= 0) return null;
        var dev = new double[n];
        // A second the references never had frames in can't be judged: it counts as normal.
        for (int s = 0; s < n; s++) dev[s] = course[s] > 0 ? trace[s] / (level * course[s]) - 1.0 : 0.0;
        used = shapes.Count;
        return dev;
    }

    private static double Median(double[] values)
    {
        var v = (double[])values.Clone();
        Array.Sort(v);
        int m = v.Length / 2;
        return v.Length % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2.0;
    }

    /// <summary>
    /// Frames in each whole second of the measurement window [<paramref name="startSec"/>, <paramref name="endSec"/>]
    /// (present timestamps in seconds on a common clock, ascending). A last part-second is left out.
    /// </summary>
    public static int[] FramesPerSecond(IReadOnlyList<double> presentSec, double startSec, double endSec)
    {
        // A window a hair short of a whole second (59.98 s) still gets its last second: frames there are 2% fewer at most.
        int seconds = Math.Max(0, (int)Math.Floor(endSec - startSec + 0.05));
        var counts = new int[seconds];
        foreach (var t in presentSec)
        {
            if (t < startSec) continue;
            if (t > endSec) break;
            int k = (int)Math.Floor(t - startSec);
            if (k >= 0 && k < seconds) counts[k]++;
        }
        return counts;
    }
}
