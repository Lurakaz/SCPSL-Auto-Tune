using System.Globalization;
using System.Text;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Core.Metrics;

/// <summary>What a line of the game's Player.log says about where the player is.</summary>
public enum MatchEvent
{
    None,
    /// <summary>The map scene finished loading: the player is on a server (after a join or a round restart).</summary>
    GameScene,
    /// <summary>A menu scene finished loading: the player left the server.</summary>
    MenuScene,
    /// <summary>The server restarts the round: a loading screen follows.</summary>
    RoundRestart,
    /// <summary>A fast round restart has finished.</summary>
    FastRestartDone,
}

public enum MatchState { Menu, Loading, InGame }

/// <summary>A Player.log event, timed on the QPC clock (seconds) when the line was read.</summary>
public sealed record MatchMark(double Sec, MatchEvent Event);

/// <summary>
/// The SCP:SL client's Player.log lines that mark loading screens (read out of this game build, 2026-10-29):
/// every scene load logs "SceneLoaded 1. &lt;menu scene&gt;" or "SceneLoaded 2. &lt;scene&gt;" (MainMenuSoundtrackController;
/// the map scene is "Facility", whose loading screen ends with that load), and round restarts log
/// "Server is performing a full round restart..." or "...by triggering a fast round restart." (RoundRestart), a fast
/// one ending with "FastRestartInProgress set to: False" (FastRoundRestartController).
/// </summary>
public static class MatchLog
{
    public const string SceneLoadedMarker = "SceneLoaded ";
    public const string GameSceneName = "Facility";
    public const string FullRestartMarker = PlayerLogParser.RoundRestartMarker;
    public const string FastRestartMarker = "by triggering a fast round restart";
    public const string FastRestartDoneMarker = "FastRestartInProgress set to: False";

    public static MatchEvent Classify(string line)
    {
        int i = line.IndexOf(SceneLoadedMarker, StringComparison.Ordinal);
        if (i >= 0)
        {
            // "SceneLoaded 2. Facility": a digit, ". ", the scene name.
            string rest = line[(i + SceneLoadedMarker.Length)..];
            if (rest.Length > 3 && char.IsDigit(rest[0]) && rest[1] == '.' && rest[2] == ' ')
            {
                string scene = rest[3..].Trim();
                if (scene.Contains(GameSceneName, StringComparison.OrdinalIgnoreCase)) return MatchEvent.GameScene;
                if (scene.Contains("Menu", StringComparison.OrdinalIgnoreCase)) return MatchEvent.MenuScene;
            }
            return MatchEvent.None;
        }
        if (line.Contains(FullRestartMarker, StringComparison.Ordinal) || line.Contains(FastRestartMarker, StringComparison.Ordinal))
            return MatchEvent.RoundRestart;
        if (line.Contains(FastRestartDoneMarker, StringComparison.Ordinal)) return MatchEvent.FastRestartDone;
        return MatchEvent.None;
    }

    /// <summary>The state after <paramref name="current"/> sees <paramref name="e"/>.</summary>
    public static MatchState Next(MatchState current, MatchEvent e) => e switch
    {
        MatchEvent.GameScene => MatchState.InGame,
        MatchEvent.MenuScene => MatchState.Menu,
        MatchEvent.RoundRestart => MatchState.Loading,
        MatchEvent.FastRestartDone => current == MatchState.Loading ? MatchState.InGame : current,
        _ => current,
    };

    /// <summary>Where the player is after these lines (a log read from its start: the game's state right now).</summary>
    public static MatchState StateAfter(IEnumerable<string> lines)
    {
        var s = MatchState.Menu;
        foreach (var l in lines) s = Next(s, Classify(l));
        return s;
    }
}

/// <summary>
/// Real-match recording (spec section 10). Counts only the time the player is in a match: loading
/// screens and menus come from the game's Player.log (from a round restart or leaving the server until the map has
/// loaded, plus the first seconds after that while the map is built), and time the game is not focused is left out
/// (plus 2 s after it gets focus back). Times are seconds on one clock (QPC).
/// </summary>
public static class RecordAnalysis
{
    public sealed record Options
    {
        /// <summary>Left out after the map scene loads: the map is built and the server state arrives.</summary>
        public double SettleSec { get; init; } = 10;
        /// <summary>Left out before a round restart line (the line is read up to a moment late).</summary>
        public double RestartLeadSec { get; init; } = 2;
        /// <summary>Left out before a scene line that ends a match: leaving loads the menu first, and its line comes at the end.</summary>
        public double SceneLeadSec { get; init; } = 5;
        /// <summary>A loading screen whose end the log never shows counts as over after this.</summary>
        public double LoadingCapSec { get; init; } = 90;
        /// <summary>Left out after the game gets the focus back.</summary>
        public double RefocusSec { get; init; } = 2;
        /// <summary>Interval of the focus samples (an unfocused stretch starts up to one interval before its first sample).</summary>
        public double FocusSampleSec { get; init; } = 0.1;
    }

