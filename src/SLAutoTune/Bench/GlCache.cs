namespace SLAutoTune.Bench;

/// <summary>
/// NVIDIA's driver shader cache (%LOCALAPPDATA%\NVIDIA\GLCache) survives game restarts and is what removes
/// Vulkan's first-draw stutters. It is wiped by every driver update and by cleanup tools. After a warm-up the
/// folders written during it are copied to a per-driver backup, and can be put back for the same driver.
/// </summary>
public static class GlCache
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVIDIA", "GLCache");

    public sealed record BackupResult(string BackupDir, List<string> Folders);

    private static string SafeDriver(string driver) => string.Concat(driver.Select(c => char.IsLetterOrDigit(c) || c == '.' ? c : '_'));

    public static BackupResult Backup(DateTime sinceUtc, string driver)
    {
        var target = Path.Combine(AppPaths.GlCacheBackups, SafeDriver(driver));
        var folders = new List<string>();
        if (!Directory.Exists(Dir)) return new BackupResult(target, folders);
        foreach (var top in Directory.GetDirectories(Dir))
        {
            foreach (var sub in Directory.GetDirectories(top).Prepend(top))
            {
                bool touched = Directory.EnumerateFiles(sub).Any(f => File.GetLastWriteTimeUtc(f) >= sinceUtc.AddMinutes(-1));
                if (!touched) continue;
                string rel = Path.GetRelativePath(Dir, sub);
                CopyDir(sub, Path.Combine(target, rel));
                folders.Add(rel);
            }
        }
        return new BackupResult(target, folders.Distinct().ToList());
    }

    /// <summary>Copies backed-up cache folders back if they are missing or smaller (same driver only).</summary>
    public static int Restore(string driver, IEnumerable<string> folders)
    {
        var source = Path.Combine(AppPaths.GlCacheBackups, SafeDriver(driver));
        int restored = 0;
        foreach (var rel in folders)
        {
            var from = Path.Combine(source, rel);
            var to = Path.Combine(Dir, rel);
            if (!Directory.Exists(from)) continue;
            long have = Directory.Exists(to) ? Directory.EnumerateFiles(to).Sum(f => new FileInfo(f).Length) : 0;
            long backup = Directory.EnumerateFiles(from).Sum(f => new FileInfo(f).Length);
            if (have >= backup) continue;
            CopyDir(from, to);
            restored++;
        }
        return restored;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from))
            File.Copy(f, Path.Combine(to, Path.GetFileName(f)), overwrite: true);
    }
}
