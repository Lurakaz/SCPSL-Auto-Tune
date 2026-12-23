using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Core.Report;

/// <summary>
/// report.html: one file without anything from the network. The result first (what it was, what it is, a picture of it to
/// share), then the charts (every step's difference with its margin, the frame rate through the benchmark), what was
/// tested, what changed, and every comparison and run in tables.
/// </summary>
public static partial class ReportBuilder
{
    // The charts' colours, checked for colour-blind readers and contrast on the cards (#141b24): the result in the accent
    // colour against a grey "before"; the graphics APIs each keep one hue.
    private const string AfterColor = "#38d9f5", BeforeColor = "#737f91";
    private static string ApiColor(GraphicsApi a) => a switch { GraphicsApi.DX11 => "#338ced", GraphicsApi.DX12 => "#00a888", _ => "#e76624" };

    /// <summary>JSON inside a script element: '&lt;' and '&amp;' escaped, so no text can end the element.</summary>
    private static readonly JsonSerializerOptions PageJson = new() { Encoder = JavaScriptEncoder.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string Html(TuneState s)
    {
        string kind = TuneSummary.KindOf(s);
        var (headline, tone) = TuneSummary.Headline(s);
        var numbers = ResultNumbers.Of(s);
        var sb = new StringBuilder();
        string title = Capital(TuneSummary.Title(s));
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">")
          .Append("<title>SCPSL Auto-Tune - ").Append(E(TuneSummary.Title(s))).Append(' ').Append(E(s.SessionId)).Append("</title><style>").Append(Css)
          .Append("</style></head><body><main>");

        sb.Append("<header><div class=\"logo\">SCPSL AUTO-TUNE</div><div class=\"meta\">").Append(E(title)).Append(" report");
        if (s.CreatedUtc != default) sb.Append(" &middot; ").Append(E(s.CreatedUtc.ToString("d MMM yyyy, HH:mm", Ci))).Append(" UTC");
        if (s.ToolVersion.Length > 0) sb.Append(" &middot; version ").Append(E(s.ToolVersion));
        sb.Append("</div></header>");

        AppendHero(sb, s, kind, title, headline, tone, numbers);
        if (kind == "bench") AppendAbHtml(sb, s);
        if (kind == "apitest") AppendApiHtml(sb, s);
        if (kind == "affinity") AppendAffinityHtml(sb, s);
        AppendStepChart(sb, s, kind);
        var course = CourseSeries(s, kind, numbers);
        AppendCourseChart(sb, s, course);

        if (kind == "tune")
        {
            var steps = TuneSummary.Steps(s);
            if (steps.Count > 0)
            {
                sb.Append("<h2>What was tested</h2><div class=\"card scroll\"><table><tr><th>Step</th><th>Result</th><th>Tried</th><th>Numbers</th></tr>");
                foreach (var r in steps)
                {
                    sb.Append("<tr><td><b>").Append(E(r.Step)).Append("</b></td><td>").Append(Pill(UiText.Cap(r.Result), r.Tone)).Append("</td><td>")
                      .Append(E(UiText.Cap(r.Tried))).Append("</td><td class=\"dim\">").Append(EO(UiText.Cap(r.Details))).Append("</td></tr>");
                }
                sb.Append("</table></div>");
            }
        }

        if (MoreFps.Of(s) is { Count: > 0 } more)
        {
            sb.Append("<h2>More FPS on this PC</h2><div class=\"card\"><div class=\"kv\">");
            foreach (var m in more) sb.Append("<div>").Append(E(m.Title)).Append("</div><div>").Append(E(m.Text)).Append("</div>");
            sb.Append("</div></div>");
        }

        if (s.Applied && s.AppliedChanges.Count > 0)
        {
            sb.Append("<h2>Changes applied to your game</h2><div class=\"card\"><ul>");
            foreach (var c in s.AppliedChanges) sb.Append("<li><code>").Append(E(TuneSummary.ChangeLine(c))).Append("</code></li>");
            sb.Append("</ul></div>");
        }

        AppendSession(sb, s);

        if (kind == "tune" && s.Final != null)
        {
            sb.Append("<h2>boot.config after the tune</h2><div class=\"card scroll\"><table><tr><th>Key</th><th>Value</th></tr>");
            foreach (var (k, v) in s.Final.ManagedValues())
                sb.Append("<tr><td><code>").Append(E(k)).Append("</code></td><td>").Append(v == null ? "<span class=\"dim\">absent</span>" : E(v)).Append("</td></tr>");
            foreach (var (k, why) in ManagedKeys.InertRemoved)
                sb.Append("<tr><td><code>").Append(E(k)).Append("</code></td><td><span class=\"dim\">removed if present (").Append(E(why)).Append(")</span></td></tr>");
            sb.Append("<tr><td>registry.txt graphics API</td><td>").Append((int)s.Final.Api).Append(" (").Append(E(s.Final.Api.DisplayName())).Append(")</td></tr>")
              .Append(s.Final.Borderless ? "<tr><td>registry.txt display mode</td><td>1 (" + E(ScreenModes.Words(ScreenMode.Borderless)) + ")</td></tr>" : "")
              .Append(string.Concat(GameTweaks.Each(s.Final.Tweaks).Select(t => $"<tr><td>registry.txt {E(GameTweaks.Names(t))}</td><td>{(t == GameTweak.Animation ? "0 (Very low)" : "hidden")}</td></tr>"))).Append("</table>")
              .Append("<p class=\"dim\">Every other line of boot.config, build-guid included, is left as it was.</p></div>");
        }

        if (kind == "tune" && s.PriorReasons.Count > 0)
        {
            sb.Append("<h2>Starting point</h2><div class=\"card\"><div>The search started from ").Append(E(ConfigText.Describe(s.Prior)))
              .Append(" (<code>").Append(E(s.Prior.ShortName)).Append("</code>), from what measured best on users' PCs:</div><ul>");
            foreach (var r in s.PriorReasons) sb.Append("<li>").Append(EO(r)).Append("</li>");
            sb.Append("</ul></div>");
        }

        sb.Append("<h2>How to read this</h2><div class=\"card\"><ul>");
        foreach (var line in HowToReadFor(s)) sb.Append("<li>").Append(EO(UiText.Cap(line))).Append("</li>");
        sb.Append("</ul></div>");

        if (s.Comparisons.Count > 0 || s.Runs.Count > 0) sb.Append("<h2>Details</h2>");
        if (s.Comparisons.Count > 0)
        {
            sb.Append("<details><summary>Every comparison (").Append(s.Comparisons.Count).Append(")</summary>");
            foreach (var c in s.Comparisons) AppendComparisonHtml(sb, c);
            sb.Append("</details>");
        }
        if (s.Runs.Count > 0) AppendRunsHtml(sb, s);
        if (s.Notes.Count > 0)
        {
            sb.Append("<h2>Notes</h2><div class=\"card\"><ul>");
            foreach (var n in s.Notes) sb.Append("<li>").Append(E(n)).Append("</li>");
            sb.Append("</ul></div>");
        }
        sb.Append("<p class=\"dim\">Undo: <code>").Append(UndoCommand).Append("</code> (or ").Append(E(UndoSteam)).Append(")</p></main>");
        sb.Append("<script type=\"application/json\" id=\"data\">").Append(PageData(s, title, headline, numbers, course)).Append("</script><script>").Append(Script)
          .Append("</script></body></html>");
        return sb.ToString();
    }

