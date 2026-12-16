using System.Text;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;

namespace SLAutoTune;

/// <summary>
/// Since 1.6 nothing personal is written into the results folder in the first place (see <see cref="PersonalData"/>:
/// the game's log is copied there without it, the benchmark server's log is filtered line by line). Folders from older
/// versions may still hold IP addresses, SteamIDs and names (1.3 and older hid nothing; 1.4 and 1.5 hid them after the
/// fact, missed IPv6 addresses and left a ".private" file). After every command, each finished session folder is gone
/// over once: personal details hidden (a build name in the copies of boot.config too), a ".private" file deleted. Which
/// folders are done is kept with the tool's own state (%LOCALAPPDATA%\SCPSLAutoTune\state), never in the results folder.
/// The snapshot of a session from before 1.6 is left alone while a restore of it is pending (that restore writes it back),
/// and its folder is gone over again once the restore is done.
/// </summary>
public static class ResultsPrivacy
{
    /// <summary>The file 1.4 and 1.5 left in each session folder: deleted.</summary>
    public const string OldMarker = ".private";
    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase) { ".log", ".txt", ".json", ".html", ".md" };

    /// <summary>
    /// The folders gone over. Since the second rule set (the servers you joined, in the copies of registry.txt) a new file,
    /// so folders gone over before are gone over once more.
    /// </summary>
    private static string DoneFile => Path.Combine(AppPaths.State, "results-checked-2.txt");
    private static string OldDoneFile => Path.Combine(AppPaths.State, "results-checked.txt");

    /// <summary>
    /// Goes over the session folders in <paramref name="roots"/> (the results folder, and those of other versions next to
    /// this one: <see cref="Commands.ReportsCommand.ResultRoots"/>). Only folders a session wrote are touched.
    /// </summary>
    public static void Sweep(IEnumerable<string> roots)
    {
        try
        {
            string? pending = null;
            try
            {
                // Since 1.6 the restore reads private copies (RestoreGuard.Begin); before, the snapshot folder itself.
                if (RestoreGuard.ReadMarker() is { } m && m.BootSnapshotPath.Length == 0 && m.SnapshotDir.Length > 0) pending = m.SnapshotDir;
            }
            catch { }
            var done = ReadDone();
            bool changed = false;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in roots)
            {
                string[] dirs;
                try
                {
                    string root = Path.GetFullPath(r).TrimEnd('\\', '/');
                    if (!seen.Add(root) || !Directory.Exists(root)) continue;
                    dirs = Directory.GetDirectories(root);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { continue; }
                foreach (var dir in dirs)
                {
                    if (!IsSessionFolder(dir) || Commands.ReportsCommand.IsActiveSession(dir)) continue;   // a session still running: its logs are being written
                    string key = Path.GetFullPath(dir).TrimEnd('\\', '/');
                    if (done.Contains(key) && !File.Exists(Path.Combine(dir, OldMarker))) continue;
                    bool holdsPending = pending != null && Path.GetFullPath(pending).StartsWith(key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        Folder(dir, pending);
                        if (!holdsPending) changed |= done.Add(key);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            if (changed) WriteDone(done);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Hides the personal details in <paramref name="dir"/>'s text files and copies of boot.config and registry.txt, and
    /// deletes a ".private" file. True when it changed something.
    /// </summary>
    public static bool Folder(string dir, string? pendingSnapshot = null)
    {
        string? skip = pendingSnapshot == null ? null : Path.GetFullPath(pendingSnapshot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => TextExtensions.Contains(Path.GetExtension(f)) || IsBootConfig(f))
            .Where(f => skip == null || !Path.GetFullPath(f).StartsWith(skip, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var privacy = new PersonalData(Environment.UserName, Environment.MachineName);
        // The names to hide: those the logs and the registry.txt snapshot name, wherever they appear.
        foreach (var f in files.Where(f => IsLog(f) || IsRegistry(f)))
            privacy.Learn(Read(f));
        bool changed = false;
        foreach (var f in files)
        {
            if (IsRegistry(f) || IsBootConfig(f))
            {
                var bytes = File.ReadAllBytes(f);
                var clean = IsRegistry(f) ? PersonalData.Registry(bytes) : PersonalData.BootConfig(bytes);
                if (!ReferenceEquals(clean, bytes) && !clean.AsSpan().SequenceEqual(bytes)) { File.WriteAllBytes(f, clean); changed = true; }
                continue;
            }
            string text = Read(f);
            string after = Path.GetFileName(f).Equals("localadmin.log", StringComparison.OrdinalIgnoreCase)
                ? string.Join('\n', text.Split('\n').Select(privacy.ServerLine))
                : IsLog(f) ? privacy.Log(text) : PersonalData.Clean(text);
            if (after != text)
            {
                File.WriteAllText(f, after, new UTF8Encoding(false));
                changed = true;
            }
        }
        string marker = Path.Combine(dir, OldMarker);
        if (File.Exists(marker))
        {
            File.Delete(marker);
            changed = true;
        }
        return changed;
    }

    private static bool IsLog(string f) => Path.GetExtension(f).Equals(".log", StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder a session or a match recording wrote (its session.json, summary.json or report.txt).</summary>
    private static bool IsSessionFolder(string dir)
        => File.Exists(Path.Combine(dir, "session.json")) || File.Exists(Path.Combine(dir, "summary.json")) || File.Exists(Path.Combine(dir, "report.txt"));

    private static bool IsRegistry(string f) => Path.GetFileName(f).Equals("registry.txt", StringComparison.OrdinalIgnoreCase);

    private static bool IsBootConfig(string f) => Path.GetFileName(f).Equals("boot.config", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> ReadDone()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(DoneFile))
                foreach (var l in File.ReadAllLines(DoneFile))
                    if (l.Trim().Length > 0) set.Add(l.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return set;
    }

    private static void WriteDone(HashSet<string> done)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.State);
            // Folders that are gone (deleted from Reports) are forgotten.
            Json.WriteFileAtomic(DoneFile, string.Join('\n', done.Where(Directory.Exists).OrderBy(d => d, StringComparer.OrdinalIgnoreCase)) + "\n");
            if (File.Exists(OldDoneFile)) File.Delete(OldDoneFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Read(string f)
    {
        using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return r.ReadToEnd();
    }
}
