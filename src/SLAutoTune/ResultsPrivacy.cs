using System.Text;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;

namespace SLAutoTune;

/// <summary>
/// Keeps personal details out of the results folder (see <see cref="Redactor"/>): after every command, each session
/// folder with files newer than its ".private" marker is gone over once. The snapshot of your files is left alone
/// while a restore of it is pending.
/// </summary>
public static class ResultsPrivacy
{
    private const string Marker = ".private";
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase) { ".log", ".txt", ".json", ".html", ".csv", ".md" };

    public static void Sweep()
    {
        try
        {
            string root = AppPaths.ResultsRoot;
            if (!Directory.Exists(root)) return;
            string? pending = null;
            try { pending = RestoreGuard.ReadMarker()?.SnapshotDir; } catch { }
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (Commands.ReportsCommand.IsActiveSession(dir)) continue;   // a session still running (its logs are being written)
                try { Folder(dir, pending); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Goes over <paramref name="dir"/> when something in it changed since the last time. True when it did.</summary>
    public static bool Folder(string dir, string? pendingSnapshot = null)
    {
        string marker = Path.Combine(dir, Marker);
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != Marker && (TextExtensions.Contains(Path.GetExtension(f))))
            .Where(f => pendingSnapshot == null || !f.StartsWith(Path.GetFullPath(pendingSnapshot), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (File.Exists(marker))
        {
            var since = File.GetLastWriteTimeUtc(marker);
            if (files.All(f => File.GetLastWriteTimeUtc(f) <= since)) return false;
        }
        // The names to hide: those the logs and the registry.txt snapshot name.
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files.Where(IsLogOrRegistry))
            names.UnionWith(Redactor.Names(Read(f)));
        string user = Environment.UserName, pc = Environment.MachineName;
        foreach (var f in files)
        {
            string text = Read(f);
            bool log = IsLogOrRegistry(f);
            bool allIps = Path.GetFileName(f).Equals("localadmin.log", StringComparison.OrdinalIgnoreCase);
            string after = Redactor.Redact(text, log ? names : null, allIps, user, pc);
            if (after != text) File.WriteAllText(f, after, new UTF8Encoding(false));
        }
        File.WriteAllText(marker, "Personal details (IP addresses, SteamIDs, names, the Windows user and PC name) are hidden in this folder's files.\n");
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
        return true;
    }

    private static bool IsLogOrRegistry(string f)
        => Path.GetExtension(f).Equals(".log", StringComparison.OrdinalIgnoreCase) ||
           Path.GetFileName(f).Equals("registry.txt", StringComparison.OrdinalIgnoreCase);

    private static string Read(string f)
    {
        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }
}