    // ---- the result ---------------------------------------------------------------------------------------

    private static void AppendHero(StringBuilder sb, TuneState s, string kind, string title, string headline, Tone tone, ResultNumbers? numbers)
    {
        string state = s.Finished ? "complete" : s.Aborted ? "stopped" : "not finished";
        sb.Append("<section class=\"card hero ").Append(ToneClass(tone)).Append("\"><div class=\"kick\">").Append(E(title)).Append(' ').Append(state).Append("</div><h1>")
          .Append(E(Capital(headline))).Append("</h1>");
        if (numbers != null)
        {
            sb.Append("<div class=\"tiles\">");
            foreach (var m in numbers.All)
                sb.Append("<div class=\"tile\"><div class=\"tl\">").Append(E(m.Name)).Append("</div><div class=\"tv\"><span>").Append(F1(m.Before))
                  .Append("</span><i aria-hidden=\"true\">&rarr;</i><b>").Append(F1(m.After)).Append("</b></div><div class=\"td ").Append(ChangeClass(m)).Append("\">")
                  .Append(m.Pct >= 0.05 ? "&#9650; " : m.Pct <= -0.05 ? "&#9660; " : "").Append(Signed(m.Pct))
                  .Append(m.Margin is double mg && mg > 0 ? " <small>&plusmn;" + F1(mg) + "</small>" : "").Append("</div></div>");
            sb.Append("</div><div class=\"cap\">").Append(E(numbers.BeforeName)).Append(" &rarr; ").Append(E(numbers.AfterName)).Append(", the mean of ")
              .Append(numbers.Rounds).Append(numbers.Rounds == 1 ? " round" : " rounds").Append(" in the benchmark</div>");
        }
        var kv = new StringBuilder();
        void Row(string k, string html) => kv.Append("<div>").Append(E(k)).Append("</div><div>").Append(html).Append("</div>");
        if (kind == "tune" && s.Final != null)
        {
            Row("Config", E(ConfigText.Describe(s.Final)) + " <span class=\"dim\">(" + E(KeptSettings(s) ?? s.Final.ShortName) + ")</span>");
            // The tiles compare with one of the two: the other one here.
            if (s.FinalVsCurrentPct is double && !s.KeptCurrent && s.FinalVsStockPct is double vs)
                Row("vs stock", Delta(vs) + " average FPS" + (s.FinalVsStockLow1Pct is double sl ? ", " + Delta(sl) + " 1% lows" : "") +
                                " <span class=\"dim\">(" + E(ConfigText.StockWords(s.Final) + (ConfigText.AsYouHadIt(s.Final) is { Length: > 0 } yours ? ", " + yours : "")) + ")</span>");
            Row("Why", E(UiText.Cap(s.FinalReason)));
            if (s.FinalVsPriorPct is double vp && s.Final.Hash != s.Prior.Hash) Row("vs rule-based", Delta(vp) + " average FPS <span class=\"dim\">(the starting point of the search)</span>");
            if (s.Affinity is { Outcome: AffinityOutcome.Faster } aff) Row("CPU affinity", E(AffinityFinding(aff)) + " " + KeepCpusHtml(aff.LaunchOption));
            if (s.Priority is { Outcome: AffinityOutcome.Faster } prio) Row("Priority", E(PriorityFinding(prio)) + " Game priority (menu 8) sets it each time the game starts.");
        }
        if (TuneSummary.InPlay(s) is string inPlay && numbers != null) Row("When you play", E(Capital(inPlay)) + ".");
        if (TuneSummary.BorderlessNote(s) is string screen) Row("Screen mode", E(Capital(screen)) + ".");
        if (TuneSummary.Held(s) is string held) Row("Frame limit", "<span class=\"warn\">! " + E(Capital(held)) + ".</span>");
        if (kind == "tune" && s.Final != null)
            Row("Applied", s.Applied ? "Yes &middot; undo with <code>" + UndoCommand + "</code>"
                : s.KeptCurrent ? "Nothing to change: your boot.config stays as it is"
                : "No &middot; apply with <code>scpsl-auto-tune apply --from \"" + E(SessionName(s)) + "\"</code>");
        else if (kind == "tune" && s.Aborted && !headline.Contains(s.AbortReason ?? "\0", StringComparison.Ordinal))
            Row("Why", E(s.AbortReason));
        if (kv.Length > 0) sb.Append("<div class=\"kv\">").Append(kv).Append("</div>");
        if (s.Finished && (numbers != null || (kind == "tune" && s.Final != null)))
            sb.Append("<div class=\"act\" id=\"act\" hidden><button id=\"save\" type=\"button\">Save as a picture</button><button id=\"copy\" type=\"button\">Copy the picture</button>")
              .Append("<button id=\"ctext\" type=\"button\">Copy as text</button><span id=\"msg\" role=\"status\"></span></div>");
        sb.Append("</section>");
    }

