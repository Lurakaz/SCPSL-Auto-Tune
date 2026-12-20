namespace SLAutoTune;

/// <summary>Where the tool keeps its own files. Nothing here is ever inside the game folder.</summary>
public static class AppPaths
{
    /// <summary>The folder's name; before 1.6 it was <see cref="LegacyFolder"/>.</summary>
    public const string Folder = "SCPSLAutoTune";
    public const string LegacyFolder = "SLAutoTune";

    /// <summary>
    /// %LOCALAPPDATA%\SCPSLAutoTune. Versions before 1.6 (SL Auto-Tune) used %LOCALAPPDATA%\SLAutoTune: the first time,
    /// that folder (the dedicated server, the backups, your original boot.config) is moved here, unless another
    /// instance runs or a file in it is in use; then it is used where it is, and moved another time.
    /// </summary>
    public static string Root { get; } = ResolveRoot();

    private static string ResolveRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string root = Path.Combine(local, Folder);
        string legacy = Path.Combine(local, LegacyFolder);
        try
        {
            if (!Directory.Exists(root) && Directory.Exists(legacy))
            {
                // Not while another instance (of any version: they share this mutex) may be using it.
                using var instance = new Mutex(false, InstanceMutex);
                bool free;
                try { free = instance.WaitOne(0); } catch (AbandonedMutexException) { free = true; }
                if (free)
                {
                    try
                    {
                        Directory.Move(legacy, root);
                        PointStateAt(root, legacy);
                    }
                    finally { instance.ReleaseMutex(); }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return Directory.Exists(root) || !Directory.Exists(legacy) ? root : legacy;
    }

    /// <summary>
    /// The state files that name paths inside the folder (a pending restore, the session running, the sessions so far)
    /// changed from <paramref name="legacy"/> to <paramref name="root"/>, as written and as JSON writes them.
    /// </summary>
    private static void PointStateAt(string root, string legacy)
    {
        foreach (var name in new[] { "pending-restore.json", "active-session.txt", "tool-state.json" })
        {
            string f = Path.Combine(root, "state", name);
            try
            {
                if (!File.Exists(f)) continue;
                string text = File.ReadAllText(f);
                string moved = text.Replace(legacy + "\\", root + "\\", StringComparison.OrdinalIgnoreCase)
                                   .Replace(legacy.Replace("\\", "\\\\") + "\\\\", root.Replace("\\", "\\\\") + "\\\\", StringComparison.OrdinalIgnoreCase);
                if (text.TrimEnd('\r', '\n').EndsWith(legacy, StringComparison.OrdinalIgnoreCase))
                    moved = moved.TrimEnd('\r', '\n')[..^legacy.Length] + root;
                if (moved != text) File.WriteAllText(f, moved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// One instance at a time, across versions: the name stays the one versions before 1.6 used, so an older version
    /// and this one never run sessions at the same time.
    /// </summary>
    public const string InstanceMutex = @"Global\SLAutoTune-Instance";
    /// <summary>SLPerf Bench's instance mutex: the two tools never launch the game at the same time.</summary>
    public const string OtherToolMutex = @"Global\SLPerfBench-Instance";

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
    /// <summary>registry.txt as it was before a session, for its restore (it holds your in-game nickname, so not in the results folder).</summary>
    public static string Snapshots => Path.Combine(Root, "snapshots");
    /// <summary>
    /// Where the game writes its log during a run: the log names your Steam account, so only a copy without personal
    /// details goes into the run's results folder.
    /// </summary>
    public static string ClientLogs => Path.Combine(Root, "client");
    public static string WindowsModule => Path.Combine(Root, "windows");

    public static string RoamingSl => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SCP Secret Laboratory");

    public static string RegistryTxt => Path.Combine(RoamingSl, "registry.txt");

    public static string PlayerLogDefault => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow", "Northwood", "SCPSL", "Player.log");

    /// <summary>results\ next to the exe if writable, else under %LOCALAPPDATA%\SCPSLAutoTune.</summary>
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
