using System.Diagnostics;
using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// Match recording (menu 7, 'record'; spec section 10): measures the frame rate of a real match on a server the
/// player joins. It starts when the player joins a server or at the next round restart, and stops at the end of the
/// round or when the player stops it. Only match time counts: loading screens and menus (read from the game's
/// Player.log as they happen), the first seconds after a map loads, and time the game is not focused are left out.
/// </summary>
public static class RecordCommand
{
    /// <summary>A recording never runs longer than this (frames are kept in memory).</summary>
    private const double SafetyCapMinutes = 240;

    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        var a = app.Args;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        MatchStart start;
        MatchStop stop;
        try
        {
            start = a.Get("start")?.ToLowerInvariant() switch
            {
                null or "join" => MatchStart.Join,
                "restart" or "round" => MatchStart.Restart,
                var v => throw new ArgumentException($"--start {v}: use join or restart."),
            };
            stop = a.Get("stop")?.ToLowerInvariant() switch
            {
                null or "manual" => MatchStop.Manual,
                "round" => MatchStop.Round,
                var v => throw new ArgumentException($"--stop {v}: use round or manual."),
            };
        }
        catch (ArgumentException ex)
        {
            ui.Error(ex.Message);
            return 1;
        }
        int minutesArg = a.GetInt("minutes", 0);
        double capMinutes = minutesArg > 0 ? Math.Min(minutesArg, SafetyCapMinutes) : SafetyCapMinutes;
        string playerLog = AppPaths.PlayerLogDefault;

        ui.Title("match recording", "SCPSL Auto-Tune " + App.Version);
        var running = FindClient(app, game);
        bool onServer = running != null && CurrentState(playerLog, running.StartTime) == MatchState.InGame;
        if (a.Get("start") == null)
        {
            int i = ui.Choose("When should the recording start?", new[]
            {
                ("When you join a server", onServer ? "you are on a server now, so it starts right away" : "it starts once the map has loaded"),
                ("At the next round restart", "it starts with the next round"),
            }, 0, allowBack: true);
            start = i == 0 ? MatchStart.Join : MatchStart.Restart;
        }
        if (a.Get("stop") == null)
        {
            int i = ui.Choose("When should it stop?", new[]
            {
                ("At the end of the round", "at the next round restart, or when you leave the server"),
                ("When you stop it", "press Enter in this window, or close the game"),
            }, start == MatchStart.Restart ? 0 : 1, allowBack: true);
            stop = i == 0 ? MatchStop.Round : MatchStop.Manual;
        }

        string startText = start == MatchStart.Join
            ? onServer ? "now: you are on a server" : "when you join a server (once the map has loaded)"
            : "at the next round restart";
        string stopText = (stop == MatchStop.Round ? "at the end of the round or when you leave the server" : "when you press Enter here") +
                          "; also when the game closes, or after " + (capMinutes >= SafetyCapMinutes ? "4 hours" : $"{capMinutes:0} min");
        ui.Card("Plan", Tone.Info, new[]
        {
            new[] { S("Starts   ", Dim), S(startText, Strong) },
            new[] { S("Stops    ", Dim), S(stopText, Text) },
            new[] { S("Counts   ", Dim), S("only the match: loading screens and menus (read from the game's log), the first 10 s after a map loads, " +
                                          "and any time the game is not focused (plus 2 s after) are left out", Text) },
            new[] { S("Game     ", Dim), S(running != null ? $"SCP:SL is running (pid {running.Pid})" : "start SCP:SL from Steam; the recording waits for it", Text) },
            new[] { S("Log      ", Dim), S(playerLog, Dim) },
        });
        ui.Wrapped("    ", "Play normally; this window can stay in the background. Ctrl+C stops too, and keeps what was recorded.", Dim);
        ui.Line();

        PresentCapture capture;
        try
        {
            capture = new PresentCapture("SLAutoTune-Record");
            capture.Start();
        }
        catch (InvalidOperationException ex)
        {
            ui.Error("The frame capture could not start: " + ex.Message);
            return 1;
        }