    private static string ChangeClass(MetricPair m) => m.Change > 0 ? "up" : m.Change < 0 ? "down" : "same";

    /// <summary>The PC, the game and how the session went.</summary>
    private static void AppendSession(StringBuilder sb, TuneState s)
    {
        sb.Append("<h2>PC and session</h2><div class=\"card\"><div class=\"kv\">");
        void Row(string k, string html) => sb.Append("<div>").Append(E(k)).Append("</div><div>").Append(html).Append("</div>");
        var p = s.Profile;
        Row("PC", E(p.OneLine()));
        if (p.Monitor is { } m) Row("Monitor", E($"{m.Width} x {m.Height} at {m.Hz} Hz" + (m.BelowMax ? $" (it can do {m.MaxHz} Hz: Windows {MonitorInfoWhere})" : "")));
        if (p.Game is { } g)
        {
            var extra = string.Join(", ", new[] { g.GameVersion, g.BuildId.Length > 0 ? "build " + g.BuildId : "", g.UnityVersion.Length > 0 ? "Unity " + g.UnityVersion : "" }.Where(x => x.Length > 0));
            if (extra.Length > 0) Row("Game", E(extra));
        }
        if (TuneSummary.Duration(s) is string took) Row("Took", E(took));
        if (TuneSummary.Noise(s) is { } noise)
            Row("Noise", E(Capital(noise.Value)) + ": <span class=\"" + (noise.Tone == Tone.Good ? "up" : noise.Tone == Tone.Bad ? "down" : "dim") + "\">" + E(noise.Meaning) + "</span>");
        if (TuneSummary.Bottleneck(s) is { } limit) Row("Limited by", E(UiText.Cap(limit.Text)));
        if (TuneSummary.Clock(s) is { } clock) Row("CPU clock", E(UiText.Cap(clock.Text)));
        if (TuneSummary.Server(s) is { } server) Row("Server", E(Capital(server.Text)));
        if (TuneSummary.PriorityLeft(s) is string left) Row("Priority", E(Capital(left)));
        foreach (var crash in TuneSummary.Crashes(s)) Row("Crashes", E(crash));
        if (TuneSummary.VulkanLayers(s) is string layers) Row("Vulkan", E(Capital(layers)) + ".");
        Row("Session", "<code>" + E(s.SessionId) + "</code>" + (TuneSummary.KindOf(s) == "tune" ? " " + E(ModeLine(s)) : $" {s.Rounds} rounds"));
        sb.Append("</div></div>");
    }

    private const string MonitorInfoWhere = Model.MonitorInfo.Where;

    // ---- chart: every step's difference --------------------------------------------------------------------

    /// <summary>One measured difference: its label, the average FPS difference with its margin, and what came of it.</summary>
    private sealed record StepPoint(string Label, double Avg, double? Margin, string Word, Tone Tone, string Tip);