    public sealed record RoundSummary(int Round, double IncludedMinutes, double AvgFps, double Low1Fps, double HitchesOver50Per10Min,
        double HitchesOver100Per10Min, bool Complete);

    public sealed record Summary
    {
        public double Minutes { get; init; }
        public double IncludedMinutes { get; init; }
        public FrameStats Stats { get; init; } = FrameStats.Empty;
        public double HitchesOver50Per10Min { get; init; }
        public double HitchesOver100Per10Min { get; init; }
        public int RoundRestarts { get; init; }
        /// <summary>Older recordings: seconds left out because they averaged 70 FPS or less.</summary>
        public int ExcludedLowFpsSec { get; init; }
        /// <summary>Older recordings: seconds left out around round restarts.</summary>
        public int ExcludedRestartSec { get; init; }
        public int ExcludedUnfocusedSec { get; init; }
        /// <summary>Seconds not in a match: loading screens, menus and the first seconds after a map loads.</summary>
        public int ExcludedLoadingSec { get; init; }
        public string Source { get; init; } = "";
        /// <summary>How the recording started: "on joining a server", "at a round restart", "on a server already".</summary>
        public string Start { get; init; } = "";
        /// <summary>Why it ended: "the round ended", "you left the server", "you stopped it", "the game closed", "time limit".</summary>
        public string StoppedBy { get; init; } = "";
        public List<RoundSummary> Rounds { get; init; } = new();
        /// <summary>2: this recorder (loading screens from Player.log); 0: an older recording.</summary>
        public int Version { get; init; }
    }

    /// <summary>
    /// The parts of [<paramref name="t0"/>, <paramref name="t1"/>) the player was in a match, from the state when the
    /// recording started and the log events after it.
    /// </summary>
    public static List<(double From, double To)> InMatch(MatchState initial, IReadOnlyList<MatchMark> marks, double t0, double t1, Options o)
    {
        var periods = new List<(double From, double To)>();
        double? openFrom = initial == MatchState.InGame ? t0 + o.SettleSec : null;
        double? loadingSince = initial == MatchState.Loading ? t0 : null;
        void Close(double at)
        {
            if (openFrom is double f && at > f) periods.Add((f, at));
            openFrom = null;
        }
        foreach (var m in marks.Where(m => m.Sec >= t0 && m.Sec <= t1).OrderBy(m => m.Sec))
        {
            if (loadingSince is double ls && m.Sec > ls + o.LoadingCapSec)
            {
                openFrom = ls + o.LoadingCapSec;
                loadingSince = null;
            }
            switch (m.Event)
            {
                case MatchEvent.GameScene:
                    // A map that loads during a match (reconnect): the load before its line was not play either.
                    Close(m.Sec - o.SceneLeadSec);
                    openFrom = m.Sec + o.SettleSec;
                    loadingSince = null;
                    break;
                case MatchEvent.MenuScene:
                    Close(m.Sec - o.SceneLeadSec);
                    loadingSince = null;
                    break;
                case MatchEvent.RoundRestart:
                    Close(m.Sec - o.RestartLeadSec);
                    loadingSince = m.Sec;
                    break;
                case MatchEvent.FastRestartDone:
                    if (loadingSince != null)
                    {
                        openFrom = m.Sec + o.SettleSec;
                        loadingSince = null;
                    }
                    break;
            }
        }
        if (loadingSince is double l2 && t1 > l2 + o.LoadingCapSec) openFrom = l2 + o.LoadingCapSec;
        Close(t1);
        return Clip(periods, t0, t1);
    }

    /// <summary>Stretches the game was not focused, each until <see cref="Options.RefocusSec"/> after the focus came back.</summary>
    public static List<(double From, double To)> Unfocused(IReadOnlyList<(double Sec, bool Focused)> samples, double t0, double t1, Options o)
    {
        var list = new List<(double From, double To)>();
        double? from = null;
        foreach (var (sec, focused) in samples.OrderBy(s => s.Sec))
        {
            if (!focused) from ??= sec - o.FocusSampleSec;
            else if (from is double f)
            {
                list.Add((f, sec + o.RefocusSec));
                from = null;
            }
        }
        if (from is double open) list.Add((open, t1));
        return Clip(Merge(list), t0, t1);
    }

