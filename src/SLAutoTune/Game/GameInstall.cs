using Microsoft.Win32;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Game;

/// <summary>Location of the SCP:SL client (Steam app 700330) and its files.</summary>
public sealed class GameInstall
{
    public const int AppId = 700330;
    public const int ServerAppId = 996560;
    public const string ExeName = "SCPSL.exe";

    public string Dir { get; init; } = "";
    public string ExePath => Path.Combine(Dir, ExeName);
    public string DataDir => Path.Combine(Dir, "SCPSL_Data");
    public string BootConfigPath => Path.Combine(DataDir, "boot.config");
    public string UnityPlayerPath => Path.Combine(Dir, "UnityPlayer.dll");
    public string BuildId { get; init; } = "";
    public string LibraryDir { get; init; } = "";

    public bool IsValid => File.Exists(ExePath) && File.Exists(BootConfigPath);

    public static string? SteamPath()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (k?.GetValue("SteamPath") is string p && p.Length > 0)
                return Path.GetFullPath(p.Replace('/', '\\'));
        }
        catch { }
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
            if (k?.GetValue("InstallPath") is string p && p.Length > 0) return p;
        }
        catch { }
        return null;
    }

    public static List<string> SteamLibraries()
    {
        var result = new List<string>();
        var steam = SteamPath();
        if (steam == null) return result;
        result.Add(steam);
        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            try
            {
                foreach (var p in Vdf.LibraryPaths(Vdf.Parse(File.ReadAllText(vdf))))
                {
                    string full = Path.GetFullPath(p);
                    if (!result.Any(r => string.Equals(r.TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                        result.Add(full);
                }
            }
            catch { }
        }
        return result;
    }

    /// <summary>Install dir of a Steam app (via appmanifest_*.acf), or null.</summary>
    public static (string Dir, string BuildId, string Library)? FindApp(int appId, string defaultFolder)
    {
        foreach (var lib in SteamLibraries())
        {
            var acf = Path.Combine(lib, "steamapps", $"appmanifest_{appId}.acf");
            string folder = defaultFolder, build = "";
            if (File.Exists(acf))
            {
                try
                {
                    var root = Vdf.Parse(File.ReadAllText(acf));
                    folder = root.Get("AppState", "installdir") ?? defaultFolder;
                    build = root.Get("AppState", "buildid") ?? "";
                }
                catch { }
                var dir = Path.Combine(lib, "steamapps", "common", folder);
                if (Directory.Exists(dir)) return (dir, build, lib);
            }
        }
        foreach (var lib in SteamLibraries())
        {
            var dir = Path.Combine(lib, "steamapps", "common", defaultFolder);
            if (Directory.Exists(dir)) return (dir, "", lib);
        }
        return null;
    }

    public static GameInstall? Locate(string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            var g = new GameInstall { Dir = Path.GetFullPath(overrideDir) };
            return g.IsValid ? g : null;
        }
        var found = FindApp(AppId, "SCP Secret Laboratory");
        if (found == null) return null;
        var gi = new GameInstall { Dir = found.Value.Dir, BuildId = found.Value.BuildId, LibraryDir = found.Value.Library };
        return gi.IsValid ? gi : null;
    }
}