    /// <summary>
    /// Every candidate's average FPS difference to what it was compared with, a dot with its 95% margin, grouped by step.
    /// A quick check whose setting got a full comparison afterwards is left out: that comparison says more.
    /// </summary>
    private static void AppendStepChart(StringBuilder sb, TuneState s, string kind)
    {
        var groups = new List<(string Step, string Against, List<StepPoint> Points)>();
        foreach (var c in s.Comparisons)
        {
            bool screen = ConfigText.IsScreen(c.Phase);
            var points = new List<StepPoint>();
            foreach (var x in c.Candidates)
            {
                if (x.FailReason != null || x.Rounds.Count == 0) continue;
                if (screen && s.Comparisons.Any(o => o != c && !ConfigText.IsScreen(o.Phase) && o.CompletedUtc >= c.CompletedUtc && o.Baseline.Hash == c.Baseline.Hash &&
                                                     o.Candidates.Any(y => y.Config.Hash == x.Config.Hash && y.Rounds.Count > 0))) continue;
                string label = !x.DecisionIsInverted ? Capital(ConfigText.Change(c.Baseline, x.Config, brief: true))
                    : c.Phase == "extras-check" ? "With vs without the fine-tuning settings"
                    : x.Config.IsStock ? "Tuned vs Northwood's stock settings"
                    : x.Config.IsCurrent ? "Tuned vs your settings before" : "Tuned vs the rule-based settings";
                var (word, tone) = ConfigText.Verdict(c, x);
                var d = x.Decision;
                var rounds = x.Rounds.Select(r => Pct(x.DecisionIsInverted ? Tuner.Invert(r).DAvgPct : r.DAvgPct));
                string tip = string.Join("|", label, ConfigText.PctPm(d.MeanAvgPct, x.MarginAvgPct) + " average FPS", ConfigText.PctPm(d.MeanLow1Pct, x.MarginLow1Pct) + " 1% lows",
                    (x.Rounds.Count == 1 ? "1 round" : $"{x.Rounds.Count} rounds: {string.Join(", ", rounds)}"), Capital(ConfigText.Reason(c, x)));
                points.Add(new StepPoint(label, d.MeanAvgPct, x.MarginAvgPct, word, tone, tip));
            }
            if (points.Count == 0) continue;
            string against = c.Candidates.Any(x => x.DecisionIsInverted) ? ""
                : c.Phase == Tuner.GameSettingsPhase ? "compared with the ones you had"
                : "compared with " + (c.Candidates.Any(x => x.Config.AffinityMask != c.Baseline.AffinityMask) ? "every CPU"
                    : c.Candidates.Any(x => x.Config.HighPriority != c.Baseline.HighPriority) ? "normal priority"
                    : c.Candidates.Select(x => ConfigText.Kept(c.Baseline, x.Config)).FirstOrDefault(k => k != null)
                      ?? (c.Baseline.IsStock ? "Northwood's stock settings" : c.Phase == "bench" ? "A" : "the settings before it"));
            groups.Add((ConfigText.PhaseName(c.Phase), against, points));
        }
        if (groups.Count == 0) return;

        var all = groups.SelectMany(g => g.Points).ToList();
        double lo = Math.Max(-15, Math.Min(-3, all.Min(p => p.Avg - (p.Margin ?? 0)))), hi = Math.Min(20, Math.Max(3, all.Max(p => p.Avg + (p.Margin ?? 0))));
        double step = hi - lo > 18 ? 5 : hi - lo > 8 ? 2 : 1;
        lo = Math.Floor(lo / step) * step;
        hi = Math.Ceiling(hi / step) * step;
        string At(double v) => (Math.Clamp((v - lo) / (hi - lo), 0, 1) * 100).ToString("0.##", Ci);
        var ticks = new List<double>();
        for (double t = lo; t <= hi + 1e-9; t += step) ticks.Add(Math.Abs(t) < 1e-9 ? 0 : t);
        string grid = string.Concat(ticks.Select(t => $"<i class=\"{(t == 0 ? "zero" : "grid")}\" style=\"left:{At(t)}%\"></i>"));

        sb.Append("<h2>").Append(kind == "tune" ? "What each step measured" : "What it measured").Append("</h2><div class=\"card\"><div class=\"cap\">The difference in average FPS. ")
          .Append("The dot is the measurement, the line its 95% margin: a line that crosses 0 can be chance.</div><div class=\"fp\">");
        foreach (var (name, against, points) in groups)
        {
            sb.Append("<div class=\"fg\"><b>").Append(E(name)).Append("</b> <span class=\"dim\">").Append(E(against)).Append("</span></div>");
            foreach (var p in points)
            {
                sb.Append("<div class=\"fr\" tabindex=\"0\" data-tip=\"").Append(E(p.Tip)).Append("\"><div class=\"fl\">").Append(E(p.Label)).Append("</div><div class=\"fx\">").Append(grid);
                if (p.Margin is double m && m > 0)
                    sb.Append("<i class=\"wh ").Append(ToneClass(p.Tone)).Append("\" style=\"left:").Append(At(p.Avg - m)).Append("%;right:")
                      .Append((100 - double.Parse(At(p.Avg + m), Ci)).ToString("0.##", Ci)).Append("%\"></i>");
                sb.Append("<i class=\"dot ").Append(ToneClass(p.Tone)).Append("\" style=\"left:").Append(At(p.Avg)).Append("%\"></i></div><div class=\"fv\">").Append(Signed(p.Avg))
                  .Append("</div><div class=\"fw\">").Append(Pill(Capital(p.Word.ToLowerInvariant()), p.Tone)).Append("</div></div>");
            }
        }
        sb.Append("<div class=\"fr ax\" aria-hidden=\"true\"><div class=\"fl\"></div><div class=\"fx\">");
        foreach (double t in ticks) sb.Append((int)Math.Round(t / step) % 2 == 0 ? "<span style=\"left:" : "<span class=\"mi\" style=\"left:").Append(At(t)).Append("%\">").Append(t > 0 ? "+" : "").Append(t.ToString("0", Ci).Replace("-", "\u2212")).Append("%</span>");
        sb.Append("</div><div class=\"fv\"></div><div class=\"fw\"></div></div></div></div>");
    }

    // ---- chart: the frame rate through the benchmark ---------------------------------------------------------

    private sealed record CourseLine(string Name, string Color, double[] Values, int Runs);

