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
public static partial class ReportBuilder
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    public const string UndoCommand = "scpsl-auto-tune restore";
    public const string UndoSteam = "Steam -> SCP: Secret Laboratory -> Properties -> Installed Files -> Verify integrity of game files";

    /// <summary>The "how to read this" lines, shared by the reports and the console.</summary>
    public static readonly string[] HowToRead =
    {
        "avg FPS: the average frame rate over the measured part of a run (the same scripted fight every time).",
        "1% low / 0.1% low: the frame rate of the slowest 1% / 0.1% of frames. Higher means fewer stutters.",
        "Each comparison takes turns: the best so far (the baseline), the test, the baseline, the test, the baseline. Every " +
        "test run is compared with the baseline runs around it, so slow drift (heat, background tasks) cancels out.",
        "FASTER: faster in every round (all but one from 3 rounds on), by at least 1.5% average FPS overall (1% lows at most " +
        "2% worse). SMOOTHER wins too: 1% lows at least 4% better (average at most 1% worse). The bar rises on a PC whose runs " +
        "vary more (Noise, at the top) and falls on a steady one, down to 0.9%. A smaller gain counts too when it is certain: " +
        "better in every round, by more than chance explains. A close call gets more rounds. Anything else is noise, and the " +
        "setting stays.",
        "± after a difference: its 95% margin. A difference smaller than that can be chance.",
        "Rounds: two for each setting. One that is not faster in its first round is dropped, because a win needs nearly every " +
        "round; one whose gain is nearly certain gets up to six.",
        "Quick check: one round; only a setting that looks faster (+0.5% average or +3% 1% lows) gets a full comparison.",
        "Final check: the result against Northwood's stock config, and against your settings before the tune when you had " +
        "your own, on fresh runs. Your settings are only replaced by something clearly faster; for a small gain, the rounds the " +
        "search measured of the same two count as well.",
        "Not counted: a run that another program slowed down, or in which the game lost focus, is measured again. A failed " +
        "run is retried; a setting is dropped only when the game fails with it twice and runs fine without it.",
    };

    /// <summary>How the screen mode step works, for the tunes that had one.</summary>
    public const string ScreenHow =
        "Screen mode: your game was set to exclusive full screen, so DirectX 11 was measured in borderless full screen as well. " +
        "One round is enough there when the difference is 6% or more. Northwood's stock config and your own settings ran in " +
        "exclusive full screen, as your game was set.";

    /// <summary>How the game settings step works, for the tunes that had one.</summary>
    public const string GameSettingsHow =
        "Game settings: measured because you said yes. One that is clearly faster in its first round (3% or more) needs no second " +
        "one; one with less than 1% in it stays as you have it. Northwood's stock config and your own settings ran with the game " +
        "settings you had.";

    /// <summary>The how-to-read lines that apply to this kind of session (tune, apitest, bench, affinity).</summary>
    public static IEnumerable<string> HowToReadFor(TuneState s) => TuneSummary.KindOf(s) switch
    {
        "tune" => HowToRead.Concat(new[] { (Tuner.ScreenPhase, ScreenHow), (Tuner.GameSettingsPhase, GameSettingsHow) }
            .Where(x => s.Comparisons.Any(c => c.Phase == x.Item1)).Select(x => x.Item2)),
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
        "few with the setting and a few without it (Match recording, menu 7) and compare their hitches.",
    };

    /// <summary>What the benchmark cannot show about high priority (for sessions that measured it).</summary>
    public const string PriorityHow =
        "High priority (" + GamePriority.Words + ") matters most when other programs want the CPU, the disk or the GPU at " +
        "the same time as the game; the benchmark runs with nothing else open, so it can show less than real play does. " +
        "Game priority (menu 8) sets it each time the game starts.";

    /// <summary>The lines of <see cref="AffinityTestHow"/>, and <see cref="PriorityHow"/> when the session measured high priority.</summary>
    public static IEnumerable<string> AffinityTestHowFor(TuneState s)
        => s.Priority != null ? AffinityTestHow.Append(PriorityHow) : AffinityTestHow;

    /// <summary>
    /// How to keep the game on some CPUs when you play: Game priority (it sets the CPUs each time the game starts), or a
    /// Steam launch option (which follows on a line of its own).
    /// </summary>
    public const string KeepCpusHow =
        "boot.config cannot set this. Game priority (menu 8) keeps the game on these CPUs each time it starts; or, without it, use a " +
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
        if (TuneSummary.VulkanLayers(s) is string layers) AppendWrapped(sb, "Vulkan   ", "         ", Capital(layers) + ".", 110);
        if (TuneSummary.Bottleneck(s) is { } limit) sb.AppendLine($"Limit    {Capital(limit.Text)}");
        if (TuneSummary.Held(s) is string held) AppendWrapped(sb, "Capped   ", "         ", Capital(held) + ".", 110);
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

        if (MoreFps.Of(s) is { Count: > 0 } more)
        {
            Section(sb, "MORE FPS ON THIS PC");
            foreach (var m in more) AppendWrapped(sb, $"  {m.Title.PadRight(18)}", new string(' ', 20), m.Text, 100);
            sb.AppendLine();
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
            if (s.Final.Borderless) sb.AppendLine($"  registry.txt: {ScreenModes.Key} = 1 ({ScreenModes.Words(ScreenMode.Borderless)})");
            if (s.Final.Tweaks != GameTweak.None) sb.AppendLine($"  registry.txt: {GameTweaks.Words(s.Final.Tweaks)}");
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
                          (ConfigText.AsYouHadIt(s.Final) is { Length: > 0 } yours ? $" (your settings before the tune, {yours})" : " (your boot.config before the tune)"));
        if (s.FinalVsPriorPct is double vp && s.Final.Hash != s.Prior.Hash)
            sb.AppendLine($"  vs rule-based config  {Pct(vp)} average FPS (the starting point of the search)");
        if (s.ExtrasGainPct is double eg && s.BeforeExtras != null && s.Final.Hash != s.BeforeExtras.Hash)
            sb.AppendLine($"  Fine-tuning  {Pct(eg)} average FPS" + (s.ExtrasGainLow1Pct is double el ? $", {Pct(el)} 1% lows" : ""));
        AppendWrapped(sb, "  Why          ", "               ", s.FinalReason, 100);
        if (TuneSummary.InPlay(s) is string inPlay && ResultNumbers.Of(s) != null)
            AppendWrapped(sb, "  In play      ", "               ", Capital(inPlay) + ".", 100);
        if (TuneSummary.BorderlessNote(s) is string screen)
            AppendWrapped(sb, "  Screen mode  ", "               ", Capital(screen) + ".", 100);
        if (s.Affinity is { Outcome: AffinityOutcome.Faster } fa)
            AppendLaunchOption(sb, "  CPU affinity ", AffinityFinding(fa) + " " + KeepCpusHow, fa.LaunchOption);
        if (s.Priority is { Outcome: AffinityOutcome.Faster } fp)
            AppendWrapped(sb, "  Priority     ", "               ", PriorityFinding(fp) + " Game priority (menu 8) sets it each time the game starts.", 100);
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
            ? AffinityFinding(a) + " boot.config cannot set this. Game priority (menu 8) keeps the game on these CPUs each time it starts; or, " +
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
        if (TuneSummary.ScreenResult(s) is string screen) AppendWrapped(sb, "  ", "  ", screen + ".", 100);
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
            AppendWrapped(sb, "  High priority: ", "                 ", "Game priority (menu 8) sets it each time the game starts.", 100);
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
        // As wide as the longest name ("dx11 w3 m3 nobatch borderless").
        int cw = Math.Clamp(s.Runs.Max(r => r.Config.ShortName.Length), 25, 44);
        sb.AppendLine("  #    step                      role        " + "config".PadRight(cw) + " avg FPS  1% low  0.1% low  >50ms  focus  main-thr   GPU  other CPU  server" +
                      (clock ? "   GHz" : "") + "  status");
        foreach (var r in s.Runs)
        {
            var st = r.Stats;
            string status = RunStatus(r);
            string ghz = clock ? " " + (r.CpuMhz is double mhz ? (mhz / 1000).ToString("0.00", Ci) : "-").PadLeft(5) : "";
            sb.AppendLine(string.Create(Ci,
                $"  {r.Index,-4} {ConfigText.PhaseName(r.Phase),-25} {r.Role,-11} {r.Config.ShortName.PadRight(cw)} {(st == null ? "-" : st.AvgFps.ToString("0.0", Ci)),7} {(st == null ? "-" : st.Low1Fps.ToString("0.0", Ci)),7} {(st == null ? "-" : st.Low01Fps.ToString("0.0", Ci)),9} {(st == null ? "-" : st.Over50Ms.ToString(Ci)),6} {r.FocusPct,5:0}% {(r.MainThreadCpuPct is double m ? m.ToString("0", Ci) + "%" : "-"),9} {(r.GpuBusyPct is double g ? g.ToString("0", Ci) + "%" : "-"),5} {(r.BackgroundCores is double b ? b.ToString("0.0", Ci) : "-"),10} {(r.ServerCores is double sv ? sv.ToString("0.0", Ci) : "-"),7}{ghz}  {status}"));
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
}
