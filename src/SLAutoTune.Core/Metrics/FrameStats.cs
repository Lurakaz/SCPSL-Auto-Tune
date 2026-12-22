using System.Globalization;
using System.Text;

namespace SLAutoTune.Core.Metrics;

/// <summary>Frame-time statistics of one measurement window.</summary>
public sealed record FrameStats
{
    public int Frames { get; init; }
    public double DurationSec { get; init; }
    public double AvgFps { get; init; }
    /// <summary>1000 / mean of the slowest 1% of frame times.</summary>
    public double Low1Fps { get; init; }
    /// <summary>1000 / mean of the slowest 0.1% of frame times (rests on very few frames: tie-breaker only).</summary>
    public double Low01Fps { get; init; }
    public double P99Ms { get; init; }
    public double MaxMs { get; init; }
    public int Over50Ms { get; init; }
    public int Over100Ms { get; init; }
    public double MeanMs { get; init; }
    public double MedianMs { get; init; }

    public static FrameStats Empty { get; } = new();

    public static FrameStats Compute(IReadOnlyList<double> frameTimesMs)
    {
        int n = frameTimesMs.Count;
        if (n == 0) return Empty;
        var sorted = frameTimesMs.ToArray();
        Array.Sort(sorted);
        double sum = 0;
        int over50 = 0, over100 = 0;
        foreach (var ft in sorted)
        {
            sum += ft;
            if (ft > 50) over50++;
            if (ft > 100) over100++;
        }
        double mean = sum / n;
        return new FrameStats
        {
            Frames = n,
            DurationSec = sum / 1000.0,
            AvgFps = mean > 0 ? 1000.0 / mean : 0,
            Low1Fps = LowFps(sorted, 0.01),
            Low01Fps = LowFps(sorted, 0.001),
            P99Ms = Percentile(sorted, 0.99),
            MaxMs = sorted[^1],
            Over50Ms = over50,
            Over100Ms = over100,
            MeanMs = mean,
            MedianMs = Percentile(sorted, 0.5),
        };
    }

    /// <summary>Count of frames that make up a "x% low" (at least one).</summary>
    public static int LowCount(int frames, double fraction) => Math.Max(1, (int)Math.Round(frames * fraction, MidpointRounding.AwayFromZero));

    private static double LowFps(double[] sortedAscending, double fraction)
    {
        int k = Math.Min(sortedAscending.Length, LowCount(sortedAscending.Length, fraction));
        double s = 0;
        for (int i = sortedAscending.Length - k; i < sortedAscending.Length; i++)
            s += sortedAscending[i];
        double m = s / k;
        return m > 0 ? 1000.0 / m : 0;
    }

    /// <summary>Nearest-rank percentile on an ascending array.</summary>
    public static double Percentile(double[] sortedAscending, double p)
    {
        if (sortedAscending.Length == 0) return 0;
        int rank = (int)Math.Ceiling(p * sortedAscending.Length);
        rank = Math.Clamp(rank, 1, sortedAscending.Length);
        return sortedAscending[rank - 1];
    }
}

public static class FrameMath
{
    /// <summary>
    /// Frame times (ms) between consecutive present timestamps that fall inside [startSec, endSec].
    /// Timestamps are in seconds on a common clock and must be ascending.
    /// </summary>
    public static List<double> FrameTimesInWindow(IReadOnlyList<double> presentSec, double startSec, double endSec)
    {
        var result = new List<double>(Math.Max(0, presentSec.Count));
        double? prev = null;
        foreach (var t in presentSec)
        {
            if (t < startSec) continue;
            if (t > endSec) break;
            if (prev is double p)
                result.Add((t - p) * 1000.0);
            prev = t;
        }
        return result;
    }

    public static string ToCsv(IReadOnlyList<double> presentSec, double startSec, double endSec)
    {
        var sb = new StringBuilder("frame,present_s,frame_ms,in_window\n");
        double? prev = null;
        int i = 0;
        foreach (var t in presentSec)
        {
            bool inWin = t >= startSec && t <= endSec;
            string ft = prev is double p ? ((t - p) * 1000.0).ToString("0.000", CultureInfo.InvariantCulture) : "";
            sb.Append(i++).Append(',')
              .Append((t - startSec).ToString("0.000000", CultureInfo.InvariantCulture)).Append(',')
              .Append(ft).Append(',')
              .Append(inWin ? '1' : '0').Append('\n');
            prev = t;
        }
        return sb.ToString();
    }

