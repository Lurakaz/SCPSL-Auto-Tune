using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Core.Report;

/// <summary>One line of "what was tested": the step, what was tried, what came out, and the numbers behind it.</summary>
public sealed record StepRow(string Step, string Tried, string Result, Tone Tone, string Details);

/// <summary>One graphics API in an API comparison, ranked against the fastest.</summary>
public sealed record ApiRank(
    GraphicsApi Api,
    TuneConfig Config,
    bool IsBaseline,
    bool IsPick,
    bool Failed,
    double? AvgFps,
    double? Low1Fps,
    double VsPickPct,
    double VsPickLow1Pct,
    string Verdict,
    Tone Tone);

/// <summary>The outcome of a two-config A/B comparison in plain numbers.</summary>
public sealed record AbResult(
    TuneConfig A,
    TuneConfig B,
    double? AvgA,
    double? AvgB,
    double? Low1A,
    double? Low1B,
    double AvgPct,
    double Low1Pct,
    double Low01Pct,
    IReadOnlyList<RoundDelta> Rounds,
    string Verdict,
    Tone Tone,
    string Sentence,
    double? MarginAvgPct = null,
    double? MarginLow1Pct = null);

/// <summary>Turns a session into short, readable results (used by the console and by the reports).</summary>
public static class TuneSummary
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    /// <summary>"tune", "bench", "apitest" or "affinity" (older sessions have no kind: inferred from their comparisons).</summary>
    public static string KindOf(TuneState s)
    {
        if (s.Kind.Length > 0) return s.Kind;
        if (s.Comparisons.Any(c => c.Phase == "bench")) return "bench";
        if (s.Comparisons.Any(c => c.Phase == "apitest")) return "apitest";
        if (s.AffinityResults.Count > 0 || s.Comparisons.Any(c => c.Phase == "affinity-test")) return "affinity";
        return "tune";
    }

    public static string Title(TuneState s) => KindOf(s) switch
    {
        "bench" => IsSettingsTest(s) ? "game settings test" : "A/B test",
        "apitest" => "graphics API test",
        "affinity" => s.Priority != null ? "CPU affinity and priority test" : "CPU affinity test",
        _ => $"{s.Mode.ToString().ToLowerInvariant()} tune",
    };

    /// <summary>An A/B test of in-game video settings (the game settings test): its B sets registry.txt settings.</summary>
    public static bool IsSettingsTest(TuneState s) =>
        s.Comparisons.Any(c => c.Phase == "bench" && c.Candidates.Any(x => !string.IsNullOrEmpty(x.Config.GameSettings)));

    // ---- CPU clock ------------------------------------------------------------------------------------

    /// <summary>The CPU clock over the session's measured runs, and what it means for the noise.</summary>
    public sealed record ClockInfo(string Text, Tone Tone, double SpreadPct, double Correlation);

    /// <summary>
    /// The CPU's clock during the measured runs (null with fewer than 4 readings, and in older sessions): its range, and
    /// whether the frame rate followed it from run to run, each run against the mean of the runs of the same settings
    /// (settings measured at least 3 times). A clock that moves with the frame rate is a CPU that boosts less when it is
    /// hot or at its power limit; a steady clock rules that out as the source of the noise.
    /// </summary>
    public static ClockInfo? Clock(TuneState s)
    {
        var runs = s.Runs.Where(r => r.Counted && r.Valid && r.Stats is { AvgFps: > 0 } && r.CpuMhz is > 0).ToList();
        if (runs.Count < 4) return null;
        double lo = runs.Min(r => r.CpuMhz!.Value), hi = runs.Max(r => r.CpuMhz!.Value);
        string range = string.Create(Ci, $"{lo / 1000:0.00}-{hi / 1000:0.00} GHz");
        var fps = new List<double>();
        var mhz = new List<double>();
        foreach (var g in runs.GroupBy(r => r.ConfigHash).Where(g => g.Count() >= 3))
        {
            double mf = g.Average(r => r.Stats!.AvgFps), mc = g.Average(r => r.CpuMhz!.Value);
            foreach (var r in g)
            {
                fps.Add(r.Stats!.AvgFps / mf - 1);
                mhz.Add(r.CpuMhz!.Value / mc - 1);
            }
        }
        if (mhz.Count < 6) return new ClockInfo($"the CPU ran at {range} during the measurements", Tone.Info, 0, 0);
        double spread = Math.Sqrt(mhz.Sum(x => x * x) / mhz.Count) * 100;
        double corr = Correlation(fps, mhz);
        // 1.3 recorded Task Manager's Speed (the average over every core, idle ones too), which also rises with the load.
        bool allCores = s.ToolVersion.StartsWith("1.3.", StringComparison.Ordinal);
        if (spread >= 1.0 && corr >= 0.6)
            return new ClockInfo(allCores
                ? string.Create(Ci, $"the CPU clock (the average over all cores, which also follows the load) varied by about {spread:0.0}% between runs ") +
                  $"of the same settings ({range}), and the frame rate moved with it: the CPU may boost less when it is hot or at its power limit " +
                  "(SCPSL Auto-Tune 1.4 and later measure the clock of the working cores, which tells the two apart)"
                : string.Create(Ci, $"the CPU clock varied by about {spread:0.0}% between runs of the same settings ({range}), and the ") +
                  "frame rate followed it: the CPU boosts less when it is hot or at its power limit, which is much of this PC's run-to-run " +
                  "noise; better cooling (or a fixed clock) makes runs steadier", Tone.Neutral, spread, corr);
        if (spread < 0.5)
            return new ClockInfo($"steady ({range}): the run-to-run noise does not come from it", Tone.Info, spread, corr);
        return new ClockInfo(string.Create(Ci, $"the CPU ran at {range}, about {spread:0.0}% apart between runs of the same settings"), Tone.Info, spread, corr);
    }

    /// <summary>Pearson correlation of two equally long lists (0 when either does not vary).</summary>
    public static double Correlation(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        int n = Math.Min(a.Count, b.Count);
        if (n < 2) return 0;
        double ma = a.Take(n).Average(), mb = b.Take(n).Average();
        double sab = 0, saa = 0, sbb = 0;
        for (int i = 0; i < n; i++)
        {
            sab += (a[i] - ma) * (b[i] - mb);
            saa += (a[i] - ma) * (a[i] - ma);
            sbb += (b[i] - mb) * (b[i] - mb);
        }
        return saa <= 0 || sbb <= 0 ? 0 : sab / Math.Sqrt(saa * sbb);
    }

    // ---- measurement noise ----------------------------------------------------------------------------

    /// <summary>The session's run-to-run noise in words (null for older sessions or without a comparison).</summary>
    public sealed record NoiseInfo(string Value, string Meaning, Tone Tone, double MinGainPct);

    public static NoiseInfo? Noise(TuneState s)
    {
        if (s.NoiseAvgPct is not double a || s.NoiseSamples == 0) return null;
        var est = new NoiseEstimate(a, s.NoiseLow1Pct ?? 0, s.NoiseSamples);
        // A quiet PC lowers the thresholds once earlier comparisons have shown it (their noise is close to the session's).
        var o = new DecisionOptions
        {
            NoiseAvgPct = a, NoiseLow1Pct = s.NoiseLow1Pct, ConfirmMarginalWins = s.NoiseScaled,
            QuietAvgPct = s.Comparisons.Any(c => c.QuietAvgPct != null) ? a : null,
        };
        double minGain = o.MinGainPct * o.AvgScale;
        string value = string.Create(Ci, $"runs of the same settings varied by about {a:0.0}%") +
                       (s.NoiseLow1Pct is double l ? string.Create(Ci, $" (1% lows {l:0.0}%)") : "");
        string meaning = est.Level == "low"
            ? string.Create(Ci, $"low: gains from about {minGain:0.0}% up are measured")
            : !s.NoiseScaled
                ? $"{est.Level}: --strict-spec-rule kept the fixed thresholds, so small gains may be noise"
                : string.Create(Ci, $"{est.Level}: gains under about {minGain:0.0}% counted as noise") +
                  (est.Level == "high" ? "; closing background programs makes the results more certain" : "");
        // 1% lows that vary much more than the average (single stutters in some runs) raise the bar for smoother settings.
        if (o.LowScale > 1.5)
            meaning += string.Create(Ci, $"; the 1% lows vary more, so smoother settings count only from about {o.LowsWinPct * o.LowScale:0}% better 1% lows");
        return new NoiseInfo(value, meaning, est.Level == "low" ? Tone.Good : est.Level == "moderate" ? Tone.Neutral : Tone.Bad, minGain);
    }

    /// <summary>
    /// What limited the frame rate in the measured runs (medians over the valid measured runs of one graphics API: the
    /// result's, else the API with the most runs): the game's main thread or the GPU. Null when the load was not
    /// recorded on at least three of those runs. A main thread that is idle for a clear part of every frame while the GPU
    /// is not the limit waits for something: DirectX 11 in exclusive full screen does (see <see cref="ScreenModes"/>).
    /// </summary>
    public static (string Text, Tone Tone)? Bottleneck(TuneState s)
    {
        var measured = s.Runs.Where(r => r.Valid && r.Counted && r.MainThreadCpuPct is > 0 && r.GpuBusyPct is > 0).ToList();
        if (measured.Count == 0) return null;
        var api = s.Final?.Api ?? measured.GroupBy(r => r.Config.Api).OrderByDescending(g => g.Count()).First().Key;
        var runs = measured.Where(r => r.Config.Api == api).ToList();
        // The screen mode of the result: the other one is what it replaced.
        if (runs.Select(r => r.Config.Borderless).Distinct().Count() > 1)
        {
            bool borderless = s.Final?.Borderless ?? false;
            runs = runs.Where(r => r.Config.Borderless == borderless).ToList();
        }
        if (runs.Count < 3) return null;
        double main = Median(runs.Select(r => r.MainThreadCpuPct!.Value));
        double gpu = Median(runs.Select(r => r.GpuBusyPct!.Value));
        // With several APIs measured, say which one this is about (the GPU load differs between them).
        bool several = s.Runs.Where(r => r.Valid && r.Counted).Select(r => r.Config.Api).Distinct().Count() > 1;
        string nums = string.Create(Ci, $"{(several ? api.DisplayName() + ": " : "")}main thread {main:0}% busy, GPU {gpu:0}%");
        double? wait = WaitMs(runs, gpu);
        if (wait is double ms && api == GraphicsApi.DX11 && runs.All(r => r.Screen == ScreenModes.LogExclusive))
            return (string.Create(Ci, $"exclusive full screen: DirectX 11 waited about {ms:0.0} ms in every frame ({nums}). Borderless full screen does not have that wait"), Tone.Neutral);
        if (gpu >= 92)
            return ($"the GPU ({nums}): graphics settings and resolution matter more than these CPU-side settings", Tone.Info);
        if (main >= 90)
            return ($"the CPU ({nums}): what these settings tune", Tone.Info);
        return ($"neither clearly ({nums})", Tone.Info);
    }

    /// <summary>
    /// How long the game's main thread waited in every frame (ms) over some runs of the same kind, or null when it did not
    /// (at least <see cref="NoWaitPct"/>% busy) or the GPU was the limit. DirectX 11 in exclusive full screen: 90 to 92%
    /// busy, 0.7 to 1.0 ms; in borderless full screen, 96% or more.
    /// </summary>
    public static double? WaitMs(IReadOnlyCollection<RunRecord> runs, double gpuPct)
    {
        var idle = runs.Where(r => r.MainThreadCpuPct is > 0 && r.Stats is { AvgFps: > 0 }).Select(r => (100 - r.MainThreadCpuPct!.Value) / 100 * 1000 / r.Stats!.AvgFps).ToList();
        if (idle.Count == 0 || gpuPct >= 80 || Median(runs.Where(r => r.MainThreadCpuPct is > 0).Select(r => r.MainThreadCpuPct!.Value)) >= NoWaitPct) return null;
        return Median(idle);
    }

    /// <summary>A main thread this busy (percent) does not wait for anything worth naming.</summary>
    public const double NoWaitPct = 94;

    /// <summary>
    /// The screen mode step in one line, for the graphics API test ("DirectX 11 in borderless vs exclusive full screen: clearly
    /// faster in the first round..."), or null without one.
    /// </summary>
    public static string? ScreenResult(TuneState s)
        => s.Comparisons.LastOrDefault(c => c.Phase == Tuner.ScreenPhase) is { Candidates.Count: > 0 } rec
            ? $"{rec.Baseline.Api.DisplayName()} in borderless vs exclusive full screen: {ConfigText.Explain(rec, rec.Candidates[0])}" : null;

    /// <summary>
    /// What to know when the result plays in borderless full screen: it uses the refresh rate Windows is set to (exclusive
    /// full screen may have used a higher one), and G-SYNC needs its windowed mode on. Null otherwise.
    /// </summary>
    public static string? BorderlessNote(TuneState s)
    {
        // The graphics API test has no result of its own to apply: the API it picked.
        var pick = s.Final ?? (KindOf(s) == "apitest" && s.Comparisons.LastOrDefault(c => c.Phase == "apitest") is { } rec ? rec.Winner ?? rec.Baseline : null);
        if (pick is not { Borderless: true }) return null;
        return BorderlessNote(s.Profile.Monitor, s.Profile.Gpu.Vendor);
    }

    public static string BorderlessNote(Model.MonitorInfo? monitor, Model.GpuVendor gpu)
    {
        string hz = monitor is not { } m ? "borderless full screen runs at the refresh rate Windows is set to"
            : m.BelowMax ? $"borderless full screen runs at the refresh rate Windows is set to: {m.Hz} Hz now, although your monitor can do {m.MaxHz} Hz. Raise it in {Model.MonitorInfo.Where}"
            : $"borderless full screen runs at the refresh rate Windows is set to ({m.Hz} Hz)";
        return hz + (gpu == Model.GpuVendor.Nvidia ? ". If you use G-SYNC, set it to \"windowed and full screen mode\" in the NVIDIA Control Panel" : "");
    }

    /// <summary>
    /// The runs on Vulkan left out capture layers that Steam starts the game with (<see cref="RunRecord.LayersKeptOut"/>):
    /// whose, why, and what playing on Vulkan needs when it is the result and the game ran on another API. Null without such runs.
    /// </summary>
    public static string? VulkanLayers(TuneState s)
    {
        if (s.Runs.LastOrDefault(r => r.LayersKeptOut is { Count: > 0 }) is not { } run) return null;
        string text = $"the Vulkan runs left out the capture layers of {PlayerLogParser.ProgramNames(run.LayersKeptOut!)}: they load into every Vulkan game, also with the " +
                      $"program closed, and on {PriorRules.Evidence.VulkanLayerCrashPcs} users' PCs SCP:SL crashed in a call that went through such a layer";
        bool result = (s.Final ?? s.Comparisons.LastOrDefault(c => c.Phase == "apitest")?.Winner)?.Api == GraphicsApi.Vulkan && s.GameApi != GraphicsApi.Vulkan;
        if (!result || run.LayersKeptOutBy is not { Count: > 0 } off || off.All(o => s.AppliedChanges.Any(c => c.Contains(o, StringComparison.Ordinal)))) return text;
        return text + $". To play on Vulkan, keep them out too: set the environment variable{(off.Count == 1 ? "" : "s")} {string.Join(" and ", off)} (Windows: \"Edit environment " +
               "variables for your account\"), then restart Steam";
    }

    /// <summary>
    /// The GPU alone limits the frame rate: busy (nearly) all the time while the game's main thread had time left. On none
    /// of the PCs users tuned: their main threads were 85-100% busy, their GPUs at most 90%.
    /// </summary>
    public static bool GpuLimited(double? gpuBusyPct, double? mainThreadPct) => gpuBusyPct >= 95 && !(mainThreadPct >= 85);

    /// <summary>
    /// The launches where the game crashed or closed by itself, grouped by what Windows or Unity recorded about it:
    /// "3 launches: exit code 0xC0000005, an access violation; Windows logged the crash in nvwgf2umx.dll, NVIDIA's
    /// DirectX 11 driver", with the overlay and capture hooks the crash went through. Most frequent first; empty when there
    /// were none (or the session is older than the records).
    /// </summary>
    public static List<string> Crashes(TuneState s)
    {
        var groups = s.Runs
            .Where(r => r.FailReason != null && (r.ExitCode != null || r.CrashModule != null || r.CrashCode != null))
            .GroupBy(r => (r.ExitCode, r.CrashModule, r.CrashCode, r.CrashSource, r.CrashNote, Through: string.Join(" and ", (r.CrashHooks ?? new()).Select(PlayerLogParser.Possessive))))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Min(r => r.Index));
        var lines = new List<string>();
        foreach (var g in groups)
        {
            var (exit, module, code, source, note, through) = g.Key;
            var crash = module != null || code != null ? new CrashInfo(source ?? "Windows", module, code) : null;
            string details = CrashParsing.Details(exit, crash);
            // Why there is no record, when that is known (Windows Error Reporting turned off).
            if (crash == null) details += (details.Length > 0 ? "; " : "") + (note ?? "no crash record from Windows or Unity");
            if (through.Length > 0) details += $"; the crash went through {through}";
            int n = g.Count();
            lines.Add($"{n} launch{(n == 1 ? "" : "es")} (run {string.Join(", ", g.Select(r => r.Index.ToString(Ci)))}): {details}");
        }
        return lines;
    }

    /// <summary>
    /// The CPU the local benchmark server used in the measured runs, and whether it took CPU time from the game (medians
    /// over the counted runs that recorded the game's, the server's and other programs' CPU use). It did only if the
    /// three together left less than a core idle, or less than twice what the server used. In a real match the server
    /// runs on another machine, so a server that competed for the CPU can favour settings that leave cores free. Null
    /// when fewer than three runs recorded it.
    /// </summary>
    public static (string Text, double Cores, bool Competes)? Server(TuneState s)
    {
        var runs = s.Runs.Where(r => r.Valid && r.Counted && r.ServerCores is double && r.ProcessCpuCores is double && r.BackgroundCores is double).ToList();
        if (runs.Count < 3) return null;
        double server = Median(runs.Select(r => r.ServerCores!.Value));
        double game = Median(runs.Select(r => r.ProcessCpuCores!.Value));
        double other = Median(runs.Select(r => r.BackgroundCores!.Value));
        int cores = Math.Max(1, s.Profile.Cpu.PhysicalCores);
        double idle = cores - game - server - other;
        bool competes = idle < Math.Max(1.0, 2 * server);
        // These are averages over the measurement: with less than a core idle the server competed with the game; with more
        // (but less than twice the server's share) it may have at busy moments, which an average cannot tell (an i7-8086K
        // with 2.1 of 6 cores idle was told "took CPU time from the game" in 1.4).
        string effect = !competes ? ": the server did not slow the game down"
            : idle < 1.0 ? ": the server slowed the game down (in real matches it runs elsewhere)"
            : ": at busy moments the server may have slowed the game down (in real matches it runs elsewhere)";
        string text = string.Create(Ci, $"the benchmark's local server used {server:0.0} CPU cores, the game {game:0.0}, other programs {other:0.0}; " +
                                        $"{Math.Max(0, idle):0.0} of the {cores} cores stayed idle") + effect;
        return (text, server, competes);
    }

    /// <summary>
    /// How long the session took and how many launches it needed: "1 h 52 min: 48 launches, 45 counted, 1 measured
    /// again". Pauses (a stop and a resume, a PC left asleep) of more than 10 minutes between two runs are left out.
    /// Null when the runs did not record their times.
    /// </summary>
    public static string? Duration(TuneState s)
    {
        var runs = s.Runs.Where(r => r.StartUtc != default && r.EndUtc > r.StartUtc).OrderBy(r => r.StartUtc).ToList();
        if (runs.Count == 0) return null;
        var pause = TimeSpan.FromMinutes(10);
        // Before the first run: finding the game, the shader warm-up (up to about 8 minutes).
        var before = s.CreatedUtc != default ? runs[0].StartUtc - s.CreatedUtc : TimeSpan.Zero;
        var active = before > TimeSpan.Zero && before < TimeSpan.FromMinutes(20) ? before : TimeSpan.Zero;
        for (int i = 0; i < runs.Count; i++)
        {
            active += runs[i].EndUtc - runs[i].StartUtc;
            if (i + 1 < runs.Count && runs[i + 1].StartUtc - runs[i].EndUtc is var gap && gap > TimeSpan.Zero)
                active += gap < pause ? gap : TimeSpan.Zero;
        }
        string time = active.TotalHours >= 1 ? $"{(int)active.TotalHours} h {active.Minutes} min" : $"{Math.Max(1, (int)Math.Round(active.TotalMinutes))} min";
        int counted = s.Runs.Count(r => r.Counted);
        int again = s.Runs.Count(r => !r.Counted && r.Role is "baseline" or "candidate");
        int warmups = s.Runs.Count(r => r.Role == "throwaway");
        // Launches without these settings after a setting failed to start, to tell the PC from the setting.
        int control = s.Runs.Count - counted - again - warmups;
        var parts = new List<string> { $"{counted} counted" };
        if (warmups > 0) parts.Add($"{warmups} warm-up{(warmups == 1 ? "" : "s")}");
        if (control > 0) parts.Add($"{control} start check{(control == 1 ? "" : "s")}");
        if (again > 0) parts.Add($"{again} not counted (failed or disturbed)");
        return $"{time}: {s.Runs.Count} launches, " + string.Join(", ", parts);
    }

    /// <summary>
    /// A change line of <see cref="TuneState.AppliedChanges"/> as reports show it. Sessions from 1.4 and earlier said
    /// "measured" about the game settings' gains, which were never measured in the tune, and
    /// listed a graphics API that did not change as "1 -> 1": shown the way 1.5 writes them.
    /// </summary>
    public static string ChangeLine(string line)
    {
        line = line.Replace("(measured +10% FPS, +7% lows)", $"({GameSettingsKeys.AnimationQualityGain}; not measured in the tune)", StringComparison.Ordinal)
                   .Replace("(measured +4.6% FPS; hotkeys keep working)", $"({GameSettingsKeys.HotkeyIconsGain}, not measured in the tune; hotkeys keep working)",
                       StringComparison.Ordinal);
        var same = System.Text.RegularExpressions.Regex.Match(line, @"^registry\.txt graphics API: (\d+) -> (\d+) \((.+)\)$");
        if (same.Success && same.Groups[1].Value == same.Groups[2].Value)
            return $"registry.txt graphics API: {same.Groups[2].Value} ({same.Groups[3].Value}, as before)";
        return line;
    }

    /// <summary>
    /// Another program kept setting the game's priority, so the session's runs left it to that program (see
    /// RunRecord.PriorityLeft): what it set, who may have, and what that means for the result. Null when not.
    /// </summary>
    public static string? PriorityLeft(TuneState s)
    {
        var first = s.Runs.FirstOrDefault(r => r.PriorityLeft != null);
        if (first == null) return null;
        string by = first.PriorityBy is { Length: > 0 } b ? $" ({b})" : "";
        return $"another program kept setting the game's priority ({first.PriorityLeft}){by}, so from run {first.Index} on the runs left it as " +
               "that program sets it: they measured the game the way it runs when you play with that program on, and the high priority check was left out";
    }

    /// <summary>
    /// What the game's own frame-rate limits do to the result when you play, since the runs measured without them: "VSync
    /// is on in your game...". Null without a limit, and for sessions before 1.9.
    /// </summary>
    public static string? InPlay(TuneState s)
    {
        if (s.Profile.Game?.Limits is not { Any: true } limits) return null;
        string stop = limits.VSync
            ? s.Profile.Monitor is { } m ? $", which stops your FPS at your monitor's {m.Hz} Hz" : ", which stops your FPS at your monitor's refresh rate"
            : "";
        bool both = limits is { VSync: true, Fps: not null };
        return $"your game has {limits.Words} on{(both ? "" : stop)}. The runs measured without {(both ? "them" : "it")}: when you play, the gain " +
               "shows while your FPS is below that limit";
    }

    /// <summary>
    /// The runs were held at a frame-rate limit, in words, or null. Since 1.9 a run says so itself and only counts with
    /// --ignore-cap; in a session from before that, the runs' frames in each second tell: without a limit about 7% of a
    /// run's seconds share its top frame rate (at most 9% in the median of any tune users sent in), in the one tune
    /// measured with VSync on 53% did.
    /// </summary>
    public static string? Held(TuneState s)
    {
        var counted = s.Runs.Where(r => r.Counted).ToList();
        var held = counted.Where(r => r.CapFps != null).ToList();
        if (held.Count > 0)
            return string.Create(Ci, $"{held.Count} of {counted.Count} counted runs were held at a limit of about {Median(held.Select(r => r.CapFps!.Value)):0} FPS " +
                                     $"outside the game (--ignore-cap): gains look smaller than they are");
        if (s.MeasureSec > 0) return null;
        var tops = counted.Where(r => r.FramesPerSecond is { Length: >= 30 } && !(r.GpuBusyPct >= Metrics.FrameMath.GpuIsTheLimitPct)).Select(r => TopRate(r.FramesPerSecond!)).ToList();
        if (tops.Count < 3 || Median(tops.Select(t => t.Share)) < 0.25) return null;
        return string.Create(Ci, $"the game was held at about {Median(tops.Select(t => t.Fps)):0} FPS during this session, by VSync or a frame limit, which hides what settings " +
                                 $"gain. Its result can't be trusted: run it again (since version 1.9 the runs switch the game's own limits off)");
    }

    /// <summary>A run's top frame rate (its third-highest second: one or two odd ones say nothing) and the share of its seconds at that rate.</summary>
    private static (double Fps, double Share) TopRate(int[] framesPerSecond)
    {
        double top = framesPerSecond.OrderByDescending(x => x).ElementAt(2), tolerance = Math.Max(1, top * 0.0125);
        return (top, framesPerSecond.Count(f => Math.Abs(f - top) <= tolerance) / (double)framesPerSecond.Length);
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
    }

    // ---- headline -----------------------------------------------------------------------------------

    /// <summary>The one-sentence result of the session.</summary>
    public static (string Text, Tone Tone) Headline(TuneState s)
    {
        string kind = KindOf(s);
        if (kind == "bench")
        {
            var ab = Ab(s);
            if (ab != null) return (ab.Sentence, ab.Tone);
        }
        else if (kind == "apitest")
        {
            var rec = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
            if (rec != null) return ApiHeadline(s, rec);
        }
        else if (kind == "affinity")
        {
            if (AffinityHeadline(s) is { } h) return h;
        }
        else if (s.Final != null)
        {
            // Your boot.config had settings of its own: the gain over those is what changes now (1.6 and later).
            if (s.KeptCurrent)
                return ("your settings stay: the tuned config was not clearly faster than them" +
                        (s.FinalVsCurrentPct is double kc ? $" ({Pct(kc)} average FPS vs them)" : ""), Tone.Neutral);
            if (s.StockReplacesYours)
                return ("Northwood's stock config measured fastest: it replaces your settings before the tune", Tone.Neutral);
            // With a screen mode or game settings of its own the gain is over all of stock, not over its boot.config alone.
            string stockWords = ConfigText.StockWords(s.Final);
            if (s.FinalVsCurrentPct is double vc)
            {
                string lows = s.FinalVsCurrentLow1Pct is double l ? $" and {Pct(l)} 1% lows" : "";
                string stock = s.FinalVsStockPct is double vs0 ? $" ({Pct(vs0)} vs {stockWords})" : "";
                return ($"{Pct(vc)} average FPS{lows} vs your settings before the tune{stock}", vc >= 1.5 ? Tone.Good : Tone.Neutral);
            }
            if (s.FinalVsStockPct is double vs)
            {
                string lows = s.FinalVsStockLow1Pct is double l ? $" and {Pct(l)} 1% lows" : "";
                return ($"{Pct(vs)} average FPS{lows} vs {stockWords}", vs >= 1.5 ? Tone.Good : Tone.Neutral);
            }
            if (s.Final.IsStock) return ("Northwood's stock config measured best on this PC: nothing to change", Tone.Neutral);
            return ("the tuned config did not clearly beat Northwood's stock config; the rule-based config is kept", Tone.Neutral);
        }
        if (s.Aborted) return ($"stopped: {s.AbortReason}", Tone.Bad);
        // Only tunes can be resumed; a test stopped with Ctrl+C is run again from the start.
        return kind == "tune" ? ("not finished - resume with: scpsl-auto-tune tune --resume", Tone.Info) : ("stopped before it finished", Tone.Info);
    }

    // ---- what was tested (tunes) ---------------------------------------------------------------------

    public static List<StepRow> Steps(TuneState s)
    {
        var rows = new List<StepRow>();
        // The final check kept the rule-based or Northwood's stock config instead of the tuned one: what the search
        // changed is then not in the result (unless the kept config has the same value).
        var confirm = s.Comparisons.LastOrDefault(c => c.Phase == "confirm");
        var keptInstead = confirm?.Winner is { } w && w.Hash != confirm.Baseline.Hash ? w : null;

        // In the order they are measured.
        AddSearchRow(rows, s, keptInstead, "Screen mode", new[] { Tuner.ScreenPhase }, ConfigText.ScreenWords, c => ScreenModes.Words(c.Borderless ? ScreenMode.Borderless : ScreenMode.Exclusive, brief: true), lows: true);
        if (GameSettingsRow(s, keptInstead) is { } game) rows.Add(game);
        var api = s.Comparisons.LastOrDefault(c => c.Phase == "api");
        if (api != null) rows.Add(ApiRow(s, api));
        else if (s.PriorReasons.Count > 0)
            rows.Add(new StepRow("Graphics API", "not compared", s.Prior.Api.DisplayName(),
                Tone.Info, s.ApiChoice != ApiChoice.Auto ? "chosen at the start"
                    : s.Mode == TuneMode.Full ? "the game's API when the tune started" : "picked when the tune started"));

        AddSearchRow(rows, s, keptInstead, "Job workers", new[] { "workers", "workers-screen", "workers-recheck" }, c => c.Workers.ToString(Ci), c => $"{c.Workers}");
        AddSearchRow(rows, s, keptInstead, "Threading mode", new[] { "mode", "mode-screen" }, ModeValue, c => $"mode {ModeValue(c)}", lows: true);
        AddSearchRow(rows, s, keptInstead, "Graphics-jobs sync", new[] { "sync" }, SyncValue, SyncValue);
        AddSearchRow(rows, s, keptInstead, "Background workers", new[] { "bg-screen", "bg" }, c => c.BackgroundWorkers.ToString(Ci), c => $"{c.BackgroundWorkers}");
        AddSearchRow(rows, s, keptInstead, "Worker spin wait", new[] { "spin-screen", "spin" }, c => ConfigText.SpinWords(c.SpinTimeNs), c => ConfigText.SpinWords(c.SpinTimeNs));

        // The checks a tune leaves out (only --extras all runs them, 1.7): one row for all of them.
        var leftOut = s.ExtraResults.Where(r => r.LeftOut && r.Outcome == ExtraOutcome.Skipped).ToList();
        foreach (var r in s.ExtraResults.Where(r => leftOut.Count < 2 || !leftOut.Contains(r)))
            rows.Add(ExtraRow(r, keptInstead));
        if (leftOut.Count >= 2)
        {
            var titles = leftOut.Select(r => r.Title).ToList();
            string list = string.Join(", ", titles.Take(titles.Count - 1)) + " and " + titles[^1];
            rows.Add(new StepRow("Fine-tuning", "-", "not tested", Tone.Info,
                char.ToUpperInvariant(list[0]) + list[1..] + ": none was ever faster in the tunes users sent in. --extras all measures them."));
        }
        var check = s.Comparisons.LastOrDefault(c => c.Phase == "extras-check");
        if (check != null && check.Candidates.Count > 0)
        {
            var d = check.Candidates[0].Decision;
            bool kept = check.Winner != null && check.Winner.Hash == check.Baseline.Hash;
            string nums = $"{Pct(d.MeanAvgPct)} avg, {Pct(d.MeanLow1Pct)} 1% lows together";
            rows.Add(kept && keptInstead != null
                ? new StepRow("Fine-tuning together", "the adopted settings vs without", "kept, then not in the result", Tone.Neutral,
                    $"the final check kept {KeptWords(keptInstead)}; {nums}")
                : new StepRow("Fine-tuning together", "the adopted settings vs without",
                    kept ? "kept" : "dropped", kept ? Tone.Good : Tone.Neutral, nums));
        }

        if (confirm != null)
        {
            var parts = new List<string>();
            foreach (var c in confirm.Candidates)
            {
                string who = c.Config.IsStock ? "Against stock" : c.Config.IsCurrent ? "Against your settings" : "Against the rule-based config";
                parts.Add(c.FailReason != null ? $"{who}: failed" : $"{who}: {Pct(c.Decision.MeanAvgPct)} avg, {Pct(c.Decision.MeanLow1Pct)} 1% lows");
            }
            bool tunedStays = s.Final != null && confirm.Baseline.Hash == s.Final.Hash;
            string result = s.KeptCurrent ? "your settings kept"
                : tunedStays ? "tuned config wins"
                : s.StockReplacesYours ? "stock fastest"
                : s.Final?.IsStock == true ? "stock kept" : "rule-based config kept";
            rows.Add(new StepRow("Final check", string.Join(", ", confirm.Candidates.Select(c => c.Config.IsStock ? "Northwood stock"
                    : c.Config.IsCurrent ? "your settings before the tune" : "rule-based config")),
                result, tunedStays && !s.KeptCurrent ? Tone.Good : Tone.Neutral, string.Join("; ", parts)));
        }
        if (s.Affinity is { } affinity) rows.Add(AffinityRow(s, affinity));
        if (s.Priority is { } priority) rows.Add(PriorityRow(s, priority));
        return rows;
    }

    /// <summary>The high priority check: the result at normal vs at high priority (informational).</summary>
    private static StepRow PriorityRow(TuneState s, AffinityResult p)
    {
        var nums = new List<string>();
        if (p.ScreenAvgPct is double sa) nums.Add($"quick check {Pct(sa)} avg, {Pct(p.ScreenLow1Pct ?? 0)} 1% lows");
        if (p.ConfirmAvgPct is double ca)
            nums.Add($"full comparison {Pct(ca)} avg, {Pct(p.ConfirmLow1Pct ?? 0)} 1% lows" + (p.ConfirmLow01Pct is double l01 ? $", {Pct(l01)} 0.1% lows" : ""));
        var (result, tone) = p.Outcome switch
        {
            AffinityOutcome.Faster => ("faster at high priority (Game priority)", Tone.Good),
            AffinityOutcome.NotConfirmed => ("normal (not confirmed)", Tone.Neutral),
            AffinityOutcome.NoGain => ("normal (no gain)", Tone.Neutral),
            AffinityOutcome.Slower => ("normal (slower at high)", Tone.Neutral),
            AffinityOutcome.Failed => ("normal (could not be measured at high)", Tone.Bad),
            AffinityOutcome.NotMeasured => ("not measured", Tone.Neutral),
            AffinityOutcome.Skipped => ("not tested", Tone.Info),
            _ => ("not run", Tone.Info),
        };
        var (full, cand) = AffinityComparison(s, "priority", p.ConfigHash);
        string reason = full != null && cand is { FailReason: null } ? ConfigText.Reason(full, cand) : "";
        string details = p.Outcome switch
        {
            AffinityOutcome.Faster => string.Join("; ", nums) + ". Game priority (menu 8) sets it when you play",
            AffinityOutcome.Failed or AffinityOutcome.NotMeasured or AffinityOutcome.Skipped or AffinityOutcome.Pending => p.Note,
            _ when nums.Count == 0 => p.Note,
            _ => (reason.Length > 0 ? reason + ": " : "") + string.Join("; ", nums),
        };
        if (p.Outcome != AffinityOutcome.Faster && cand != null && SmootherHint(cand))
            details += $". The 1% and 0.1% lows were better in every round ({Pct(cand.Decision.MeanLow01Pct)} 0.1% lows): fewer stutters, " +
                       "perhaps; the CPU affinity and priority test (menu 5) measures it with more rounds";
        return new StepRow("High priority", "normal vs high priority", result, tone, details);
    }

    /// <summary>"Northwood's stock config", "your settings" or "the rule-based config": what the final check kept instead of the tuned config.</summary>
    private static string KeptWords(TuneConfig kept) => kept.IsStock ? "Northwood's stock config" : kept.IsCurrent ? "your settings" : "the rule-based config";

    /// <summary>The CPU affinity check: the result on every CPU vs the game kept on some (informational).</summary>
    private static StepRow AffinityRow(TuneState s, AffinityResult a)
    {
        string tried = a.Kind.Length == 0 ? "-" : $"{a.Title} (CPUs {a.Cpus})";
        var nums = new List<string>();
        if (a.ScreenAvgPct is double sa) nums.Add($"quick check {Pct(sa)} avg, {Pct(a.ScreenLow1Pct ?? 0)} 1% lows");
        if (a.ConfirmAvgPct is double ca)
            nums.Add($"full comparison {Pct(ca)} avg, {Pct(a.ConfirmLow1Pct ?? 0)} 1% lows" + (a.ConfirmLow01Pct is double l01 ? $", {Pct(l01)} 0.1% lows" : ""));
        var (result, tone) = a.Outcome switch
        {
            AffinityOutcome.Faster => ("faster on those CPUs (Steam launch option)", Tone.Good),
            AffinityOutcome.NotConfirmed => ("every CPU (not confirmed)", Tone.Neutral),
            AffinityOutcome.NoGain => ("every CPU (no gain)", Tone.Neutral),
            AffinityOutcome.Slower => ("every CPU (slower on those)", Tone.Neutral),
            AffinityOutcome.Failed => ("every CPU (could not be measured on those)", Tone.Bad),
            AffinityOutcome.NotMeasured => ("not measured", Tone.Neutral),
            AffinityOutcome.Skipped => ("not tested", Tone.Info),
            _ => ("not run", Tone.Info),
        };
        // The full comparison's reason in words ("within run-to-run noise"), and whether it looked smoother anyway.
        var (full, cand) = AffinityComparison(s, "affinity", a.ConfigHash);
        string reason = full != null && cand is { FailReason: null } ? ConfigText.Reason(full, cand) : "";
        string details = a.Outcome switch
        {
            AffinityOutcome.Faster => string.Join("; ", nums) + ". Steam launch option: " + a.LaunchOption,
            AffinityOutcome.Failed or AffinityOutcome.NotMeasured or AffinityOutcome.Skipped or AffinityOutcome.Pending => a.Note,
            _ when nums.Count == 0 => a.Note,
            _ => (reason.Length > 0 ? reason + ": " : "") + string.Join("; ", nums),
        };
        if (a.Outcome != AffinityOutcome.Faster && cand != null && SmootherHint(cand))
            details += $". The 1% and 0.1% lows were better in every round ({Pct(cand.Decision.MeanLow01Pct)} 0.1% lows): fewer stutters, " +
                       "perhaps; the CPU affinity and priority test (menu 5) measures it with more rounds";
        return new StepRow("CPU affinity", tried, result, tone, details);
    }

    /// <summary>The comparison of <paramref name="phase"/> that measured the config with hash <paramref name="hash"/>, and its result.</summary>
    private static (ComparisonRecord? Rec, CandidateResult? Cand) AffinityComparison(TuneState s, string phase, string hash)
    {
        foreach (var rec in Enumerable.Reverse(s.Comparisons))
        {
            if (rec.Phase != phase) continue;
            var cand = rec.Candidates.FirstOrDefault(c => c.Config.Hash == hash);
            if (cand != null) return (rec, cand);
        }
        return (null, null);
    }

    /// <summary>
    /// A set of CPUs that was not clearly faster but smoother in every round: the 1% and the 0.1% lows better in each
    /// one (the 0.1% lows by 10% or more on average) at an average no more than 1% lower. A hint, not a verdict: the
    /// 0.1% lows rest on a few dozen frames per run.
    /// </summary>
    public static bool SmootherHint(CandidateResult c)
        => c.FailReason == null && c.Decision.Verdict != Verdict.Win && c.Rounds.Count >= 2 &&
           c.Rounds.All(r => r.DLow1Pct > 0 && r.DLow01Pct > 0) && c.Decision.MeanLow01Pct >= 10 && c.Decision.MeanAvgPct >= -1.0;

    // ---- CPU affinity test ------------------------------------------------------------------------------

    /// <summary>One set of CPUs of the CPU affinity test, with its verdict and its frame rates.</summary>
    public sealed record AffinityTestRow(AffinityResult Result, string Verdict, Tone Tone, string Reason, bool Smoother,
        double? AvgFps, double? Low1Fps, double? HitchesPerRun);

    /// <summary>
    /// The frame rates on every CPU in the CPU affinity test (the baseline): avg, 1% low, and frames over 50 ms per run;
    /// and the settings it ran with, in words.
    /// </summary>
    public sealed record AffinityBaseline(double? AvgFps, double? Low1Fps, double? HitchesPerRun, string Config);

    /// <summary>The (first) comparison of a CPU affinity test (null before it finished).</summary>
    public static ComparisonRecord? AffinityTestComparison(TuneState s) => s.Comparisons.LastOrDefault(c => c.Phase == "affinity-test");

    /// <summary>The second comparison of a CPU affinity test, of the sets that won the first one (null when none did).</summary>
    public static ComparisonRecord? AffinityConfirmComparison(TuneState s) => s.Comparisons.LastOrDefault(c => c.Phase == "affinity-confirm");

    /// <summary>The CPU affinity test's sets in the order they were measured, each with what it found.</summary>
    public static List<AffinityTestRow> AffinityTest(TuneState s)
    {
        var rec = AffinityTestComparison(s);
        var again = AffinityConfirmComparison(s);
        var recs = new[] { rec, again }.OfType<ComparisonRecord>().ToList();
        var rows = new List<AffinityTestRow>();
        foreach (var a in s.AffinityResults)
        {
            var c1 = rec?.Candidates.FirstOrDefault(c => c.Config.Hash == a.ConfigHash);
            var c2 = again?.Candidates.FirstOrDefault(c => c.Config.Hash == a.ConfigHash);
            var (verdict, tone) = a.Outcome switch
            {
                AffinityOutcome.Faster when a.Best => ("FASTEST", Tone.Good),
                AffinityOutcome.Faster => ("FASTER", Tone.Good),
                AffinityOutcome.NotConfirmed => ("NOT CONFIRMED", Tone.Neutral),
                AffinityOutcome.Slower => ("SLOWER", Tone.Bad),
                AffinityOutcome.NoGain => ("NO CLEAR DIFFERENCE", Tone.Neutral),
                AffinityOutcome.Failed => ("FAILED", Tone.Bad),
                AffinityOutcome.NotMeasured => ("NOT MEASURED", Tone.Neutral),
                _ => ("NOT RUN", Tone.Info),
            };
            bool first = rec != null && c1 is { FailReason: null };
            bool second = again != null && c2 is { FailReason: null };
            string reason = a.Outcome switch
            {
                // A smaller set and its job workers on every CPU: what the CPUs themselves added (the attribution's note).
                AffinityOutcome.NoGain or AffinityOutcome.Slower when a.Kind is CpuAffinity.KindCompact or CpuAffinity.KindWorkers && a.Note.Length > 0 => a.Note,
                AffinityOutcome.Faster when a.Kind == CpuAffinity.KindCompact && a.Note.Length > 0 => a.Note,
                AffinityOutcome.Faster when first && second => $"faster in both comparisons (the second one: {ConfigText.Reason(again!, c2!)})",
                AffinityOutcome.NotConfirmed when first && second => $"faster in the first comparison, but not in a second one on fresh runs ({ConfigText.Reason(again!, c2!)})",
                AffinityOutcome.Slower or AffinityOutcome.NoGain when first => ConfigText.Reason(rec!, c1!),
                _ => a.Note,
            };
            bool smoother = a.Outcome is AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed && first && SmootherHint(c1!);
            var (avg, low1, hitches) = Fps(s, recs, a.ConfigHash);
            rows.Add(new AffinityTestRow(a, verdict, tone, reason, smoother, avg, low1, hitches));
        }
        return rows;
    }

    /// <summary>The high priority comparison of a CPU affinity and priority test (null when it did not run).</summary>
    public static ComparisonRecord? PriorityTestComparison(TuneState s) => s.Comparisons.LastOrDefault(c => c.Phase == "priority-test");

    /// <summary>The test's high priority comparison as a row like the sets' (null when the test did not measure it).</summary>
    public static AffinityTestRow? PriorityTest(TuneState s)
    {
        if (s.Priority is not { } p || KindOf(s) != "affinity") return null;
        var rec = PriorityTestComparison(s);
        var c = rec?.Candidates.FirstOrDefault(x => x.Config.Hash == p.ConfigHash);
        var (verdict, tone) = p.Outcome switch
        {
            AffinityOutcome.Faster => ("FASTER", Tone.Good),
            AffinityOutcome.Slower => ("SLOWER", Tone.Bad),
            AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed => ("NO CLEAR DIFFERENCE", Tone.Neutral),
            AffinityOutcome.Failed => ("FAILED", Tone.Bad),
            AffinityOutcome.NotMeasured => ("NOT MEASURED", Tone.Neutral),
            _ => ("NOT RUN", Tone.Info),
        };
        bool measured = rec != null && c is { FailReason: null };
        string reason = measured && p.Outcome is AffinityOutcome.Faster or AffinityOutcome.Slower or AffinityOutcome.NoGain
            ? ConfigText.Reason(rec!, c!) : p.Note;
        bool smoother = p.Outcome == AffinityOutcome.NoGain && measured && SmootherHint(c!);
        var (avg, low1, hitches) = rec == null ? (null, null, null) : Fps(s, new[] { rec }, p.ConfigHash);
        return new AffinityTestRow(p, verdict, tone, reason, smoother, avg, low1, hitches);
    }

    /// <summary>The frame rates on every CPU in the CPU affinity test, or null before it finished.</summary>
    public static AffinityBaseline? AffinityTestBaseline(TuneState s)
    {
        var rec = AffinityTestComparison(s);
        if (rec == null) return null;
        var recs = new[] { rec, AffinityConfirmComparison(s) }.OfType<ComparisonRecord>().ToList();
        var (avg, low1, hitches) = Fps(s, recs, rec.Baseline.Hash);
        return new AffinityBaseline(avg, low1, hitches, ConfigText.Describe(rec.Baseline));
    }

    /// <summary>A set's name in a few words, for a table: "V-Cache CCD", "P-cores", "all but 1st core", "1 thread per core".</summary>
    public static string ShortTitle(AffinityResult a) => a.Kind switch
    {
        GamePriority.KindPriority => "high priority",
        CpuAffinity.KindCcd => a.Title.Contains("V-Cache", StringComparison.Ordinal) ? "V-Cache CCD"
            : a.Title.Contains("larger L3", StringComparison.Ordinal) ? "larger-L3 cores" : a.Title.Replace("the ", ""),
        CpuAffinity.KindPCores => a.Title.Contains("full-size", StringComparison.Ordinal) ? "full-size cores" : "P-cores",
        CpuAffinity.KindReserve => "all but 1st core",
        CpuAffinity.KindReserveTwo => "all but 2 cores",
        CpuAffinity.KindOnePerCore => "1 thread per core",
        CpuAffinity.KindCompact or CpuAffinity.KindWorkers => a.Title.Replace("only ", "", StringComparison.Ordinal)
                                                                     .Replace(" with ", ", ", StringComparison.Ordinal)
                                                                     .Replace(" job workers", " workers", StringComparison.Ordinal),
        _ => a.Title,
    };

    /// <summary>"every core but the first (CPUs 2-15)", or "CPUs 2-15" for a set someone named.</summary>
    public static string SetWords(AffinityResult a) => a.Kind is CpuAffinity.KindCustom or CpuAffinity.KindWorkers ? a.Title : $"{a.Title} (CPUs {a.Cpus})";

    /// <summary>The test's result in one sentence (null when nothing was measured).</summary>
    private static (string, Tone)? AffinityHeadline(TuneState s)
    {
        if (s.Aborted && !s.Finished) return null;   // stopped: the headline says so, the rows show what was measured
        var cpus = CpuSetsHeadline(s);
        var prio = PriorityTest(s);
        if (prio == null || prio.Result.Outcome is AffinityOutcome.Pending or AffinityOutcome.Skipped) return cpus;
        var p = prio.Result;
        if (p.Outcome == AffinityOutcome.Faster)
        {
            string fast = $"{Pct(p.ConfirmAvgPct ?? 0)} average FPS, {Pct(p.ConfirmLow1Pct ?? 0)} 1% lows";
            if (cpus is { Item2: Tone.Good } good) return (good.Item1 + $"; at high priority {fast}", Tone.Good);
            return ($"the game is faster at high priority: {fast}; no set of CPUs was clearly faster", Tone.Good);
        }
        string prioText = p.Outcome switch
        {
            AffinityOutcome.Slower => "slower at high priority",
            AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed => "no clear difference at high priority",
            _ => "high priority not measured",
        };
        if (cpus == null) return (p.Outcome is AffinityOutcome.Failed or AffinityOutcome.NotMeasured ? p.Note : "the game is " + prioText, Tone.Neutral);
        return (cpus.Value.Item1 + "; " + prioText, cpus.Value.Item2);
    }

    /// <summary>The CPU sets' result in one sentence (null when no set was measured).</summary>
    private static (string, Tone)? CpuSetsHeadline(TuneState s)
    {
        var rows = AffinityTest(s);
        if (rows.FirstOrDefault(r => r.Result.Best) is { } best)
            return ($"the game is faster kept on {SetWords(best.Result)}: {Pct(best.Result.ConfirmAvgPct ?? 0)} average FPS, " +
                    $"{Pct(best.Result.ConfirmLow1Pct ?? 0)} 1% lows vs every CPU, in two comparisons", Tone.Good);
        // The smaller sets' workers on every CPU are not a set of CPUs: they only tell the CPUs' share apart.
        var measured = rows.Where(r => r.Result.Kind != CpuAffinity.KindWorkers &&
                                       r.Result.Outcome is AffinityOutcome.Slower or AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed).ToList();
        if (measured.Count == 0)
        {
            if (rows.Count > 0 && rows.All(r => r.Result.Outcome is AffinityOutcome.Failed or AffinityOutcome.NotMeasured))
                return (rows.All(r => r.Result.Note == rows[0].Result.Note) ? rows[0].Result.Note : "no set of CPUs could be measured", Tone.Bad);
            return null;
        }
        if (measured.Any(r => r.Smoother))
            return ("no set of CPUs was clearly faster than every CPU; " +
                    string.Join(" and ", measured.Where(r => r.Smoother).Select(r => r.Result.Title)) + " looked smoother, but within this PC's run-to-run noise", Tone.Neutral);
        return (measured.All(r => r.Result.Outcome == AffinityOutcome.Slower)
            ? "the game is slower on every set of CPUs measured: leave it on every CPU"
            : "no set of CPUs was clearly faster than every CPU: the game can stay on every CPU", Tone.Neutral);
    }

    /// <summary>Mean avg FPS, 1% low and frames over 50 ms of a config's valid runs in some comparisons, by its hash.</summary>
    private static (double? Avg, double? Low1, double? Hitches) Fps(TuneState s, IEnumerable<ComparisonRecord> recs, string hash)
    {
        var runs = recs.SelectMany(rec => rec.RunIndexes).Distinct().Where(i => i >= 1 && i <= s.Runs.Count).Select(i => s.Runs[i - 1])
                       .Where(r => r.Valid && r.Stats != null && r.ConfigHash == hash).ToList();
        if (runs.Count == 0) return (null, null, null);
        return (runs.Average(r => r.Stats!.AvgFps), runs.Average(r => r.Stats!.Low1Fps), runs.Average(r => (double)r.Stats!.Over50Ms));
    }

    private static StepRow ApiRow(TuneState s, ComparisonRecord rec)
    {
        var ranks = RankApis(s, rec);
        var pick = ranks.First(r => r.IsPick);
        var others = ranks.Where(r => !r.IsPick).Select(r => r.Failed ? $"{r.Api.DisplayName()} failed" : $"{r.Api.DisplayName()} {Pct(r.VsPickPct)}");
        bool changed = !pick.IsBaseline;
        bool fastest = changed || rec.Candidates.Where(c => c.FailReason == null).All(c => c.Decision.Verdict == Verdict.Loss);
        return new StepRow("Graphics API", string.Join(", ", ranks.Select(r => r.Api.DisplayName())),
            pick.Api.DisplayName() + (pick.Config.Borderless && changed ? " in borderless full screen" : "") + (changed ? $" (fastest; instead of {rec.Baseline.Api.DisplayName()})" : fastest ? " (fastest)" : " (kept)"),
            changed ? Tone.Good : Tone.Neutral,
            others.Any() ? "others vs it: " + string.Join(", ", others) : "");
    }

    /// <summary>The game settings step (<see cref="Tuner.GameSettingsPhase"/>): what each setting gained and which stay; null without one.</summary>
    private static StepRow? GameSettingsRow(TuneState s, TuneConfig? keptInstead)
    {
        if (s.Comparisons.LastOrDefault(c => c.Phase == Tuner.GameSettingsPhase && c.Candidates.Count > 0) is not { } rec) return null;
        GameTweak Of(TuneConfig c) => c.Tweaks & ~rec.Baseline.Tweaks;
        string tried = string.Join(", ", rec.Candidates.Select(c => GameTweaks.Words(Of(c.Config))));
        string details = string.Join("; ", rec.Candidates.Select(c => $"{GameTweaks.Words(Of(c.Config))}: " + (c.FailReason != null
            ? c.EnvironmentFailure ? "not measured (the game kept failing to start, also with other settings)" : "dropped (the game could not run it)"
            : $"{Pct(c.Decision.MeanAvgPct)} avg, {Pct(c.Decision.MeanLow1Pct)} 1% lows")));
        var won = rec.Winner is { } w ? Of(w) : GameTweak.None;
        if (won == GameTweak.None) return new StepRow("Game settings", tried, "yours stay (no clear gain)", Tone.Neutral, details);
        if (keptInstead != null && (keptInstead.Tweaks & won) != won)
            return new StepRow("Game settings", tried, $"{GameTweaks.Words(won)}, not kept", Tone.Neutral, $"not in the result: the final check kept {KeptWords(keptInstead)}; {details}");
        return new StepRow("Game settings", tried, GameTweaks.Words(won), Tone.Good, details);
    }

    /// <summary>"default", "late-update" (after-script-late-update) or another gfx-jobs-sync value.</summary>
    private static string SyncValue(TuneConfig c)
        => c.JobsSync == null ? "default" : c.JobsSync == ManagedKeys.LateUpdateSync ? "late-update" : c.JobsSync;

    /// <summary>"6", or "2 with graphics jobs off" (mode 2 is tested that way).</summary>
    private static string ModeValue(TuneConfig c)
        => c.ThreadingMode.ToString(Ci) + (c.GfxJobs == 0 ? " with graphics jobs off" : "");

    private static void AddSearchRow(List<StepRow> rows, TuneState s, TuneConfig? keptInstead, string step, string[] phases,
        Func<TuneConfig, string> value, Func<TuneConfig, string> label, bool lows = false)
    {
        var recs = s.Comparisons.Where(c => phases.Contains(c.Phase) && c.Candidates.Count > 0).ToList();
        if (recs.Count == 0) return;
        string start = value(recs[0].Baseline);
        var final = recs[^1].Winner ?? recs[^1].Baseline;
        string end = value(final);
        var tried = recs.SelectMany(r => r.Candidates.Select(c => value(c.Config))).Distinct().ToList();
        var details = new List<string>();
        // A quick round that a full comparison of the same settings followed: the full comparison says it.
        var compared = recs.Where(r => !ConfigText.IsScreen(r.Phase)).SelectMany(r => r.Candidates.Select(c => c.Config.Hash)).ToHashSet();
        foreach (var r in recs)
        {
            foreach (var c in r.Candidates)
            {
                if (ConfigText.IsScreen(r.Phase) && c.FailReason == null && compared.Contains(c.Config.Hash)) continue;
                string d = c.FailReason != null
                    ? c.EnvironmentFailure ? "not measured (the game kept failing to start, also with other settings)" : "dropped (the game could not run it)"
                    : lows ? $"{Pct(c.Decision.MeanAvgPct)} avg, {Pct(c.Decision.MeanLow1Pct)} 1% lows"
                    : Pct(c.Decision.MeanAvgPct);
                if (c.FailReason == null && ConfigText.IsScreen(r.Phase)) d += " (quick check)";
                details.Add($"{label(c.Config)} vs {value(r.Baseline)}: {d}");
            }
        }
        bool changed = start != end;
        if (changed && keptInstead != null && (keptInstead.IsStock || value(keptInstead) != end))
        {
            rows.Add(new StepRow(step, string.Join(", ", tried), $"{end} (was {start}), not kept", Tone.Neutral,
                $"not in the result: the final check kept {KeptWords(keptInstead)}; " + string.Join("; ", details)));
            return;
        }
        rows.Add(new StepRow(step, string.Join(", ", tried), changed ? $"{end} (was {start})" : $"{end} (kept)",
            changed ? Tone.Good : Tone.Neutral, string.Join("; ", details)));
    }

    private static StepRow ExtraRow(ExtraResult r, TuneConfig? keptInstead)
    {
        string step = r.Title.Length == 0 ? r.Id : char.ToUpperInvariant(r.Title[0]) + r.Title[1..];
        string tried = r.Candidates.Count == 0 ? "-" : string.Join(", ", r.Candidates.Select(c => ShortValue(c.Token)));
        var nums = new List<string>();
        foreach (var c in r.Candidates)
        {
            if (c.FailReason != null) { nums.Add((c.EnvironmentFailure ? "not measured: " : "failed: ") + c.FailReason); continue; }
            if (c.ScreenAvgPct is double sa) nums.Add($"quick check {Pct(sa)} avg, {Pct(c.ScreenLow1Pct ?? 0)} 1% lows");
            if (c.ConfirmAvgPct is double ca) nums.Add($"full comparison {Pct(ca)} avg, {Pct(c.ConfirmLow1Pct ?? 0)} 1% lows");
        }
        // "off (kept: on was no faster)" where the session recorded the starting value (1.5 and later), else
        // "unchanged (no gain)" as before.
        string others = r.Candidates.Count == 1 ? ShortValue(r.Candidates[0].Token) : "the other values";
        string verb = r.Candidates.Count == 1 ? "was" : "were";
        string Kept(string what, string old) => r.Kept is string k ? $"{k} (kept: {what})" : $"unchanged ({old})";
        var (result, tone) = r.Outcome switch
        {
            ExtraOutcome.Adopted => ($"{ShortValue(r.AdoptedToken ?? "")} (new{(r.Kept is string was ? ", was " + was : "")})", Tone.Good),
            ExtraOutcome.Reverted => (Kept($"{others} dropped in the combined check", "the other value was dropped by the combined check"), Tone.Neutral),
            ExtraOutcome.NoGain => (Kept($"{others} {verb} no faster", "no gain"), Tone.Neutral),
            ExtraOutcome.Slower => (Kept($"{others} {verb} slower", "the other value was slower"), Tone.Neutral),
            ExtraOutcome.NotConfirmed => (Kept($"{others} not confirmed", "not confirmed"), Tone.Neutral),
            ExtraOutcome.Loss => (Kept($"{others} {verb} slower", "the other value was slower"), Tone.Neutral),
            ExtraOutcome.Failed => (Kept($"the game failed with {others}", "the game failed with the other value"), Tone.Bad),
            ExtraOutcome.Skipped => ("not tested", Tone.Info),
            ExtraOutcome.NotMeasured => ("unchanged (not measured: the game kept failing to start)", Tone.Neutral),
            _ => ("not run", Tone.Info),
        };
        string details = nums.Count > 0 ? string.Join("; ", nums) : r.Note;
        // Adopted, but the final check kept a config without it.
        if (r.Outcome == ExtraOutcome.Adopted && keptInstead != null && r.AdoptedToken is string token &&
            !keptInstead.ShortName.Split(' ').Contains(token))
        {
            result = $"{ShortValue(token)} (adopted), not kept";
            tone = Tone.Neutral;
            details = $"not in the result: the final check kept {KeptWords(keptInstead)}" + (details.Length > 0 ? "; " + details : "");
        }
        return new StepRow(step, tried, result, tone, details);
    }

    /// <summary>The value a fine-tuning token sets, in a few words ("off", "flip forced").</summary>
    public static string ShortValue(string token) => token switch
    {
        "nobatch" => "off",
        "batch" => "on",
        "late" => "late-update",
        "nosync" => "Unity's default",
        "bg1" => "1",
        "bg4" => "4",
        "spin125000" => "125 µs",
        "spin2000000" => "2 ms",
        "flip" => "flip forced",
        "bitblt" => "BitBlt forced",
        "present-default" => "left to the game",
        _ => ConfigText.TokenWords(token),
    };

    // ---- graphics API comparisons ---------------------------------------------------------------------

    /// <summary>Every API of an API comparison, fastest first, with its speed relative to the pick.</summary>
    public static List<ApiRank> RankApis(TuneState s, ComparisonRecord rec)
    {
        var pick = rec.Winner ?? rec.Baseline;
        var entries = new List<(TuneConfig Cfg, bool Base, double D, double DLow, CandidateResult? C)>
        {
            (rec.Baseline, true, 0, 0, null),
        };
        foreach (var c in rec.Candidates) entries.Add((c.Config, false, c.Decision.MeanAvgPct, c.Decision.MeanLow1Pct, c));
        var pickEntry = entries.First(e => e.Cfg.Hash == pick.Hash);
        var valid = rec.Candidates.Where(c => c.FailReason == null).ToList();
        bool clearlyFastest = rec.Winner != null || (valid.Count > 0 && valid.All(c => c.Decision.Verdict == Verdict.Loss));
        var list = new List<ApiRank>();
        foreach (var e in entries)
        {
            bool failed = e.C?.FailReason != null;
            double rel = ((1 + e.D / 100.0) / (1 + pickEntry.D / 100.0) - 1) * 100.0;
            double relLow = ((1 + e.DLow / 100.0) / (1 + pickEntry.DLow / 100.0) - 1) * 100.0;
            bool isPick = e.Cfg.Hash == pick.Hash;
            string verdict;
            Tone tone;
            if (failed) { verdict = "failed"; tone = Tone.Bad; }
            else if (isPick) { verdict = clearlyFastest ? "fastest" : "kept: nothing was clearly faster"; tone = clearlyFastest ? Tone.Good : Tone.Neutral; }
            else if (!e.Base && ConfigText.IsWorseLowsStop(e.C!.Decision)) { verdict = "much worse 1% lows"; tone = Tone.Bad; }
            else if (e.Base || e.C!.Decision.Verdict == Verdict.Loss) { verdict = "slower"; tone = Tone.Bad; }
            else if (e.C.Decision.Verdict == Verdict.Win) { verdict = $"also beats {rec.Baseline.Api.DisplayName()}"; tone = Tone.Neutral; }
            else if (ConfigText.IsNotFasterStop(e.C.Decision)) { verdict = "not faster"; tone = Tone.Neutral; }
            else { verdict = "no clear difference"; tone = Tone.Neutral; }
            var (avg, low) = MeanFps(s, rec, e.Cfg);
            list.Add(new ApiRank(e.Cfg.Api, e.Cfg, e.Base, isPick, failed, avg, low, failed ? 0 : rel, failed ? 0 : relLow, verdict, tone));
        }
        return list.OrderByDescending(r => r.IsPick).ThenBy(r => r.Failed).ThenByDescending(r => r.VsPickPct).ToList();
    }

    private static (string, Tone) ApiHeadline(TuneState s, ComparisonRecord rec)
    {
        if (rec.Winner != null)
        {
            var w = rec.Candidates.First(c => c.Config.Hash == rec.Winner.Hash);
            string mode = w.Config.Borderless ? " in borderless full screen" : "";
            return ($"{w.Config.Api.DisplayName()}{mode} is the fastest graphics API on this PC: {Pct(w.Decision.MeanAvgPct).TrimStart('+')} faster than {rec.Baseline.Api.DisplayName()} on average", Tone.Good);
        }
        var valid = rec.Candidates.Where(c => c.FailReason == null).ToList();
        string kept = rec.Baseline.Api.DisplayName() + (rec.Baseline.Borderless ? " in borderless full screen" : "");
        if (valid.Count > 0 && valid.All(c => c.Decision.Verdict == Verdict.Loss))
            return ($"{kept} is the fastest graphics API on this PC", Tone.Good);
        return ($"no graphics API is clearly faster than {kept} on this PC", Tone.Neutral);
    }

    // ---- A/B --------------------------------------------------------------------------------------------

    /// <summary>The A/B result of a bench session (null if it has no finished comparison).</summary>
    public static AbResult? Ab(TuneState s)
    {
        var rec = s.Comparisons.LastOrDefault(c => c.Phase == "bench");
        if (rec == null || rec.Candidates.Count == 0) return null;
        var c = rec.Candidates[0];
        var (avgA, lowA) = MeanFps(s, rec, rec.Baseline);
        var (avgB, lowB) = MeanFps(s, rec, c.Config);
        var d = c.Decision;
        string sentence;
        string verdict;
        Tone tone;
        if (c.FailReason != null)
        {
            verdict = "FAILED"; tone = Tone.Bad;
            sentence = "B failed: " + c.FailReason;
        }
        else
        {
            switch (d.Verdict)
            {
                case Verdict.Win:
                    verdict = "B IS FASTER"; tone = Tone.Good;
                    sentence = d.Reason.StartsWith("1% low", StringComparison.Ordinal)
                        ? $"B is smoother than A: 1% lows {Pct(d.MeanLow1Pct)}, average {Pct(d.MeanAvgPct)}"
                        : $"B is {Pct(d.MeanAvgPct).TrimStart('+')} faster than A on average (1% lows {Pct(d.MeanLow1Pct)})";
                    break;
                case Verdict.Loss:
                    verdict = "B IS SLOWER"; tone = Tone.Bad;
                    sentence = $"B is {Pct(-d.MeanAvgPct).TrimStart('+')} slower than A on average (1% lows {Pct(d.MeanLow1Pct)})";
                    break;
                default:
                    verdict = "NO CLEAR DIFFERENCE"; tone = Tone.Neutral;
                    sentence = $"no clear difference between A and B (B: {Pct(d.MeanAvgPct)} avg, {Pct(d.MeanLow1Pct)} 1% lows)";
                    break;
            }
        }
        return new AbResult(rec.Baseline, c.Config, avgA, avgB, lowA, lowB, d.MeanAvgPct, d.MeanLow1Pct, d.MeanLow01Pct, c.Rounds, verdict, tone, sentence,
            c.MarginAvgPct, c.MarginLow1Pct);
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    /// <summary>Mean avg FPS and 1% low of a config's valid runs in a comparison.</summary>
    public static (double? Avg, double? Low1) MeanFps(TuneState s, ComparisonRecord rec, TuneConfig cfg)
    {
        var runs = rec.RunIndexes.Where(i => i >= 1 && i <= s.Runs.Count).Select(i => s.Runs[i - 1])
                      .Where(r => r.Valid && r.Stats != null && r.ConfigHash == cfg.Hash).ToList();
        if (runs.Count == 0) return (null, null);
        return (runs.Average(r => r.Stats!.AvgFps), runs.Average(r => r.Stats!.Low1Fps));
    }

    public static string Pct(double v) => DecisionRule.Fmt(v);
}