        int pid = 0;
        ulong? gameCpus = null;   // the CPUs the game may use (a launch option or another program can limit them)
        string gamePriority = "";   // its priorities (Game priority or another program can raise them), read now and then
        double lastPriorityRead = double.NegativeInfinity;
        using var focus = new FocusSampler(() => pid);
        focus.Begin();
        var tail = new LogFollower(playerLog);
        var session = new MatchSession(start, stop);
        double freq = Stopwatch.Frequency;
        double Now() => Stopwatch.GetTimestamp() / freq;
        double attachedAt = 0, lastProcessCheck = double.NegativeInfinity;
        bool kernelChecked = false, warnedNoLog = false, userStopped = false;
        var rate = new LiveRate();
        double lastRateAt = Now(), fps = 0, counted = 0, lastLoop = Now();

        try
        {
            while (!session.Done)
            {
                await Task.Delay(250, ct);
                double now = Now();

                // ---- the game process ----
                if (now - lastProcessCheck >= 1)
                {
                    lastProcessCheck = now;
                    var client = FindClient(app, game);
                    if (pid != 0 && (client == null || client.Pid != pid))
                    {
                        session.GameGone(now);
                        if (session.Done) break;
                        pid = 0;
                        tail.Detach();
                    }
                    // Game priority sets the priorities a second after the game starts: read them again now and then.
                    if (pid != 0 && now - lastPriorityRead >= 15)
                    {
                        lastPriorityRead = now;
                        gamePriority = PriorityText(pid) ?? gamePriority;
                    }
                    if (pid == 0 && client != null)
                    {
                        pid = client.Pid;
                        gameCpus = ProcessCpus(pid) ?? gameCpus;
                        lastPriorityRead = now;
                        gamePriority = PriorityText(pid) ?? gamePriority;
                        capture.AddTargetPid(pid);
                        tail.Attach(client.StartTime);
                        attachedAt = now;
                        kernelChecked = false;
                        rate = new LiveRate();
                    }
                }
                if (pid != 0 && !kernelChecked && now - attachedAt > 15)
                {
                    kernelChecked = true;
                    if (capture.DxgiPresentsForTarget == 0 && capture.EnableKernelFallback())
                        ui.Warn("No DXGI presents from the game: recording DxgKrnl present events instead.");
                }
                if (pid != 0 && !tail.Found && !warnedNoLog && now - attachedAt > 20)
                {
                    warnedNoLog = true;
                    ui.Warn($"The game's log was not found ({playerLog}). Joining, round restarts and loading screens are read from it: " +
                            "without it the recording can't start. Was the game started with -logFile or -nolog?");
                }

                // ---- the game's log ----
                if (pid != 0)
                {
                    bool replayedBefore = tail.Replayed;
                    foreach (var (line, replay) in tail.ReadNew())
                    {
                        if (replay)
                        {
                            session.Replay(line);
                            continue;
                        }
                        if (session.Line(line, now) is string said) ui.Ok(said);
                        if (session.Done) break;
                    }
                    if (session.Done) break;
                    if (!replayedBefore && tail.Replayed && session.ReplayDone(now) is string saidNow) ui.Ok(saidNow);
                }

                // ---- the user and the time limit ----
                if (StopKeyPressed())
                {
                    userStopped = true;
                    session.UserStop(now);
                    break;
                }
                session.CheckLimit(now, capMinutes * 60);
                if (session.Done) break;

                // ---- live status ----
                if (now - lastRateAt >= 1)
                {
                    var (frames, last) = capture.LiveFrames;
                    fps = rate.Add(frames, last, now) ?? 0;
                    lastRateAt = now;
                }
                bool focused = focus.LastFocused;
                bool settling = now < session.SettledAt;
                if (session.Recording && session.State == MatchState.InGame && !settling && focused) counted += now - lastLoop;
                lastLoop = now;
                ui.Status(StatusText(pid, session, now, settling, focused, fps, counted),
                    $"{pid != 0}|{session.T0 != null}|{session.State}|{settling}|{focused}");
            }
        }
        catch (OperationCanceledException)
        {
            userStopped = true;
            session.UserStop(Now());
        }
        finally
        {
            focus.End();
            capture.Stop();
        }
        ui.Line();

