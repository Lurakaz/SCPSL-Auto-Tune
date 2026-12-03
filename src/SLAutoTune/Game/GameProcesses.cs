using System.Diagnostics;
using SLAutoTune.Platform;

namespace SLAutoTune.Game;

/// <summary>Finds SCPSL.exe processes and tells the client apart from dedicated-server copies by path.</summary>
public static class GameProcesses
{
    public sealed record Found(int Pid, string Path, DateTime StartTime);

    public static List<Found> All()
    {
        var list = new List<Found>();
        foreach (var p in Process.GetProcessesByName("SCPSL"))
        {
            try
            {
                string path = Native.ProcessImagePath(p.Id) ?? "";
                DateTime start = DateTime.MinValue;
                try { start = p.StartTime; } catch { }
                list.Add(new Found(p.Id, path, start));
            }
            catch { }
            finally { p.Dispose(); }
        }
        return list;
    }

    private static bool Under(string path, string dir) =>
        path.Length > 0 && dir.Length > 0 &&
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Running clients: SCPSL.exe inside the client game folder (or any SCPSL.exe outside known server folders).</summary>
    public static List<Found> Clients(GameInstall game, IEnumerable<string>? serverDirs = null)
    {
        var servers = (serverDirs ?? Array.Empty<string>()).Where(d => !string.IsNullOrEmpty(d)).ToList();
        return All().Where(p =>
        {
            if (Under(p.Path, game.Dir)) return true;
            if (p.Path.Length == 0) return false;
            return !servers.Any(s => Under(p.Path, s)) && !p.Path.Contains("Dedicated Server", StringComparison.OrdinalIgnoreCase);
        }).ToList();
    }

    public static List<Found> ServersIn(string serverDir) => All().Where(p => Under(p.Path, serverDir)).ToList();

    public static void Kill(int pid, TimeSpan wait)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
            p.WaitForExit((int)wait.TotalMilliseconds);
        }
        catch { }
    }

    public static bool IsAlive(int pid, DateTime startTime)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            return startTime == default || Math.Abs((p.StartTime.ToUniversalTime() - startTime.ToUniversalTime()).TotalSeconds) < 2;
        }
        catch
        {
            return false;
        }
    }
}