    /// <summary>
    /// The recording's result: frames inside the counted time only, frame times never spanning a gap. A round counts as
    /// complete when it began at a round restart (<paramref name="startedAtRestart"/> for the first) and ended at the
    /// next one (<paramref name="endedAtRestart"/> for the last).
    /// </summary>
    public static Summary Analyze(List<double> presents, IReadOnlyList<(double Sec, bool Focused)> focus, MatchState initial,
        IReadOnlyList<MatchMark> marks, double t0, double t1, string source, Options? options = null,
        bool startedAtRestart = false, bool endedAtRestart = false)
    {
        var o = options ?? new Options();
        var inMatch = InMatch(initial, marks, t0, t1, o);
        var included = Subtract(inMatch, Unfocused(focus, t0, t1, o));
        var sorted = presents.Where(p => p >= t0 && p <= t1).OrderBy(p => p).ToList();
        var restarts = marks.Where(m => m.Event == MatchEvent.RoundRestart && m.Sec > t0 && m.Sec < t1).Select(m => m.Sec).OrderBy(s => s).ToList();

        var all = FrameTimes(sorted, included, double.NegativeInfinity, double.PositiveInfinity);
        var stats = FrameStats.Compute(all);
        double includedSec = Total(included);
        double inMatchSec = Total(inMatch);

        var rounds = new List<RoundSummary>();
        var bounds = new List<double> { t0 };
        bounds.AddRange(restarts);
        bounds.Add(t1);
        for (int k = 0; k + 1 < bounds.Count; k++)
        {
            double a = bounds[k], b = bounds[k + 1];
            var window = Clip(included, a, b);
            double sec = Total(window);
            if (sec < 1) continue;
            var rs = FrameStats.Compute(FrameTimes(sorted, window, a, b));
            double per10 = 600.0 / sec;
            bool complete = (k > 0 || startedAtRestart) && (k + 2 < bounds.Count || endedAtRestart);
            rounds.Add(new RoundSummary(k + 1, sec / 60.0, rs.AvgFps, rs.Low1Fps, rs.Over50Ms * per10, rs.Over100Ms * per10, complete));
        }

        double perTen = includedSec > 0 ? 600.0 / includedSec : 0;
        return new Summary
        {
            Minutes = (t1 - t0) / 60.0,
            IncludedMinutes = includedSec / 60.0,
            Stats = stats,
            HitchesOver50Per10Min = stats.Over50Ms * perTen,
            HitchesOver100Per10Min = stats.Over100Ms * perTen,
            RoundRestarts = restarts.Count,
            ExcludedLoadingSec = (int)Math.Round(Math.Max(0, t1 - t0 - inMatchSec)),
            ExcludedUnfocusedSec = (int)Math.Round(Math.Max(0, inMatchSec - includedSec)),
            Source = source,
            Rounds = rounds,
            Version = 2,
        };
    }

    /// <summary>Frame times (ms) of consecutive presents that both lie in the same counted stretch.</summary>
    private static List<double> FrameTimes(List<double> sorted, List<(double From, double To)> included, double from, double to)
    {
        var ft = new List<double>();
        int k = 0;
        for (int i = 1; i < sorted.Count; i++)
        {
            double prev = sorted[i - 1], cur = sorted[i];
            if (cur < from || cur > to) continue;
            while (k < included.Count && included[k].To < prev) k++;
            if (k >= included.Count) break;
            var (a, b) = included[k];
            if (prev >= a && cur <= b) ft.Add((cur - prev) * 1000.0);
        }
        return ft;
    }

