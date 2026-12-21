using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.UI;

namespace SLAutoTune.Priority;

/// <summary>
/// Game priority: a scheduled task (<see cref="GamePriorityTask.Name"/>) that runs SCPSL Auto-Tune's background agent as
/// SYSTEM from a copy in Program Files, so it can set the game's I/O and GPU priority (which need administrator rights)
/// each time the game starts, without SCPSL Auto-Tune itself running. Its files live in a folder only administrators can
/// change (a program that runs as SYSTEM must never run or read anything a normal user could replace).
/// </summary>
public static class GamePriorityService
{
    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SCPSL Auto-Tune");
    public static string AgentExe => Path.Combine(InstallDir, "scpsl-auto-tune.exe");
    public static string SettingsPath => Path.Combine(InstallDir, "game-priority.json");
    public static string StatusPath => Path.Combine(InstallDir, "agent-status.json");
    public static string LogPath => Path.Combine(InstallDir, "agent.log");
    public static string PausePath => Path.Combine(InstallDir, "pause.json");

    /// <summary>Game priority as versions before 1.6 (SL Auto-Tune) installed it: moved to the names above (<see cref="MoveFromLegacy"/>).</summary>
    private static string LegacyInstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SL Auto-Tune");
    private static string LegacyAgentExe => Path.Combine(LegacyInstallDir, "slauto-tune.exe");
    private static string LegacySettingsPath => Path.Combine(LegacyInstallDir, "game-priority.json");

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
    /// After SCPSL Auto-Tune wrote a new boot.config <paramref name="doc"/> (a tune's result, a set of CPUs' job workers):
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
    /// After SCPSL Auto-Tune changed one line of boot.config (the job workers of a set of CPUs): Keep boot.config, when on,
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
    /// to keep (SCPSL Auto-Tune has not changed it: it matches the original in every line kept) or cannot be read.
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
    /// Game priority installed by an older version of SCPSL Auto-Tune: its background task is updated to this version (its
    /// fixes, and what new settings need), with the same settings. Quietly does nothing otherwise.
    /// </summary>
    public static void UpdateIfOutdated(ConsoleUi ui)
    {
        try
        {
            MoveFromLegacy(ui);
            if (!File.Exists(SettingsPath)) return;
            var st = Read(checkTask: false);
            if (st.Settings is not { } settings || settings.Problem() != null) return;
            if (!System.Version.TryParse(settings.ToolVersion, out var installed) || !System.Version.TryParse(App.Version, out var mine) ||
                installed >= mine)
                return;
            string was = settings.ToolVersion;   // Install sets it to this version
            Install(ui, settings);
            ui.Info($"Game priority: its background task was updated from version {was} to {App.Version}.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            ui.Warn("Game priority: its background task could not be updated to this version: " + ex.Message);
        }
    }

    /// <summary>
    /// Game priority installed by a version before 1.6 (SL Auto-Tune: its folder "SL Auto-Tune" in Program Files, its task
    /// SLAutoTune-GamePriority): installed again under this version's names with the same settings, then the old task and
    /// folder removed. If that fails, the old one runs on as it was. Quietly does nothing when there is none.
    /// </summary>
    private static void MoveFromLegacy(ConsoleUi ui)
    {
        // The folder first: no process started when there is nothing to move (the usual case).
        if (!Directory.Exists(LegacyInstallDir)) return;
        bool legacyTask = Schtasks($"/Query /TN \"{GamePriorityTask.LegacyName}\"", out _);
        GamePrioritySettings? settings = null;
        string? problem = null;
        try
        {
            if (File.Exists(LegacySettingsPath)) settings = Json.Deserialize<GamePrioritySettings>(File.ReadAllText(LegacySettingsPath));
            problem = settings == null ? "no settings" : settings.Problem();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            problem = "its settings could not be read: " + ex.Message;
        }
        if (legacyTask) Schtasks($"/End /TN \"{GamePriorityTask.LegacyName}\"", out _);
        StopProcesses(LegacyAgentExe);
        if (settings != null && problem == null && !File.Exists(SettingsPath))
        {
            try
            {
                Install(ui, settings);
                ui.Info("Game priority: moved to SCPSL Auto-Tune's folder in Program Files and its new task, with the same settings.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or Win32Exception)
            {
                if (legacyTask) Schtasks($"/Run /TN \"{GamePriorityTask.LegacyName}\"", out _);
                ui.Warn($"Game priority: it could not be moved to SCPSL Auto-Tune's folder ({ex.Message}); it keeps running as an earlier version installed it.");
                return;
            }
        }
        else if (problem != null && File.Exists(LegacySettingsPath) && !File.Exists(SettingsPath))
        {
            ui.Warn($"Game priority from an earlier version was removed ({problem}): turn it on again in menu 8 if you want it.");
        }
        RemoveLegacy(legacyTask);
    }

    /// <summary>The old task and the files of the old folder deleted (a file still in use at the next restart).</summary>
    private static List<string> RemoveLegacy(bool legacyTask)
    {
        var removed = new List<string>();
        if (legacyTask && Schtasks($"/Delete /TN \"{GamePriorityTask.LegacyName}\" /F", out _))
            removed.Add($"an earlier version's task ({GamePriorityTask.LegacyName}) deleted");
        if (!Directory.Exists(LegacyInstallDir)) return removed;
        StopProcesses(LegacyAgentExe);
        foreach (var f in new[] { "game-priority.json", "agent-status.json", "agent.log", "pause.json", "task.xml", "slauto-tune.exe.new", "slauto-tune.exe" })
        {
            string path = Path.Combine(LegacyInstallDir, f);
            if (File.Exists(path) && !TryDelete(path)) MoveFileEx(path, null, MOVEFILE_DELAY_UNTIL_REBOOT);
        }
        try
        {
            if (Directory.Exists(LegacyInstallDir) && !Directory.EnumerateFileSystemEntries(LegacyInstallDir).Any()) Directory.Delete(LegacyInstallDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        removed.Add($"an earlier version's folder {LegacyInstallDir} removed" + (Directory.Exists(LegacyInstallDir) ? " (the rest goes at the next restart)" : ""));
        return removed;
    }

    /// <summary>The background agent runs now.</summary>
    public static bool AgentRunning()
    {
        var procs = AgentProcesses();
        foreach (var p in procs) p.Dispose();
        return procs.Count > 0;
    }

    /// <summary>
    /// The background agent's processes (the copy in Program Files running, or the copy at <paramref name="exe"/>),
    /// never this process.
    /// </summary>
    public static List<Process> AgentProcesses(string? exe = null)
    {
        exe ??= AgentExe;
        var list = new List<Process>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            bool ours = false;
            try
            {
                ours = p.Id != Environment.ProcessId &&
                       GamePrioritySettings.SamePath(Platform.Native.ProcessImagePath(p.Id) ?? "", exe);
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
        ui.Warn("Game priority: the background task did not start within 10 seconds; it starts with Windows next time. 'scpsl-auto-tune priority' shows its state.");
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
        bool legacyTask = Schtasks($"/Query /TN \"{GamePriorityTask.LegacyName}\"", out _);
        if (legacyTask) Schtasks($"/End /TN \"{GamePriorityTask.LegacyName}\"", out _);
        removed.AddRange(RemoveLegacy(legacyTask));
        return removed;
    }

    /// <summary>Stops the background agent (the task, then any copy still running).</summary>
    private static void StopAgent()
    {
        if (TaskExists()) Schtasks($"/End /TN \"{GamePriorityTask.Name}\"", out _);
        StopProcesses(AgentExe);
    }

    /// <summary>Waits briefly for the agent copy at <paramref name="exe"/> to end, then ends it.</summary>
    private static void StopProcesses(string exe)
    {
        foreach (var p in AgentProcesses(exe))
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
    /// While a benchmark session runs: tells the background agent to leave the games SCPSL Auto-Tune starts alone (they get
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
