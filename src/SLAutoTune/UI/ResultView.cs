using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Util;
using SLAutoTune.Core.Search;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.UI;

/// <summary>Shows the result of a tune, A/B test or API test in the console: the outcome first, details after.</summary>
public static class ResultView
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    public static void Show(ConsoleUi ui, TuneState s, string sessionDir)
    {
        switch (TuneSummary.KindOf(s))
        {
            case "bench": Bench(ui, s, sessionDir); break;
            case "apitest": ApiTest(ui, s, sessionDir); break;
            case "affinity": AffinityTest(ui, s, sessionDir); break;
            default: Tune(ui, s, sessionDir); break;
        }
    }

    /// <summary>True when <paramref name="sessionDir"/> is the tune 'tune --resume' would continue.</summary>
    private static bool IsActiveSession(string sessionDir)
    {
        try
        {
            if (!File.Exists(AppPaths.ActiveSessionFile)) return false;
            string active = File.ReadAllText(AppPaths.ActiveSessionFile).Trim();
            return string.Equals(Path.GetFullPath(active).TrimEnd('\\', '/'), Path.GetFullPath(sessionDir).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    public static void Tune(ConsoleUi ui, TuneState s, string sessionDir)
    {
        var (headline, tone) = TuneSummary.Headline(s);
        var rows = new List<Span[]> { new[] { S(Cap(headline), ToneColor(tone)) } };
        string title = s.Finished ? $"{TuneSummary.Title(s)} complete" : s.Aborted ? $"{TuneSummary.Title(s)} stopped" : $"{TuneSummary.Title(s)} not finished";
        rows.AddRange(Figures(ui, ResultNumbers.Of(s)));
        if (s.Final != null)
        {
            rows.Add(new[] { S("") });
            rows.Add(new[] { S("Config   ", Dim), S(ConfigText.Describe(s.Final), Strong) });
            if (ReportBuilder.KeptSettings(s) is string keptText)
                rows.Add(new[] { S("         ", Dim), S($"({keptText})", Text) });
            if (s.FinalVsCurrentPct is double vc && !s.KeptCurrent && s.FinalVsStockPct is double vs)
                rows.Add(new[] { S("Stock    ", Dim), S($"{(vs >= 0 ? "+" : "")}{vs.ToString("0.0", Ci)}% average FPS vs {ConfigText.StockWords(s.Final)}" +
                    (ConfigText.AsYouHadIt(s.Final) is { Length: > 0 } yours ? $" ({yours})" : ""), Text) });
            rows.Add(new[] { S("Applied  ", Dim), s.KeptCurrent
                ? S("nothing to change: your boot.config stays as it is", Neutral)
                : s.Applied ? S("yes: active the next time you start SCP:SL", Good) : S("no (see Next below)", Neutral) });
            if (s.Affinity is { Outcome: AffinityOutcome.Faster } aff)
                rows.Add(new[] { S("CPUs     ", Dim), S($"the game kept on {aff.Title} (CPUs {aff.Cpus}): {aff.Note}; Game priority or a Steam launch option does it (see Next)", Good) });
            if (s.Priority is { Outcome: AffinityOutcome.Faster } prio)
                rows.Add(new[] { S("Priority ", Dim), S($"the game at high priority: {prio.Note}; Game priority sets it when you play (see Next)", Good) });
        }
        if (TuneSummary.Held(s) is string held)
            rows.Add(new[] { S("Capped   ", Dim), S(Cap(held), Bad) });
        if (TuneSummary.InPlay(s) is string play)
            rows.Add(new[] { S("In play  ", Dim), S(Cap(play), Neutral) });
        if (TuneSummary.BorderlessNote(s) is string screen)
            rows.Add(new[] { S("Screen   ", Dim), S(Cap(screen), Neutral) });
        if (TuneSummary.Noise(s) is { } noise)
            rows.Add(new[] { S("Noise    ", Dim), S(Cap(noise.Value) + "; ", Text), S(noise.Meaning, ToneColor(noise.Tone)) });
        if (TuneSummary.Clock(s) is { Tone: Tone.Neutral } clock)
            rows.Add(new[] { S("Clock    ", Dim), S(Cap(clock.Text), Text) });
        if (TuneSummary.Server(s) is { } server)
            rows.Add(new[] { S("Server   ", Dim), S(Cap(server.Text), Text) });
        if (TuneSummary.PriorityLeft(s) is string left)
            rows.Add(new[] { S("Priority ", Dim), S(Cap(left), Neutral) });
        if (TuneSummary.Duration(s) is string took)
            rows.Add(new[] { S("Took     ", Dim), S(took, Text) });
        var crashes = TuneSummary.Crashes(s);
        for (int i = 0; i < crashes.Count; i++)
            rows.Add(new[] { S(i == 0 ? "Crashes  " : "         ", Dim), S(crashes[i], Text) });
        if (TuneSummary.VulkanLayers(s) is string layers)
            rows.Add(new[] { S("Vulkan   ", Dim), S(Cap(layers), Text) });
        if (TuneSummary.Bottleneck(s) is { } limit)
            rows.Add(new[] { S("Limit    ", Dim), S(Cap(limit.Text), Text) });
        // An unfinished tune: what it had found so far (a finished one shows its config above).
        if (s.Final == null && s.Best != null)
            rows.Add(new[] { S("Best so far  ", Dim), S(ConfigText.Describe(s.Best), Text) });
        ui.Card(title, s.Finished ? tone : s.Aborted ? Tone.Bad : Tone.Info, rows);

        var steps = TuneSummary.Steps(s);
        if (steps.Count > 0)
        {
            ui.Heading("What was tested");
            foreach (var r in steps)
            {
                ui.Line(S("    " + ui.ToneMark(r.Tone) + " ", ToneColor(r.Tone)), S(r.Step.PadRight(24, '.') + " ", Text),
                    S(UiText.Cap(r.Result), r.Tone == Tone.Good ? Good : r.Tone == Tone.Bad ? Bad : Strong));
                if (r.Details.Length > 0) ui.Wrapped("        ", UiText.Cap(r.Details), Dim);
            }
            string legend = $"    {ui.G.Up} Faster setting found   {ui.G.Same} Kept (nothing clearly faster)   {ui.G.Fail} Failed   {ui.G.Dot} Not tested";
            if (legend.Length > ui.Width) legend = $"    {ui.G.Up} Faster   {ui.G.Same} Kept   {ui.G.Fail} Failed   {ui.G.Dot} Not tested";
            ui.Line(S(legend, Dim));
        }

        if (s.Applied && s.AppliedChanges.Count > 0)
        {
            ui.Heading("Changes applied to your game");
            foreach (var c in s.AppliedChanges) ui.Line(S("    " + Arrows(ui, TuneSummary.ChangeLine(c)), Text));
        }

        More(ui, s);
        ui.Heading("Next");
        var next = new List<(string Text, string? Option)>();
        if (s.KeptCurrent) next.Add(("Play as before: your settings measured as fast as anything the tune tried.", null));
        else if (s.Applied) next.Add(("Start SCP:SL and play: the new settings are active.", null));
        else if (s.Final != null) next.Add(($"Apply this result: scpsl-auto-tune apply --from \"{sessionDir}\"", null));
        if (s.Affinity is { Outcome: AffinityOutcome.Faster } faster)
            next.Add(($"Optional: keep the game on {faster.Title} (CPUs {faster.Cpus}), which measured faster. boot.config cannot do that: Game priority " +
                      "(menu 8) does it each time the game starts; or, without it, use a Steam launch option.", faster.LaunchOption));
        if (s.Priority is { Outcome: AffinityOutcome.Faster })
            next.Add(("Optional: run the game at high priority, which measured faster: Game priority (menu 8) sets it each time the game starts.", null));
        if (s.Final is { } f && f.Api.IsModern())
            next.Add(($"{f.Api.DisplayName()} compiles shaders the first time it needs them: after GPU driver or game updates, run the shader warm-up (menu 6, 'scpsl-auto-tune warmup') so the first matches don't stutter.", null));
        if (!s.Finished && s.Runs.Any(r => r.Counted) && IsActiveSession(sessionDir))
            next.Insert(0, ("Continue this tune later: menu R, or 'scpsl-auto-tune tune --resume'. Finished comparisons are kept; the interrupted one runs again.", null));
        next.Add(($"Undo everything: {ReportBuilder.UndoCommand} (menu 13), or Steam > Verify integrity of game files.", null));
        next.Add(($"Full report: {Path.Combine(sessionDir, "report.html")}", null));
        foreach (var (text, option) in next)
        {
            if (option == null) ui.Bullet(text);
            else LaunchOption(ui, text, option);
        }
        if (s.Final?.Api == GraphicsApi.DX12) ui.Warn(ConfigText.Dx12Caveat);
    }

    /// <summary>What else would give FPS on this PC, when there is something (see <see cref="MoreFps"/>).</summary>
    private static void More(ConsoleUi ui, TuneState s)
    {
        var more = MoreFps.Of(s);
        if (more.Count == 0) return;
        ui.Heading("More FPS on this PC");
        foreach (var m in more) ui.Term(m.Title, m.Text, Text);
    }

    /// <summary>
    /// The result in frames per second, side by side in a card: what each figure was, what it is now, and the measured
    /// difference with its margin. Nothing for a result without figures.
    /// </summary>
    private static IEnumerable<Span[]> Figures(ConsoleUi ui, ResultNumbers? n)
    {
        if (n == null) yield break;
        var all = n.All.ToList();
        int col = Math.Clamp((ui.Width - 6) / all.Count, 18, 26);
        Span[] Row(Func<MetricPair, Span[]> cell) => all.SelectMany(m =>
        {
            var spans = cell(m);
            return spans.Append(S(new string(' ', Math.Max(1, col - spans.Sum(x => x.Text.Length)))));
        }).ToArray();
        yield return new[] { S("") };
        yield return Row(m => new[] { S(m.Name, Dim) });
        yield return Row(m => new[] { S(F(m.Before) + " " + ui.G.To + " ", Text), new Span(F(m.After), Strong, null, null, true) });
        yield return Row(m => new[] { S(ui.DeltaText(m.Pct), m.Change > 0 ? Good : m.Change < 0 ? Bad : Text), S(Pm(ui, m.Margin), Dim) });
    }

    /// <summary>
    /// A bullet with <paramref name="text"/> and where the Steam launch option goes, then the option on a line of its
    /// own (never wrapped, so it can be copied whole), then what to know about it.
    /// </summary>
    public static void LaunchOption(ConsoleUi ui, string text, string option)
    {
        ui.Bullet(text + " " + CpuAffinity.SteamWhere);
        ui.Line(S("        " + option, Strong));
        ui.Wrapped("      ", CpuAffinity.SteamNotes, Dim);
    }

    public static void Bench(ConsoleUi ui, TuneState s, string sessionDir)
    {
        var ab = TuneSummary.Ab(s);
        var (headline, tone) = TuneSummary.Headline(s);
        ui.Card("A/B result", ab?.Tone ?? tone, new[] { new[] { S(Cap(headline), ToneColor(ab?.Tone ?? tone)) } });
        if (ab != null)
        {
            ui.Line();
            ui.Table(new[] { "", "config", "avg FPS", "1% low", "what it changes" }, new IReadOnlyList<Span>[]
            {
                new[] { S("A (baseline)", Strong), S(ab.A.ShortName), S(F(ab.AvgA)), S(F(ab.Low1A)), S("", Dim) },
                new[] { S("B", Strong), S(ab.B.ShortName), S(F(ab.AvgB)), S(F(ab.Low1B)), S(ConfigText.Change(ab.A, ab.B), Dim) },
            }, new[] { false, false, true, true, false });
            var avgColor = DeltaColor(ab.AvgPct, ab.MarginAvgPct);
            var lowColor = ab.MarginLow1Pct is > 0 ? DeltaColor(ab.Low1Pct, ab.MarginLow1Pct, Text) : ab.Low1Pct >= 4 ? Good : ab.Low1Pct <= -2 ? Bad : Text;
            ui.Line(S("    B vs A      ", Dim), S($"{ui.DeltaText(ab.AvgPct)}", avgColor), S(Pm(ui, ab.MarginAvgPct), Dim), S(" avg", avgColor), S("   "),
                S($"{ui.DeltaText(ab.Low1Pct)}", lowColor), S(Pm(ui, ab.MarginLow1Pct), Dim), S(" 1% low", lowColor), S("   "),
                S($"{ReportBuilder.Pct(ab.Low01Pct)} 0.1% low", Dim));
            if (ab.MarginAvgPct != null)
                ui.Line(S("                ", Dim), S($"{ui.G.PlusMinus} is the 95% margin: differences smaller than it can be noise", Dim));
            ui.Line(S("    Per round   ", Dim), S(string.Join(", ", ab.Rounds.Select(r => ReportBuilder.Pct(r.DAvgPct))), Text),
                S("  (each B run vs the A runs before and after it)", Dim));
            ui.Line(S("    Verdict     ", Dim), S(ab.Verdict, ToneColor(ab.Tone)));
            var faster = ab.Verdict == "B IS FASTER" ? ab.B : ab.Verdict == "B IS SLOWER" ? ab.A : null;
            if (faster is { AffinityMask: not 0 })
                LaunchOption(ui, $"The faster config keeps the game on {CpuAffinity.Words(faster.AffinityMask)}, which boot.config cannot do: Game " +
                                 "priority (menu 8) can, each time the game starts; or, without it, use a Steam launch option.",
                    CpuAffinity.LaunchOption(faster.AffinityMask));
            if (faster is { HighPriority: true })
                ui.Bullet("The faster config runs the game at high priority, which boot.config cannot do: Game priority (menu 8) sets it each time the game starts.");
        }
        Footnote(ui, s, sessionDir, null);
    }

    /// <summary>The end of a test's result: what counts as noise on this PC, and where the full report is.</summary>
    private static void Footnote(ConsoleUi ui, TuneState s, string sessionDir, string? settings)
    {
        var n = TuneSummary.Noise(s);
        ui.Line();
        if (settings != null) ui.Term("Settings", settings, Dim);
        ui.Term("Noise", n != null
            ? $"{Cap(n.Value)}, so differences under about {n.MinGainPct.ToString("0.0", Ci)}% are noise."
            : "Differences under about 1.5% are within run-to-run noise.", Dim);
        ui.Term("Full report", Path.Combine(sessionDir, "report.html"), Dim);
    }

    public static void ApiTest(ConsoleUi ui, TuneState s, string sessionDir)
    {
        var rec = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
        var (headline, tone) = TuneSummary.Headline(s);
        ui.Card("Graphics API test", s.Aborted ? Tone.Bad : tone, new[] { new[] { S(Cap(s.Aborted ? "stopped: " + s.AbortReason : headline), ToneColor(s.Aborted ? Tone.Bad : tone)) } });
        if (rec == null || rec.Candidates.Count == 0) return;
        var ranks = TuneSummary.RankApis(s, rec);
        var pick = ranks.First(r => r.IsPick);
        ui.Line();
        int i = 1;
        ui.Table(new[] { "#", "API", "settings", "avg FPS", "1% low", "vs " + pick.Api.DisplayName(), "verdict" },
            ranks.Select(r => (IReadOnlyList<Span>)new[]
            {
                S((i++).ToString(Ci), Dim),
                S(r.Api.DisplayName(), r.IsPick ? Strong : Text),
                S(r.Config.ShortName, Dim),
                S(F(r.AvgFps)),
                S(F(r.Low1Fps)),
                r.Failed ? S("-", Dim) : r.IsPick ? S("-", Dim) : S(ReportBuilder.Pct(r.VsPickPct), DeltaColor(r.VsPickPct)),
                S(r.Verdict, ToneColor(r.Tone)),
            }).ToList(),
            new[] { true, false, false, true, true, true, false });
        if (TuneSummary.ScreenResult(s) is string screen) ui.Wrapped("    ", screen + ".", Text);
        if (TuneSummary.VulkanLayers(s) is string layers) ui.Wrapped("    ", layers + ".", Text);
        More(ui, s);
        Footnote(ui, s, sessionDir, "Each API ran with the settings that suit it on this PC.");
        if (pick.Api == GraphicsApi.DX12) ui.Warn(ConfigText.Dx12Caveat);
    }

    public static void AffinityTest(ConsoleUi ui, TuneState s, string sessionDir)
    {
        var (headline, tone) = TuneSummary.Headline(s);
        bool stopped = s.Aborted && !s.Finished;
        string first = stopped ? "stopped: " + s.AbortReason : headline;
        ui.Card(Cap(TuneSummary.Title(s)), stopped ? Tone.Bad : tone, new[] { new[] { S(Cap(first), ToneColor(stopped ? Tone.Bad : tone)) } });
        var rec = TuneSummary.AffinityTestComparison(s);
        var rows = TuneSummary.AffinityTest(s);
        var prio = TuneSummary.PriorityTest(s);
        // Every row of the table: the sets of CPUs, then high priority (on every CPU), each vs the baseline.
        var all = rows.ToList();
        if (prio != null) all.Add(prio);
        if ((rec != null && rows.Count > 0) || prio != null)
        {
            ui.Line();
            var table = new List<IReadOnlyList<Span>>();
            if (TuneSummary.AffinityTestBaseline(s) is { } b)
                table.Add(new[] { S("", Dim), S("every CPU", Strong), S(F(b.AvgFps)), S(F(b.Low1Fps)), S("", Dim), S("", Dim), S("", Dim), S("baseline", Dim) });
            for (int i = 0; i < all.Count; i++)
            {
                var r = all[i];
                var a = r.Result;
                table.Add(new[]
                {
                    S((i + 1).ToString(Ci), Dim), S(TuneSummary.ShortTitle(a), a.Best ? Strong : Text), S(F(r.AvgFps)), S(F(r.Low1Fps)),
                    a.ConfirmAvgPct is double d1 ? S(ReportBuilder.Pct(d1), DeltaColor(d1, a.ConfirmMarginAvgPct)) : S("-", Dim),
                    a.ConfirmLow1Pct is double d2 ? S(ReportBuilder.Pct(d2), d2 >= 4 ? Good : d2 <= -2 ? Bad : Text) : S("-", Dim),
                    a.ConfirmLow01Pct is double d3 ? S(ReportBuilder.Pct(d3), Text) : S("-", Dim),
                    S(r.Verdict, ToneColor(r.Tone)),
                });
            }
            ui.Table(new[] { "#", "setting", "avg FPS", "1% low", "avg", "1% lows", "0.1% lows", "verdict" }, table,
                new[] { true, false, true, true, true, true, true, false });
            ui.Wrapped("    ", prio != null
                ? "Avg, 1% lows, 0.1% lows: each setting vs every CPU at normal priority, the mean of its rounds"
                : "Avg, 1% lows, 0.1% lows: each set vs every CPU, the mean of its rounds", Dim);
            for (int i = 0; i < all.Count; i++)
            {
                var r = all[i];
                string name = r.Result.Kind == GamePriority.KindPriority ? $"High priority ({GamePriority.Words}), on every CPU" : Cap(TuneSummary.SetWords(r.Result));
                ui.Wrapped($"    {i + 1}. ", "       ", $"{name}: {r.Reason}" +
                                                       (r.Smoother ? ". The 1% and 0.1% lows were better in every round (fewer stutters)" : ""), Dim);
            }
        }

        ui.Heading("Next");
        if (rows.FirstOrDefault(r => r.Result.Best) is { } best)
            LaunchOption(ui, $"Keep the game on {TuneSummary.SetWords(best.Result)}: boot.config cannot do that. Game priority (menu 8) does it each " +
                             "time the game starts; or, without it, use a Steam launch option.", best.Result.LaunchOption);
        if (prio?.Result.Outcome == AffinityOutcome.Faster)
            ui.Bullet("Run the game at high priority: Game priority (menu 8) sets it each time the game starts.");
        if (rec != null || prio != null)
            ui.Bullet("The benchmark runs with nothing else open; in real play other programs need CPU time too. To check a setting " +
                      "in real matches, record a few with it and a few without (Match recording, menu 7) and compare their hitches.");
        ui.Bullet($"Full report: {Path.Combine(sessionDir, "report.html")}");
    }

    private static string Arrows(ConsoleUi ui, string s) => s.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal);

    private static string F(double? v) => v is double d ? d.ToString("0.0", Ci) : "-";

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>" ±1.8" (95% margin), or nothing.</summary>
    private static string Pm(ConsoleUi ui, double? margin)
        => margin is double m && m > 0 ? " " + ui.G.PlusMinus + m.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "";
}
