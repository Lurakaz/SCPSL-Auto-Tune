namespace SLAutoTune;

/// <summary>Where the tool keeps its own files. Nothing here is ever inside the game folder.</summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SLAutoTune");

    public static string Backups => Path.Combine(Root, "backups");
    public static string OriginalBackup => Path.Combine(Backups, "original");
    public static string State => Path.Combine(Root, "state");
    public static string PendingRestoreMarker => Path.Combine(State, "pending-restore.json");
    public static string ActiveSessionFile => Path.Combine(State, "active-session.txt");
    public static string ToolStateFile => Path.Combine(State, "tool-state.json");
    public static string ServerRoot => Path.Combine(Root, "server");
    public static string SteamCmdDir => Path.Combine(Root, "steamcmd");
    public static string ServerIo(int port) => Path.Combine(Root, "io", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static string GlCacheBackups => Path.Combine(Root, "glcache");
    public static string WindowsModule => Path.Combine(Root, "windows");

    public static string RoamingSl => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SCP Secret Laboratory");

    public static string RegistryTxt => Path.Combine(RoamingSl, "registry.txt");

    public static string PlayerLogDefault => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Northwood", "SCPSL", "Player.log");

    /// <summary>results\ next to the exe if writable, else under %LOCALAPPDATA%\SLAutoTune.</summary>
    public static string ResultsRoot
    {
        get
        {
            if (_results != null) return _results;
            string exeDir = AppContext.BaseDirectory;
            string candidate = Path.Combine(exeDir, "results");
            try
            {
                Directory.CreateDirectory(candidate);
                string probe = Path.Combine(candidate, ".write-test");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                _results = candidate;
            }
            catch
            {
                _results = Path.Combine(Root, "results");
                Directory.CreateDirectory(_results);
            }
            return _results;
        }
        set => _results = value;
    }

    private static string? _results;

    public static void EnsureBase()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Backups);
        Directory.CreateDirectory(State);
    }
}
