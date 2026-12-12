using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.UI;

namespace SLAutoTune.Priority;

/// <summary>
/// Game priority: a scheduled task (<see cref="GamePriorityTask.Name"/>) that runs SL Auto-Tune's background agent as
/// SYSTEM from a copy in Program Files, so it can set the game's I/O and GPU priority (which need administrator rights)
/// each time the game starts, without SL Auto-Tune itself running. Its files live in a folder only administrators can
/// change (a program that runs as SYSTEM must never run or read anything a normal user could replace).
/// </summary>
public static class GamePriorityService
{
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SL Auto-Tune");
    public static string AgentExe => Path.Combine(InstallDir, "slauto-tune.exe");
    public static string SettingsPath => Path.Combine(InstallDir, "game-priority.json");
    public static string StatusPath => Path.Combine(InstallDir, "agent-status.json");
    public static string LogPath => Path.Combine(InstallDir, "agent.log");
    public static string PausePath => Path.Combine(InstallDir, "pause.json");

    /// <summary>What is installed, and what the background task reported.</summary>
    public sealed record State(bool Installed, bool TaskExists, GamePrioritySettings? Settings, bool AgentRunning, GamePriorityAgentStatus? Status, string? Problem)
    {
        public bool On => Installed && TaskExists && Settings is { DoesAnything: true };
    }