    /// <summary>
    /// The frame-rate limit (VSync, a limiter in the game, the GPU driver or RivaTuner) a run was measured under, or null.
    /// Three signs, each enough:
    /// <list type="bullet">
    /// <item>Pinned all the time: 90% of the frames sit within 3% of the median near a common refresh rate, or 95% within
    /// 2% at any rate (an RTSS, driver or G-SYNC/Reflex cap such as 117, 141 or 157 FPS).</item>
    /// <item>Frames pile up at one frame time: a 4% wide band holds a quarter of them and next to none are shorter. An
    /// exact limiter shows this way from about 1% of lost FPS on.</item>
    /// <item>Seconds pile up at one frame rate: the rate of one second after another comes back to the same number (within
    /// 2%) and next to never passes it. Under VSync on DirectX 11 single frames swing by milliseconds, their number per
    /// second does not; found from about 5% of lost FPS on.</item>
    /// </list>
    /// Calibrated on the runs of the tunes users sent in: in 1,252 runs without a limit, over windows of 15 to 60 seconds,
    /// no band held more than 21% of the frames, at least 5% were shorter, and at most 19% of 40 seconds shared one top
    /// rate. The one tune measured with VSync on (80 FPS) shows in all of its 42 runs.
    /// </summary>
    /// <param name="gpuBusyPct">
    /// How busy the GPU was (null: not known). Behind a limiter it has time to spare (34-43% busy in the VSync tune); one
    /// that is busy (nearly) all the time is the limit itself, and may hold the frame rate as steady as a limiter does.
    /// </param>
    public static FrameCap? FindCap(IReadOnlyList<double> frameTimesMs, double? gpuBusyPct = null)
    {
        int n = frameTimesMs.Count;
        if (n < 200 || gpuBusyPct >= GpuIsTheLimitPct) return null;
        var sorted = frameTimesMs.Where(f => f > 0).ToArray();
        Array.Sort(sorted);
        double median = FrameStats.Percentile(sorted, 0.5);
        if (median <= 0) return null;
        int near3 = sorted.Count(f => Math.Abs(f - median) <= median * 0.03);
        int near2 = sorted.Count(f => Math.Abs(f - median) <= median * 0.02);
        double fps = 1000.0 / median;
        int[] caps = { 30, 60, 75, 90, 100, 120, 144, 165, 170, 180, 200, 240, 280, 300, 360 };
        bool nearCap = caps.Any(c => Math.Abs(fps - c) <= c * 0.015);
        if ((near3 >= n * 0.9 && nearCap) || near2 >= n * 0.95)
            return new FrameCap(Math.Round(fps), Math.Max(near2, near3) / (double)n);

        var rates = RatesPerSecond(frameTimesMs);
        if (rates.Length < MinRates) return null;
        var (start, count) = DensestBand(sorted, 1.04);
        if (count >= sorted.Length * 0.25 && start <= sorted.Length * 0.06)
            return new FrameCap(Math.Round(1000.0 / sorted[start + (count - 1) / 2]), count / (double)sorted.Length);

        (start, count) = DensestBand(rates, 1.02);
        int above = rates.Length - start - count;
        return count >= rates.Length * MinCapShare(rates.Length) && above <= rates.Length * 0.05
            ? new FrameCap(Math.Round(rates[start + (count - 1) / 2]), count / (double)rates.Length)
            : null;
    }

    /// <summary>From here on the GPU's own work holds the frame rate, not a limiter.</summary>
    public const double GpuIsTheLimitPct = 90;

    /// <summary>At least 14 seconds of frames: less says nothing about a limit that only holds part of the time.</summary>
    private const int MinRates = 27;

    /// <summary>
    /// The share of the seconds at one top frame rate from which it is a limit, by the number of half-second steps: the less
    /// was measured, the more a chance pile-up can hold (at most 19% of 40 seconds, 24% of 30, 34% of 20 and 43% of 15 in
    /// users' runs without a limit).
    /// </summary>
    private static double MinCapShare(int rates) => rates >= 75 ? 0.28 : rates >= 55 ? 0.34 : rates >= 37 ? 0.48 : 0.60;

    /// <summary>Where in <paramref name="ascending"/> the most values lie within a factor of <paramref name="width"/> of each other.</summary>
    private static (int Start, int Count) DensestBand(double[] ascending, double width)
    {
        int start = 0, count = 0;
        for (int i = 0, j = 0; i < ascending.Length; i++)
        {
            if (j < i) j = i;
            while (j < ascending.Length && ascending[j] <= ascending[i] * width) j++;
            if (j - i > count) (start, count) = (i, j - i);
        }
        return (start, count);
    }

    /// <summary>The frame rate of every second of a run, in half-second steps, ascending.</summary>
    private static double[] RatesPerSecond(IReadOnlyList<double> frameTimesMs)
    {
        var at = new double[frameTimesMs.Count + 1];
        for (int i = 0; i < frameTimesMs.Count; i++) at[i + 1] = at[i] + Math.Max(0, frameTimesMs[i]);
        var rates = new List<double>();
        int from = 0, to = 0;
        for (double t = 0; t + 1000 <= at[^1]; t += 500)
        {
            while (from < at.Length && at[from] < t) from++;
            while (to < at.Length && at[to] < t + 1000) to++;
            // Fewer than 8 frames in a second is a hang, not a frame rate.
            if (to - from >= 8 && at[to - 1] > at[from]) rates.Add((to - from - 1) * 1000.0 / (at[to - 1] - at[from]));
        }
        rates.Sort();
        return rates.ToArray();
    }
}

/// <summary>A frame-rate limit found in a run (<see cref="FrameMath.FindCap"/>).</summary>
/// <param name="Fps">The limit, about.</param>
/// <param name="Share">The share of the time (or frames) it held the game back.</param>
public sealed record FrameCap(double Fps, double Share);
