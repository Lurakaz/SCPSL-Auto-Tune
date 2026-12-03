using System.Diagnostics;
using SLAutoTune.Core.Util;
using SLAutoTune.UI;

namespace SLAutoTune.Game;

/// <summary>
/// "Pending restore" marker: written before the first benchmark edit, removed only after the user's files are
/// back to their pre-session bytes. If the tool is killed, the next start finds the marker and restores.
/// </summary>
public sealed class PendingRestore
{
    public string SnapshotDir { get; set; } = "";
    public string BootPath { get; set; } = "";
    public string RegistryPath { get; set; } = "";
    public bool RegistryExisted { get; set; }
    public string BootSha256 { get; set; } = "";
    public string RegistrySha256 { get; set; } = "";
    public int OwnerPid { get; set; }
    public DateTime OwnerStartUtc { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Reason { get; set; } = "";
    public string GameDir { get; set; } = "";
    public List<int> ClientPids { get; set; } = new();
    /// <summary>LocalAdmin processes this session started (killed with their child server on recovery).</summary>
    public List<TrackedProcess> ServerProcesses { get; set; } = new();
    public string ServerDir { get; set; } = "";
}

public sealed class TrackedProcess
{
    public int Pid { get; set; }
    public DateTime StartUtc { get; set; }
}

public static class RestoreGuard
{
    private static readonly object Lock = new();
    private static PendingRestore? _active;

    public static PendingRestore? Active => _active;

