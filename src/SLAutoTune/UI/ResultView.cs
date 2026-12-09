using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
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
        if (s.Final != null)
        {
            rows.Add(new[] { S("") });
            rows.Add(new[] { S("Config   ", Dim), S(ConfigText.Describe(s.Final), Strong) });
            rows.Add(new[] { S("Applied  ", Dim), s.Applied ? S("yes: active the next time you start SCP:SL", Good) : S("no (see Next below)", Neutral) });
            if (s.Affinity is { Outcome: AffinityOutcome.Faster } aff)
                rows.Add(new[] { S("CPUs     ", Dim), S($"the game kept on {aff.Title} (CPUs {aff.Cpus}): {aff.Note}; a Steam launch option does it (see Next)", Good) });
        }
        if (TuneSummary.Noise(s) is { } noise)
            rows.Add(new[] { S("Noise    ", Dim), S(Cap(noise.Value) + "; ", Text), S(noise.Meaning, ToneColor(noise.Tone)) });
        if (TuneSummary.Server(s) is { } server)
            rows.Add(new[] { S("Server   ", Dim), S(Cap(server.Text), Text) });
        var crashes = TuneSummary.Crashes(s);
        for (int i = 0; i < crashes.Count; i++)
            rows.Add(new[] { S(i == 0 ? "Crashes  " : "         ", Dim), S(crashes[i], Text) });
        if (TuneSummary.Bottleneck(s) is { } limit)
            rows.Add(new[] { S("Limit    ", Dim), S(Cap(limit.Text), Text) });
        else if (s.Best != null)
        {
            rows.Add(new[] { S("Best so far  ", Dim), S(ConfigText.Describe(s.Best), Text) });
        }
        ui.Card(title, s.Finished ? tone : s.Aborted ? Tone.Bad : Tone.Info, rows);

        var steps = TuneSummary.Steps(s);
        if (steps.Count > 0)
        {
            ui.Heading("What was tested");
            foreach (var r in steps)
            {
                ui.Line(S("    " + ui.ToneMark(r.Tone) + " ", ToneColor(r.Tone)), S(r.Step.PadRight(24, '.') + " ", Text),
                    S(r.Result, r.Tone == Tone.Good ? Good : r.Tone == Tone.Bad ? Bad : Strong));
                if (r.Details.Length > 0) ui.Wrapped("        ", r.Details, Dim);
            }
            ui.Line(S($"    {ui.G.Up} faster setting found   {ui.G.Same} kept (nothing clearly faster)   {ui.G.Fail} failed   {ui.G.Dot} not tested", Dim));
        }

        if (s.Applied && s.AppliedChanges.Count > 0)
        {
            ui.Heading("Changes applied to your game");
            foreach (var c in s.AppliedChanges) ui.Line(S("    " + Arrows(ui, c), Text));
        }

        ui.Heading("Next");
        var next = new List<string>();
        if (s.Applied) next.Add("Start SCP:SL and play: the new settings are active.");
        else if (s.Final != null) next.Add($"Apply this result: slauto-tune apply --from \"{sessionDir}\"");
        if (s.Affinity is { Outcome: AffinityOutcome.Faster } faster)
            next.Add($"Optional: keep the game on {faster.Title} (CPUs {faster.Cpus}), which measured faster. boot.config cannot do that. " +
                     CpuAffinity.SteamHowTo(faster.LaunchOption));
        if (s.Final is { } f && f.Api.IsModern())
            next.Add($"{f.Api.DisplayName()} compiles shaders the first time it needs them: after GPU driver or game updates, run the shader warm-up (menu 4, 'slauto-tune warmup') so the first matches don't stutter.");
        if (!s.Finished && s.Runs.Any(r => r.Counted) && IsActiveSession(sessionDir))
            next.Insert(0, "Continue this tune later: menu R, or 'slauto-tune tune --resume'. Finished comparisons are kept; the interrupted one runs again.");
        next.Add($"Undo everything: {ReportBuilder.UndoCommand} (menu 9), or Steam > Verify integrity of game files.");
        next.Add($"Full report: {Path.Combine(sessionDir, "report.html")}");
        foreach (var n in next) ui.Bullet(n);
        if (s.Final?.Api == GraphicsApi.DX12) ui.Warn(ConfigText.Dx12Caveat);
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
            ui.Line(S("    B vs A      ", Dim), S($"{ui.DeltaText(ab.AvgPct)}", DeltaColor(ab.AvgPct)), S(Pm(ui, ab.MarginAvgPct), Dim), S(" avg", DeltaColor(ab.AvgPct)), S("   "),
                S($"{ui.DeltaText(ab.Low1Pct)}", ab.Low1Pct >= 4 ? Good : ab.Low1Pct <= -2 ? Bad : Text), S(Pm(ui, ab.MarginLow1Pct), Dim), S(" 1% low", ab.Low1Pct >= 4 ? Good : ab.Low1Pct <= -2 ? Bad : Text), S("   "),
                S($"{ReportBuilder.Pct(ab.Low01Pct)} 0.1% low", Dim));
            if (ab.MarginAvgPct != null)
                ui.Line(S("                ", Dim), S($"{ui.G.PlusMinus} is the 95% margin: differences smaller than it can be noise", Dim));
            ui.Line(S("    Per round   ", Dim), S(string.Join(", ", ab.Rounds.Select(r => ReportBuilder.Pct(r.DAvgPct))), Text),
                S("  (each B run vs the A runs before and after it)", Dim));
            ui.Line(S("    Verdict     ", Dim), S(ab.Verdict, ToneColor(ab.Tone)));
            var faster = ab.Verdict == "B IS FASTER" ? ab.B : ab.Verdict == "B IS SLOWER" ? ab.A : null;
            if (faster is { AffinityMask: not 0 })
                ui.Wrapped("    ", $"The faster config keeps the game on {CpuAffinity.Words(faster.AffinityMask)}, which boot.config cannot do. " +
                                   CpuAffinity.SteamHowTo(CpuAffinity.LaunchOption(faster.AffinityMask)), Text);
        }
        var n = TuneSummary.Noise(s);
        ui.Wrapped("    ", (n != null
            ? $"{Cap(n.Value)}, so differences under about {n.MinGainPct.ToString("0.0", Ci)}% are noise. "
            : "Differences under about 1.5% are within run-to-run noise. ") + "Full report: " + Path.Combine(sessionDir, "report.html"), Dim);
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
        var noise = TuneSummary.Noise(s);
        ui.Wrapped("    ", "Each API ran with the settings that suit it on this PC. " +
                           (noise != null
                               ? $"{Cap(noise.Value)}, so differences under about {noise.MinGainPct.ToString("0.0", Ci)}% are noise. "
                               : "Differences under about 1.5% are within run-to-run noise. ") +
                           "Full report: " + Path.Combine(sessionDir, "report.html"), Dim);
        if (pick.Api == GraphicsApi.DX12) ui.Warn(ConfigText.Dx12Caveat);
    }

    private static string Arrows(ConsoleUi ui, string s) => s.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal);

    private static string F(double? v) => v is double d ? d.ToString("0.0", Ci) : "-";

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>" ±1.8" (95% margin), or nothing.</summary>
    private static string Pm(ConsoleUi ui, double? margin)
        => margin is double m && m > 0 ? " " + ui.G.PlusMinus + m.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "";
}