    /// <summary>
    /// The lines of the benchmark chart: the result against what it replaces, or each graphics API of an API comparison.
    /// Empty when the session has no frames per second (before 1.4), or nothing to compare.
    /// </summary>
    private static List<CourseLine> CourseSeries(TuneState s, string kind, ResultNumbers? numbers)
    {
        var lines = new List<CourseLine>();
        ComparisonRecord? rec = s.Comparisons.LastOrDefault(c => c.Phase == (kind == "tune" ? "confirm" : kind));
        int Runs(string hash) => rec!.RunIndexes.Where(i => i >= 1 && i <= s.Runs.Count).Count(i => s.Runs[i - 1] is { Valid: true, FramesPerSecond.Length: >= 20 } r && r.ConfigHash == hash);
        if (rec == null) return lines;
        if (kind == "apitest")
        {
            foreach (var cfg in new[] { rec.Baseline }.Concat(rec.Candidates.Select(c => c.Config)))
                if (ResultNumbers.Course(s, rec, cfg.Hash) is { } v)
                    lines.Add(new CourseLine(cfg.Api.DisplayName(), ApiColor(cfg.Api), v, Runs(cfg.Hash)));
        }
        else if (numbers is { BeforeCourse: { } before, AfterCourse: { } after })
        {
            string beforeHash, afterHash;
            var c = kind == "tune" ? rec.Candidates.First(x => numbers.BeforeName.StartsWith("Your", StringComparison.Ordinal) ? x.Config.IsCurrent : x.Config.IsStock) : rec.Candidates[0];
            (beforeHash, afterHash) = c.DecisionIsInverted ? (c.Config.Hash, rec.Baseline.Hash) : (rec.Baseline.Hash, c.Config.Hash);
            lines.Add(new CourseLine(numbers.BeforeName, BeforeColor, before, Runs(beforeHash)));
            lines.Add(new CourseLine(numbers.AfterName, AfterColor, after, Runs(afterHash)));
        }
        if (lines.Count < 2) return new List<CourseLine>();
        int n = lines.Min(l => l.Values.Length);
        return lines.Select(l => l with { Values = l.Values[..n] }).ToList();
    }

    private static void AppendCourseChart(StringBuilder sb, TuneState s, List<CourseLine> lines)
    {
        if (lines.Count < 2) return;
        int n = lines[0].Values.Length;
        double min = lines.Min(l => l.Values.Min()), max = lines.Max(l => l.Values.Max());
        double step = new[] { 5.0, 10, 20, 25, 50, 100, 200 }.First(x => (Math.Ceiling(max / x) - Math.Floor(min / x)) <= 5 || x == 200);
        double lo = Math.Floor(min / step) * step, hi = Math.Ceiling(max / step) * step;
        if (hi <= lo) hi = lo + step;
        double Y(double v) => 100 - (v - lo) / (hi - lo) * 100;
        string N(double v) => v.ToString("0.##", Ci);

        sb.Append("<h2>Through the benchmark</h2><div class=\"card\"><div class=\"cap\">Frames in each second of the scripted fight, the mean of the runs.</div><div class=\"lg\">");
        foreach (var l in Enumerable.Reverse(lines))
            sb.Append("<span><i style=\"background:").Append(l.Color).Append("\"></i>").Append(E(l.Name)).Append(" <span class=\"dim\">(")
              .Append(l.Runs).Append(l.Runs == 1 ? " run" : " runs").Append(")</span></span>");
        sb.Append("</div><div class=\"lc\"><div class=\"ly\">");
        for (double t = lo; t <= hi + 1e-9; t += step) sb.Append("<span style=\"top:").Append(N(Y(t))).Append("%\">").Append(t.ToString("0", Ci)).Append("</span>");
        sb.Append("</div><div class=\"lp\" id=\"course\" tabindex=\"0\" aria-label=\"Frame rate in each second of the benchmark; the table below has the numbers\"><svg viewBox=\"0 0 ")
          .Append(n).Append(" 100\" preserveAspectRatio=\"none\" aria-hidden=\"true\">");
        for (double t = lo; t <= hi + 1e-9; t += step)
            sb.Append("<line class=\"g\" x1=\"0\" x2=\"").Append(n).Append("\" y1=\"").Append(N(Y(t))).Append("\" y2=\"").Append(N(Y(t))).Append("\"/>");
        // The stations take turns every 20 seconds since scene 2, the Heavy Containment one first.
        bool stations = s.SceneVersion >= 2 && n >= 30;
        if (stations)
            for (int x = 20; x < n; x += 20) sb.Append("<line class=\"g\" x1=\"").Append(x).Append("\" x2=\"").Append(x).Append("\" y1=\"0\" y2=\"100\"/>");
        foreach (var l in lines)
            sb.Append("<polyline stroke=\"").Append(l.Color).Append("\" points=\"").Append(string.Join(" ", l.Values.Select((v, i) => N(i + 0.5) + "," + N(Y(v))))).Append("\"/>");
        sb.Append("</svg>");
        if (stations)
            for (int x = 0, k = 0; x < n; x += 20, k++)
                sb.Append("<span class=\"st\" style=\"left:").Append(N(100.0 * x / n)).Append("%;width:").Append(N(100.0 * Math.Min(20, n - x) / n)).Append("%\">").Append(k % 2 == 0 ? "Heavy Containment" : "Surface").Append("</span>");
        sb.Append("<div class=\"cr\" hidden></div></div><div></div><div class=\"lx\">");
        for (int x = 0; x <= n; x += 10) sb.Append("<span style=\"left:").Append(N(100.0 * x / n)).Append("%\">").Append(x).Append(x == 0 ? " s" : "").Append("</span>");
        sb.Append("</div></div><details><summary>The numbers</summary><div class=\"scroll\"><table><tr><th>Second</th>");
        foreach (var l in lines) sb.Append("<th class=\"n\">").Append(E(l.Name)).Append("</th>");
        sb.Append("</tr>");
        for (int i = 0; i < n; i++)
        {
            sb.Append("<tr><td>").Append(i + 1).Append("</td>");
            foreach (var l in lines) sb.Append("<td class=\"n\">").Append(F1(l.Values[i])).Append("</td>");
            sb.Append("</tr>");
        }
        sb.Append("</table></div></details></div>");
    }