    /// <summary>Every present of the recording with its frame time and whether it counted (frames.csv).</summary>
    public static string FramesCsv(List<double> presents, IReadOnlyList<(double Sec, bool Focused)> focus, MatchState initial,
        IReadOnlyList<MatchMark> marks, double t0, double t1, Options? options = null)
    {
        var o = options ?? new Options();
        var included = Subtract(InMatch(initial, marks, t0, t1, o), Unfocused(focus, t0, t1, o));
        var sorted = presents.Where(p => p >= t0 && p <= t1).OrderBy(p => p).ToList();
        var sb = new StringBuilder("seconds,frame_ms,counted\n");
        int k = 0;
        for (int i = 0; i < sorted.Count; i++)
        {
            double cur = sorted[i];
            string ms = "";
            bool counted = false;
            if (i > 0)
            {
                double prev = sorted[i - 1];
                ms = ((cur - prev) * 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
                while (k < included.Count && included[k].To < prev) k++;
                counted = k < included.Count && prev >= included[k].From && cur <= included[k].To;
            }
            sb.Append((cur - t0).ToString("0.0000", CultureInfo.InvariantCulture)).Append(',').Append(ms).Append(',').Append(counted ? '1' : '0').Append('\n');
        }
        return sb.ToString();
    }

    // ---- intervals (sorted, disjoint) -----------------------------------------------------------------

    private static double Total(List<(double From, double To)> l) => l.Sum(p => p.To - p.From);

    private static List<(double From, double To)> Merge(List<(double From, double To)> l)
    {
        var res = new List<(double From, double To)>();
        foreach (var p in l.Where(p => p.To > p.From).OrderBy(p => p.From))
        {
            if (res.Count > 0 && p.From <= res[^1].To) res[^1] = (res[^1].From, Math.Max(res[^1].To, p.To));
            else res.Add(p);
        }
        return res;
    }

    private static List<(double From, double To)> Clip(List<(double From, double To)> l, double a, double b)
        => Merge(l.Select(p => (Math.Max(p.From, a), Math.Min(p.To, b))).Where(p => p.Item2 > p.Item1).ToList());

    /// <summary><paramref name="keep"/> minus <paramref name="remove"/>.</summary>
    public static List<(double From, double To)> Subtract(List<(double From, double To)> keep, List<(double From, double To)> remove)
    {
        var res = new List<(double From, double To)>();
        var rem = Merge(remove);
        foreach (var (a0, b) in Merge(keep))
        {
            double a = a0;
            foreach (var (ra, rb) in rem)
            {
                if (rb <= a || ra >= b) continue;
                if (ra > a) res.Add((a, ra));
                a = Math.Max(a, rb);
                if (a >= b) break;
            }
            if (a < b) res.Add((a, b));
        }
        return res;
    }

    // ---- text ---------------------------------------------------------------------------------------------

    public static string Describe(Summary s, string api)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append("API: ").Append(api).Append('\n');
        sb.Append("Real-match recording (").Append(s.Source).Append(")\n");
        if (s.Start.Length > 0) sb.Append("  started ").Append(s.Start).Append(", stopped because ").Append(s.StoppedBy).Append('\n');
        sb.Append(string.Create(ci, $"  recorded {s.Minutes:0.0} min, counted {s.IncludedMinutes:0.0} min\n"));
        sb.Append(string.Create(ci, $"  left out: {s.ExcludedLoadingSec} s in loading screens and menus (from the game's Player.log, plus the first 10 s after a map loads), " +
                                    $"{s.ExcludedUnfocusedSec} s with the game not focused (plus 2 s after coming back); {s.RoundRestarts} round restart(s)\n"));
        if (s.Stats.Frames == 0)
        {
            sb.Append("  no frames counted\n");
            return sb.ToString();
        }
        sb.Append(string.Create(ci, $"  in-game avg {s.Stats.AvgFps:0.0} FPS, 1% low {s.Stats.Low1Fps:0.0}, 0.1% low {s.Stats.Low01Fps:0.0}, p99 {s.Stats.P99Ms:0.0} ms, worst frame {s.Stats.MaxMs:0} ms\n"));
        sb.Append(string.Create(ci, $"  hitches per 10 min: {s.HitchesOver50Per10Min:0.00} over 50 ms, {s.HitchesOver100Per10Min:0.00} over 100 ms\n"));
        if (s.Rounds.Count > 1)
        {
            sb.Append("  per round:\n");
            foreach (var r in s.Rounds)
                sb.Append(string.Create(ci, $"    round {r.Round}{(r.Complete ? "" : " (part)")}: {r.IncludedMinutes:0.0} min, avg {r.AvgFps:0.0} FPS, 1% low {r.Low1Fps:0.0}, " +
                                            $"{r.HitchesOver50Per10Min:0.0} / {r.HitchesOver100Per10Min:0.0} hitches over 50 / 100 ms per 10 min\n"));
        }
        sb.Append("  Player count and map events change FPS a lot: compare hitches per 10 minutes rather than averages between matches.\n");
        return sb.ToString();
    }
}