    public static PendingRestore? ReadMarker()
    {
        try
        {
            return File.Exists(AppPaths.PendingRestoreMarker)
                ? Json.Deserialize<PendingRestore>(File.ReadAllText(AppPaths.PendingRestoreMarker))
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Snapshots both files into <paramref name="sessionDir"/> and writes the marker.</summary>
    public static PendingRestore Begin(GameFiles files, string sessionDir, string reason, string serverDir)
    {
        lock (Lock)
        {
            if (_active != null) return _active;
            string snap = Path.Combine(sessionDir, "snapshot");
            Directory.CreateDirectory(snap);
            var boot = files.ReadBoot();
            var reg = files.ReadRegistry();
            File.WriteAllBytes(Path.Combine(snap, "boot.config"), boot);
            if (reg != null) File.WriteAllBytes(Path.Combine(snap, "registry.txt"), reg);
            using var self = Process.GetCurrentProcess();
            var m = new PendingRestore
            {
                SnapshotDir = snap,
                BootPath = files.Game.BootConfigPath,
                RegistryPath = files.RegistryPath,
                RegistryExisted = reg != null,
                BootSha256 = GameFiles.Sha256(boot),
                RegistrySha256 = GameFiles.Sha256(reg),
                OwnerPid = self.Id,
                OwnerStartUtc = self.StartTime.ToUniversalTime(),
                CreatedUtc = DateTime.UtcNow,
                Reason = reason,
                GameDir = files.Game.Dir,
                ServerDir = serverDir,
            };
            Save(m);
            _active = m;
            return m;
        }
    }

    public static void Save(PendingRestore m)
    {
        Directory.CreateDirectory(AppPaths.State);
        Json.WriteFileAtomic(AppPaths.PendingRestoreMarker, Json.Serialize(m));
    }

    public static void TrackClient(int pid)
    {
        lock (Lock)
        {
            if (_active == null) return;
            if (!_active.ClientPids.Contains(pid)) _active.ClientPids.Add(pid);
            Save(_active);
        }
    }

    public static void TrackServer(int pid, DateTime startUtc)
    {
        lock (Lock)
        {
            if (_active == null) return;
            _active.ServerProcesses.Add(new TrackedProcess { Pid = pid, StartUtc = startUtc });
            Save(_active);
        }
    }

    /// <summary>Kills benchmark servers this session started (and anything inside the tool's private server folder).</summary>
    public static void KillServers(PendingRestore m)
    {
        foreach (var t in m.ServerProcesses)
        {
            if (!GameProcesses.IsAlive(t.Pid, t.StartUtc)) continue;
            GameProcesses.Kill(t.Pid, TimeSpan.FromSeconds(10));
        }
        ServerProcessCleanup(AppPaths.ServerRoot);
    }

    public static byte[] SnapshotBoot(PendingRestore m) => File.ReadAllBytes(Path.Combine(m.SnapshotDir, "boot.config"));

    public static byte[]? SnapshotRegistry(PendingRestore m)
    {
        var p = Path.Combine(m.SnapshotDir, "registry.txt");
        return File.Exists(p) ? File.ReadAllBytes(p) : null;
    }

    /// <summary>
    /// Writes the snapshot back. The game must be closed (it rewrites registry.txt on exit), so clients we
    /// launched are killed first. Returns false if a client we did not launch is running.
    /// </summary>
    public static bool RestoreFiles(PendingRestore m, ConsoleUi? ui, bool killOurClients = true)
    {
        lock (Lock)
        {
            if (killOurClients)
            {
                foreach (var pid in m.ClientPids)
                    GameProcesses.Kill(pid, TimeSpan.FromSeconds(10));
            }
            var game = new GameInstall { Dir = m.GameDir };
            var running = GameProcesses.Clients(game, new[] { m.ServerDir, AppPaths.ServerRoot });
            if (running.Count > 0)
            {
                ui?.Error("SCP:SL is running. Close the game, then run 'slauto-tune restore' (registry.txt is rewritten by the game on exit).");
                return false;
            }
            var files = new GameFiles(game, m.RegistryPath);
            var boot = SnapshotBoot(m);
            if (GameFiles.Sha256(boot) != m.BootSha256)
                throw new InvalidDataException("Snapshot of boot.config is damaged; use 'slauto-tune restore' or verify game files in Steam.");
            if (File.Exists(m.BootPath)) files.WriteBoot(boot);
            var reg = SnapshotRegistry(m);
            if (m.RegistryExisted && reg != null)
            {
                files.WriteRegistry(reg);
            }
            else if (!m.RegistryExisted && File.Exists(m.RegistryPath))
            {
                // registry.txt did not exist before the session: only the game itself may have created it since.
                ui?.Info("registry.txt did not exist before this session; leaving the one the game created.");
            }
            return GameFiles.Sha256(files.ReadBoot()) == m.BootSha256
                   && (!m.RegistryExisted || GameFiles.Sha256(files.ReadRegistry()) == m.RegistrySha256);
        }
    }

    public static void Complete()
    {
        lock (Lock)
        {
            try { File.Delete(AppPaths.PendingRestoreMarker); } catch { }
            _active = null;
        }
    }

    /// <summary>Called at every start: restores files left modified by a killed session.</summary>
    public static void RecoverIfNeeded(ConsoleUi ui)
    {
        var m = ReadMarker();
        if (m == null) return;
        if (GameProcesses.IsAlive(m.OwnerPid, m.OwnerStartUtc) && m.OwnerPid != Environment.ProcessId)
        {
            ui.Warn($"Another SL Auto-Tune instance (pid {m.OwnerPid}) is running a session; its restore marker is left alone.");
            return;
        }
        ui.Warn($"A previous session ({m.Reason}, {m.CreatedUtc.ToLocalTime():g}) did not finish. Restoring boot.config and registry.txt to their pre-session state...");
        try
        {
            KillServers(m);
            if (RestoreFiles(m, ui))
            {
                ui.Ok("Restored. Files match the pre-session snapshot byte-for-byte.");
                Complete();
            }
            else
            {
                ui.Error("Restore incomplete; the marker is kept and restore will be retried next start.");
            }
        }
        catch (Exception ex)
        {
            ui.Error($"Restore failed: {ex.Message}. The marker is kept; run 'slauto-tune restore' or verify game files in Steam.");
        }
    }

    /// <summary>Stops processes running from the tool's own private server folder (never a user's server install).</summary>
    public static void ServerProcessCleanup(string serverDir)
    {
        if (string.IsNullOrEmpty(serverDir) || !Directory.Exists(serverDir)) return;
        foreach (var name in new[] { "LocalAdmin", "SCPSL" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = Platform.Native.ProcessImagePath(p.Id) ?? "";
                    if (path.StartsWith(Path.GetFullPath(serverDir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(10000);
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
    }
}