    // ---- the page's data: the chart's values, the picture and the text to share --------------------------------

    private static string PageData(TuneState s, string title, string headline, ResultNumbers? numbers, List<CourseLine> course)
    {
        var p = s.Profile;
        var hardware = new List<string> { HardwareNames.Cpu(p.Cpu.Name), HardwareNames.Gpu(p.Gpu.Name) };
        if (p.Ram.Type.Length > 0) hardware.Add(p.Ram.Type + (p.Ram.ConfiguredSpeed > 0 ? "-" + p.Ram.ConfiguredSpeed.ToString(Ci) : ""));
        string pc = string.Join("  \u00b7  ", hardware.Where(x => x.Length > 0 && x != "unknown"));
        string config = s.Final is { } f ? (KeptSettings(s) is string kept ? f.Api.DisplayName() + ", " + kept : ConfigText.Describe(f)) : numbers?.AfterName ?? "";
        var text = new StringBuilder();
        text.Append("**SCPSL Auto-Tune** ").Append(TuneSummary.Title(s)).Append('\n').Append(Capital(headline)).Append('\n');
        if (numbers != null)
            text.Append($"{F1(numbers.Avg.Before)} \u2192 {F1(numbers.Avg.After)} FPS, 1% lows {F1(numbers.Low1.Before)} \u2192 {F1(numbers.Low1.After)}\n");
        if (pc.Length > 0) text.Append(pc.Replace("  \u00b7  ", ", ")).Append('\n');
        if (config.Length > 0) text.Append(config).Append('\n');
        text.Append('<').Append(ProjectUrl).Append('>');
        return JsonSerializer.Serialize(new
        {
            title,
            date = s.CreatedUtc == default ? "" : s.CreatedUtc.ToString("d MMM yyyy", Ci),
            file = "scpsl-auto-tune-" + (s.SessionId.Length > 0 ? s.SessionId : "result"),
            headline = Capital(headline),
            // Without a gain to show: what the picture says instead.
            big = numbers != null ? null : s.KeptCurrent || s.Final is { IsStock: true } or { IsCurrent: true } ? "Already at its best" : "No clear gain",
            before = ShortName(numbers?.BeforeName ?? ""),
            after = ShortName(numbers?.AfterName ?? ""),
            metrics = numbers?.All.Take(2).Select(m => new { name = m.Name, before = Math.Round(m.Before, 1), after = Math.Round(m.After, 1), pct = Pct(m.Pct).Replace('-', '\u2212') }),
            pc,
            config = UiText.Cap(config),
            url = ProjectUrl["https://".Length..],
            text = text.ToString(),
            course = course.Count < 2 ? null : new { n = course[0].Values.Length, lines = course.Select(l => new { name = l.Name, color = l.Color, v = l.Values.Select(v => Math.Round(v, 1)) }) },
        }, PageJson);
    }

    /// <summary>The project's page, on the picture and in the text to share.</summary>
    public const string ProjectUrl = "https://github.com/Lurakaz/SCPSL-Auto-Tune";

    private static string ShortName(string name) => name switch
    {
        "Northwood's stock settings" => "Stock",
        "Your settings before" => "Before",
        "Tuned settings" => "Tuned",
        "A: your settings" => "Your settings",
        "B: the changed settings" => "Changed",
        _ => name.Length > 26 ? name[..25] + "\u2026" : name,
    };

    // ---- tables ----------------------------------------------------------------------------------------------

    private static void AppendRunsHtml(StringBuilder sb, TuneState s)
    {
        bool clock = s.Runs.Any(r => r.CpuMhz != null);
        sb.Append("<details><summary>Every run (").Append(s.Runs.Count).Append(")</summary><div class=\"card scroll\"><table><tr><th>#</th><th>Step</th><th>Role</th><th>Config</th><th class=\"n\">avg</th><th class=\"n\">1% low</th><th class=\"n\">0.1% low</th><th class=\"n\">p99 ms</th><th class=\"n\">&gt;50 ms</th><th class=\"n\">focus</th><th class=\"n\" title=\"CPU cores other programs used during the measurement\">other CPU</th><th class=\"n\" title=\"CPU cores the local benchmark server used during the measurement\">server</th>")
          .Append(clock ? "<th class=\"n\" title=\"the CPU's average clock during the measurement, all cores\">GHz</th>" : "").Append("<th>status</th></tr>");
        foreach (var r in s.Runs)
        {
            var st = r.Stats;
            sb.Append("<tr><td class=\"n\">").Append(r.Index).Append("</td><td>").Append(E(ConfigText.PhaseName(r.Phase))).Append("</td><td>").Append(E(r.Role))
              .Append("</td><td><code>").Append(E(r.Config.ShortName)).Append("</code></td><td class=\"n\">").Append(st?.AvgFps.ToString("0.0", Ci) ?? "-")
              .Append("</td><td class=\"n\">").Append(st?.Low1Fps.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">").Append(st?.Low01Fps.ToString("0.0", Ci) ?? "-")
              .Append("</td><td class=\"n\">").Append(st?.P99Ms.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">").Append(st?.Over50Ms.ToString(Ci) ?? "-")
              .Append("</td><td class=\"n\">").Append(r.FocusPct.ToString("0", Ci)).Append("%</td><td class=\"n\">")
              .Append(r.BackgroundCores is double bg ? bg.ToString("0.0", Ci) : "-").Append("</td><td class=\"n\">")
              .Append(r.ServerCores is double sv ? sv.ToString("0.0", Ci) : "-").Append("</td>")
              .Append(clock ? "<td class=\"n\">" + (r.CpuMhz is double mhz ? (mhz / 1000).ToString("0.00", Ci) : "-") + "</td>" : "").Append("<td>")
              .Append(r.Valid ? "ok"
                  : "<span class=\"" + (r.Disturbed || r.FocusLost || r.FailReason == null ? "dim" : "down") + "\">" + E(RunStatus(r)) + "</span>").Append("</td></tr>");
        }
        sb.Append("</table></div></details>");
    }

