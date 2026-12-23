using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Core.Report;

/// <summary>How good a result is, for colours and icons.</summary>
public enum Tone
{
    /// <summary>Something faster was found and adopted (or a clear win).</summary>
    Good,
    /// <summary>Slower, failed or stopped.</summary>
    Bad,
    /// <summary>No clear difference: the current setting stays.</summary>
    Neutral,
    /// <summary>Not a verdict (skipped, chosen, informational).</summary>
    Info,
}

/// <summary>Plain-language names for configs, settings, steps and verdicts (console and reports).</summary>
public static class ConfigText
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    public static string ModeName(int mode) => mode switch
    {
        0 => "direct",
        1 => "single-threaded",
        2 => "render thread",
        3 => "legacy graphics jobs",
        4 => "native graphics jobs",
        5 => "direct native jobs",
        6 => "split graphics jobs",
        _ => "unknown",
    };

    /// <summary>One line, e.g. "Vulkan, 4 job workers, threading mode 6 (split graphics jobs), default sync, job batching on".</summary>
    public static string Describe(TuneConfig c)
    {
        string text = DescribeSettings(c);
        if (c.Borderless) text += ", " + ScreenModes.Words(ScreenMode.Borderless);
        if (c.Tweaks != GameTweak.None) text += ", " + GameTweaks.Words(c.Tweaks);
        if (c.AffinityMask != 0) text += ", " + AffinityWords(c.AffinityMask);
        if (c.HighPriority) text += ", " + PriorityWords(true);
        return string.IsNullOrEmpty(c.GameSettings) ? text : text + ", game settings: " + GameVideoSettings.Words(c.GameSettings);
    }

    /// <summary>
    /// "the game at high priority (CPU, GPU and I/O priority High, priority boost on)" (brief: "high priority"); for
    /// false, Windows' defaults: "the game at normal priority" (brief: "normal priority").
    /// </summary>
    public static string PriorityWords(bool high, bool brief = false)
        => high ? (brief ? GamePriority.Title : $"the game at {GamePriority.Title} ({GamePriority.Words})")
            : (brief ? "normal priority" : "the game at normal priority");

    /// <summary>
    /// "the game kept on CPUs 2-11" (brief: "only CPUs 2-11"); for 0, Windows' own scheduling: "the game on every CPU"
    /// (brief: "every CPU").
    /// </summary>
    public static string AffinityWords(ulong mask, bool brief = false)
        => mask == 0 ? (brief ? "every CPU" : "the game on every CPU")
            : (brief ? "only " : "the game kept on ") + CpuAffinity.Words(mask);

    private static string DescribeSettings(TuneConfig c)
    {
        var extras = ExtraWords(c.ExtraSettings);
        if (c.IsStock) return $"Northwood's stock boot.config on {c.Api.DisplayName()}" + (extras.Count > 0 ? ", " + string.Join(", ", extras) : "");
        if (c.IsCurrent) return $"your boot.config as it is, on {c.Api.DisplayName()}" + (extras.Count > 0 ? ", " + string.Join(", ", extras) : "");
        var parts = new List<string>
        {
            c.Api.DisplayName(),
            $"{c.Workers} job workers",
            $"threading mode {c.ThreadingMode} ({ModeName(c.ThreadingMode)})",
            SyncWords(c.JobsSync, brief: true),
            BatchingWords(c.JobBatching),
        };
        if (c.GfxJobs != 1) parts.Add(c.GfxJobs == 0 ? "graphics jobs off" : $"gfx-enable-gfx-jobs={c.GfxJobs}");
        if (c.BackgroundWorkers != 2) parts.Add($"{c.BackgroundWorkers} background workers");
        if (c.SpinTimeNs != 500000) parts.Add("spin wait " + SpinWords(c.SpinTimeNs));
        parts.AddRange(extras);
        return string.Join(", ", parts);
    }

    /// <summary>job-system-wait-spin-time-ns in plain words: "no spin", "125 µs", "0.5 ms", "2 ms".</summary>
    public static string SpinWords(long ns)
    {
        if (ns <= 0) return "no spin";
        if (ns < 500_000) return (ns / 1000.0).ToString("0.#", Ci) + " µs";
        return (ns / 1_000_000.0).ToString("0.##", Ci) + " ms";
    }

    /// <summary>
    /// What <paramref name="c"/> changes compared with <paramref name="b"/>, e.g. "5 job workers" or
    /// "DirectX 11 (2 workers, mode 3, late-update sync)". <paramref name="brief"/> leaves out details (live run lines).
    /// </summary>
    public static string Change(TuneConfig b, TuneConfig c, bool brief = false)
    {
        var parts = new List<string>();
        string settings = SettingsChange(b, c, brief);
        if (settings != "same settings") parts.Add(settings);
        // With another graphics API only when it is borderless: Vulkan always is, and DirectX 12 runs the same in both.
        if (c.Borderless != b.Borderless && (c.Borderless || c.Api == b.Api)) parts.Add(ScreenWords(c));
        if (c.Tweaks != b.Tweaks) parts.Add(TweakWords(b, c));
        if (c.AffinityMask != b.AffinityMask) parts.Add(AffinityWords(c.AffinityMask, brief));
        if (c.HighPriority != b.HighPriority) parts.Add(PriorityWords(c.HighPriority, brief));
        if ((c.GameSettings ?? "") != (b.GameSettings ?? ""))
            parts.Add(string.IsNullOrEmpty(c.GameSettings) ? "the game settings of A" : (brief ? "" : "game settings: ") + GameVideoSettings.Words(c.GameSettings));
        return parts.Count == 0 ? "same settings" : string.Join(", ", parts);
    }

    /// <summary>
    /// How a config of a session with a screen mode step fills the screen: "borderless full screen", or the player's own
    /// mode, which was exclusive full screen (the step only runs then).
    /// </summary>
    public static string ScreenWords(TuneConfig c) => ScreenModes.Words(c.Borderless ? ScreenMode.Borderless : ScreenMode.Exclusive);

    /// <summary>
    /// How <paramref name="c"/>'s game settings differ from <paramref name="b"/>'s: "hotkey icons hidden", "your own animation
    /// quality" (where only <paramref name="b"/> sets it).
    /// </summary>
    private static string TweakWords(TuneConfig b, TuneConfig c)
    {
        var parts = new List<string>();
        if ((c.Tweaks & ~b.Tweaks) is var sets && sets != GameTweak.None) parts.Add(GameTweaks.Words(sets));
        if ((b.Tweaks & ~c.Tweaks) is var yours && yours != GameTweak.None) parts.Add("your own " + GameTweaks.Names(yours));
        return string.Join(", ", parts);
    }

    /// <summary>
    /// What Northwood's stock config and your settings kept of yours in the final check against <paramref name="tuned"/>: "in
    /// exclusive full screen", "with your own animation quality", both, or "" when nothing outside boot.config differs.
    /// </summary>
    public static string AsYouHadIt(TuneConfig tuned)
    {
        var parts = new List<string>();
        if (tuned.Borderless) parts.Add("in " + ScreenModes.Words(ScreenMode.Exclusive));
        if (tuned.Tweaks != GameTweak.None) parts.Add("with your own " + GameTweaks.Names(tuned.Tweaks));
        return string.Join(" and ", parts);
    }

    /// <summary>"Northwood's stock boot.config", or "Northwood's stock settings" when <paramref name="tuned"/> also changes settings of the game.</summary>
    public static string StockWords(TuneConfig tuned)
        => AsYouHadIt(tuned).Length > 0 ? "Northwood's stock settings" : "Northwood's stock boot.config";

    private static string SettingsChange(TuneConfig b, TuneConfig c, bool brief)
    {
        if (c.IsStock && !b.IsStock) return "Northwood's stock config";
        if (c.IsCurrent && !b.IsCurrent) return "your boot.config as it is";
        bool bPlain = !b.IsStock && !b.IsCurrent, cPlain = !c.IsStock && !c.IsCurrent;
        if (!bPlain && cPlain) return brief ? (c with { AffinityMask = 0, HighPriority = false, Borderless = false, Tweaks = GameTweak.None }).ShortName : DescribeSettings(c);
        var parts = new List<string>();
        if (c.Api != b.Api)
        {
            parts.Add(brief || !cPlain
                ? c.Api.DisplayName()
                : $"{c.Api.DisplayName()} ({c.Workers} workers, mode {c.ThreadingMode}" + (c.JobsSync == null ? "" : ", " + SyncWords(c.JobsSync, brief: true)) + ")");
        }
        else if (cPlain)
        {
            // Short form for run lines: "mode 2, graphics jobs off" (the full tune tests mode 2 that way).
            bool modeWithJobsOff = brief && c.ThreadingMode != b.ThreadingMode && c.GfxJobs == 0 && b.GfxJobs != 0;
            if (c.Workers != b.Workers) parts.Add($"{c.Workers} job workers");
            if (modeWithJobsOff) parts.Add($"mode {c.ThreadingMode}, graphics jobs off");
            else if (c.ThreadingMode != b.ThreadingMode) parts.Add(brief ? $"threading mode {c.ThreadingMode}" : $"threading mode {c.ThreadingMode} ({ModeName(c.ThreadingMode)})");
            if (c.JobsSync != b.JobsSync) parts.Add(SyncWords(c.JobsSync, brief));
            if (c.JobBatching != b.JobBatching) parts.Add(BatchingWords(c.JobBatching));
            if (c.GfxJobs != b.GfxJobs && !modeWithJobsOff) parts.Add(c.GfxJobs == 0 ? "graphics jobs off" : "graphics jobs on");
            if (c.BackgroundWorkers != b.BackgroundWorkers) parts.Add($"{c.BackgroundWorkers} background workers");
            if (c.SpinTimeNs != b.SpinTimeNs) parts.Add("spin wait " + SpinWords(c.SpinTimeNs));
        }
        var bx = b.ExtraSettings.ToDictionary(x => x.Key, x => x.Value);
        var cx = c.ExtraSettings.ToDictionary(x => x.Key, x => x.Value);
        var diff = c.ExtraSettings.Where(x => !bx.TryGetValue(x.Key, out var v) || v != x.Value).ToList();
        parts.AddRange(ExtraWords(diff));
        // Settings of b that c does not have at all: c leaves those keys as the user's file has them.
        var dropped = b.ExtraSettings.Where(x => !cx.ContainsKey(x.Key)).ToList();
        if (dropped.Count > 0) parts.AddRange(ExtraWords(dropped).Select(w => "without " + w));
        return parts.Count == 0 ? "same settings" : string.Join(", ", parts);
    }

    /// <summary>
    /// The value <paramref name="b"/> has for what <paramref name="c"/> changes (core settings), e.g. "4 job workers",
    /// for "keeps ..." lines. Null when the difference is not in the core settings.
    /// </summary>
    public static string? Kept(TuneConfig b, TuneConfig c)
    {
        if (b.IsStock || b.IsCurrent || c.IsStock || c.IsCurrent) return null;
        if (c.Api != b.Api) return b.Api.DisplayName();
        var parts = new List<string>();
        if (c.Workers != b.Workers) parts.Add($"{b.Workers} job workers");
        if (c.ThreadingMode != b.ThreadingMode) parts.Add($"threading mode {b.ThreadingMode}");
        if (c.JobsSync != b.JobsSync) parts.Add(SyncWords(b.JobsSync, brief: true));
        if (c.JobBatching != b.JobBatching) parts.Add(BatchingWords(b.JobBatching));
        if (c.GfxJobs != b.GfxJobs) parts.Add(b.GfxJobs == 0 ? "graphics jobs off" : "graphics jobs on");
        if (c.BackgroundWorkers != b.BackgroundWorkers) parts.Add($"{b.BackgroundWorkers} background workers");
        if (c.SpinTimeNs != b.SpinTimeNs) parts.Add("spin wait " + SpinWords(b.SpinTimeNs));
        if (c.Borderless != b.Borderless) parts.Add(ScreenWords(b));
        if (c.Tweaks != b.Tweaks) parts.Add(TweakWords(c, b));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>"default sync" / "late-update sync" (brief), "default gfx-jobs-sync" / "gfx-jobs-sync after-script-late-update".</summary>
    public static string SyncWords(string? sync, bool brief = false)
    {
        if (sync == null) return brief ? "default sync" : "default gfx-jobs-sync";
        if (sync == ManagedKeys.LateUpdateSync) return brief ? "late-update sync" : "gfx-jobs-sync " + sync;
        return (brief ? "sync " : "gfx-jobs-sync ") + sync;
    }

    public static string BatchingWords(int batching) => batching switch
    {
        0 => "job batching off",
        1 => "job batching on",
        _ => string.Create(Ci, $"job-batching={batching}"),
    };

    /// <summary>Plain words for extra settings ("DX11 flip model forced", "strict-shader-variant-matching=1").</summary>
    public static List<string> ExtraWords(IReadOnlyList<KeySetting> settings)
        => ExtraTokens.Encode(settings).Select(TokenWords).ToList();

    public static string TokenWords(string token) => token switch
    {
        "flip" => "DX11 flip model forced",
        "bitblt" => "DX11 BitBlt model forced",
        "present-default" => "DX11 presentation model left to the game",
        "novtxdyn" => "static Vulkan vertex input",
        "nobatch" => "job batching off",
        "batch" => "job batching on",
        "nogfxjobs" => "graphics jobs off",
        "late" => "late-update sync",
        "nosync" => "Unity's default graphics-jobs sync",
        "bg1" => "1 background worker",
        "bg4" => "4 background workers",
        "spin125000" => "spin wait 125 µs",
        "spin2000000" => "spin wait 2 ms",
        _ when token.StartsWith('-') => token[1..] + " removed",
        _ => token,
    };

    /// <summary>Display name of a comparison phase.</summary>
    public static string PhaseName(string phase) => phase switch
    {
        Tuner.ScreenPhase => "Screen mode",
        Tuner.GameSettingsPhase => "Game settings",
        "api" => "Graphics API",
        "workers" => "Job workers",
        "workers-recheck" => "Job workers (re-check)",
        "workers-screen" => "Job workers (quick check)",
        "mode" => "Threading mode",
        "mode-screen" => "Threading mode (quick check)",
        "sync" => "Graphics-jobs sync",
        "bg" => "Background workers",
        "bg-screen" => "Background workers (quick check)",
        "spin" => "Worker spin wait",
        "spin-screen" => "Worker spin wait (quick check)",
        "extras-screen" => "Fine-tuning (quick check)",
        "extras" => "Fine-tuning (full comparison)",
        "extras-check" => "Fine-tuning (combined check)",
        "confirm" => "Final check",
        "affinity-screen" => "CPU affinity (quick check)",
        "affinity-test-screen" => "CPU affinity test (quick round)",
        "affinity" => "CPU affinity",
        "affinity-test" => "CPU affinity test",
        "affinity-confirm" => "CPU affinity test (second comparison)",
        "priority-screen" => "High priority (quick check)",
        "priority" => "High priority",
        "priority-test" => "High priority test",
        "bench" => "A/B test",
        "apitest" => "Graphics API test",
        "warmup" => "Warm-up",
        _ => phase,
    };

    /// <summary>
    /// A one-round screen (fine-tuning, CPU affinity or high priority quick check): it never decides, it picks what gets
    /// a full comparison.
    /// </summary>
    public static bool IsScreen(string phase) => phase is "extras-screen" or "affinity-screen" or "priority-screen" or "bg-screen" or "spin-screen"
        or "affinity-test-screen" or "workers-screen" or "mode-screen";

    /// <summary>
    /// A comparison that changes nothing by itself (A/B and API tests, the CPU affinity and priority checks and tests):
    /// the tool says what its result means instead of "keeps the current setting".
    /// </summary>
    public static bool IsInformational(string phase)
        => phase is "bench" or "apitest" or "affinity" or "affinity-test" or "affinity-confirm" or "priority" or "priority-test";

    /// <summary>
    /// Short verdict for a candidate of a finished comparison: SMOOTHER for a win by the 1% lows, whose average may even be a
    /// little lower. In inverted comparisons (final check, combined check) the verdict is about the baseline: FASTER means
    /// the tuned config beat this candidate.
    /// </summary>
    public static (string Word, Tone Tone) Verdict(ComparisonRecord rec, CandidateResult c)
    {
        if (c.FailReason != null) return c.EnvironmentFailure ? ("NOT MEASURED", Tone.Neutral) : ("FAILED", Tone.Bad);
        if (IsScreen(rec.Phase))
        {
            if (c.Decision.Reason.StartsWith("promising", StringComparison.Ordinal)) return ("PROMISING", Tone.Good);
            return c.SlowerInQuickRound ? ("SLOWER", Tone.Bad) : ("NO GAIN", Tone.Neutral);
        }
        string won = IsSmootherWin(c.Decision) ? "SMOOTHER" : "FASTER";
        if (c.DecisionIsInverted)
        {
            return c.Decision.Verdict switch
            {
                Stats.Verdict.Win => (won, Tone.Good),
                Stats.Verdict.Loss => ("SLOWER", Tone.Bad),
                _ => ("NO CLEAR DIFFERENCE", Tone.Neutral),
            };
        }
        if (IsWorseLowsStop(c.Decision)) return ("WORSE 1% LOWS", Tone.Bad);
        if (IsNotFasterStop(c.Decision)) return ("NO GAIN", Tone.Neutral);
        return c.Decision.Verdict switch
        {
            Stats.Verdict.Win => (won, Tone.Good),
            Stats.Verdict.Loss => ("SLOWER", Tone.Bad),
            Stats.Verdict.NeedExtraRound => ("UNDECIDED", Tone.Neutral),
            _ => ("NO CLEAR GAIN", Tone.Neutral),
        };
    }

    /// <summary>A candidate stopped after its first round (see Tuner.Futile): its decision's reason says why.</summary>
    public static bool IsEarlyStop(DecisionResult d)
        => d.Verdict == Stats.Verdict.Loss && d.Reason.StartsWith("clearly ", StringComparison.Ordinal) && d.Reason.Contains("in the first round", StringComparison.Ordinal);

    /// <summary>Stopped after its first round because it was not faster in it, by too little to call it slower (see Tuner.Futile).</summary>
    public static bool IsNotFasterStop(DecisionResult d)
        => d.Verdict == Stats.Verdict.Tie && (d.Reason.StartsWith("not faster in the first round", StringComparison.Ordinal) || IsHardlyFasterStop(d));

    /// <summary>Stopped after its first round because its gain was too small to change what the player sees for it (the game settings step).</summary>
    public static bool IsHardlyFasterStop(DecisionResult d)
        => d.Verdict == Stats.Verdict.Tie && d.Reason.StartsWith("hardly faster in the first round", StringComparison.Ordinal);

    /// <summary>A gain below the usual thresholds that is certain all the same (see <see cref="DecisionOptions.MarginAvgPct"/>).</summary>
    public static bool IsCertainWin(DecisionResult d)
        => d.Verdict == Stats.Verdict.Win && d.Reason.StartsWith(DecisionRule.CertainReason, StringComparison.Ordinal);

    /// <summary>A win by better 1% lows (at least 4% in nearly every round, or a smaller gain there that is certain), not by the average.</summary>
    public static bool IsSmootherWin(DecisionResult d)
        => d.Verdict == Stats.Verdict.Win && (d.Reason.StartsWith("1% low", StringComparison.Ordinal) || (IsCertainWin(d) && d.Reason.Contains(": 1% low", StringComparison.Ordinal)));

    /// <summary>Decided after its first round as clearly faster (see Tuner.Settled): its decision's reason says so.</summary>
    public static bool IsEarlyWin(DecisionResult d)
        => d.Verdict == Stats.Verdict.Win && d.Reason.StartsWith("clearly faster in the first round", StringComparison.Ordinal);

    /// <summary>Stopped after its first round for much worse 1% lows (the average may have been fine).</summary>
    public static bool IsWorseLowsStop(DecisionResult d) => IsEarlyStop(d) && d.Reason.StartsWith("clearly worse 1% lows", StringComparison.Ordinal);

    /// <summary>
    /// Why a candidate got its verdict, in plain words and without the mean differences (the console shows those in
    /// the same row). For the final and combined checks the sentence is about the tuned config.
    /// </summary>
    public static string Reason(ComparisonRecord rec, CandidateResult c)
    {
        if (c.FailReason != null) return c.EnvironmentFailure ? c.FailReason : "the game failed with this setting: " + c.FailReason;
        var d = c.Decision;
        int n = c.Rounds.Count;
        if (IsScreen(rec.Phase))
        {
            return d.Reason.StartsWith("promising", StringComparison.Ordinal)
                ? "one quick round: promising"
                : "one quick round: not worth a full comparison";
        }
        if (n == 0) return "no valid rounds";
        // The thresholds the decision used: the fixed ones, scaled by the noise it was decided with (when the session recorded it).
        var o = new DecisionOptions { NoiseAvgPct = rec.NoiseAvgPct, NoiseLow1Pct = rec.NoiseLow1Pct, QuietAvgPct = rec.QuietAvgPct };
        double minGain = o.MinGainPct * o.AvgScale, maxLowLoss = o.MaxLow1LossPct * o.LowScale, lowsWin = o.LowsWinPct * o.LowScale;
        string Of(int k) => k == n ? (n == 2 ? "both rounds" : $"all {n} rounds") : $"{k} of {n} rounds";
        bool lowsRule = d.Reason.StartsWith("1% low", StringComparison.Ordinal);
        // Small but certain: which figure carries it, in how many rounds.
        bool bySmoothness = d.Reason.Contains(": 1% lows better in ", StringComparison.Ordinal);
        string? certain = !IsCertainWin(d) ? null
            : bySmoothness ? $"smoother in {Of(c.Rounds.Count(r => (c.DecisionIsInverted ? -r.DLow1Pct : r.DLow1Pct) > 0))}: a small gain, but certain"
            : $"faster in {Of(c.Rounds.Count(r => (c.DecisionIsInverted ? -r.DAvgPct : r.DAvgPct) > 0))}: a small gain, but certain";
        if (c.DecisionIsInverted)
        {
            // The rounds are the candidate's; the tuned config (the baseline) was faster where the candidate was slower.
            int tunedFaster = c.Rounds.Count(r => r.DAvgPct < 0);
            int tunedSmoother = c.Rounds.Count(r => Tuner.Invert(r).DLow1Pct >= lowsWin);
            string who = rec.Phase == "extras-check" ? "with the fine-tuning settings the game is" : "the tuned config is";
            return d.Verdict switch
            {
                Stats.Verdict.Win when c.WithEarlier is { } p =>
                    $"{who} faster: a small gain, but certain with the {p.Earlier} round{(p.Earlier == 1 ? "" : "s")} measured before " +
                    $"({PctPm(p.AvgPct, p.MarginAvgPct)} avg, {PctPm(p.Low1Pct, p.MarginLow1Pct)} 1% lows over all {p.Rounds})",
                Stats.Verdict.Win when certain != null => $"{who} {certain}",
                Stats.Verdict.Win when lowsRule => $"{who} smoother: 1% lows at least {lowsWin.ToString("0.#", Ci)}% better in {Of(tunedSmoother)}",
                Stats.Verdict.Win => $"{who} faster in {Of(tunedFaster)}",
                Stats.Verdict.Loss => $"{who} slower in every round",
                _ when o.AvgScale > 1 => $"no clear difference at this PC's run-to-run noise (about {Noise(rec)}% per run)",
                _ => "no clear difference",
            };
        }
        int faster = c.Rounds.Count(r => r.DAvgPct > 0);
        int smoother = c.Rounds.Count(r => r.DLow1Pct >= lowsWin);
        int required = n <= 2 ? n : n - 1;
        // The CPU affinity and priority checks change nothing either way: the tuner says what their result means.
        string keep = IsInformational(rec.Phase) ? "" : ": keeps the current setting";
        // Stopped after one round: the reason names the numbers too, the console shows them; just what it was.
        if (IsEarlyStop(d))
            return IsWorseLowsStop(d) ? "much worse 1% lows in the first round, so no more rounds" : "clearly slower in the first round, so no more rounds";
        if (IsHardlyFasterStop(d)) return "hardly faster in the first round: not worth changing what you see";
        if (IsNotFasterStop(d)) return "not faster in the first round, so it could not win any more" + keep;
        if (IsEarlyWin(d)) return "clearly faster in the first round, so one was enough";
        return d.Verdict switch
        {
            Stats.Verdict.Win when certain != null => certain,
            Stats.Verdict.Win when lowsRule => $"smoother: 1% lows at least {lowsWin.ToString("0.#", Ci)}% better in {Of(smoother)}",
            Stats.Verdict.Win => $"faster in {Of(faster)}",
            Stats.Verdict.Loss => "slower in every round",
            Stats.Verdict.NeedExtraRound => "not decided yet",
            _ when d.MeanAvgPct >= minGain && d.MeanLow1Pct < -maxLowLoss => "faster on average, but the 1% lows got worse" + keep,
            _ when d.MeanAvgPct >= minGain => $"faster on average, but only in {Of(faster)}" + keep,
            _ when o.AvgScale > 1 && faster >= required && d.MeanAvgPct >= o.MinGainPct =>
                $"faster, but within this PC's run-to-run noise (about {Noise(rec)}% per run)" + keep,
            _ when d.MeanAvgPct <= -minGain => "slower on average (not in every round)" + keep,
            _ when d.MeanLow1Pct <= -lowsWin => "about the same average, worse 1% lows" + keep,
            _ when d.MeanLow1Pct >= lowsWin => "better 1% lows, but not clearly enough" + keep,
            // Better 1% lows by the fixed threshold, but not by the one this PC's noisy 1% lows call for.
            _ when o.LowScale > 1 && d.MeanLow1Pct >= o.LowsWinPct && c.Rounds.Count(r => r.DLow1Pct >= o.LowsWinPct) >= required &&
                   d.MeanAvgPct >= o.LowsWinAvgFloorPct * o.AvgScale =>
                $"smoother, but within this PC's run-to-run noise of the 1% lows (about {NoiseLow(rec)}% per run)" + keep,
            // Beyond the margin the report shows beside it: a difference, not noise, but too small a one to act on.
            _ when c.MarginAvgPct is double m && d.MeanAvgPct <= -m => "a little slower" + keep,
            _ when c.MarginAvgPct is double m && d.MeanAvgPct >= m => "a little faster, but too little to count" + keep,
            _ => "within run-to-run noise" + keep,
        };
    }

    private static string Noise(ComparisonRecord rec) => (rec.NoiseAvgPct ?? 0).ToString("0.0", Ci);

    private static string NoiseLow(ComparisonRecord rec) => (rec.NoiseLow1Pct ?? 0).ToString("0.0", Ci);

    /// <summary>The reason with the mean differences, for reports: "faster in both rounds (+2.6% avg, +1.0% 1% lows)".</summary>
    public static string Explain(ComparisonRecord rec, CandidateResult c)
    {
        string reason = Reason(rec, c);
        if (c.FailReason != null || c.Rounds.Count == 0) return reason;
        // The figures behind it are in the reason: these rounds and the ones before.
        if (c.WithEarlier != null) return reason;
        string who = !c.DecisionIsInverted || c.Decision.Verdict is Stats.Verdict.Win or Stats.Verdict.Loss ? ""
            : rec.Phase == "extras-check" ? " with the fine-tuning settings" : " for the tuned config";
        return $"{reason} ({PctPm(c.Decision.MeanAvgPct, c.MarginAvgPct)} avg, {PctPm(c.Decision.MeanLow1Pct, c.MarginLow1Pct)} 1% lows{who})";
    }

    /// <summary>"+2.6% ±1.8": a mean difference with its 95% margin (just the difference when there is no margin).</summary>
    public static string PctPm(double v, double? margin, string pm = "±")
        => margin is double m && m > 0 ? Pct(v) + " " + pm + m.ToString("0.0", Ci) : Pct(v);

    /// <summary>The note for a candidate that needs one more round (shown before that round runs).</summary>
    public static string ExtraRoundNote(ComparisonRecord rec, CandidateResult c)
    {
        string what = Change(rec.Baseline, c.Config);
        string avg = Pct(c.Decision.MeanAvgPct);
        string r = c.Decision.Reason;
        if (r.StartsWith("marginal", StringComparison.Ordinal)) return $"{what}: a small gain ({avg} avg); one confirming round before it counts";
        if (r.StartsWith("close", StringComparison.Ordinal))
            return r.Contains("beyond chance", StringComparison.Ordinal)
                ? $"{what}: faster in every round ({avg} avg), by nearly more than chance; two more rounds show whether it is real"
                : $"{what}: faster in every round ({avg} avg), just under what this PC's noise needs; two more rounds decide";
        return $"{what}: the two rounds disagree ({avg} avg); one more round decides";
    }

    /// <summary>What users' tunes showed about DirectX 12.</summary>
    public static readonly string Dx12Caveat =
        $"DirectX 12 was slower than DirectX 11 in {Config.PriorRules.Evidence.Dx12Slower} of {Config.PriorRules.Evidence.Dx12VsDx11Tunes} " +
        "tunes users sent in, and a benchmark win does not always feel the same in real matches. Play a few rounds with it and compare " +
        "a match recording (menu 7, 'scpsl-auto-tune record') with one on your old API before you keep it.";

    public static string Pct(double v) => DecisionRule.Fmt(v);
}