        if (!session.Done)
        {
            ui.Info(userStopped ? "Stopped before the recording started: nothing was recorded." : "Nothing was recorded.");
            capture.Dispose();
            return 2;
        }

        var (presents, source) = capture.GetPresents();
        capture.Dispose();
        var focusTimeline = focus.Timeline();
        var summary = session.Analyze(presents, focusTimeline, source);
        var (api, config) = GameSetup(game, playerLog);
        string cpus = CpusText(gameCpus);
        string limits = LimitsText(game);
        double t0 = session.T0!.Value;

        string dir = BenchSession.NewSessionDir("record");
        File.WriteAllText(Path.Combine(dir, "frames.csv"), session.FramesCsv(presents, focusTimeline));
        File.WriteAllText(Path.Combine(dir, "events.csv"), "seconds,event\n" + string.Concat(session.Marks.Select(mk =>
            string.Create(CultureInfo.InvariantCulture, $"{mk.Sec - t0:0.000},{mk.Event}\n"))));
        Json.WriteFileAtomic(Path.Combine(dir, "summary.json"), PersonalData.Clean(Json.Serialize(summary)));
        File.WriteAllText(Path.Combine(dir, "report.txt"), RecordAnalysis.Describe(summary, api) + (config.Length > 0 ? $"  boot.config: {config}\n" : "") +
                                                           (cpus.Length > 0 ? $"  CPUs: {cpus}\n" : "") +
                                                           (gamePriority.Length > 0 ? $"  Priority: {gamePriority}\n" : "") +
                                                           (limits.Length > 0 ? $"  Frame limits: {limits}\n" : ""));
        ShowSummary(ui, summary, api, config, dir, cpus, gamePriority, limits);
        app.JsonResult = new { api, config, cpus, priority = gamePriority, limits, summary };
        return 0;
    }

    /// <summary>The frame-rate limits the match was played with, or "": above one, a faster setup shows nothing in a recording.</summary>
    private static string LimitsText(GameInstall game)
    {
        try { return FrameLimits.InPlay(FrameLimits.Read(new GameFiles(game).ReadRegistry()), Display.Primary(), SLAutoTune.Detection.Detector.NvidiaLimit(game)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>"CPU High, I/O High, GPU High, boost on": a process's priorities, or null when they cannot be read.</summary>
    private static string? PriorityText(int pid)
    {
        IntPtr h = ProcessPriority.Open(pid, write: false);
        if (h == IntPtr.Zero) return null;
        try
        {
            string text = ProcessPriority.Read(h).Text;
            return text.Length > 0 ? text : null;
        }
        finally
        {
            ProcessPriority.Close(h);
        }
    }

    /// <summary>The CPUs a process may run on (its affinity mask), or null when that cannot be read.</summary>
    private static ulong? ProcessCpus(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return unchecked((ulong)(long)p.ProcessorAffinity);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// "every CPU", or "CPUs 2-15 (of 0-15)" when a Steam launch option or another program kept the game on some, so
    /// recordings with and without a CPU affinity launch option can be told apart. Empty when unknown.
    /// </summary>
    private static string CpusText(ulong? mask)
    {
        if (mask is not ulong m || m == 0) return "";
        ulong all = 0;
        try { all = SLAutoTune.Detection.Detector.DetectCpu().AllMask; }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        if (all == 0) return "";
        return (m & all) == all ? "every CPU" : $"{CpuAffinity.Words(m & all)} (of {CpuAffinity.CpuList(all)})";
    }

    /// <summary>The newest running SCP:SL client (never the tool's own benchmark server).</summary>
    private static GameProcesses.Found? FindClient(App app, GameInstall game)
        => GameProcesses.Clients(game, new[] { AppPaths.ServerRoot, app.Tool.ServerDir }).OrderByDescending(c => c.StartTime).FirstOrDefault();

    /// <summary>Where the player is according to the game's log, if the log belongs to the game run that started at <paramref name="gameStart"/>.</summary>
    private static MatchState CurrentState(string playerLog, DateTime gameStart)
    {
        try
        {
            var fi = new FileInfo(playerLog);
            if (!fi.Exists || fi.LastWriteTimeUtc < gameStart.ToUniversalTime().AddSeconds(-2)) return MatchState.Menu;
            using var fs = new FileStream(playerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var lines = new List<string>();
            string? l;
            while ((l = sr.ReadLine()) != null) lines.Add(l);
            return MatchLog.StateAfter(lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return MatchState.Menu;
        }
    }

    /// <summary>The graphics API (from the game's log, else registry.txt) and the boot.config settings, for comparing recordings.</summary>
    private static (string Api, string Config) GameSetup(GameInstall game, string playerLog)
    {
        var files = new GameFiles(game);
        GraphicsApi? api = null;
        try { api = PlayerLogParser.ParseFile(playerLog).Api; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        api ??= files.CurrentApi() ?? GraphicsApi.DX11;
        string config = "";
        try
        {
            var doc = BootConfigDocument.Parse(files.ReadBoot());
            config = TuneConfig.FromFile(doc, api.Value).IsStock ? "Northwood's stock settings" : Entry.BootSummary(doc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (api.Value.DisplayName(), config);
    }

    /// <summary>Enter, Esc or Q in this window (console input only).</summary>
    private static bool StopKeyPressed()
    {
        try
        {
            if (Console.IsInputRedirected) return false;
            bool stop = false;
            while (Console.KeyAvailable)
            {
                var k = Console.ReadKey(intercept: true).Key;
                if (k is ConsoleKey.Enter or ConsoleKey.Escape or ConsoleKey.Q) stop = true;
            }
            return stop;
        }
        catch (InvalidOperationException) { return false; }
    }

    private static string Clock(double sec)
    {
        int s = (int)Math.Max(0, sec);
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    internal static string StatusText(int pid, MatchSession session, double now, bool settling, bool focused, double fps, double counted)
    {
        string where = session.State switch
        {
            MatchState.Menu => "in the menu",
            MatchState.Loading => "loading screen",
            _ => settling ? "map just loaded" : "in a match",
        };
        if (pid == 0) return "Waiting for SCP:SL to start...   Enter stops";
        if (session.T0 is not double t0)
        {
            string wait = session.Start == MatchStart.Join ? "Waiting for you to join a server" : "Waiting for the next round restart";
            return $"{wait} ({where})   Enter stops";
        }
        string fpsText = fps > 0 ? string.Create(CultureInfo.InvariantCulture, $"{fps:0} FPS") : "";
        string what = !focused ? "Game not focused: left out"
            : session.State != MatchState.InGame || settling ? UiText.Cap(where) + ": left out"
            : $"In a match  {fpsText}";
        return $"Recording {Clock(now - t0)}   {what}   Counted {Clock(counted)}   Enter stops";
    }

    internal static void ShowSummary(ConsoleUi ui, RecordAnalysis.Summary s, string api, string config, string dir, string cpus = "", string priority = "", string limits = "")
    {
        var st = s.Stats;
        var ci = CultureInfo.InvariantCulture;
        string left = string.Create(ci, $"{s.ExcludedLoadingSec} s loading screens and menus, {s.ExcludedUnfocusedSec} s not focused");
        if (st.Frames == 0)
        {
            ui.Card("Recording result", Tone.Neutral, new[]
            {
                new[] { S("Nothing counted", Strong), S(string.Create(ci, $" ({s.Minutes:0.0} min recorded, {api})"), Dim) },
                new[] { S("Left out ", Dim), S(left, Text) },
                new[] { S("Started  ", Dim), S($"{s.Start}; stopped because {s.StoppedBy}", Dim) },
            });
            ui.Wrapped("    ", "Saved to " + dir, Dim);
            return;
        }
        var good = s.HitchesOver100Per10Min <= 1 ? Tone.Good : s.HitchesOver100Per10Min <= 5 ? Tone.Neutral : Tone.Bad;
        var rows = new List<Span[]>
        {
            new[] { S(string.Create(ci, $"{s.IncludedMinutes:0.0} min of play counted"), Strong), S(string.Create(ci, $" ({s.Minutes:0.0} recorded, {api}{(config.Length > 0 ? ", " + config : "")})"), Dim) },
            new[] { S("FPS      ", Dim), S(string.Create(ci, $"avg {st.AvgFps:0.0}   1% low {st.Low1Fps:0.0}   0.1% low {st.Low01Fps:0.0}   worst frame {st.MaxMs:0} ms"), Text) },
            new[] { S("Hitches  ", Dim), S(string.Create(ci, $"{s.HitchesOver50Per10Min:0.0} over 50 ms and {s.HitchesOver100Per10Min:0.0} over 100 ms per 10 minutes"), ToneColor(good)) },
            new[] { S("Left out ", Dim), S(left + $"; {s.RoundRestarts} round restart{(s.RoundRestarts == 1 ? "" : "s")}", Dim) },
            new[] { S("Started  ", Dim), S($"{s.Start}; stopped because {s.StoppedBy}", Dim) },
        };
        // The CPUs the game ran on: a CPU affinity launch option shows here, to compare recordings with and without it.
        if (cpus.Length > 0)
            rows.Insert(1, new[] { S("CPUs     ", Dim), S(cpus, cpus == "every CPU" ? Text : Strong) });
        // Its priorities: Game priority (or another program) shows here, to compare recordings with and without it.
        if (priority.Length > 0)
            rows.Insert(cpus.Length > 0 ? 2 : 1, new[] { S("Priority ", Dim), S(priority, priority.StartsWith("CPU Normal", StringComparison.Ordinal) ? Text : Strong) });
        if (limits.Length > 0)
            rows.Insert(rows.FindIndex(r => r[0].Text.StartsWith("Hitches", StringComparison.Ordinal)),
                new[] { S("Limits   ", Dim), S(UiText.Cap(limits) + ": your FPS stops there, so a faster setup shows only while you are below it", Neutral) });
        if (s.Rounds.Count > 1)
        {
            foreach (var r in s.Rounds)
                rows.Add(new[] { S(string.Create(ci, $"Round {r.Round,-2} "), Dim),
                    S(string.Create(ci, $"{r.IncludedMinutes:0.0} min, avg {r.AvgFps:0.0}, 1% low {r.Low1Fps:0.0}, {r.HitchesOver100Per10Min:0.0} hitches over 100 ms per 10 min{(r.Complete ? "" : " (part of the round)")}"), Text) });
        }
        ui.Card("Recording result", good, rows);

        // The previous recording, for an easy before/after (another API or config).
        try
        {
            var prev = Directory.GetDirectories(AppPaths.ResultsRoot, "*-record")
                .Where(d => !string.Equals(Path.GetFullPath(d), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(d, "summary.json")))
                .OrderByDescending(d => d, StringComparer.Ordinal).FirstOrDefault();
            if (prev != null && Json.Deserialize<RecordAnalysis.Summary>(File.ReadAllText(Path.Combine(prev, "summary.json"))) is { Stats.Frames: > 0 } p)
            {
                string prevApi = "", prevCpus = "";
                try
                {
                    var lines = File.ReadLines(Path.Combine(prev, "report.txt")).ToList();
                    prevApi = lines.FirstOrDefault(l => l.StartsWith("API: ", StringComparison.Ordinal))?[5..] ?? "";
                    prevCpus = lines.FirstOrDefault(l => l.StartsWith("  CPUs: ", StringComparison.Ordinal))?[8..] ?? "";
                }
                catch { }
                string prevSetup = string.Join(", ", new[] { prevApi, prevCpus }.Where(x => x.Length > 0));
                ui.Line(S("    Previous recording ", Dim), S(Path.GetFileName(prev) + (prevSetup.Length > 0 ? $" ({prevSetup})" : ""), Text),
                    S(string.Create(ci, $": {p.HitchesOver50Per10Min:0.0} / {p.HitchesOver100Per10Min:0.0} hitches per 10 min, avg {p.Stats.AvgFps:0.0} FPS"), Dim));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        ui.Line();
        ui.Term("Comparing", "Player count and map events change the average a lot: compare hitches per 10 minutes between recordings.", Dim);
        ui.Term("Saved to", dir, Dim);
    }
}