    private static void AppendAbHtml(StringBuilder sb, TuneState s)
    {
        var ab = TuneSummary.Ab(s);
        if (ab == null) return;
        // No clear difference: no colours that say otherwise.
        string D(double v) => ab.Tone == Tone.Neutral ? "<b>" + Signed(v) + "</b>" : Delta(v);
        sb.Append("<h2>A/B result</h2><div class=\"card scroll\"><table><tr><th></th><th>Config</th><th class=\"n\">avg FPS</th><th class=\"n\">1% low</th></tr>")
          .Append("<tr><td>A (baseline)</td><td><code>").Append(E(ab.A.ShortName)).Append("</code></td><td class=\"n\">").Append(Fps(ab.AvgA)).Append("</td><td class=\"n\">").Append(Fps(ab.Low1A)).Append("</td></tr>")
          .Append("<tr><td>B</td><td><code>").Append(E(ab.B.ShortName)).Append("</code> <span class=\"dim\">").Append(E(ConfigText.Change(ab.A, ab.B))).Append("</span></td><td class=\"n\">")
          .Append(Fps(ab.AvgB)).Append("</td><td class=\"n\">").Append(Fps(ab.Low1B)).Append("</td></tr></table>")
          .Append("<p>B vs A: ").Append(D(ab.AvgPct)).Append(" avg, ").Append(D(ab.Low1Pct)).Append(" 1% low, ").Append(D(ab.Low01Pct)).Append(" 0.1% low &middot; ")
          .Append(Pill(Capital(ab.Verdict.ToLowerInvariant().Replace("b is", "B is", StringComparison.Ordinal)), ab.Tone)).Append("</p></div>");
    }

    private static void AppendApiHtml(StringBuilder sb, TuneState s)
    {
        var rec = s.Comparisons.LastOrDefault(c => c.Phase == "apitest");
        if (rec == null) return;
        var ranks = TuneSummary.RankApis(s, rec);
        var pick = ranks.First(r => r.IsPick);
        sb.Append("<h2>Graphics APIs</h2><div class=\"card scroll\"><table><tr><th>#</th><th>API</th><th>Settings</th><th class=\"n\">avg FPS</th><th class=\"n\">1% low</th><th class=\"n\">vs ")
          .Append(E(pick.Api.DisplayName())).Append("</th><th>Verdict</th></tr>");
        int i = 1;
        foreach (var r in ranks)
        {
            sb.Append("<tr><td>").Append(i++).Append("</td><td><b>").Append(E(r.Api.DisplayName())).Append("</b></td><td><code>").Append(E(r.Config.ShortName))
              .Append("</code></td><td class=\"n\">").Append(Fps(r.AvgFps)).Append("</td><td class=\"n\">").Append(Fps(r.Low1Fps)).Append("</td><td class=\"n\">")
              .Append(r.Failed ? "-" : r.IsPick ? "&mdash;" : Delta(r.VsPickPct)).Append("</td><td>").Append(Pill(Capital(r.Verdict.ToLowerInvariant()), r.Tone)).Append("</td></tr>");
        }
        sb.Append("</table>");
        if (TuneSummary.ScreenResult(s) is string screen) sb.Append("<p>").Append(E(screen)).Append(".</p>");
        sb.Append("<p class=\"dim\">").Append(E(ApiTestHow(s))).Append("</p></div>");
    }