    /// <param name="checkTask">Ask Task Scheduler whether the task exists (takes a moment); else assume it does when installed.</param>
    public static State Read(bool checkTask = true)
    {
        GamePrioritySettings? settings = null;
        string? problem = null;
        bool installed = File.Exists(SettingsPath);
        if (installed)
        {
            try
            {
                settings = Json.Deserialize<GamePrioritySettings>(File.ReadAllText(SettingsPath));
                problem = settings?.Problem();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                problem = "its settings file cannot be read: " + ex.Message;
            }
        }
        GamePriorityAgentStatus? status = null;
        try
        {
            if (File.Exists(StatusPath)) status = Json.Deserialize<GamePriorityAgentStatus>(File.ReadAllText(StatusPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        bool task = installed && (!checkTask || TaskExists());
        return new State(installed, task, settings, installed && AgentRunning(), status, problem);
    }

    /// <summary>
    /// After SL Auto-Tune wrote a new boot.config <paramref name="doc"/> (a tune's result, a set of CPUs' job workers):
    /// Keep boot.config, when on, keeps that file from now on instead of the lines it kept before. True when updated.
    /// </summary>
    public static bool KeepNewBootConfig(BootConfigDocument doc)
    {
        var st = Read(checkTask: false);
        if (st.Settings is not { KeepsBootConfig: true } settings || settings.Problem() != null) return false;
        settings.BootConfig = KeptBootConfig.FromDocument(doc);
        settings.BootConfigEngine = Platform.GameEngine.Version(settings.GameExe);
        settings.ChangedUtc = DateTime.UtcNow;
        Json.WriteFileAtomic(SettingsPath, Json.Serialize(settings));
        return true;
    }

    /// <summary>
    /// After SL Auto-Tune changed one line of boot.config (the job workers of a set of CPUs): Keep boot.config, when on,
    /// keeps that line from now on (the other kept lines stay as they are). True when updated.
    /// </summary>
    public static bool KeepLine(string key, string? value)
    {
        var st = Read(checkTask: false);
        if (st.Settings is not { KeepsBootConfig: true } settings || settings.Problem() != null) return false;
        settings.BootConfig = KeptBootConfig.WithLine(settings.BootConfig!, key, value);
        settings.ChangedUtc = DateTime.UtcNow;
        Json.WriteFileAtomic(SettingsPath, Json.Serialize(settings));
        return true;
    }

    /// <summary>
    /// The lines Keep boot.config would keep from the game's boot.config as it is now, or null when it has nothing tuned
    /// to keep (SL Auto-Tune has not changed it: it matches the original in every line kept) or cannot be read.
    /// </summary>
    public static List<BootLine>? TunedBootLines(Game.GameInstall game)
    {
        try
        {
            string orig = Path.Combine(AppPaths.OriginalBackup, "boot.config");
            if (!File.Exists(orig)) return null;
            var now = KeptBootConfig.FromDocument(BootConfigDocument.Parse(File.ReadAllBytes(game.BootConfigPath)));
            var was = KeptBootConfig.FromDocument(BootConfigDocument.Parse(File.ReadAllBytes(orig)));
            return now.SequenceEqual(was) ? null : now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Game priority installed by an older version of SL Auto-Tune: its background task is updated to this version (its
    /// fixes, and what new settings need), with the same settings. Quietly does nothing otherwise.
    /// </summary>
    public static void UpdateIfOutdated(ConsoleUi ui)
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var st = Read(checkTask: false);
            if (st.Settings is not { } settings || settings.Problem() != null) return;
            if (!System.Version.TryParse(settings.ToolVersion, out var installed) || !System.Version.TryParse(App.Version, out var mine) ||
                installed >= mine)
                return;
            Install(ui, settings);
            ui.Info($"Game priority: its background task was updated from version {settings.ToolVersion} to {App.Version}.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            ui.Warn("Game priority: its background task could not be updated to this version: " + ex.Message);
        }
    }

    /// <summary>The background agent runs now.</summary>
    public static bool AgentRunning()
    {
        var procs = AgentProcesses();
        foreach (var p in procs) p.Dispose();
        return procs.Count > 0;
    }

    /// <summary>The background agent's processes (the copy in Program Files running), never this process.</summary>
    public static List<Process> AgentProcesses()
    {
        var list = new List<Process>();
        foreach (var p in Process.GetProcessesByName("slauto-tune"))
        {
            bool ours = false;
            try
            {
                ours = p.Id != Environment.ProcessId &&
                       GamePrioritySettings.SamePath(Platform.Native.ProcessImagePath(p.Id) ?? "", AgentExe);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            if (ours) list.Add(p);
            else p.Dispose();
        }
        return list;
    }

    public static bool TaskExists() => Schtasks($"/Query /TN \"{GamePriorityTask.Name}\"", out _);

    /// <summary>
    /// Installs (or updates) Game priority with <paramref name="settings"/>: copies this exe to Program Files, writes the
    /// settings, registers the task and starts it. Throws with a message saying what failed (nothing half-done is left
    /// running: a failed install removes the task again).
    /// </summary>
    public static void Install(ConsoleUi ui, GamePrioritySettings settings)
    {
        if (settings.Problem() is string problem) throw new InvalidOperationException("Game priority: " + problem);
        string self = Environment.ProcessPath ?? throw new InvalidOperationException("Game priority: this program's path is unknown");
        StopAgent();
        Directory.CreateDirectory(InstallDir);
        if (!GamePrioritySettings.SamePath(self, AgentExe))
        {
            string tmp = AgentExe + ".new";
            File.Copy(self, tmp, overwrite: true);
            File.Move(tmp, AgentExe, overwrite: true);
        }
        settings.ToolVersion = App.Version;
        settings.ChangedUtc = DateTime.UtcNow;
        Json.WriteFileAtomic(SettingsPath, Json.Serialize(settings));
        try { File.Delete(PausePath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        // The task's definition goes in the admin-only folder too: in the user's temp folder, a program running without
        // administrator rights could change it between writing and registering, and so run its own program as SYSTEM.
        string xml = Path.Combine(InstallDir, "task.xml");
        try
        {
            File.WriteAllText(xml, GamePriorityTask.Xml(AgentExe, InstallDir), Encoding.Unicode);
            if (!Schtasks($"/Create /TN \"{GamePriorityTask.Name}\" /XML \"{xml}\" /F", out string err))
                throw new InvalidOperationException("Game priority: Windows did not create the scheduled task (" + err + ")");
        }
        finally
        {
            try { File.Delete(xml); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (!Schtasks($"/Run /TN \"{GamePriorityTask.Name}\"", out string runErr))
            ui.Warn("Game priority: the task is set up but did not start now (" + runErr + "); it starts with Windows next time.");
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (AgentRunning()) return;
            Thread.Sleep(250);
        }
        ui.Warn("Game priority: the background task did not start within 10 seconds; it starts with Windows next time. 'slauto-tune priority' shows its state.");
    }

    /// <summary>
    /// Removes Game priority: stops and deletes the task and deletes its folder in Program Files. Returns what it
    /// removed (empty when nothing was installed).
    /// </summary>
    public static List<string> Remove()
    {
        var removed = new List<string>();
        bool task = TaskExists();
        if (task)
        {
            Schtasks($"/End /TN \"{GamePriorityTask.Name}\"", out _);
            if (Schtasks($"/Delete /TN \"{GamePriorityTask.Name}\" /F", out string err)) removed.Add("Game priority's scheduled task deleted");
            else removed.Add("Game priority's scheduled task could not be deleted (" + err + "); delete " + GamePriorityTask.Name + " in Task Scheduler");
        }
        StopAgent();
        if (Directory.Exists(InstallDir))
        {
            foreach (var f in new[] { SettingsPath, StatusPath, LogPath, PausePath, AgentExe + ".new", Path.Combine(InstallDir, "task.xml") })
                TryDelete(f);
            if (File.Exists(AgentExe) && !GamePrioritySettings.SamePath(Environment.ProcessPath ?? "", AgentExe) && !TryDelete(AgentExe))
                MoveFileEx(AgentExe, null, MOVEFILE_DELAY_UNTIL_REBOOT);
            try
            {
                if (Directory.Exists(InstallDir) && !Directory.EnumerateFileSystemEntries(InstallDir).Any()) Directory.Delete(InstallDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            removed.Add($"its folder {InstallDir} removed" + (Directory.Exists(InstallDir) ? " (the rest goes at the next restart)" : ""));
        }
        return removed;
    }

    /// <summary>Stops the background agent (the task, then any copy still running).</summary>
    private static void StopAgent()
    {
        if (TaskExists()) Schtasks($"/End /TN \"{GamePriorityTask.Name}\"", out _);
        foreach (var p in AgentProcesses())
        {
            try
            {
                if (!p.WaitForExit(3000))
                {
                    p.Kill();
                    p.WaitForExit(5000);
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            finally { p.Dispose(); }
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// While a benchmark session runs: tells the background agent to leave the games SL Auto-Tune starts alone (they get
    /// the priority the run asks for). Null when Game priority is not installed. Dispose to end the pause; should the
    /// tool crash, the agent sees that the process in the file is gone.
    /// </summary>
    public static IDisposable? PauseForBenchmark()
    {
        if (!File.Exists(SettingsPath)) return null;
        try
        {
            using var me = Process.GetCurrentProcess();
            Json.WriteFileAtomic(PausePath, Json.Serialize(new PauseRecord { Pid = me.Id, StartUtc = me.StartTime.ToUniversalTime() }));
            return new Pause();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public sealed class PauseRecord
    {
        public int Pid { get; set; }
        public DateTime StartUtc { get; set; }
    }

    private sealed class Pause : IDisposable
    {
        public void Dispose() => TryDelete(PausePath);
    }

    /// <summary>The last lines of the agent's log (oldest first).</summary>
    public static List<string> LogTail(int lines)
    {
        try
        {
            if (!File.Exists(LogPath)) return new List<string>();
            var all = File.ReadAllLines(LogPath);
            return all.Skip(Math.Max(0, all.Length - lines)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<string>();
        }
    }

    /// <summary>Runs schtasks.exe; true on exit code 0, else <paramref name="error"/> says why.</summary>
    private static bool Schtasks(string args, out string error)
    {
        error = "";
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(20000))
            {
                try { p.Kill(); } catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
                error = "schtasks did not answer";
                return false;
            }
            if (p.ExitCode == 0) return true;
            string msg = (stderr.Result + " " + stdout.Result).Trim();
            error = msg.Length > 0 ? msg.Replace("\r", "").Replace('\n', ' ') : $"schtasks exit code {p.ExitCode}";
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    private const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool MoveFileEx(string existing, string? replacement, uint flags);
}
