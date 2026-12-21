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

    /// <summary>The game's engine build, "6000.4.11f1 (...)" (UnityPlayer.dll), or null.</summary>
    public string? UnityVersion => Platform.GameEngine.Version(ExePath);

    /// <summary>The SCP:SL line of this game (14: 14.x, 15: 15.0 and later), from its engine build; null if unknown.</summary>
    public int? Line => Core.Util.GameLine.FromUnityVersion(UnityVersion);

    /// <summary>
    /// The Steam branch the game is on ("" = the public one, also for a folder outside Steam), from its app manifest:
    /// the dedicated server is installed from the branch of the same name.
    /// </summary>
    public string Branch
    {
        get
        {
            try
            {
                if (LibraryDir.Length == 0) return "";
                var acf = Path.Combine(LibraryDir, "steamapps", $"appmanifest_{AppId}.acf");
                if (!File.Exists(acf)) return "";
                var root = Vdf.Parse(File.ReadAllText(acf));
                string key = (root.Get("AppState", "UserConfig", "BetaKey") ?? root.Get("AppState", "MountedConfig", "BetaKey") ?? "").Trim();
                return key.Equals("public", StringComparison.OrdinalIgnoreCase) ? "" : key;
            }
            catch (Exception) { return ""; }
        }
    }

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

    /// <summary>
    /// The game in <paramref name="overrideDir"/> (--game-dir, or the folder chosen in the menu), else where Steam has it;
    /// null when it is not there.
    /// </summary>
    public static GameInstall? Locate(string? overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            string? dir = FullDir(overrideDir);
            if (dir == null) return null;
            var (build, library) = ManifestFor(dir);
            var g = new GameInstall { Dir = dir, BuildId = build, LibraryDir = library };
            return g.IsValid ? g : null;
        }
        var found = FindApp(AppId, "SCP Secret Laboratory");
        if (found == null) return null;
        var gi = new GameInstall { Dir = found.Value.Dir, BuildId = found.Value.BuildId, LibraryDir = found.Value.Library };
        return gi.IsValid ? gi : null;
    }

    /// <summary>The folder Steam has SCP:SL in (ignores a chosen folder), or null.</summary>
    public static string? SteamDir()
    {
        try { return FindApp(AppId, "SCP Secret Laboratory")?.Dir; }
        catch (Exception) { return null; }
    }

    /// <summary>The full path of the folder <paramref name="input"/> names (see <see cref="GamePaths.Clean"/>), or null.</summary>
    public static string? FullDir(string? input)
    {
        string? dir = GamePaths.Clean(Environment.ExpandEnvironmentVariables(input ?? ""));
        if (dir == null) return null;
        try { return Path.GetFullPath(dir); }
        catch (Exception) { return null; }
    }

    /// <summary>Why <paramref name="dir"/> is not an SCP:SL client folder, or null when it is one.</summary>
    public static string? Problem(string dir)
    {
        if (!Directory.Exists(dir)) return "there is no such folder";
        if (!File.Exists(Path.Combine(dir, ExeName)))
            return File.Exists(Path.Combine(dir, "SCPSL.x86_64")) || File.Exists(Path.Combine(dir, "LocalAdmin.exe"))
                ? "that is the dedicated server, not the game"
                : $"{ExeName} is not in that folder";
        if (!File.Exists(Path.Combine(dir, "SCPSL_Data", "boot.config")))
            return "SCPSL_Data\\boot.config is missing (start the game once, or verify its files in Steam)";
        return null;
    }

    /// <summary>
    /// The Steam build id and library of a game folder inside a Steam library (steamapps\common\&lt;folder&gt;), read from
    /// its app manifest; empty when the folder is elsewhere (a copy) or the manifest is about another folder.
    /// </summary>
    private static (string Build, string Library) ManifestFor(string dir)
    {
        try
        {
            string? common = Path.GetDirectoryName(dir);
            string? steamapps = common == null ? null : Path.GetDirectoryName(common);
            if (steamapps == null || !string.Equals(Path.GetFileName(common), "common", StringComparison.OrdinalIgnoreCase)) return ("", "");
            var acf = Path.Combine(steamapps, $"appmanifest_{AppId}.acf");
            if (!File.Exists(acf)) return ("", "");
            var root = Vdf.Parse(File.ReadAllText(acf));
            if (root.Get("AppState", "installdir") is string installed && !string.Equals(installed, Path.GetFileName(dir), StringComparison.OrdinalIgnoreCase))
                return ("", "");
            return (root.Get("AppState", "buildid") ?? "", Path.GetDirectoryName(steamapps) ?? "");
        }
        catch (Exception) { return ("", ""); }
    }
}
