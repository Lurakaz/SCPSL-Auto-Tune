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
    /// Heuristic: is the frame rate pinned by VSync or a frame-rate limiter? A cap holds nearly every frame at one
    /// length, while uncapped runs of the benchmark scene vary far more (measured on a 7600X with an RTX 4070 SUPER:
    /// 13-16% of frames within 3% of the median, frame-time variation 17-20%). True when 90% of the frames sit within
    /// 3% of the median near a common refresh rate, or 95% within 2% at any rate (an RTSS, driver or G-SYNC/Reflex cap
    /// such as 117, 141 or 157 FPS).
    /// </summary>
    public static bool LooksCapped(IReadOnlyList<double> frameTimesMs, out double capFps)
    {
        capFps = 0;
        if (frameTimesMs.Count < 200) return false;
        var sorted = frameTimesMs.ToArray();
        Array.Sort(sorted);
        double median = FrameStats.Percentile(sorted, 0.5);
        if (median <= 0) return false;
        int near3 = sorted.Count(f => Math.Abs(f - median) <= median * 0.03);
        int near2 = sorted.Count(f => Math.Abs(f - median) <= median * 0.02);
        double fps = 1000.0 / median;
        int[] caps = { 30, 60, 75, 90, 100, 120, 144, 165, 170, 180, 200, 240, 280, 300, 360 };
        bool nearCap = caps.Any(c => Math.Abs(fps - c) <= c * 0.015);
        if ((near3 >= sorted.Length * 0.9 && nearCap) || near2 >= sorted.Length * 0.95)
        {
            capFps = Math.Round(fps);
            return true;
        }
        return false;
    }
}
