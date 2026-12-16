using System.Globalization;
using System.Net;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Core.Report;

/// <summary>
/// Builds report.txt / report.html from a session state: the result in plain words first, then what was tested,
/// what changed, how to read the numbers, and every comparison and run for those who want the details.
/// </summary>
public static class ReportBuilder
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    public const string UndoCommand = "scpsl-auto-tune restore";
    public const string UndoSteam = "Steam -> SCP: Secret Laboratory -> Properties -> Installed Files -> Verify integrity of game files";

    /// <summary>The "how to read this" lines, shared by the reports and the console.</summary>
    public static readonly string[] HowToRead =
    {
        "avg FPS: the average frame rate over a run's 60-second measured window.",
        "1% low / 0.1% low: the frame rate of the slowest 1% / 0.1% of frames. Higher means fewer stutters.",
        "Each comparison alternates the baseline (the best so far) with what is tested: baseline, test, baseline, test, " +
        "baseline. Every test run is compared with the baseline runs right before and after it, so slow drift (heat, " +
        "background tasks) cancels out.",
        "FASTER means: faster in both rounds and at least 1.5% faster on average (1% lows at most 2% worse), or 1% lows at " +
        "least 4% better in both rounds (average at most 1% worse). Small wins get one confirming round. A graphics API, job " +
        "worker count or threading mode that is faster in both rounds but just under that (and the tuned config in the final " +
        "check) gets two more rounds: over 4 rounds it must be faster in 3 and about a quarter less faster on average, as " +
        "a mean of 4 rounds varies less. Anything else is within run-to-run noise, and the current setting stays. On a PC " +
        "whose runs vary by more than about 1%, all of these thresholds grow in proportion; on a quieter PC the average " +
        "thresholds shrink the same way, down to +0.9%, once earlier comparisons have shown it (the noise line at the top " +
        "says how much).",
        "± after a difference: its 95% margin, from this session's run-to-run noise and the number of rounds. A " +
        "difference smaller than its margin can be chance.",
        "Stopped after one round: a setting whose first round was so much slower (at least 3%, and three times what one " +
        "round varies by on this PC) or so much less smooth (1% lows at least 10% worse) that the rounds left could not " +
        "make it win. Replayed on 15 earlier tunes, that never stopped a setting that went on to win.",
        "Quick check (fine-tuning): one round first; only promising settings (+0.5% avg or +3% 1% lows) get the full test.",
        "Final check: the tuned config against Northwood's stock config, and against your settings before the tune when " +
        "your boot.config had settings of its own (or else the rule-based config), on fresh runs. Settings of your own are " +
        "only replaced by something clearly faster than them: the tuned config, or stock when it was clearly faster than both.",
        "Not counted: a run that something outside the game slowed down, or in which the game window lost focus, is " +
        "measured again and never held against the setting. A run that failed is tried again; only a setting the game " +
        "fails with twice while it runs fine without it is dropped.",
    };

    /// <summary>The how-to-read lines that apply to this kind of session (tune, apitest, bench, affinity).</summary>
    public static IEnumerable<string> HowToReadFor(TuneState s) => TuneSummary.KindOf(s) switch
    {
        "tune" => HowToRead,
        "affinity" => HowToRead.Take(5).Append(
            $"This test ran {s.Rounds} rounds per set of CPUs, so " + (s.Rounds <= 2 ? "both rounds" : $"at least {s.Rounds - 1} of the {s.Rounds} rounds") +
            " must agree; a set that wins is measured once more on fresh runs and counts only if it wins again." +
            (s.Priority != null ? " High priority ran the same rounds on every CPU under the same rule, in a comparison of its own." : "")),
        _ => HowToRead.Take(5),
    };

    /// <summary>How the CPU affinity test ran, and what the benchmark cannot show about it.</summary>
    public static readonly string[] AffinityTestHow =
    {
        "The sets: the P-cores or the CCD with the V-Cache (whole: AMD's own driver keeps games on the whole V-Cache CCD), " +
        "every core but the first (CPU 0, and its second thread with SMT/Hyper-Threading, where Windows does much of its " +
        "own work and handles many device interrupts), one thread of each core (like SMT off for the game alone), and a " +
        "few cores off the first one. The runs alternate between every CPU, as Windows schedules the game by default, and " +
        "each set, so slow drift cancels out.",
        "The benchmark runs with nothing else open. In real play Discord, a browser, voice chat and overlays need CPU time " +
        "too, and keeping the game off some cores can matter more there than here. To check it in real matches, record a " +
        "few with the setting and a few without it (Match recording, menu 6) and compare their hitches.",
    };

    /// <summary>What the benchmark cannot show about high priority (for sessions that measured it).</summary>
    public const string PriorityHow =
        "High priority (" + GamePriority.Words + ") matters most when other programs want the CPU, the disk or the GPU at " +
        "the same time as the game; the benchmark runs with nothing else open, so it can show less than real play does. " +
        "Game priority (menu 7) sets it each time the game starts.";

    /// <summary>The lines of <see cref="AffinityTestHow"/>, and <see cref="PriorityHow"/> when the session measured high priority.</summary>
    public static IEnumerable<string> AffinityTestHowFor(TuneState s)
        => s.Priority != null ? AffinityTestHow.Append(PriorityHow) : AffinityTestHow;

    /// <summary>
    /// How to keep the game on some CPUs when you play: Game priority (it sets the CPUs each time the game starts), or a
    /// Steam launch option (which follows on a line of its own).
    /// </summary>
    public const string KeepCpusHow =
        "boot.config cannot set this. Game priority (menu 7) keeps the game on these CPUs each time it starts; or, without it, use a " +
        "Steam launch option.";

    /// <summary>How the API test session ran (shader warm-up only when it actually ran).</summary>
    private static string ApiTestHow(TuneState s)
        => "Each API ran with the settings that suit it on this PC, in one interleaved session" +
           (s.ShaderWarmupDone ? " after a Vulkan shader warm-up" : "") + ", with one unmeasured launch per API before its first measured run.";

    // =========================================================================================== text

    public static string Text(TuneState s)
    {
        var sb = new StringBuilder();
        string kind = TuneSummary.KindOf(s);
        string title = $"SCPSL Auto-Tune {(s.ToolVersion.Length > 0 ? s.ToolVersion + " " : "")}- {TuneSummary.Title(s)} report";
        sb.AppendLine(title);
        sb.AppendLine(new string('=', Math.Max(title.Length, 78)));
        sb.AppendLine($"Session  {s.SessionId}" + (kind == "tune" ? $"  ({ModeLine(s)})" : $"  ({s.Rounds} rounds)"));
        if (s.CreatedUtc != default) sb.AppendLine($"Started  {s.CreatedUtc.ToString("yyyy-MM-dd HH:mm", Ci)} UTC");
        if (TuneSummary.Duration(s) is string took) sb.AppendLine($"Took     {took}");
        sb.AppendLine($"System   {s.Profile.OneLine()}");
        if (s.Profile.Game != null)
        {
            var g = s.Profile.Game;
            var extra = string.Join(", ", new[] { g.BuildId.Length > 0 ? "build " + g.BuildId : "", g.GameVersion }.Where(x => x.Length > 0));
            sb.AppendLine($"Game     {g.Directory}{(extra.Length > 0 ? $" ({extra})" : "")}");
        }
        if (TuneSummary.Noise(s) is { } noise) sb.AppendLine($"Noise    {Capital(noise.Value)}: {noise.Meaning}");
        if (TuneSummary.Clock(s) is { } clockInfo) AppendWrapped(sb, "Clock    ", "         ", Capital(clockInfo.Text), 110);
        if (TuneSummary.Server(s) is { } server) sb.AppendLine($"Server   {Capital(server.Text)}");
        if (TuneSummary.PriorityLeft(s) is string left) AppendWrapped(sb, "Priority ", "         ", Capital(left), 110);
        var crashes = TuneSummary.Crashes(s);
        for (int i = 0; i < crashes.Count; i++) sb.AppendLine((i == 0 ? "Crashes  " : "         ") + crashes[i]);
        if (TuneSummary.Bottleneck(s) is { } limit) sb.AppendLine($"Limit    {Capital(limit.Text)}");
        sb.AppendLine();

        Section(sb, "RESULT");
        var (headline, _) = TuneSummary.Headline(s);
        sb.AppendLine("  " + Capital(headline));
        if (kind == "bench") AppendAbText(sb, s);
        else if (kind == "apitest") AppendApiText(sb, s);
        else if (kind == "affinity") AppendAffinityText(sb, s);
        else AppendTuneResultText(sb, s);
        sb.AppendLine();

        if (kind == "tune")
        {
            var steps = TuneSummary.Steps(s);
            if (steps.Count > 0)
            {
                Section(sb, "WHAT WAS TESTED");
                sb.AppendLine("  [+] changed to something faster   [=] kept (nothing clearly faster)   [x] failed   [ ] not tested");
                sb.AppendLine();
                foreach (var r in steps)
                {
                    sb.AppendLine($"  {Mark(r.Tone)} {r.Step.PadRight(22, '.')} {r.Result}");
                    if (r.Tried.Length > 0 && r.Tried != "-") sb.AppendLine($"        tried: {r.Tried}");
                    if (r.Details.Length > 0) sb.AppendLine($"        {r.Details}");
                }
                sb.AppendLine();
            }
        }

        if (s.Applied && s.AppliedChanges.Count > 0)
        {
            Section(sb, "CHANGES APPLIED TO YOUR GAME");
            foreach (var c in s.AppliedChanges) sb.AppendLine($"  {TuneSummary.ChangeLine(c)}");
            sb.AppendLine();
        }

        if (kind == "tune" && s.Final != null)
        {
            Section(sb, "boot.config KEYS AFTER THE TUNE");
            foreach (var (k, v) in s.Final.ManagedValues())
                sb.AppendLine(v == null ? $"  {k}  (removed / absent)" : $"  {k}={v}");
            foreach (var (k, why) in ManagedKeys.InertRemoved)
                sb.AppendLine($"  {k}  (removed if present: {why})");
            sb.AppendLine($"  registry.txt: {GameSettingsKeys.GraphicsApiLegacy} and {GameSettingsKeys.GraphicsApi} = {(int)s.Final.Api} ({s.Final.Api.DisplayName()})");
            sb.AppendLine("  Every other line of boot.config (build-guid included) is left as it was.");
            sb.AppendLine();
        }

        if (kind == "tune" && s.PriorReasons.Count > 0)
        {
            Section(sb, "STARTING POINT");
            AppendWrapped(sb, "  ", "  ", $"The search started from {ConfigText.Describe(s.Prior)} ({s.Prior.ShortName}), from what measured best on users' PCs:", 100);
            foreach (var r in s.PriorReasons) AppendWrapped(sb, "  - ", "    ", r, 100);
            sb.AppendLine();
        }

        Section(sb, "HOW TO READ THIS");
        foreach (var line in HowToReadFor(s)) AppendWrapped(sb, "  - ", "    ", line, 100);
        sb.AppendLine();

        if (s.Comparisons.Count > 0)
        {
            Section(sb, "DETAILS: EVERY COMPARISON");
            foreach (var c in s.Comparisons) AppendComparisonText(sb, s, c);
        }

        AppendRunsText(sb, s);

        if (s.Notes.Count > 0 || s.Aborted)
        {
            Section(sb, "NOTES");
            if (s.Aborted) sb.AppendLine($"  Session stopped: {s.AbortReason}");
            foreach (var n in s.Notes) sb.AppendLine($"  {n}");
            sb.AppendLine();
        }
        sb.AppendLine($"Undo: {UndoCommand}   (or {UndoSteam})");
        return sb.ToString();
    }

    private static string ModeLine(TuneState s)
    {
        string api = s.ApiChoice switch
        {
            ApiChoice.Auto when s.Mode == TuneMode.Full => "Vulkan, DX12 and DX11 compared",
            // A quick tune that measured the game's API against DirectX 11 first (1.5 and later).
            ApiChoice.Auto when s.Comparisons.Any(c => c.Phase == "api") => $"{s.Prior.Api.DisplayName()} and DirectX 11 compared",
            ApiChoice.Auto => s.Prior.Api.DisplayName() + " (picked at the start)",
            _ => s.Prior.Api.DisplayName() + " (chosen)",
        };
        return $"{s.Mode.ToString().ToLowerInvariant()} tune, {api}, {s.Rounds} rounds per comparison";
    }

    private static void AppendTuneResultText(StringBuilder sb, TuneState s)
    {
        if (s.Final == null)
        {
            if (s.Best != null) sb.AppendLine($"  Best so far  {ConfigText.Describe(s.Best)}  [{s.Best.ShortName}]");
            return;
        }
        sb.AppendLine($"  Config       {ConfigText.Describe(s.Final)}");
        if (KeptSettings(s) is string keptText)
            AppendWrapped(sb, "               ", "               ", $"({keptText})", 100);
        else
            sb.AppendLine($"               (short name: {s.Final.ShortName})");
        if (s.FinalVsCurrentPct is double vc && !s.KeptCurrent)
            sb.AppendLine($"  vs yours     {Pct(vc)} average FPS" + (s.FinalVsCurrentLow1Pct is double vl ? $", {Pct(vl)} 1% lows" : "") +
                          " (your boot.config before the tune)");
        if (s.FinalVsPriorPct is double vp && s.Final.Hash != s.Prior.Hash)
            sb.AppendLine($"  vs rule-based config  {Pct(vp)} average FPS (the starting point of the search)");
        if (s.ExtrasGainPct is double eg && s.BeforeExtras != null && s.Final.Hash != s.BeforeExtras.Hash)
            sb.AppendLine($"  Fine-tuning  {Pct(eg)} average FPS" + (s.ExtrasGainLow1Pct is double el ? $", {Pct(el)} 1% lows" : ""));
        AppendWrapped(sb, "  Why          ", "               ", s.FinalReason, 100);
        if (s.Affinity is { Outcome: AffinityOutcome.Faster } fa)
            AppendLaunchOption(sb, "  CPU affinity ", AffinityFinding(fa) + " " + KeepCpusHow, fa.LaunchOption);
        if (s.Priority is { Outcome: AffinityOutcome.Faster } fp)
            AppendWrapped(sb, "  Priority     ", "               ", PriorityFinding(fp) + " Game priority (menu 7) sets it each time the game starts.", 100);
        sb.AppendLine(s.Applied
            ? $"  Applied      yes (see the changes below). Undo: {UndoCommand}"
            : $"  Applied      no. Apply with: scpsl-auto-tune apply --from \"{SessionName(s)}\"");
    }

    /// <summary>
    /// The settings of a boot.config the tune kept as it was ("2 job workers, threading mode 3 ..."), from what the
    /// tune read when it started; null when the result is not a kept file.
    /// </summary>
    public static string? KeptSettings(TuneState s)
    {
        if (s.Final is not { IsCurrent: true } kept || s.Profile.Game?.CurrentConfig is not { } file) return null;
        string text = ConfigText.Describe(file with { Api = kept.Api });
        string api = kept.Api.DisplayName() + ", ";
        return text.StartsWith(api, StringComparison.Ordinal) ? text[api.Length..] : text;
    }

    /// <summary>
    /// The session's folder name, which 'apply --from' finds in the results folder (the full path would name the
    /// Windows user).
    /// </summary>
    public static string SessionName(TuneState s)
        => s.SessionId.Length > 0 ? s.SessionId : Path.GetFileName(s.SessionDir.TrimEnd('\\', '/'));

    /// <summary>
    /// <paramref name="text"/> and where the launch option goes, wrapped, then the launch option on a line of its own
    /// (never wrapped, so it can be copied whole), then what to know about it.
    /// </summary>
    public static void AppendLaunchOption(StringBuilder sb, string first, string text, string launchOption)
    {
        string rest = new(' ', first.Length);
        AppendWrapped(sb, first, rest, text + " " + CpuAffinity.SteamWhere, 100);
        sb.AppendLine(rest + "  " + launchOption);
        AppendWrapped(sb, rest, rest, CpuAffinity.SteamNotes, 100);
    }

    /// <summary>
    /// When the CPU affinity check found the game faster on some CPUs: what it measured, Game priority and the Steam
    /// launch option that do it, in one paragraph (null otherwise).
    /// </summary>
    public static string? AffinityAdvice(TuneState s)
        => s.Affinity is { Outcome: AffinityOutcome.Faster } a
            ? AffinityFinding(a) + " boot.config cannot set this. Game priority (menu 7) keeps the game on these CPUs each time it starts; or, " +
              "without it: " + CpuAffinity.SteamHowTo(a.LaunchOption)
            : null;

    /// <summary>"The game kept on the P-cores (CPUs 0-15): faster in both rounds (+2.1% ±1.8 avg, +0.5% ±2.0 1% lows)."</summary>
    public static string AffinityFinding(AffinityResult a) => $"The game kept on {a.Title} (CPUs {a.Cpus}): {a.Note}.";

    /// <summary>"The game at high priority: faster in both rounds (+2.1% ±1.8 avg, +0.5% ±2.0 1% lows)."</summary>
    public static string PriorityFinding(AffinityResult p) => $"The game at high priority ({GamePriority.Words}): {p.Note}.";

    private static void AppendAbText(StringBuilder sb, TuneState s)
    {
        var ab = TuneSummary.Ab(s);
        if (ab == null) return;
        sb.AppendLine($"  A (baseline)  {ab.A.ShortName,-28} {Fps(ab.AvgA)} avg, {Fps(ab.Low1A)} 1% low");
        sb.AppendLine($"  B             {ab.B.ShortName,-28} {Fps(ab.AvgB)} avg, {Fps(ab.Low1B)} 1% low");
        sb.AppendLine($"  B vs A        {ConfigText.PctPm(ab.AvgPct, ab.MarginAvgPct)} avg, {ConfigText.PctPm(ab.Low1Pct, ab.MarginLow1Pct)} 1% low, {Pct(ab.Low01Pct)} 0.1% low (mean of {ab.Rounds.Count} rounds" +
                      (ab.MarginAvgPct != null ? "; ± is the 95% margin from this session's noise)" : ")"));
        for (int i = 0; i < ab.Rounds.Count; i++)
            sb.AppendLine($"    round {i + 1}     {Pct(ab.Rounds[i].DAvgPct)} avg, {Pct(ab.Rounds[i].DLow1Pct)} 1% low");
        sb.AppendLine($"  Verdict       {ab.Verdict}");
        sb.AppendLine($"  B changes     {ConfigText.Change(ab.A, ab.B)}");
    }

    private static void AppendApiText(StringBuilder sb, TuneState s)
    {
        var rec = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
        if (rec == null) return;
        var ranks = TuneSummary.RankApis(s, rec);
        var pick = ranks.First(r => r.IsPick);
        sb.AppendLine();
        sb.AppendLine($"  {"#",-3} {"API",-12} {"settings",-22} {"avg FPS",8} {"1% low",8} {"vs " + pick.Api.DisplayName(),14}  verdict");
        int i = 1;
        foreach (var r in ranks)
        {
            string vs = r.Failed ? "-" : r.IsPick ? "fastest" : Pct(r.VsPickPct);
            sb.AppendLine($"  {i++,-3} {r.Api.DisplayName(),-12} {r.Config.ShortName,-22} {Fps(r.AvgFps),8} {Fps(r.Low1Fps),8} {vs,14}  {r.Verdict}");
        }
        AppendWrapped(sb, "  ", "  ", ApiTestHow(s), 100);
    }

    private static void AppendAffinityText(StringBuilder sb, TuneState s)
    {
        var rows = TuneSummary.AffinityTest(s);
        if (rows.Count == 0 && TuneSummary.PriorityTest(s) == null) return;
        sb.AppendLine();
        if (TuneSummary.AffinityTestBaseline(s) is { } b)
        {
            AppendWrapped(sb, "  Settings: ", "            ", b.Config, 100);
            sb.AppendLine($"  Every CPU (as Windows schedules the game): {FpsLine(b.AvgFps, b.Low1Fps, b.HitchesPerRun)}");
        }
        int i = 1;
        foreach (var r in rows)
        {
            var a = r.Result;
            sb.AppendLine($"  {i++}. {Capital(TuneSummary.SetWords(a))}{(a.Best ? "   <- recommended" : "")}");
            if (r.AvgFps != null) sb.AppendLine($"       {FpsLine(r.AvgFps, r.Low1Fps, r.HitchesPerRun)}");
            if (a.ConfirmAvgPct is double avg)
                sb.AppendLine($"       vs every CPU: {Pct(avg)} avg, {Pct(a.ConfirmLow1Pct ?? 0)} 1% lows, {Pct(a.ConfirmLow01Pct ?? 0)} 0.1% lows ({a.Rounds} rounds)");
            AppendWrapped(sb, $"       {r.Verdict}: ", "         ", r.Reason + (r.Smoother ? ". The 1% and 0.1% lows were better in every round (fewer stutters)" : ""), 100);
        }
        if (TuneSummary.PriorityTest(s) is { } pr)
        {
            var p = pr.Result;
            sb.AppendLine($"  {i++}. High priority ({GamePriority.Words}), on every CPU");
            if (pr.AvgFps != null) sb.AppendLine($"       {FpsLine(pr.AvgFps, pr.Low1Fps, pr.HitchesPerRun)}");
            if (p.ConfirmAvgPct is double pavg)
                sb.AppendLine($"       vs normal priority: {Pct(pavg)} avg, {Pct(p.ConfirmLow1Pct ?? 0)} 1% lows, {Pct(p.ConfirmLow01Pct ?? 0)} 0.1% lows ({p.Rounds} rounds)");
            AppendWrapped(sb, $"       {pr.Verdict}: ", "         ", pr.Reason + (pr.Smoother ? ". The 1% and 0.1% lows were better in every round (fewer stutters)" : ""), 100);
        }
        if (rows.FirstOrDefault(r => r.Result.Best) is { } best)
        {
            sb.AppendLine();
            AppendLaunchOption(sb, "  To use it: ", KeepCpusHow, best.Result.LaunchOption);
        }
        if (s.Priority is { Outcome: AffinityOutcome.Faster })
        {
            sb.AppendLine();
            AppendWrapped(sb, "  High priority: ", "                 ", "Game priority (menu 7) sets it each time the game starts.", 100);
        }
        sb.AppendLine();
        foreach (var line in AffinityTestHowFor(s)) AppendWrapped(sb, "  ", "  ", line, 100);
    }

    /// <summary>"135.2 FPS avg, 76.4 1% low, 1.3 frames over 50 ms per run".</summary>
    private static string FpsLine(double? avg, double? low1, double? hitches)
        => $"{Fps(avg)} FPS avg, {Fps(low1)} 1% low" + (hitches is double h ? string.Create(Ci, $", {h:0.0} frames over 50 ms per run") : "");

    private static void AppendComparisonText(StringBuilder sb, TuneState s, ComparisonRecord c)
    {
        sb.AppendLine($"  {ConfigText.PhaseName(c.Phase)}: {c.Title}");
        sb.AppendLine($"    baseline: {c.Baseline.ShortName} = {ConfigText.Describe(c.Baseline)}");
        foreach (var cand in c.Candidates)
        {
            sb.AppendLine($"    vs {cand.Config.ShortName} ({ConfigText.Change(c.Baseline, cand.Config)})");
            for (int i = 0; i < cand.Rounds.Count; i++)
            {
                var r = cand.Rounds[i];
                string basis = r.Basis == "interp" ? "" : $" (baseline {r.Basis} only)";
                sb.AppendLine(string.Create(Ci,
                    $"       round {i + 1}: {r.AvgFps,6:0.0} FPS vs {r.BaseAvgFps,6:0.0} baseline{basis} -> {Pct(r.DAvgPct)} avg, {Pct(r.DLow1Pct)} 1% low, {Pct(r.DLow01Pct)} 0.1% low"));
            }
            var (word, _) = ConfigText.Verdict(c, cand);
            string who = cand.DecisionIsInverted ? "tuned config vs it: " : "";
            sb.AppendLine($"       {who}{word}: {ConfigText.Explain(c, cand)}");
            sb.AppendLine($"       (rule: {cand.Decision.Reason})");
        }
        if (c.Summary.Length > 0) sb.AppendLine($"    -> {c.Summary}");
        sb.AppendLine();
    }

    private static void AppendRunsText(StringBuilder sb, TuneState s)
    {
        if (s.Runs.Count == 0) return;
        Section(sb, "DETAILS: EVERY RUN");
        bool clock = s.Runs.Any(r => r.CpuMhz != null);
        sb.AppendLine("  #    step                      role        config                    avg FPS  1% low  0.1% low  >50ms  focus  main-thr   GPU  other CPU  server" +
                      (clock ? "   GHz" : "") + "  status");
        foreach (var r in s.Runs)
        {
            var st = r.Stats;
            string status = RunStatus(r);
            string ghz = clock ? " " + (r.CpuMhz is double mhz ? (mhz / 1000).ToString("0.00", Ci) : "-").PadLeft(5) : "";
            sb.AppendLine(string.Create(Ci,
                $"  {r.Index,-4} {ConfigText.PhaseName(r.Phase),-25} {r.Role,-11} {r.Config.ShortName,-25} {(st == null ? "-" : st.AvgFps.ToString("0.0", Ci)),7} {(st == null ? "-" : st.Low1Fps.ToString("0.0", Ci)),7} {(st == null ? "-" : st.Low01Fps.ToString("0.0", Ci)),9} {(st == null ? "-" : st.Over50Ms.ToString(Ci)),6} {r.FocusPct,5:0}% {(r.MainThreadCpuPct is double m ? m.ToString("0", Ci) + "%" : "-"),9} {(r.GpuBusyPct is double g ? g.ToString("0", Ci) + "%" : "-"),5} {(r.BackgroundCores is double b ? b.ToString("0.0", Ci) : "-"),10} {(r.ServerCores is double sv ? sv.ToString("0.0", Ci) : "-"),7}{ghz}  {status}"));
        }
        sb.AppendLine("  other CPU: cores other programs used during the measurement (Windows' own programs, such as its desktop compositor, included).");
        sb.AppendLine("  server: cores the local benchmark server used (in a real match it runs on another machine).");
        if (clock) sb.AppendLine("  GHz: the CPU's average clock during the measurement, all cores (what Task Manager shows as Speed).");
        sb.AppendLine();
    }

    /// <summary>
    /// "ok", "warm-up (not counted)", "check launch: the game started (not counted)", "not counted: something slowed it
    /// down..." (or the game window lost focus) or "FAILED: ..." (also for a warm-up or check launch that failed).
    /// </summary>
    private static string RunStatus(RunRecord r) => r.Role switch
    {
        "throwaway" => r.FailReason == null ? "warm-up (not counted)" : "warm-up FAILED: " + r.FailReason,
        "control" => r.FailReason == null ? "check launch: the game started (not counted)" : "check launch FAILED: " + r.FailReason,
        _ => r.Valid ? "ok"
            : r.Disturbed || r.FocusLost ? "not counted: " + r.FailReason
            : "FAILED: " + r.FailReason,
    };

    private static void Section(StringBuilder sb, string title)
    {
        sb.AppendLine(title);
        sb.AppendLine(new string('-', title.Length));
    }

    private static string Mark(Tone t) => t switch
    {
        Tone.Good => "[+]",
        Tone.Bad => "[x]",
        Tone.Neutral => "[=]",
        _ => "[ ]",
    };

    /// <summary>Word-wraps <paramref name="text"/> at <paramref name="width"/> columns with the given prefixes.</summary>
    public static void AppendWrapped(StringBuilder sb, string first, string rest, string text, int width)
    {
        foreach (var line in Wrap(text, Math.Max(20, width - first.Length)).Select((l, i) => (i == 0 ? first : rest) + l))
            sb.AppendLine(line);
    }

    public static List<string> Wrap(string text, int width)
    {
        var lines = new List<string>();
        var cur = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (cur.Length > 0 && cur.Length + 1 + word.Length > width)
            {
                lines.Add(cur.ToString());
                cur.Clear();
            }
            if (cur.Length > 0) cur.Append(' ');
            cur.Append(word);
        }
        if (cur.Length > 0 || lines.Count == 0) lines.Add(cur.ToString());
        return lines;
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string Fps(double? v) => v is double d ? d.ToString("0.0", Ci) : "-";

    public static string Pct(double v) => DecisionRule.Fmt(v);

    /// <summary>Old name kept for callers: the outcome word of a fine-tuning check.</summary>
    public static string OutcomeText(ExtraOutcome o) => o switch
    {
        ExtraOutcome.Adopted => "ADOPTED",
        ExtraOutcome.NotConfirmed => "not confirmed",
        ExtraOutcome.NoGain => "no gain",
        ExtraOutcome.Slower => "slower",
        ExtraOutcome.Loss => "LOSS",
        ExtraOutcome.Failed => "FAILED",
        ExtraOutcome.Skipped => "skipped",
        ExtraOutcome.Reverted => "dropped",
        ExtraOutcome.NotMeasured => "not measured",
        _ => "not run",
    };

    // =========================================================================================== html

    public static string Html(TuneState s)
    {
        string kind = TuneSummary.KindOf(s);
        var (headline, tone) = TuneSummary.Headline(s);
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>SCPSL Auto-Tune - ").Append(E(TuneSummary.Title(s))).Append(' ').Append(E(s.SessionId)).Append("</title><style>")
          .Append(":root{--bg:#0f1419;--card:#172029;--line:#263241;--text:#d9e2ec;--dim:#8796a8;--acc:#36c5d6;--good:#3fb27f;--bad:#e5534b;--neu:#d4a72c}")
          .Append("*{box-sizing:border-box}body{background:var(--bg);color:var(--text);font:15px/1.5 'Segoe UI',system-ui,sans-serif;margin:0;padding:2rem 1rem}")
          .Append("main{max-width:1100px;margin:auto}h1{font-size:1.6rem;margin:0 0 .25rem;letter-spacing:.04em}h1 b{color:var(--acc)}")
          .Append("h2{font-size:1rem;text-transform:uppercase;letter-spacing:.12em;color:var(--acc);margin:2rem 0 .6rem}")
          .Append(".meta{color:var(--dim);font-size:.9rem}.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:1rem 1.25rem;margin:.75rem 0}")
          .Append(".hero{border-left:6px solid var(--acc)}.hero.good{border-left-color:var(--good)}.hero.bad{border-left-color:var(--bad)}.hero.neutral{border-left-color:var(--neu)}")
          .Append(".big{font-size:1.35rem;font-weight:600;margin:.1rem 0 .5rem}.kv{display:grid;grid-template-columns:150px 1fr;gap:.25rem 1rem}.kv div:nth-child(odd){color:var(--dim)}")
          .Append("table{border-collapse:collapse;width:100%;font-size:.92rem}th,td{padding:.45rem .6rem;border-bottom:1px solid var(--line);text-align:left;vertical-align:top}")
          .Append("th{color:var(--dim);font-weight:600}td.n{text-align:right;font-variant-numeric:tabular-nums}")
          .Append(".pill{display:inline-block;padding:.05rem .55rem;border-radius:99px;font-size:.78rem;font-weight:700;letter-spacing:.04em}")
          .Append(".p-good{background:#1e3d30;color:var(--good)}.p-bad{background:#45201e;color:var(--bad)}.p-neutral{background:#3d3418;color:var(--neu)}.p-info{background:#22303d;color:var(--dim)}")
          .Append(".up{color:var(--good)}.down{color:var(--bad)}.dim{color:var(--dim)}code{background:#0b1015;padding:.1rem .35rem;border-radius:4px;font-size:.88em}")
          .Append("details{margin:.5rem 0}summary{cursor:pointer;color:var(--acc);font-weight:600}ul{margin:.25rem 0;padding-left:1.25rem}")
          .Append("</style></head><body><main>");

        sb.Append("<h1>SL <b>AUTO-TUNE</b></h1><div class=\"meta\">").Append(E(Capital(TuneSummary.Title(s)))).Append(" report &middot; session <code>")
          .Append(E(s.SessionId)).Append("</code>");
        if (s.ToolVersion.Length > 0) sb.Append(" &middot; version ").Append(E(s.ToolVersion));
        if (s.CreatedUtc != default) sb.Append(" &middot; ").Append(E(s.CreatedUtc.ToString("yyyy-MM-dd HH:mm", Ci))).Append(" UTC");
        if (TuneSummary.Duration(s) is string tookHtml) sb.Append(" &middot; took ").Append(E(tookHtml));
        sb.Append("</div><div class=\"meta\">").Append(E(s.Profile.OneLine())).Append("</div>");
        if (TuneSummary.Noise(s) is { } noise)
            sb.Append("<div class=\"meta\">").Append(E(Capital(noise.Value))).Append(": <span class=\"")
              .Append(noise.Tone == Tone.Good ? "up" : noise.Tone == Tone.Bad ? "down" : "dim").Append("\">").Append(E(noise.Meaning)).Append("</span></div>");
        if (TuneSummary.Clock(s) is { } clockInfo)
            sb.Append("<div class=\"meta\">").Append(E(Capital(clockInfo.Text))).Append("</div>");
        if (TuneSummary.Server(s) is { } server)
            sb.Append("<div class=\"meta\">").Append(E(Capital(server.Text))).Append("</div>");
        if (TuneSummary.PriorityLeft(s) is string leftHtml)
            sb.Append("<div class=\"meta\">").Append(E(Capital(leftHtml))).Append("</div>");
        foreach (var crash in TuneSummary.Crashes(s))
            sb.Append("<div class=\"meta\">Crashes: ").Append(E(crash)).Append("</div>");
        if (TuneSummary.Bottleneck(s) is { } limit)
            sb.Append("<div class=\"meta\">Frame rate limited by ").Append(E(limit.Text)).Append("</div>");

        // ---- result
        sb.Append("<div class=\"card hero ").Append(ToneClass(tone)).Append("\"><div class=\"big\">").Append(E(Capital(headline))).Append("</div>");
        if (kind == "tune" && s.Final != null)
        {
            sb.Append("<div class=\"kv\"><div>Config</div><div>").Append(E(ConfigText.Describe(s.Final))).Append(" <span class=\"dim\">(")
              .Append(E(KeptSettings(s) ?? s.Final.ShortName)).Append(")</span></div>");
            if (s.FinalVsCurrentPct is double vc && !s.KeptCurrent)
                sb.Append("<div>vs yours</div><div>").Append(Delta(vc)).Append(" average FPS")
                  .Append(s.FinalVsCurrentLow1Pct is double vl ? ", " + Delta(vl) + " 1% lows" : "").Append(" <span class=\"dim\">(your boot.config before the tune)</span></div>");
            sb.Append("<div>Why</div><div>").Append(E(s.FinalReason)).Append("</div>");
            if (s.FinalVsPriorPct is double vp && s.Final.Hash != s.Prior.Hash)
                sb.Append("<div>vs rule-based</div><div>").Append(Delta(vp)).Append(" average FPS</div>");
            if (s.Affinity is { Outcome: AffinityOutcome.Faster } aff)
                sb.Append("<div>CPU affinity</div><div>").Append(E(AffinityFinding(aff))).Append(' ').Append(KeepCpusHtml(aff.LaunchOption)).Append("</div>");
            if (s.Priority is { Outcome: AffinityOutcome.Faster } prio)
                sb.Append("<div>Priority</div><div>").Append(E(PriorityFinding(prio))).Append(" Game priority (menu 7) sets it each time the game starts.</div>");
            sb.Append("<div>Applied</div><div>").Append(s.Applied ? "yes &middot; undo with <code>" + UndoCommand + "</code>" : "no &middot; apply with <code>scpsl-auto-tune apply --from \"" + E(SessionName(s)) + "\"</code>").Append("</div></div>");
        }
        else if (kind == "tune" && s.Aborted)
        {
            sb.Append("<div class=\"dim\">").Append(E(s.AbortReason)).Append("</div>");
        }
        sb.Append("</div>");

        if (kind == "bench") AppendAbHtml(sb, s);
        if (kind == "apitest") AppendApiHtml(sb, s);
        if (kind == "affinity") AppendAffinityHtml(sb, s);

        if (kind == "tune")
        {
            var steps = TuneSummary.Steps(s);
            if (steps.Count > 0)
            {
                sb.Append("<h2>What was tested</h2><div class=\"card\"><table><tr><th>Step</th><th>Result</th><th>Tried</th><th>Numbers</th></tr>");
                foreach (var r in steps)
                {
                    sb.Append("<tr><td><b>").Append(E(r.Step)).Append("</b></td><td><span class=\"pill p-").Append(ToneClass(r.Tone)).Append("\">")
                      .Append(E(r.Result)).Append("</span></td><td>").Append(E(r.Tried)).Append("</td><td class=\"dim\">").Append(E(r.Details)).Append("</td></tr>");
                }
                sb.Append("</table></div>");
            }
        }

        if (s.Applied && s.AppliedChanges.Count > 0)
        {
            sb.Append("<h2>Changes applied to your game</h2><div class=\"card\"><ul>");
            foreach (var c in s.AppliedChanges) sb.Append("<li><code>").Append(E(TuneSummary.ChangeLine(c))).Append("</code></li>");
            sb.Append("</ul></div>");
        }

        if (kind == "tune" && s.Final != null)
        {
            sb.Append("<h2>boot.config after the tune</h2><div class=\"card\"><table><tr><th>Key</th><th>Value</th></tr>");
            foreach (var (k, v) in s.Final.ManagedValues())
                sb.Append("<tr><td><code>").Append(E(k)).Append("</code></td><td>").Append(v == null ? "<span class=\"dim\">absent</span>" : E(v)).Append("</td></tr>");
            foreach (var (k, why) in ManagedKeys.InertRemoved)
                sb.Append("<tr><td><code>").Append(E(k)).Append("</code></td><td><span class=\"dim\">removed if present (").Append(E(why)).Append(")</span></td></tr>");
            sb.Append("<tr><td>registry.txt graphics API</td><td>").Append((int)s.Final.Api).Append(" (").Append(E(s.Final.Api.DisplayName())).Append(")</td></tr></table>")
              .Append("<div class=\"dim\">Every other line of boot.config, build-guid included, is left as it was.</div></div>");
        }

        if (kind == "tune" && s.PriorReasons.Count > 0)
        {
            sb.Append("<h2>Starting point</h2><div class=\"card\"><div>The search started from ").Append(E(ConfigText.Describe(s.Prior)))
              .Append(" (<code>").Append(E(s.Prior.ShortName)).Append("</code>), from what measured best on users' PCs:</div><ul>");
            foreach (var r in s.PriorReasons) sb.Append("<li>").Append(E(r)).Append("</li>");
            sb.Append("</ul></div>");
        }

        sb.Append("<h2>How to read this</h2><div class=\"card\"><ul>");
        foreach (var line in HowToReadFor(s)) sb.Append("<li>").Append(E(line)).Append("</li>");
        sb.Append("</ul></div>");

        if (s.Comparisons.Count > 0)
        {
            sb.Append("<h2>Details</h2><details><summary>Every comparison (").Append(s.Comparisons.Count).Append(")</summary>");
            foreach (var c in s.Comparisons) AppendComparisonHtml(sb, c);
            sb.Append("</details>");
        }
        if (s.Runs.Count > 0)
        {
            bool clock = s.Runs.Any(r => r.CpuMhz != null);
            sb.Append("<details><summary>Every run (").Append(s.Runs.Count).Append(")</summary><div class=\"card\"><table><tr><th>#</th><th>Step</th><th>Role</th><th>Config</th><th>avg</th><th>1% low</th><th>0.1% low</th><th>p99 ms</th><th>&gt;50 ms</th><th>focus</th><th title=\"CPU cores other programs used during the measurement\">other CPU</th><th title=\"CPU cores the local benchmark server used during the measurement\">server</th>")
              .Append(clock ? "<th title=\"the CPU's average clock during the measurement, all cores\">GHz</th>" : "").Append("<th>status</th></tr>");
            foreach (var r in s.Runs)
            {
                var st = r.Stats;
                sb.Append("<tr><td class=\"n\">").Append(r.Index).Append("</td><td>").Append(E(ConfigText.PhaseName(r.Phase))).Append("</td><td>").Append(E(r.Role))
                  .Append("</td><td><code>").Append(E(r.Config.ShortName)).Append("</code></td><td class=\"n\">").Append(st?.AvgFps.ToString("0.0", Ci) ?? "-")
                  .Append("</td><td class=\"n\">").Append(st?.Low1Fps.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">").Append(st?.Low01Fps.ToString("0.0", Ci) ?? "-")
                  .Append("</td><td class=\"n\">").Append(st?.P99Ms.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">").Append(st?.Over50Ms.ToString(Ci) ?? "-")
                  .Append("</td><td class=\"n\">").Append(r.FocusPct.ToString("0", Ci)).Append("%</td><td class=\"n\">")
                  .Append(r.BackgroundCores is double bg ? bg.ToString("0.0", Ci) : "-").Append("</td><td class=\"n\">")
                  .Append(r.ServerCores is double sv ? sv.ToString("0.0", Ci) : "-").Append("</td><td>")
                  .Append(clock ? (r.CpuMhz is double mhz ? (mhz / 1000).ToString("0.00", Ci) : "-") + "</td><td>" : "")
                  .Append(r.Valid ? "ok"
                      : "<span class=\"" + (r.Disturbed || r.FocusLost || r.FailReason == null ? "dim" : "down") + "\">" + E(RunStatus(r)) + "</span>").Append("</td></tr>");
            }
            sb.Append("</table></div></details>");
        }
        if (s.Notes.Count > 0)
        {
            sb.Append("<h2>Notes</h2><div class=\"card\"><ul>");
            foreach (var n in s.Notes) sb.Append("<li>").Append(E(n)).Append("</li>");
            sb.Append("</ul></div>");
        }
        sb.Append("<p class=\"dim\">Undo: <code>").Append(UndoCommand).Append("</code> (or ").Append(E(UndoSteam)).Append(")</p></main></body></html>");
        return sb.ToString();
    }

    private static void AppendAbHtml(StringBuilder sb, TuneState s)
    {
        var ab = TuneSummary.Ab(s);
        if (ab == null) return;
        sb.Append("<h2>A/B result</h2><div class=\"card\"><table><tr><th></th><th>Config</th><th>avg FPS</th><th>1% low</th></tr>")
          .Append("<tr><td>A (baseline)</td><td><code>").Append(E(ab.A.ShortName)).Append("</code></td><td class=\"n\">").Append(Fps(ab.AvgA)).Append("</td><td class=\"n\">").Append(Fps(ab.Low1A)).Append("</td></tr>")
          .Append("<tr><td>B</td><td><code>").Append(E(ab.B.ShortName)).Append("</code> <span class=\"dim\">").Append(E(ConfigText.Change(ab.A, ab.B))).Append("</span></td><td class=\"n\">")
          .Append(Fps(ab.AvgB)).Append("</td><td class=\"n\">").Append(Fps(ab.Low1B)).Append("</td></tr></table>")
          .Append("<p>B vs A: ").Append(Delta(ab.AvgPct)).Append(" avg, ").Append(Delta(ab.Low1Pct)).Append(" 1% low, ").Append(Delta(ab.Low01Pct)).Append(" 0.1% low &middot; ")
          .Append("<span class=\"pill p-").Append(ToneClass(ab.Tone)).Append("\">").Append(E(ab.Verdict)).Append("</span></p></div>");
    }

    private static void AppendApiHtml(StringBuilder sb, TuneState s)
    {
        var rec = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
        if (rec == null) return;
        var ranks = TuneSummary.RankApis(s, rec);
        var pick = ranks.First(r => r.IsPick);
        sb.Append("<h2>Graphics APIs</h2><div class=\"card\"><table><tr><th>#</th><th>API</th><th>Settings</th><th>avg FPS</th><th>1% low</th><th>vs ")
          .Append(E(pick.Api.DisplayName())).Append("</th><th>Verdict</th></tr>");
        int i = 1;
        foreach (var r in ranks)
        {
            sb.Append("<tr><td class=\"n\">").Append(i++).Append("</td><td><b>").Append(E(r.Api.DisplayName())).Append("</b></td><td><code>").Append(E(r.Config.ShortName))
              .Append("</code></td><td class=\"n\">").Append(Fps(r.AvgFps)).Append("</td><td class=\"n\">").Append(Fps(r.Low1Fps)).Append("</td><td class=\"n\">")
              .Append(r.Failed ? "-" : r.IsPick ? "&mdash;" : Delta(r.VsPickPct)).Append("</td><td><span class=\"pill p-").Append(ToneClass(r.Tone)).Append("\">")
              .Append(E(r.Verdict)).Append("</span></td></tr>");
        }
        sb.Append("</table><div class=\"dim\">").Append(E(ApiTestHow(s))).Append("</div></div>");
    }

    private static void AppendAffinityHtml(StringBuilder sb, TuneState s)
    {
        var rows = TuneSummary.AffinityTest(s);
        if (rows.Count == 0 && TuneSummary.PriorityTest(s) == null) return;
        var b = TuneSummary.AffinityTestBaseline(s);
        sb.Append(s.Priority != null ? "<h2>Sets of CPUs and priority</h2><div class=\"card\">" : "<h2>Sets of CPUs</h2><div class=\"card\">");
        if (b != null) sb.Append("<div class=\"dim\">Settings: ").Append(E(b.Config)).Append("</div>");
        sb.Append("<table><tr><th>Kept on</th><th>CPUs</th><th>avg FPS</th><th>1% low</th>")
          .Append("<th title=\"frames over 50 ms per run\">&gt;50 ms</th><th>&Delta; avg</th><th>&Delta; 1% low</th><th>&Delta; 0.1% low</th><th>Verdict</th></tr>");
        if (b != null)
            sb.Append("<tr><td><b>Every CPU</b><div class=\"dim\">as Windows schedules the game</div></td><td>")
              .Append(E(CpuAffinity.CpuList(s.Profile.Cpu.AllMask))).Append("</td><td class=\"n\">").Append(Fps(b.AvgFps)).Append("</td><td class=\"n\">")
              .Append(Fps(b.Low1Fps)).Append("</td><td class=\"n\">").Append(b.HitchesPerRun?.ToString("0.0", Ci) ?? "-")
              .Append("</td><td></td><td></td><td></td><td><span class=\"pill p-info\">BASELINE</span></td></tr>");
        foreach (var r in rows)
        {
            var a = r.Result;
            sb.Append("<tr><td><b>").Append(E(Capital(a.Title))).Append("</b><div class=\"dim\">").Append(E(r.Reason))
              .Append(r.Smoother ? E(". The 1% and 0.1% lows were better in every round (fewer stutters).") : "").Append("</div></td><td>").Append(E(a.Cpus))
              .Append("</td><td class=\"n\">").Append(Fps(r.AvgFps)).Append("</td><td class=\"n\">").Append(Fps(r.Low1Fps)).Append("</td><td class=\"n\">")
              .Append(r.HitchesPerRun?.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">")
              .Append(a.ConfirmAvgPct is double d1 ? Delta(d1) : "-").Append("</td><td class=\"n\">")
              .Append(a.ConfirmLow1Pct is double d2 ? Delta(d2) : "-").Append("</td><td class=\"n\">")
              .Append(a.ConfirmLow01Pct is double d3 ? Delta(d3) : "-").Append("</td><td><span class=\"pill p-").Append(ToneClass(r.Tone)).Append("\">")
              .Append(E(r.Verdict)).Append("</span></td></tr>");
        }
        if (TuneSummary.PriorityTest(s) is { } pr)
        {
            var p = pr.Result;
            sb.Append("<tr><td><b>High priority</b><div class=\"dim\">").Append(E(GamePriority.Words)).Append(". ").Append(E(pr.Reason))
              .Append(pr.Smoother ? E(". The 1% and 0.1% lows were better in every round (fewer stutters).") : "").Append("</div></td><td>every CPU")
              .Append("</td><td class=\"n\">").Append(Fps(pr.AvgFps)).Append("</td><td class=\"n\">").Append(Fps(pr.Low1Fps)).Append("</td><td class=\"n\">")
              .Append(pr.HitchesPerRun?.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">")
              .Append(p.ConfirmAvgPct is double p1 ? Delta(p1) : "-").Append("</td><td class=\"n\">")
              .Append(p.ConfirmLow1Pct is double p2 ? Delta(p2) : "-").Append("</td><td class=\"n\">")
              .Append(p.ConfirmLow01Pct is double p3 ? Delta(p3) : "-").Append("</td><td><span class=\"pill p-").Append(ToneClass(pr.Tone)).Append("\">")
              .Append(E(pr.Verdict)).Append("</span></td></tr>");
        }
        sb.Append("</table>");
        if (rows.FirstOrDefault(r => r.Result.Best) is { } best)
            sb.Append("<p><b>To use it:</b> ").Append(KeepCpusHtml(best.Result.LaunchOption)).Append("</p>");
        if (s.Priority is { Outcome: AffinityOutcome.Faster })
            sb.Append("<p><b>High priority:</b> Game priority (menu 7) sets it each time the game starts.</p>");
        foreach (var line in AffinityTestHowFor(s)) sb.Append("<div class=\"dim\">").Append(E(line)).Append("</div>");
        sb.Append("</div>");
    }

    /// <summary>How to keep the game on some CPUs when you play (HTML): Game priority, or the Steam launch option.</summary>
    private static string KeepCpusHtml(string launchOption)
        => "boot.config cannot set this. Game priority (menu 7) keeps the game on these CPUs each time it starts; or, without it, in Steam, " +
           "right-click SCP: Secret Laboratory &gt; Properties &gt; General &gt; Launch Options and enter <code>" + E(launchOption) +
           "</code> (keep any options you already use after <code>%command%</code>). A console window may flash when the game starts. Clear " +
           "the launch option to undo it, if the game no longer starts, and before you change the CPU or turn SMT/Hyper-Threading on or off.";

    private static void AppendComparisonHtml(StringBuilder sb, ComparisonRecord c)
    {
        sb.Append("<div class=\"card\"><b>").Append(E(ConfigText.PhaseName(c.Phase))).Append("</b> &middot; ").Append(E(c.Title))
          .Append("<div class=\"dim\">baseline <code>").Append(E(c.Baseline.ShortName)).Append("</code> = ").Append(E(ConfigText.Describe(c.Baseline))).Append("</div>")
          .Append("<table><tr><th>Candidate</th><th>Round</th><th>FPS</th><th>Baseline</th><th>&Delta; avg</th><th>&Delta; 1% low</th><th>&Delta; 0.1% low</th></tr>");
        foreach (var cand in c.Candidates)
        {
            for (int i = 0; i < cand.Rounds.Count; i++)
            {
                var r = cand.Rounds[i];
                sb.Append("<tr><td>").Append(i == 0 ? "<code>" + E(cand.Config.ShortName) + "</code><div class=\"dim\">" + E(ConfigText.Change(c.Baseline, cand.Config)) + "</div>" : "")
                  .Append("</td><td class=\"n\">").Append(i + 1).Append("</td><td class=\"n\">").Append(r.AvgFps.ToString("0.0", Ci)).Append("</td><td class=\"n\">")
                  .Append(r.BaseAvgFps.ToString("0.0", Ci)).Append("</td><td class=\"n\">").Append(Delta(r.DAvgPct)).Append("</td><td class=\"n\">").Append(Delta(r.DLow1Pct))
                  .Append("</td><td class=\"n\">").Append(Delta(r.DLow01Pct)).Append("</td></tr>");
            }
            var (word, tone) = ConfigText.Verdict(c, cand);
            sb.Append("<tr><td colspan=\"7\"><span class=\"pill p-").Append(ToneClass(tone)).Append("\">").Append(E((cand.DecisionIsInverted ? "TUNED " : "") + word))
              .Append("</span> ").Append(E(ConfigText.Explain(c, cand))).Append(" <span class=\"dim\">(").Append(E(cand.Decision.Reason)).Append(")</span></td></tr>");
        }
        sb.Append("</table>");
        if (c.Summary.Length > 0) sb.Append("<div class=\"dim\">").Append(E(c.Summary)).Append("</div>");
        sb.Append("</div>");
    }

    private static string ToneClass(Tone t) => t switch
    {
        Tone.Good => "good",
        Tone.Bad => "bad",
        Tone.Neutral => "neutral",
        _ => "info",
    };

    private static string Delta(double v) => $"<span class=\"{(v >= 0.05 ? "up" : v <= -0.05 ? "down" : "dim")}\">{E(Pct(v))}</span>";

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
}
