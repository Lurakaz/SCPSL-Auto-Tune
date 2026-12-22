using System.Text.Json;
using System.Text.RegularExpressions;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>The figures before and after, the page they are on, and the picture's words.</summary>
public static class ReportTests
{
    /// <summary>A finished quick tune with frames per second on every run.</summary>
    private static TuneState Tuned(Action<TuneOptions>? _ = null, IReadOnlyDictionary<string, string?>? current = null)
    {
        var state = new TuneState { SessionId = "2026-12-22_10-00-00-tune", CreatedUtc = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc), Profile = ProfileTests.Ryzen7600X(), ToolVersion = "1.9.0", SceneVersion = BenchScene.Version, MeasureSec = 40, WarmupSec = 20 };
        var exec = new SimExecutor(c => c.IsStock ? (100.0, 58.0, 40.0) : c.IsCurrent ? (103.0, 59.0, 40.5) : (112.0, 64.0, 43.0), SimulationTests.Gauss1, 77) { Traces = true };
        new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true, Api = ApiChoice.DX11, CurrentValues = current }, state, exec, new SilentUi(), new NullStore())
            .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        return state;
    }

    private static JsonElement Data(string html)
    {
        var m = Regex.Match(html, "<script type=\"application/json\" id=\"data\">(.*?)</script>", RegexOptions.Singleline);
        T.True(m.Success, "the page has its data");
        return JsonDocument.Parse(m.Groups[1].Value).RootElement;
    }

    public static void All()
    {
        T.Section("report: figures, page, picture");

        T.Run("CPU and GPU names as people say them", () =>
        {
            foreach (var (name, want) in new[]
                     {
                         ("AMD Ryzen 5 7600X 6-Core Processor", "Ryzen 5 7600X"), ("13th Gen Intel(R) Core(TM) i9-13900KS", "Core i9-13900KS"),
                         ("Intel(R) Core(TM) i7-8086K CPU @ 4.00GHz", "Core i7-8086K"), ("AMD Ryzen 7 5700G with Radeon Graphics", "Ryzen 7 5700G"),
                         ("AMD Ryzen 7 7840HS w/ Radeon 780M Graphics", "Ryzen 7 7840HS"), ("Intel(R) Core(TM) Ultra 7 265K", "Core Ultra 7 265K"), ("Processor", "Processor"),
                     })
                T.Eq(want, HardwareNames.Cpu(name), name);
            foreach (var (name, want) in new[]
                     {
                         ("NVIDIA GeForce RTX 4070 SUPER", "RTX 4070 SUPER"), ("NVIDIA GeForce RTX 4050 Laptop GPU", "RTX 4050 Laptop GPU"), ("AMD Radeon RX 9070 XT", "Radeon RX 9070 XT"),
                         ("Intel(R) Arc(TM) B580 Graphics", "Arc B580"), ("AMD Radeon(TM) Graphics", "Radeon"), ("unknown", "unknown"),
                     })
                T.Eq(want, HardwareNames.Gpu(name), name);
        });

        T.Run("figures: before and after agree with the measured difference, against what the result replaces", () =>
        {
            var s = Tuned();
            var n = ResultNumbers.Of(s);
            T.True(n != null, "a tune that found something faster has figures");
            T.Eq("Northwood's stock settings", n!.BeforeName, "no settings of your own: against stock");
            T.Near(s.FinalVsStockPct!.Value, n.Avg.Pct, 0.25, "the tune's own number");
            foreach (var m in n.All) T.Near(m.Pct, (m.After / m.Before - 1) * 100, 1e-9, m.Name + ": the figures give the percentage");
            T.Near(112, n.Avg.After, 3, "the tuned FPS");
            T.True(n.AfterCourse is { Length: >= 20 } a && n.BeforeCourse is { Length: >= 20 } b && a.Average() > b.Average(), "the course of both, the tuned one faster");

            // Settings of your own before the tune: the figures are against those.
            var own = Tuned(current: new Dictionary<string, string?> { [ManagedKeys.JobWorkerCount] = "9", [ManagedKeys.GfxThreadingMode] = "3" });
            if (own.Final is { IsCurrent: false, IsStock: false } && own.FinalVsCurrentPct is double vc)
            {
                var o = ResultNumbers.Of(own)!;
                T.Eq("Your settings before", o.BeforeName, "against yours");
                T.Near(vc, o.Avg.Pct, 0.25, "the headline's number");
            }
            else
            {
                throw new AssertException("the simulated tune should replace the user's settings: " + own.FinalReason);
            }
            own.KeptCurrent = true;
            T.True(ResultNumbers.Of(own) == null, "your settings stay: nothing was replaced, no figures");
            T.True(ResultNumbers.Of(new TuneState { Profile = ProfileTests.Ryzen7600X() }) == null, "an empty session");
        });

        T.Run("the page: one file, tiles, both charts, and data no text can break out of", () =>
        {
            var s = Tuned();
            s.SessionId = "x</script><script>alert(1)</script>";
            s.Finished = true;
            s.Profile.Gpu.Name = "NVIDIA <b>\"GPU\"</b>";
            string html = ReportBuilder.Html(s);
            T.True(html.Contains("class=\"tile\"") && html.Contains("id=\"course\"") && html.Contains("class=\"fp\""), "tiles and charts");
            T.True(html.Contains("Tuned vs Northwood&#39;s stock settings"), "the final check is a row of the step chart");
            T.Eq(2, Regex.Matches(html, "<script").Count, "the data and the script, nothing injected");
            T.True(!html.Contains("alert(1)</script>"), "an odd session name stays text");
            string markup = Regex.Replace(html, "<script>.*?</script>", "", RegexOptions.Singleline);
            T.True(!Regex.IsMatch(markup, @"(src|href)\s*=|<link|@import|url\(", RegexOptions.IgnoreCase) && !Regex.IsMatch(html, @"fetch\(|XMLHttp|import\("), "nothing is loaded from anywhere");
            var d = Data(html);
            T.Eq("Quick tune", d.GetProperty("title").GetString() ?? "", "title");
            T.Eq(2, d.GetProperty("metrics").GetArrayLength(), "average and 1% lows on the picture");
            T.Eq("Stock", d.GetProperty("before").GetString() ?? "", "short name");
            T.True(d.GetProperty("text").GetString()!.Contains(ReportBuilder.ProjectUrl), "the text to share");
            T.True(d.GetProperty("course").GetProperty("lines")[0].GetProperty("v").GetArrayLength() == d.GetProperty("course").GetProperty("n").GetInt32(), "a value for every second");
            T.True(PersonalData.Clean(html) == html, "the privacy filter leaves the page as it is");
        });

        T.Run("a result without a gain says so on the picture", () =>
        {
            var s = Tuned();
            s.Finished = true;
            s.KeptCurrent = true;
            var d = Data(ReportBuilder.Html(s));
            T.Eq("Already at its best", d.GetProperty("big").GetString() ?? "", "kept settings");
            T.True(d.GetProperty("metrics").ValueKind == JsonValueKind.Null, "no figures");
        });

        T.Run("limits when you play, and old sessions measured under one", () =>
        {
            var s = Tuned();
            s.Profile.Game = new GameInfo();
            T.True(TuneSummary.InPlay(s) == null, "older sessions, or no limit: nothing");
            s.Profile.Game!.Limits = new FrameLimits(true, null);
            T.True(TuneSummary.InPlay(s)!.Contains("your monitor's refresh rate"), TuneSummary.InPlay(s)!);
            s.Profile.Monitor = new MonitorInfo(1920, 1080, 144, 144);
            T.Eq("your game has VSync on, which stops your FPS at your monitor's 144 Hz. The runs measured without it: when you play, the gain shows while your FPS is below that limit",
                TuneSummary.InPlay(s)!, "VSync");
            s.Profile.Game!.Limits = new FrameLimits(true, 120);
            T.True(TuneSummary.InPlay(s)!.StartsWith("your game has VSync and a 120 FPS limit on. The runs measured without them"), TuneSummary.InPlay(s)!);
            s.Profile.Game!.Limits = FrameLimits.None;
            T.True(TuneSummary.InPlay(s) == null, "no limit");

            T.True(TuneSummary.Held(s) == null, "a normal session");
            foreach (var r in s.Runs.Where(r => r.Counted)) r.CapFps = 141;
            T.True(TuneSummary.Held(s)!.Contains("141 FPS") && TuneSummary.Held(s)!.Contains("--ignore-cap"), TuneSummary.Held(s)!);
            // A session from before 1.9 (no measured length): from the runs' own seconds.
            var old = Tuned();
            old.MeasureSec = 0;
            T.True(TuneSummary.Held(old) == null, "an old session without a limit");
            foreach (var r in old.Runs.Where(r => r.FramesPerSecond != null))
                r.FramesPerSecond = r.FramesPerSecond!.Select(f => Math.Min(f, 105)).ToArray();
            T.True(TuneSummary.Held(old) is string h && h.Contains("about 105 FPS") && h.Contains("run it again"), TuneSummary.Held(old) ?? "-");
            T.True(ReportBuilder.Html(old).Contains("<div>Frame limit</div>") && ReportBuilder.Text(old).Contains("Capped "), "in both reports");
        });
    }
}
