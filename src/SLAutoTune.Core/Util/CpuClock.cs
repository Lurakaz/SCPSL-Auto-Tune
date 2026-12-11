namespace SLAutoTune.Core.Util;

/// <summary>The CPU's clock while it worked, from Windows' per-processor performance counters.</summary>
public static class CpuClock
{
    /// <summary>
    /// The logical processors' "% Processor Performance" weighted by their "% Processor Time" (instances such as "0,3";
    /// the "_Total" instances are skipped), so idle processors, which report low clocks, count little; the "_Total"
    /// value when the processors were almost idle; null without data.
    /// </summary>
    public static double? BusyWeighted(IReadOnlyDictionary<string, double> performance, IReadOnlyDictionary<string, double> busy)
    {
        double sum = 0, weight = 0;
        foreach (var (name, perf) in performance)
        {
            if (name.Contains("_Total", StringComparison.OrdinalIgnoreCase)) continue;
            if (!busy.TryGetValue(name, out double b) || b <= 0 || perf <= 0) continue;
            sum += perf * b;
            weight += b;
        }
        if (weight >= 1) return sum / weight;
        return performance.TryGetValue("_Total", out double total) && total > 0 ? total : null;
    }
}
