using System.Diagnostics;

namespace SLAutoTune.Platform;

/// <summary>The game's engine build: UnityPlayer.dll's version next to SCPSL.exe.</summary>
public static class GameEngine
{
    /// <summary>"6000.0.43f1 (97272b72f107)" (its version as the file states it), or null when it cannot be read.</summary>
    public static string? Version(string gameExe)
    {
        try
        {
            string dir = Path.GetDirectoryName(gameExe) ?? "";
            if (dir.Length == 0) return null;
            string dll = Path.Combine(dir, "UnityPlayer.dll");
            if (!File.Exists(dll)) return null;
            var v = FileVersionInfo.GetVersionInfo(dll);
            string s = (!string.IsNullOrWhiteSpace(v.ProductVersion) ? v.ProductVersion
                       : !string.IsNullOrWhiteSpace(v.FileVersion) ? v.FileVersion
                       : "size " + new FileInfo(dll).Length).Trim();
            s = new string(s.Where(c => !char.IsControl(c)).ToArray());
            return s.Length > 100 ? s[..100] : s;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