    private static void AppendAffinityHtml(StringBuilder sb, TuneState s)
    {
        var rows = TuneSummary.AffinityTest(s);
        if (rows.Count == 0 && TuneSummary.PriorityTest(s) == null) return;
        var b = TuneSummary.AffinityTestBaseline(s);
        sb.Append(s.Priority != null ? "<h2>Sets of CPUs and priority</h2><div class=\"card scroll\">" : "<h2>Sets of CPUs</h2><div class=\"card scroll\">");
        if (b != null) sb.Append("<div class=\"dim\">Settings: ").Append(E(b.Config)).Append("</div>");
        sb.Append("<table><tr><th>Kept on</th><th>CPUs</th><th class=\"n\">avg FPS</th><th class=\"n\">1% low</th>")
          .Append("<th class=\"n\" title=\"frames over 50 ms per run\">&gt;50 ms</th><th class=\"n\">&Delta; avg</th><th class=\"n\">&Delta; 1% low</th><th class=\"n\">&Delta; 0.1% low</th><th>Verdict</th></tr>");
        if (b != null)
            sb.Append("<tr><td><b>Every CPU</b><div class=\"dim\">as Windows schedules the game</div></td><td>")
              .Append(E(CpuAffinity.CpuList(s.Profile.Cpu.AllMask))).Append("</td><td class=\"n\">").Append(Fps(b.AvgFps)).Append("</td><td class=\"n\">")
              .Append(Fps(b.Low1Fps)).Append("</td><td class=\"n\">").Append(b.HitchesPerRun?.ToString("0.0", Ci) ?? "-")
              .Append("</td><td></td><td></td><td></td><td>").Append(Pill("Baseline", Tone.Info)).Append("</td></tr>");
        void Measured(string name, string note, string cpus, TuneSummary.AffinityTestRow r)
        {
            var a = r.Result;
            sb.Append("<tr><td><b>").Append(E(name)).Append("</b><div class=\"dim\">").Append(E(note))
              .Append(r.Smoother ? E(". The 1% and 0.1% lows were better in every round (fewer stutters).") : "").Append("</div></td><td>").Append(E(cpus))
              .Append("</td><td class=\"n\">").Append(Fps(r.AvgFps)).Append("</td><td class=\"n\">").Append(Fps(r.Low1Fps)).Append("</td><td class=\"n\">")
              .Append(r.HitchesPerRun?.ToString("0.0", Ci) ?? "-").Append("</td><td class=\"n\">")
              .Append(a.ConfirmAvgPct is double d1 ? Delta(d1) : "-").Append("</td><td class=\"n\">")
              .Append(a.ConfirmLow1Pct is double d2 ? Delta(d2) : "-").Append("</td><td class=\"n\">")
              .Append(a.ConfirmLow01Pct is double d3 ? Delta(d3) : "-").Append("</td><td>").Append(Pill(Capital(r.Verdict.ToLowerInvariant()), r.Tone)).Append("</td></tr>");
        }
        foreach (var r in rows) Measured(Capital(r.Result.Title), Capital(r.Reason), r.Result.Cpus, r);
        if (TuneSummary.PriorityTest(s) is { } pr) Measured("High priority", GamePriority.Words + ". " + Capital(pr.Reason), "every CPU", pr);
        sb.Append("</table>");
        if (rows.FirstOrDefault(r => r.Result.Best) is { } best)
            sb.Append("<p><b>To use it:</b> ").Append(KeepCpusHtml(best.Result.LaunchOption)).Append("</p>");
        if (s.Priority is { Outcome: AffinityOutcome.Faster })
            sb.Append("<p><b>High priority:</b> Game priority (menu 8) sets it each time the game starts.</p>");
        foreach (var line in AffinityTestHowFor(s)) sb.Append("<p class=\"dim\">").Append(E(line)).Append("</p>");
        sb.Append("</div>");
    }

    /// <summary>How to keep the game on some CPUs when you play (HTML): Game priority, or the Steam launch option.</summary>
    private static string KeepCpusHtml(string launchOption)
        => "boot.config cannot set this. Game priority (menu 8) keeps the game on these CPUs each time it starts; or, without it, in Steam, " +
           "right-click SCP: Secret Laboratory &gt; Properties &gt; General &gt; Launch Options and enter <code>" + E(launchOption) +
           "</code> (keep any options you already use after <code>%command%</code>). A console window may flash when the game starts. Clear " +
           "the launch option to undo it, if the game no longer starts, and before you change the CPU or turn SMT/Hyper-Threading on or off.";

    private static void AppendComparisonHtml(StringBuilder sb, ComparisonRecord c)
    {
        sb.Append("<div class=\"card scroll\"><b>").Append(E(ConfigText.PhaseName(c.Phase))).Append("</b> &middot; ").Append(E(c.Title))
          .Append("<div class=\"dim\">Baseline <code>").Append(E(c.Baseline.ShortName)).Append("</code> = ").Append(E(ConfigText.Describe(c.Baseline))).Append("</div>")
          .Append("<table><tr><th>Candidate</th><th class=\"n\">Round</th><th class=\"n\">FPS</th><th class=\"n\">Baseline</th><th class=\"n\">&Delta; avg</th><th class=\"n\">&Delta; 1% low</th><th class=\"n\">&Delta; 0.1% low</th></tr>");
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
            sb.Append("<tr><td colspan=\"7\">").Append(Pill((cand.DecisionIsInverted ? "Tuned: " + word.ToLowerInvariant() : Capital(word.ToLowerInvariant())), tone))
              .Append(' ').Append(E(ConfigText.Explain(c, cand))).Append(" <span class=\"dim\">(").Append(E(cand.Decision.Reason)).Append(")</span></td></tr>");
        }
        sb.Append("</table>");
        if (c.Summary.Length > 0) sb.Append("<div class=\"dim\">").Append(E(UiText.Cap(c.Summary))).Append("</div>");
        sb.Append("</div>");
    }

    private static string ToneClass(Tone t) => t switch
    {
        Tone.Good => "good",
        Tone.Bad => "bad",
        Tone.Neutral => "neutral",
        _ => "info",
    };

    /// <summary>A verdict: its word on a chip, with a sign of its own (never colour alone).</summary>
    private static string Pill(string word, Tone tone)
        => $"<span class=\"pill p-{ToneClass(tone)}\">{(tone switch { Tone.Good => "&#9650; ", Tone.Bad => "&times; ", Tone.Neutral => "= ", _ => "" })}{E(word)}</span>";

    private static string Delta(double v) => $"<span class=\"{(v >= 0.05 ? "up" : v <= -0.05 ? "down" : "dim")}\">{Signed(v)}</span>";

    private static string F1(double v) => v.ToString("0.0", Ci);

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>Encoded, with command-line options ("--extras all") set as code, so they stay in one piece.</summary>
    private static string EO(string? s) => System.Text.RegularExpressions.Regex.Replace(E(s), @"--[a-z][a-z-]*(?: all)?", m => "<code class=\"nw\">" + m.Value + "</code>");

    /// <summary>A signed percentage with a real minus sign, as the charts' axes write it.</summary>
    private static string Signed(double v) => E(Pct(v)).Replace('-', '\u2212');
}
