using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.Platform;

namespace SLAutoTune.Priority;

/// <summary>
/// Game priority's background agent ("scpsl-auto-tune priority-agent", run by its scheduled task as SYSTEM from the copy in
/// Program Files). Once a second it looks for SCPSL.exe; when the game (the client exe of game-priority.json) starts,
/// it sets the game's priorities and CPUs, then checks that they held (5 s, 30 s and 2 min after, then every 5 min),
/// and sets them again when another program changed them back (twice, or more when the user chose to override such
/// programs). The GPU priority sticks only once the game has started its graphics, so it is retried for 2 minutes. Games
/// SCPSL Auto-Tune starts for its benchmark runs are left alone (pause.json, their parent is SCPSL Auto-Tune, or their command
/// line joins the local benchmark server). What it did goes to agent-status.json (for the tool's status) and agent.log.
/// </summary>
public static class GamePriorityAgent
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan[] Checks = { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2) };
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan GpuRetryFor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan GpuRetryEvery = TimeSpan.FromSeconds(2);

    private sealed class Game
    {
        public required int Pid;
        public required IntPtr Handle;
        public required DateTime StartedUtc;
        public required GamePriorityAgentStatus.GameStart Record;
        public int CheckIndex;
        public DateTime NextCheckUtc;
        public int Reapplied;
        public bool GaveUp;
        public bool GpuDone = true;
        public DateTime GpuUntilUtc;
        public DateTime GpuNextUtc;
        public string? GpuProblem;
    }

    public static int Run()
    {
        string dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "";
        if (dir.Length == 0) return 1;
        var log = new AgentLog(Path.Combine(dir, "agent.log"));
        string settingsPath = Path.Combine(dir, "game-priority.json");
        string statusPath = Path.Combine(dir, "agent-status.json");
        string pausePath = Path.Combine(dir, "pause.json");
        var status = new GamePriorityAgentStatus { AgentVersion = App.Version, AgentStartedUtc = DateTime.UtcNow };
        bool privilege = ProcessPriority.EnableIncreasePriority();
        log.Write($"started (SCPSL Auto-Tune {App.Version}{(privilege ? "" : "; without the privilege to raise I/O priority")})");

        GamePrioritySettings? settings = null;
        DateTime settingsStamp = default;
        var games = new Dictionary<int, Game>();
        var ignored = new Dictionary<int, DateTime>();   // pid -> its start time: not the game, or a benchmark run
        string? lastError = null;
        DateTime lastErrorUtc = default;
        var boot = new BootWatch();
        DateTime settingsLoadedUtc = default;

        while (true)
        {
            try
            {
                // ---- settings: read again when the file changed; gone means Game priority was turned off
                if (!File.Exists(settingsPath))
                {
                    log.Write("settings removed: stopping");
                    foreach (var g in games.Values) ProcessPriority.Close(g.Handle);
                    return 0;
                }
                var stamp = File.GetLastWriteTimeUtc(settingsPath);
                if (stamp != settingsStamp)
                {
                    settingsStamp = stamp;
                    GamePrioritySettings? read = null;
                    string? problem;
                    try
                    {
                        read = Json.Deserialize<GamePrioritySettings>(File.ReadAllText(settingsPath));
                        problem = read == null ? "the settings file is empty" : read.Problem();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    {
                        problem = ex.Message;
                    }
                    if (problem != null)
                    {
                        settings = null;
                        status.Problem = "its settings cannot be used: " + problem;
                        log.Write(status.Problem);
                    }
                    else
                    {
                        settings = read!;
                        status.Problem = null;
                        status.BootConfigNote = null;
                        status.BootConfigNoteUtc = null;
                        status.Settings = settings.Words;
                        log.Write("settings: " + settings.Words + (settings.Insist ? " (set again whenever another program changes them)" : ""));
                        // Games that run now get the new settings; boot.config is checked again.
                        foreach (var g in games.Values) ProcessPriority.Close(g.Handle);
                        games.Clear();
                        ignored.Clear();
                        boot = new BootWatch();
                        // A game that runs already is not a game start for Keep boot.config (SCPSL Auto-Tune may be writing
                        // the file right now, with these settings): its regular look waits until the file is settled.
                        settingsLoadedUtc = DateTime.UtcNow;
                    }
                    WriteStatus(statusPath, status);
                }

                if (settings != null)
                {
                    var now = DateTime.UtcNow;
                    bool gameStarted = Scan(settings, games, ignored, pausePath, status, statusPath, log, now, settingsLoadedUtc);
                    if (settings.KeepsBootConfig)
                    {
                        // A game start: the file is checked a few seconds later, once the game has read it (never while it does).
                        if (gameStarted)
                        {
                            boot.StartCheck = now + BootAfterStart;
                            boot.LastGameStart = now;
                        }
                        bool atStart = boot.StartCheck is DateTime sc && now >= sc;
                        if (atStart || now >= boot.Next)
                        {
                            boot.Next = now + BootEvery;
                            if (atStart) boot.StartCheck = null;
                            KeepBootConfig(settings, ref boot, pausePath, status, statusPath, log, now, atGameStart: atStart);
                        }
                    }
                    foreach (var g in games.Values.ToList())
                    {
                        if (ProcessPriority.HasExited(g.Handle))
                        {
                            g.Record.EndedUtc = now;
                            log.Write($"SCP:SL (pid {g.Pid}) closed");
                            ProcessPriority.Close(g.Handle);
                            games.Remove(g.Pid);
                            WriteStatus(statusPath, status);
                            continue;
                        }
                        Step(settings, g, now, status, statusPath, log);
                    }
                }
            }
            catch (Exception ex)
            {
                // Never stop for one bad moment; say the same problem at most every 10 minutes.
                string msg = ex.GetType().Name + ": " + ex.Message;
                if (msg != lastError || DateTime.UtcNow - lastErrorUtc > TimeSpan.FromMinutes(10))
                {
                    log.Write("problem: " + msg);
                    lastError = msg;
                    lastErrorUtc = DateTime.UtcNow;
                }
            }
            Thread.Sleep(Tick);
        }
    }

    private static readonly TimeSpan BootEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BootSettle = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan BootAfterStart = TimeSpan.FromSeconds(5);

    /// <summary>Keep boot.config's view of the file.</summary>
    private struct BootWatch
    {
        /// <summary>The file as last checked (or found unusable): looked at again only when it changes.</summary>
        public (DateTime Time, long Size) Seen;
        /// <summary>The file that could not be opened (said once; tried again).</summary>
        public (DateTime Time, long Size) Failed;
        public DateTime Next;
        /// <summary>When to look at the file after a game start (whatever its time stamp), or null.</summary>
        public DateTime? StartCheck;
        /// <summary>When the game last started (not a benchmark run), or null.</summary>
        public DateTime? LastGameStart;
    }

    /// <summary>
    /// Keep boot.config: when the game's boot.config changed since the last look (and has not changed for a moment, so
    /// Steam has finished writing it) and lost tuned lines, sets them again; every other line stays as it is. Also a few
    /// seconds after the game starts (a file Steam reset just before then counts from the next start). Never while SL
    /// Auto-Tune runs a benchmark (its runs write boot.config themselves), and not after an update to another game engine.
    /// </summary>
    private static void KeepBootConfig(GamePrioritySettings settings, ref BootWatch w, string pausePath,
        GamePriorityAgentStatus status, string statusPath, AgentLog log, DateTime now, bool atGameStart)
    {
        string path = settings.BootConfigPath;
        var fi = new FileInfo(path);
        if (!fi.Exists) return;
        var stamp = (fi.LastWriteTimeUtc, fi.Length);
        if (!atGameStart && (stamp == w.Seen || now - fi.LastWriteTimeUtc < BootSettle)) return;
        if (Paused(pausePath)) return;
        // The game started after the file was reset: it runs with the reset file this time.
        bool gameHadIt = w.LastGameStart is DateTime gs && gs >= fi.LastWriteTimeUtc.AddSeconds(-1);

        if (settings.BootConfigEngine is { Length: > 0 } tuned && GameEngine.Version(settings.GameExe) is { } engine &&
            !string.Equals(engine, tuned, StringComparison.Ordinal))
        {
            w.Seen = stamp;
            Note(status, statusPath, log, now, $"not checked: the game's engine changed since your tune (Unity {tuned} -> {engine}), " +
                                                "so the tuned lines may not suit it; a new tune (or Apply) measures the new engine");
            return;
        }

        var lines = settings.BootConfig!;
        List<string> changes = new();
        string? refused = null;
        string? problem = SafeFile.Rewrite(path, bytes =>
        {
            var doc = BootConfigDocument.Parse(bytes);
            changes = KeptBootConfig.Apply(doc, lines);
            if (changes.Count == 0) return null;
            var after = doc.ToBytesForGame();
            if (UnityBootReader.Problem(after) is string bad)
            {
                refused = bad;
                return null;
            }
            return after;
        }, out bool written, out bool retry);
        if (problem != null)
        {
            if (retry)
            {
                // In use (Steam still writing it), read-only...: tried again at the next look, said once.
                if (w.Failed != stamp) log.Write($"boot.config not checked now: {problem} ({path}); trying again");
                w.Failed = stamp;
                return;
            }
            w.Seen = stamp;
            Note(status, statusPath, log, now, $"not checked: {problem} ({path})");
            return;
        }
        fi.Refresh();
        w.Seen = (fi.LastWriteTimeUtc, fi.Length);
        if (refused != null)
        {
            Note(status, statusPath, log, now, "not set: the result would not read as a boot.config (" + refused + ")");
            return;
        }
        if (!written)
        {
            // The file has every tuned line: whatever stopped Keep boot.config before is over.
            if (status.BootConfigNote != null)
            {
                status.BootConfigNote = null;
                status.BootConfigNoteUtc = null;
                WriteStatus(statusPath, status);
            }
            return;
        }
        status.BootConfigSetUtc = now;
        status.BootConfigChanges = changes;
        status.BootConfigAfterStart = gameHadIt;
        status.BootConfigNote = null;
        status.BootConfigNoteUtc = null;
        log.Write("boot.config had lost your tuned settings (a game update or Steam's file check): set again: " + string.Join("; ", changes) +
                  (gameHadIt ? " (the game had already started with the reset file: they count from its next start)" : ""));
        WriteStatus(statusPath, status);
    }

    private static void Note(GamePriorityAgentStatus status, string statusPath, AgentLog log, DateTime now, string note)
    {
        if (status.BootConfigNote == note) return;
        status.BootConfigNote = note;
        status.BootConfigNoteUtc = now;
        log.Write("boot.config " + note);
        WriteStatus(statusPath, status);
    }

    /// <summary>
    /// Finds SCP:SL processes that started since the last look and handles each once. True when the game (not a
    /// benchmark run) started after <paramref name="startedAfterUtc"/> (when these settings were read).
    /// </summary>
    private static bool Scan(GamePrioritySettings settings, Dictionary<int, Game> games, Dictionary<int, DateTime> ignored, string pausePath,
        GamePriorityAgentStatus status, string statusPath, AgentLog log, DateTime now, DateTime startedAfterUtc)
    {
        bool gameStarted = false;
        var seen = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("SCPSL"))
        {
            int pid = p.Id;
            p.Dispose();
            seen.Add(pid);
            if (games.ContainsKey(pid)) continue;
            // A process that cannot be opened (yet) is tried again on the next look.
            IntPtr h = ProcessPriority.Open(pid);
            if (h == IntPtr.Zero) continue;
            var started = ProcessPriority.CreationTimeUtc(h) ?? now;
            if (ignored.TryGetValue(pid, out var was) && was == started)
            {
                ProcessPriority.Close(h);
                continue;
            }
            // Only the client this was set up for (the dedicated server is SCPSL.exe too, in another folder).
            string? path = ProcessPriority.ImagePath(h);
            if (path == null || !GamePrioritySettings.SamePath(path, settings.GameExe))
            {
                ignored[pid] = started;
                ProcessPriority.Close(h);
                continue;
            }
            // Keep boot.config alone: nothing to set on the game itself (benchmark runs: Keep boot.config sees the pause).
            if (!settings.HighPriority && settings.CpuMask == 0)
            {
                ignored[pid] = started;
                ProcessPriority.Close(h);
                gameStarted |= started >= startedAfterUtc;
                continue;
            }
            // A benchmark run of SCPSL Auto-Tune sets the priority it measures: three independent signs, any one is enough.
            var (byName, byTool) = Parent(h, started);
            bool benchLaunch = GamePriority.IsBenchmarkLaunch(ProcessPriority.CommandLine(h));
            if (byTool || benchLaunch || Paused(pausePath))
            {
                string why = byTool ? "started by SCPSL Auto-Tune" : benchLaunch ? "joins SCPSL Auto-Tune's local benchmark server" : "SCPSL Auto-Tune runs a benchmark now";
                log.Write($"SCP:SL started (pid {pid}) for a benchmark run ({why}): left alone (the run sets its own priority)");
                ignored[pid] = started;
                ProcessPriority.Close(h);
                continue;
            }
            var g = new Game
            {
                Pid = pid,
                Handle = h,
                StartedUtc = started,
                Record = new GamePriorityAgentStatus.GameStart { Pid = pid, StartedUtc = started, StartedBy = byName },
            };
            games[pid] = g;
            status.LastGame = g.Record;
            Apply(settings, g, now, initial: true);
            g.Record.SetAfterSec = Math.Round(Math.Max(0, (now - started).TotalSeconds), 1);
            g.NextCheckUtc = now + Checks[0];
            log.Write($"SCP:SL started (pid {pid}{(byName.Length > 0 ? ", by " + byName : "")}): set {string.Join(", ", g.Record.Set)}" +
                      string.Create(CultureInfo.InvariantCulture, $" {g.Record.SetAfterSec:0.#} s after it started") +
                      (g.Record.Problems.Count > 0 ? "; could not set " + string.Join("; ", g.Record.Problems) : "") +
                      (!g.GpuDone ? "; GPU priority: waiting for the game's graphics" : ""));
            WriteStatus(statusPath, status);
            gameStarted |= started >= startedAfterUtc;
        }
        // Forget processes that are gone (a new process may get the same id).
        foreach (var pid in ignored.Keys.Where(k => !seen.Contains(k)).ToList()) ignored.Remove(pid);
        return gameStarted;
    }

    /// <summary>The GPU priority retry, and the checks that the settings held.</summary>
    private static void Step(GamePrioritySettings settings, Game g, DateTime now, GamePriorityAgentStatus status, string statusPath, AgentLog log)
    {
        if (!g.GpuDone && now >= g.GpuNextUtc)
        {
            g.GpuProblem = ProcessPriority.SetGpu(g.Handle, high: true);
            if (g.GpuProblem == null)
            {
                g.GpuDone = true;
                g.Record.Set.Add(string.Create(CultureInfo.InvariantCulture, $"GPU priority High ({(now - g.StartedUtc).TotalSeconds:0} s after the game started)"));
                log.Write($"SCP:SL (pid {g.Pid}): GPU priority High");
                WriteStatus(statusPath, status);
            }
            else if (now >= g.GpuUntilUtc)
            {
                g.GpuDone = true;
                g.Record.Problems.Add("GPU priority: " + g.GpuProblem);
                log.Write($"SCP:SL (pid {g.Pid}): could not set the GPU priority: {g.GpuProblem}");
                WriteStatus(statusPath, status);
            }
            else
            {
                g.GpuNextUtc = now + GpuRetryEvery;
            }
        }
        if (g.GaveUp || now < g.NextCheckUtc) return;
        g.CheckIndex++;
        g.NextCheckUtc = now + (g.CheckIndex < Checks.Length ? Checks[g.CheckIndex] - Checks[g.CheckIndex - 1] : CheckEvery);
        g.Record.CheckedUtc = now;
        var changed = Differences(settings, g);
        if (changed.Count == 0)
        {
            WriteStatus(statusPath, status);
            return;
        }
        int limit = settings.Insist ? GamePrioritySettings.InsistRetries : GamePrioritySettings.NormalRetries;
        string when = string.Create(CultureInfo.InvariantCulture, $"{(now - g.StartedUtc).TotalSeconds:0} s after the game started");
        if (g.Reapplied < limit)
        {
            g.Reapplied++;
            Apply(settings, g, now, initial: false);
            string note = $"{string.Join(", ", changed)} {when} (another program, or the game itself, changed it): set again";
            if (g.Record.Changes.Count < 20) g.Record.Changes.Add(note);
            log.Write($"SCP:SL (pid {g.Pid}): {note}");
        }
        else
        {
            g.GaveUp = true;
            string note = $"{string.Join(", ", changed)} {when}: another program keeps changing it, left as it is";
            g.Record.Changes.Add(note);
            log.Write($"SCP:SL (pid {g.Pid}): {note}");
        }
        WriteStatus(statusPath, status);
    }

    /// <summary>Sets what the settings ask for; the first time, records what was set and what could not be.</summary>
    private static void Apply(GamePrioritySettings settings, Game g, DateTime now, bool initial)
    {
        var problems = new List<string>();
        if (settings.HighPriority) problems.AddRange(ProcessPriority.SetCpuIoBoost(g.Handle, high: true));
        ulong mask = settings.CpuMask;
        if (mask != 0 && ProcessPriority.SetAffinity(g.Handle, mask) is string cpus) problems.Add("CPUs: " + cpus);
        if (settings.HighPriority && g.GpuDone && !initial)
        {
            // Set again after a change (the first time, the retry loop below takes care of it).
            if (ProcessPriority.SetGpu(g.Handle, high: true) is string gpu) problems.Add("GPU priority: " + gpu);
        }
        if (!initial) return;
        if (settings.HighPriority)
        {
            foreach (var (what, label) in new[] { ("CPU priority", "CPU priority High"), ("I/O priority", "I/O priority High"), ("priority boost", "priority boost on") })
                if (!problems.Any(p => p.StartsWith(what, StringComparison.Ordinal))) g.Record.Set.Add(label);
            g.GpuProblem = ProcessPriority.SetGpu(g.Handle, high: true);
            if (g.GpuProblem == null) g.Record.Set.Add("GPU priority High");
            else
            {
                g.GpuDone = false;
                g.GpuUntilUtc = now + GpuRetryFor;
                g.GpuNextUtc = now + GpuRetryEvery;
            }
        }
        if (mask != 0 && !problems.Any(p => p.StartsWith("CPUs", StringComparison.Ordinal))) g.Record.Set.Add(CpuAffinity.Words(mask));
        g.Record.Problems.AddRange(problems);
    }

    /// <summary>What is no longer as the settings ask ("CPU priority Normal", "CPUs 0-15").</summary>
    private static List<string> Differences(GamePrioritySettings settings, Game g)
    {
        var list = new List<string>();
        if (settings.HighPriority)
        {
            var now = ProcessPriority.Read(g.Handle);
            // The GPU priority counts once it was set (before that the retry loop is still at it).
            if (!g.GpuDone || g.GpuProblem != null) now = now with { Gpu = null };
            list.AddRange(GamePriority.Differences(now, high: true));
        }
        if (settings.CpuMask != 0 && ProcessPriority.Affinity(g.Handle) is ulong a && a != settings.CpuMask)
            list.Add(CpuAffinity.Words(a));
        return list;
    }

    /// <summary>The name of the program that started the game, and whether it is SCPSL Auto-Tune (a benchmark run).</summary>
    private static (string Name, bool Tool) Parent(IntPtr game, DateTime gameStartedUtc)
    {
        if (ProcessPriority.ParentPid(game) is not int ppid) return ("", false);
        try
        {
            using var parent = Process.GetProcessById(ppid);
            // A parent that started after the game is another process that got the same id.
            if (parent.StartTime.ToUniversalTime() > gameStartedUtc.AddSeconds(1)) return ("", false);
            string name = parent.ProcessName;
            // This version, or one from before 1.6 (slauto-tune.exe).
            return (name + ".exe", name.Equals("scpsl-auto-tune", StringComparison.OrdinalIgnoreCase) ||
                                   name.Equals("slauto-tune", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return ("", false);
        }
    }

    /// <summary>SCPSL Auto-Tune runs a benchmark session now (its pause.json names a process that is still running).</summary>
    private static bool Paused(string pausePath)
    {
        try
        {
            if (!File.Exists(pausePath)) return false;
            var p = Json.Deserialize<GamePriorityService.PauseRecord>(File.ReadAllText(pausePath));
            if (p == null) return false;
            using var proc = Process.GetProcessById(p.Pid);
            return Math.Abs((proc.StartTime.ToUniversalTime() - p.StartUtc).TotalSeconds) < 2;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException
                                       or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static void WriteStatus(string path, GamePriorityAgentStatus status)
    {
        try { Json.WriteFileAtomic(path, Json.Serialize(status)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>agent.log: one line per event, local time; trimmed to its last half past 256 KB.</summary>
    private sealed class AgentLog
    {
        private readonly string _path;
        private const long MaxBytes = 256 * 1024;

        public AgentLog(string path) => _path = path;

        public void Write(string line)
        {
            try
            {
                var fi = new FileInfo(_path);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    var lines = File.ReadAllLines(_path);
                    File.WriteAllLines(_path, lines.Skip(lines.Length / 2));
                }
                File.AppendAllText(_path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "  " + line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
