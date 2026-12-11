using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.Platform;

namespace SLAutoTune.Priority;

/// <summary>
/// Game priority's background agent ("slauto-tune priority-agent", run by its scheduled task as SYSTEM from the copy in
/// Program Files). Once a second it looks for SCPSL.exe; when the game (the client exe of game-priority.json) starts,
/// it sets the game's priorities and CPUs, then checks that they held (5 s, 30 s and 2 min after, then every 5 min),
/// and sets them again when another program changed them back (twice, or more when the user chose to override such
/// programs). The GPU priority sticks only once the game has started its graphics, so it is retried for 2 minutes. Games
/// SL Auto-Tune starts for its benchmark runs are left alone (pause.json, or their parent is SL Auto-Tune). What it did
/// goes to agent-status.json (for the tool's status) and agent.log.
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
        log.Write($"started (SL Auto-Tune {App.Version}{(privilege ? "" : "; without the privilege to raise I/O priority")})");

        GamePrioritySettings? settings = null;
        DateTime settingsStamp = default;
        var games = new Dictionary<int, Game>();
        var ignored = new Dictionary<int, DateTime>();   // pid -> its start time: not the game, or a benchmark run
        string? lastError = null;
        DateTime lastErrorUtc = default;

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
                        status.Settings = settings.Words;
                        log.Write("settings: " + settings.Words + (settings.Insist ? " (set again whenever another program changes them)" : ""));
                        // Games that run now get the new settings.
                        foreach (var g in games.Values) ProcessPriority.Close(g.Handle);
                        games.Clear();
                        ignored.Clear();
                    }
                    WriteStatus(statusPath, status);
                }

                if (settings != null)
                {
                    var now = DateTime.UtcNow;
                    Scan(settings, games, ignored, pausePath, status, statusPath, log, now);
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

    /// <summary>Finds SCP:SL processes that started since the last look and handles each once.</summary>
    private static void Scan(GamePrioritySettings settings, Dictionary<int, Game> games, Dictionary<int, DateTime> ignored, string pausePath,
        GamePriorityAgentStatus status, string statusPath, AgentLog log, DateTime now)
    {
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
            var (byName, byTool) = Parent(h, started);
            if (byTool || Paused(pausePath))
            {
                log.Write($"SCP:SL started (pid {pid}) by SL Auto-Tune for a benchmark run: left alone (the run sets its own priority)");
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
        }
        // Forget processes that are gone (a new process may get the same id).
        foreach (var pid in ignored.Keys.Where(k => !seen.Contains(k)).ToList()) ignored.Remove(pid);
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

    /// <summary>The name of the program that started the game, and whether it is SL Auto-Tune (a benchmark run).</summary>
    private static (string Name, bool Tool) Parent(IntPtr game, DateTime gameStartedUtc)
    {
        if (ProcessPriority.ParentPid(game) is not int ppid) return ("", false);
        try
        {
            using var parent = Process.GetProcessById(ppid);
            // A parent that started after the game is another process that got the same id.
            if (parent.StartTime.ToUniversalTime() > gameStartedUtc.AddSeconds(1)) return ("", false);
            string name = parent.ProcessName;
            return (name + ".exe", name.Equals("slauto-tune", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return ("", false);
        }
    }

    /// <summary>SL Auto-Tune runs a benchmark session now (its pause.json names a process that is still running).</summary>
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
