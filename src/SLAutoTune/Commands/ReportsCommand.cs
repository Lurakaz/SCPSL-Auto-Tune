using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;
using SLAutoTune.Platform;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// Every saved report (menu 11 and 'reports'): tunes, graphics API tests, CPU affinity tests, A/B tests and match
/// recordings, grouped and newest first. Pick one to see it; 0 goes back.
/// </summary>
public static class ReportsCommand
{
    public sealed record Entry(string Dir, string Group, DateTime CreatedUtc, string Title, string Headline, Tone Tone,
        string Status, Tone StatusTone, string Version, bool Recording);

    private const string TunesGroup = "Tunes", ApiTestsGroup = "Graphics API tests", AffinityTestsGroup = "CPU affinity tests",
        AbTestsGroup = "A/B tests", RecordingsGroup = "Match recordings";

    /// <summary>Display order of the groups.</summary>
    public static readonly string[] Groups = { TunesGroup, ApiTestsGroup, AffinityTestsGroup, AbTestsGroup, RecordingsGroup };

    /// <summary>
    /// Session folders in the results folder, in the results folders of earlier sessions (another version's folder)
    /// and in SCPSL Auto-Tune folders next to this one. Sessions that stopped before their first run are only counted.
    /// </summary>
    public static (List<Entry> Entries, int WithoutRuns) Collect(App app)
    {
        var known = KnownSessions(app);
        var roots = ResultRoots(app, known);
        var dirs = new List<string>(known);
        var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            try
            {
                string full = Path.GetFullPath(root).TrimEnd('\\', '/');
                if (seenRoots.Add(full) && Directory.Exists(full)) dirs.AddRange(Directory.GetDirectories(full));
            }
            catch { }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<Entry>();
        int withoutRuns = 0;
        foreach (var raw in dirs)
        {
            string dir;
            try { dir = Path.GetFullPath(raw).TrimEnd('\\', '/'); }
            catch { continue; }
            if (raw.Length == 0 || !seen.Add(dir) || !Directory.Exists(dir)) continue;
            try
            {
                if (File.Exists(SessionFiles.StatePath(dir)))
                {
                    var s = SessionFiles.Load(dir);
                    if (s == null) continue;
                    if (!s.Finished && !s.Runs.Any(r => r.Counted)) { withoutRuns++; continue; }
                    entries.Add(FromSession(s, dir));
                }
                else if (Recording(dir) is { } rec)
                {
                    entries.Add(rec);
                }
            }
            catch (Exception)
            {
                // An unreadable or foreign folder is not a report.
            }
        }
        var order = Groups.Select((g, i) => (g, i)).ToDictionary(x => x.g, x => x.i);
        entries = entries.OrderBy(e => order[e.Group]).ThenByDescending(e => e.CreatedUtc).ToList();
        return (entries, withoutRuns);
    }

    private static Entry FromSession(TuneState s, string dir)
    {
        string kind = TuneSummary.KindOf(s);
        string group = kind switch { "apitest" => ApiTestsGroup, "affinity" => AffinityTestsGroup, "bench" => AbTestsGroup, _ => TunesGroup };
        string title = TuneSummary.Title(s);
        if (kind == "tune")
        {
            GraphicsApi? api = s.Final?.Api ?? (s.ApiChoice switch
            {
                ApiChoice.Vulkan => GraphicsApi.Vulkan,
                ApiChoice.DX11 => GraphicsApi.DX11,
                ApiChoice.DX12 => GraphicsApi.DX12,
                _ => (GraphicsApi?)null,
            });
            if (api is { } x) title += ", " + x.DisplayName();
        }
        var (headline, tone) = TuneSummary.Headline(s);
        // Short enough for one list row; the report itself has the full sentence.
        headline = headline.Replace("vs Northwood's stock boot.config", "vs stock", StringComparison.Ordinal)
                           .Replace("Northwood's stock config", "stock", StringComparison.Ordinal);
        bool active = IsActiveSession(dir);
        var (status, statusTone) = s.Applied ? ("applied", Tone.Good)
            : !s.Finished && !s.Aborted ? (active ? "unfinished: R resumes" : "unfinished", Tone.Neutral)
            : ("", Tone.Neutral);
        return new Entry(dir, group, s.CreatedUtc, title, headline, tone, status, statusTone, s.ToolVersion, false);
    }

