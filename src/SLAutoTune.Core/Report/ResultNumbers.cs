using System.Text.RegularExpressions;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Core.Report;

/// <summary>One figure before and after, and the measured difference with its 95% margin (null: not known).</summary>
public sealed record MetricPair(string Name, double Before, double After, double Pct, double? Margin)
{
    /// <summary>1 better, -1 worse, 0 when the difference is within its margin or has none (0.1% lows): what it is coloured by.</summary>
    public int Change => Margin is not double m || Math.Abs(Pct) <= Math.Max(m, 0.05) ? 0 : Math.Sign(Pct);
}

/// <summary>
/// The result in frames per second: what the winning settings measured against what they replace (see <see cref="Of"/>).
/// The figures are the means of the rounds that decided it, so they agree with the percentages: "before" is the "after"
/// figure without the measured gain.
/// </summary>
/// <param name="BeforeName">"Northwood's stock settings", "your settings before the tune", "A"...</param>
/// <param name="AfterName">"Tuned settings", "B", "Vulkan"...</param>
/// <param name="Rounds">The rounds behind the figures.</param>
/// <param name="BeforeCourse">Frames in each second of the benchmark, the mean of the runs (null in sessions without them).</param>
public sealed record ResultNumbers(string BeforeName, string AfterName, MetricPair Avg, MetricPair Low1, MetricPair Low01, int Rounds,
    double[]? BeforeCourse, double[]? AfterCourse)
{
    public IEnumerable<MetricPair> All => new[] { Avg, Low1, Low01 };

    /// <summary>
    /// A finished tune whose tuned config is the result: against your settings before it, when the final check measured
    /// them, else against Northwood's stock config. An A/B test: B against A. A graphics API test: the API to play with
    /// against the one the game used, when they differ. Null for everything else (nothing was replaced, or not measured).
    /// </summary>
    public static ResultNumbers? Of(TuneState s)
    {
        switch (TuneSummary.KindOf(s))
        {
            case "tune":
            {
                var rec = s.Comparisons.LastOrDefault(c => c.Phase == "confirm");
                if (rec == null || s.Final == null || s.KeptCurrent || rec.Baseline.Hash != s.Final.Hash) return null;
                var c = rec.Candidates.FirstOrDefault(x => x.Config.IsCurrent && Usable(x)) ?? rec.Candidates.FirstOrDefault(x => x.Config.IsStock && Usable(x));
                return c == null ? null : From(s, rec, c, c.Config.IsCurrent ? "Your settings before" : "Northwood's stock settings", "Tuned settings");
            }
            case "bench":
            {
                var rec = s.Comparisons.LastOrDefault(c => c.Phase == "bench");
                if (rec == null || rec.Candidates.Count == 0 || !Usable(rec.Candidates[0])) return null;
                bool game = TuneSummary.IsSettingsTest(s);
                return From(s, rec, rec.Candidates[0], game ? "A: your settings" : "A: " + rec.Baseline.ShortName, game ? "B: the changed settings" : "B: " + rec.Candidates[0].Config.ShortName);
            }
            case "apitest":
            {
                var rec = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
                var win = rec?.Winner is { } w ? rec.Candidates.FirstOrDefault(c => c.Config.Hash == w.Hash && Usable(c)) : null;
                if (win != null) return From(s, rec!, win, rec!.Baseline.Api.DisplayName(), win.Config.Api.DisplayName());
                // DirectX 11 stays, in borderless full screen: what that gained is the result.
                var screen = rec is { Baseline.Borderless: true } ? s.Comparisons.LastOrDefault(c => c.Phase == Tuner.ScreenPhase) : null;
                return screen?.Winner is { Borderless: true } && Usable(screen.Candidates[0])
                    ? From(s, screen, screen.Candidates[0], "Exclusive full screen", "Borderless full screen") : null;
            }
            default:
                return null;
        }
    }

    private static bool Usable(CandidateResult c) => c.FailReason == null && c.Rounds.Count > 0;

    private static ResultNumbers From(TuneState s, ComparisonRecord rec, CandidateResult c, string before, string after)
    {
        // Inverted (the final check): the candidate is what the baseline, the tuned config, replaces.
        bool inv = c.DecisionIsInverted;
        double After(Func<RoundDelta, double> candidate, Func<RoundDelta, double> baseline) => c.Rounds.Average(inv ? baseline : candidate);
        MetricPair Pair(string name, double value, double pct, double? margin) => new(name, value / (1 + pct / 100), value, pct, margin);
        var d = c.Decision;
        var baseCourse = Course(s, rec, rec.Baseline.Hash);
        var candCourse = Course(s, rec, c.Config.Hash);
        return new ResultNumbers(before, after,
            Pair("Average FPS", After(r => r.AvgFps, r => r.BaseAvgFps), d.MeanAvgPct, c.MarginAvgPct),
            Pair("1% lows", After(r => r.Low1Fps, r => r.BaseLow1Fps), d.MeanLow1Pct, c.MarginLow1Pct),
            Pair("0.1% lows", After(r => r.Low01Fps, r => r.BaseLow01Fps), d.MeanLow01Pct, null),
            c.Rounds.Count, inv ? candCourse : baseCourse, inv ? baseCourse : candCourse);
    }

    /// <summary>
    /// Frames in each second of the benchmark for one config of a comparison: the mean of its valid runs, as long as the
    /// shortest of them (null without at least 20 seconds of one).
    /// </summary>
    public static double[]? Course(TuneState s, ComparisonRecord rec, string hash)
    {
        var runs = rec.RunIndexes.Where(i => i >= 1 && i <= s.Runs.Count).Select(i => s.Runs[i - 1])
                      .Where(r => r.Valid && r.ConfigHash == hash && r.FramesPerSecond is { Length: >= 20 }).Select(r => r.FramesPerSecond!).ToList();
        if (runs.Count == 0) return null;
        int n = runs.Min(r => r.Length);
        return Enumerable.Range(0, n).Select(i => runs.Average(r => (double)r[i])).ToArray();
    }
}

/// <summary>Short names of CPUs and GPUs, as people say them: "Ryzen 5 7600X", "Core i9-13900KS", "RTX 4070 SUPER".</summary>
public static class HardwareNames
{
    public static string Cpu(string name)
    {
        string s = Clean(name);
        s = Regex.Replace(s, @"\s+(CPU\s*)?@.*$", "");                          // "CPU @ 4.00GHz"
        s = Regex.Replace(s, @"\s+(w/|with)\s+.*$", "", RegexOptions.IgnoreCase); // "with Radeon Graphics"
        s = Regex.Replace(s, @"\s+\d+-Core Processor$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+(CPU|Processor)$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(\d+th Gen\s+)?(Intel|AMD)\s+", "", RegexOptions.IgnoreCase);
        return s.Length > 0 ? s : name;
    }

    public static string Gpu(string name)
    {
        string s = Clean(name);
        s = Regex.Replace(s, @"^(NVIDIA\s+)?(GeForce\s+)?", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"^(AMD|Intel)\s+", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+Graphics$", "", RegexOptions.IgnoreCase);
        return s.Length > 0 ? s : name;
    }

    private static string Clean(string s) => Regex.Replace(Regex.Replace(s, @"\((R|TM|C)\)", "", RegexOptions.IgnoreCase), @"\s+", " ").Trim();
}