    /// <summary>A real-match recording ('scpsl-auto-tune record'): summary.json and report.txt.</summary>
    private static Entry? Recording(string dir)
    {
        string summary = Path.Combine(dir, "summary.json");
        if (!dir.EndsWith("-record", StringComparison.OrdinalIgnoreCase) || !File.Exists(summary) || !File.Exists(Path.Combine(dir, "report.txt")))
            return null;
        var sum = Json.Deserialize<RecordAnalysis.Summary>(File.ReadAllText(summary));
        if (sum == null) return null;
        string api = "";
        try { api = File.ReadLines(Path.Combine(dir, "report.txt")).FirstOrDefault(l => l.StartsWith("API: ", StringComparison.Ordinal))?[5..].Trim() ?? ""; }
        catch { }
        string text = sum.Stats.Frames == 0
            ? string.Create(CultureInfo.InvariantCulture, $"nothing counted ({sum.Minutes:0.#} min recorded)")
            : string.Create(CultureInfo.InvariantCulture,
                $"{sum.Stats.AvgFps:0.0} FPS average, {sum.Stats.Low1Fps:0.0} 1% low over {sum.IncludedMinutes:0.#} min of play");
        // The folder name is the start time (yyyy-MM-dd_HH-mm-ss-record); the folder date is the fallback.
        string name = Path.GetFileName(dir);
        DateTime created = DateTime.TryParseExact(name.Length >= 19 ? name[..19] : name, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeLocal, out var t) ? t.ToUniversalTime() : Directory.GetCreationTimeUtc(dir);
        return new Entry(dir, RecordingsGroup, created, "match recording" + (api.Length > 0 ? ", " + api : ""), text, Tone.Info, "", Tone.Neutral, "", true);
    }

    /// <summary>The sessions the tool remembers (the last ones, the one running).</summary>
    private static List<string> KnownSessions(App app)
    {
        var known = new List<string>(app.Tool.SessionHistory) { app.Tool.LastSessionDir };
        try { if (File.Exists(AppPaths.ActiveSessionFile)) known.Add(File.ReadAllText(AppPaths.ActiveSessionFile).Trim()); } catch { }
        return known.Where(d => d.Length > 0).ToList();
    }

    /// <summary>
    /// The folders sessions are in: the results folder, the folders of the sessions the tool remembers, and the results
    /// folders of other versions unpacked next to this one.
    /// </summary>
    public static List<string> ResultRoots(App app, List<string>? known = null)
    {
        var roots = new List<string> { AppPaths.ResultsRoot };
        foreach (var d in known ?? KnownSessions(app))
            if (Path.GetDirectoryName(d) is { Length: > 0 } parent) roots.Add(parent);
        try
        {
            string exeDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/');
            if (Path.GetDirectoryName(exeDir) is { Length: > 0 } around && IsToolFolder(Path.GetFileName(exeDir)))
                foreach (var sibling in Directory.GetDirectories(around).Where(d => IsToolFolder(Path.GetFileName(d))))
                    roots.Add(Path.Combine(sibling, "results"));
        }
        catch { }
        return roots;
    }

    /// <summary>
    /// A folder a release was unpacked into: "scpsl-auto-tune-1.6.0-win-x64", before 1.6 "slauto-tune-1.5.0-win-x64",
    /// or renamed by its owner ("SCPSL Auto-Tune", "SLAutoTune-test").
    /// </summary>
    public static bool IsToolFolder(string name)
        => name.Contains("auto-tune", StringComparison.OrdinalIgnoreCase) || name.Contains("autotune", StringComparison.OrdinalIgnoreCase);

    public static bool IsActiveSession(string dir)
    {
        try
        {
            return File.Exists(AppPaths.ActiveSessionFile) &&
                   string.Equals(Path.GetFullPath(File.ReadAllText(AppPaths.ActiveSessionFile).Trim()).TrimEnd('\\', '/'), dir, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public static int Run(App app)
    {
        var ui = app.Ui;
        var (entries, withoutRuns) = Collect(app);
        app.JsonResult = entries.Select(e => new { dir = e.Dir, group = e.Group, created = e.CreatedUtc, title = e.Title, headline = e.Headline, status = e.Status, version = e.Version });
        bool interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected && !app.Args.Has("json");
        if (!interactive)
        {
            ui.Title("reports", "SCPSL Auto-Tune " + App.Version);
            if (entries.Count == 0) ui.Info("  No reports yet.");
            else ShowPage(ui, entries, 0, entries.Count, withoutRuns);
            return 0;
        }

        int page = 0;
        while (true)
        {
            int perPage = PageSize(ui);
            int pages = Math.Max(1, (entries.Count + perPage - 1) / perPage);
            page = Math.Clamp(page, 0, pages - 1);
            ui.ClearScreen();
            ui.Title("reports", "SCPSL Auto-Tune " + App.Version);
            if (entries.Count == 0)
            {
                ui.Line();
                ui.Info("  No reports yet: they appear here after a tune, a test or a match recording.");
                ui.Line();
                ui.AskLine(ui.InMenu ? "   Press Enter to go back to the menu: " : "   Press Enter to close: ");
                if (ui.InMenu) throw new BackToMenuException();
                return 0;
            }
            ShowPage(ui, entries, page * perPage, perPage, withoutRuns);
            if (pages > 1)
                ui.Line(S($"     Page {page + 1} of {pages}:  ", Dim), Chip(" N ", Theme.Cyan), S(" Next  ", Text), Chip(" P ", Theme.Cyan), S(" Previous", Text));
            ui.Line(S("     "), Chip(" 0 ", Theme.Shade(Theme.Of(Dim), 0.9)), S("  " + (ui.InMenu ? "Back to the menu" : "Exit"), Strong));
            ui.Line();
            string? choice = ui.AskLine($"   {ui.G.Arrow} Show report number: ")?.Trim().ToLowerInvariant();
            if (choice == null || choice is "0" or "b" or "back" or "q")
            {
                if (ui.InMenu) throw new BackToMenuException();
                return 0;
            }
            if (choice is "n" or "next" || (choice.Length == 0 && page < pages - 1)) { page = Math.Min(pages - 1, page + 1); continue; }
            if (choice is "p" or "prev" or "previous") { page = Math.Max(0, page - 1); continue; }
            if (!int.TryParse(choice, NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) || k < 1 || k > entries.Count) continue;

            var e = entries[k - 1];
            ui.ClearScreen();
            SessionFiles.LastPage = null;
            ShowReport(app, e);
            ui.Line();
            // A page this version could write now, else the one that is there (a read-only folder).
            Browser.Offer(ui, SessionFiles.LastPage ?? Path.Combine(e.Dir, "report.html"), "Back to the list", "go back to the list");
            SessionFiles.LastPage = null;
        }
    }

    /// <summary>Rows that fit on one screen with the title, group headings and the prompt.</summary>
    private static int PageSize(ConsoleUi ui)
    {
        int height = 30;
        try { height = Console.WindowHeight; } catch { }
        return Math.Max(6, height - 18);
    }

    private static void ShowPage(ConsoleUi ui, List<Entry> entries, int start, int count, int withoutRuns)
    {
        string? group = null;
        int end = Math.Min(entries.Count, start + count);
        int titleWidth = Math.Min(30, entries.Max(e => e.Title.Length) + 2);
        string current = App.Version.Split('.') is { Length: >= 2 } v ? v[0] + "." + v[1] : App.Version;
        for (int i = start; i < end; i++)
        {
            var e = entries[i];
            if (e.Group != group)
            {
                group = e.Group;
                int total = entries.Count(x => x.Group == group);
                ui.Line();
                ui.Line(S("   "), C(ui.G.Block, Theme.Periwinkle, AccentDim), C(" " + group.ToUpperInvariant(), Theme.Shade(Theme.Periwinkle, 0.9), AccentDim, bold: true), S($"  {total}", Dim));
            }
            int kw = entries.Count >= 100 ? 3 : entries.Count >= 10 ? 2 : 1;
            string key = " " + (i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(kw) + " ";
            string when = When(e.CreatedUtc).PadRight(14);
            string title = Fit(UiText.Cap(e.Title), titleWidth - 2).PadRight(titleWidth);
            string version = e.Version.Length > 0 && !e.Version.StartsWith(current + ".", StringComparison.Ordinal) && e.Version != current
                ? "v" + string.Join('.', e.Version.Split('.').Take(2)) : "";
            string tail = e.Status.Length > 0 ? "  " + UiText.Cap(e.Status) : "";
            string ver = version.Length > 0 ? "  " + version : "";
            int room = ui.Width - 5 - key.Length - 2 - when.Length - title.Length - tail.Length - ver.Length;
            // The number as a chip, tinted along the brand gradient down the list.
            var tint = Theme.BrandAt(entries.Count <= 1 ? 0 : (double)i / (entries.Count - 1));
            ui.Line(S("     "), Chip(key, tint), S("  " + when, Dim), S(title, Strong), S(Fit(UiText.Cap(e.Headline), room), ToneColor(e.Tone)),
                S(tail, ToneColor(e.StatusTone)), S(ver, Dim));
        }
        ui.Line();
        if (withoutRuns > 0)
            ui.Line(S($"   {withoutRuns} session{(withoutRuns == 1 ? "" : "s")} that stopped before the first run {(withoutRuns == 1 ? "is" : "are")} not listed.", Dim));
    }

    private static void ShowReport(App app, Entry e)
    {
        var ui = app.Ui;
        if (e.Recording)
        {
            ui.Title($"match recording {ui.G.Dot} {Path.GetFileName(e.Dir)}", null);
            ui.Plain(File.ReadAllText(Path.Combine(e.Dir, "report.txt")));
            ui.Ok($"report.txt and frames.csv are in {e.Dir}");
            return;
        }
        var s = SessionFiles.Load(e.Dir);
        if (s == null)
        {
            ui.Error($"{e.Dir} has no readable session.json any more.");
            return;
        }
        // Refresh report.txt/html/json with this version's layout; a read-only folder keeps its old files.
        try { SessionFiles.WriteReports(s, e.Dir, html: true); } catch (Exception) { }
        ui.Title($"{TuneSummary.Title(s)} {ui.G.Dot} {s.SessionId}", s.ToolVersion.Length > 0 ? "version " + s.ToolVersion : null);
        ResultView.Show(ui, s, e.Dir);
        ui.Line();
        ui.Ok($"report.txt and report.html are in {e.Dir}");
    }

    private static string When(DateTime utc)
    {
        var local = utc.ToLocalTime();
        return local.Year == DateTime.Now.Year
            ? local.ToString("MMM d, HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MMM d yyyy", CultureInfo.InvariantCulture);
    }

    private static string Fit(string s, int max)
    {
        max = Math.Max(max, 12);
        if (s.Length <= max) return s;
        int cut = max - 3;
        int space = s.LastIndexOf(' ', cut);
        if (space > max / 2) cut = space;
        return s[..cut].TrimEnd(' ', ',', ';', ':') + "...";
    }
}
