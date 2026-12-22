using System.Diagnostics;
using System.Globalization;
using System.Text;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.UI;

namespace SLAutoTune.Server;

/// <summary>Settings the plugin reads (env vars at server start; control.txt per client join).</summary>
public sealed record ScenarioSettings
{
    public string Scenario { get; init; } = "intense";
    public int Bots { get; init; } = 20;
    public int WarmupSec { get; init; } = BenchScene.WarmupSec;
    public int MeasureSec { get; init; } = BenchScene.MeasureSec;
    /// <summary>Empty: the plugin's own HCZ station room (the MicroHID room). A room name overrides it (testing only).</summary>
    public string HczRoom { get; init; } = "";
    public int Seed { get; init; } = 1922;
    public string RunId { get; init; } = "";

    /// <summary>The seconds measured and warmed up.</summary>
    public void Deconstruct(out int measureSec, out int warmupSec) => (measureSec, warmupSec) = (MeasureSec, WarmupSec);

    public string ToControlFile() => string.Create(CultureInfo.InvariantCulture,
        $"scenario={Scenario}\nbots={Bots}\nwarmup={WarmupSec}\nmeasure={MeasureSec}\nhczroom={HczRoom}\nseed={Seed}\nrun={RunId}\n");
}

/// <summary>
/// The local SCP:SL dedicated server used as benchmark host: LocalAdmin on its own port, fixed map seed, idle
/// mode off, the bench plugin deployed only to that port's plugin folder.
/// </summary>
public sealed class ServerManager : IAsyncDisposable
{
    public const int DefaultPort = 7790;
    public const string PluginFileName = "SLAutoTuneBench.dll";
    private const string ServerFolderName = "SCP Secret Laboratory Dedicated Server";

    private readonly ConsoleUi _ui;
    private Process? _process;
    private StreamWriter? _log;
    private readonly object _logLock = new();

    public ServerManager(string serverDir, int port, ConsoleUi ui, string logDir)
    {
        ServerDir = serverDir;
        Port = port;
        _ui = ui;
        LogDir = logDir;
    }

    public string ServerDir { get; }
    public int Port { get; }
    public string LogDir { get; set; }

    /// <summary>
    /// Keeps personal details out of localadmin.log: the server prints your public IP address, the SteamID and name of
    /// the player who joins (you) and the sign-in serial. The session shares it with the game's logs, so names learned
    /// in one are hidden in the other.
    /// </summary>
    public PersonalData Privacy { get; set; } = new(Environment.UserName, Environment.MachineName);

    /// <summary>
    /// When the server last saw a client connect (its "incoming connection" and "preauthenticated" lines): a game that
    /// never got this far did not reach the server at all.
    /// </summary>
    public DateTime? LastIncomingUtc { get; private set; }
    public string LocalAdminExe => Path.Combine(ServerDir, "LocalAdmin.exe");
    public bool IsInstalled => File.Exists(LocalAdminExe) && File.Exists(Path.Combine(ServerDir, GameInstall.ExeName));
    public bool IsRunning => _process is { HasExited: false };
    public string IoDir => AppPaths.ServerIo(Port);
    public string StatusLogPath => Path.Combine(IoDir, "status.log");
    public string ControlPath => Path.Combine(IoDir, "control.txt");

    private bool HosterPolicy
    {
        get
        {
            var p = Path.Combine(ServerDir, "hoster_policy.txt");
            try { return File.Exists(p) && File.ReadAllText(p).Contains("gamedir_for_configs: true", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
    }

    public string SlAppData => HosterPolicy ? Path.Combine(ServerDir, "AppData", "SCP Secret Laboratory") : AppPaths.RoamingSl;
    public string ConfigDir => Path.Combine(SlAppData, "config", Port.ToString(CultureInfo.InvariantCulture));
    public string GameplayConfig => Path.Combine(ConfigDir, "config_gameplay.txt");
    public string PluginDir => Path.Combine(SlAppData, "LabAPI", "plugins", Port.ToString(CultureInfo.InvariantCulture));

    /// <summary>True when the server is the tool's own install (SteamCMD), which the tool installs and updates itself.</summary>
    public bool IsOwn => SamePath(ServerDir, AppPaths.ServerRoot);

    /// <summary>The LabAPI major version of the server in <paramref name="serverDir"/> (1: SCP:SL 14.x, 2: 15.0), or null if it cannot be read.</summary>
    public static int? LabApiMajorOf(string serverDir)
    {
        try
        {
            var p = Path.Combine(serverDir, "SCPSL_Data", "Managed", "LabApi.dll");
            return File.Exists(p) ? System.Reflection.AssemblyName.GetAssemblyName(p).Version?.Major : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException) { return null; }
    }

    /// <summary>The SCP:SL line of the server in <paramref name="serverDir"/> (14 or 15): from its LabAPI, else its engine build.</summary>
    public static int? LineOf(string serverDir) =>
        GameLine.FromLabApiMajor(LabApiMajorOf(serverDir)) ??
        GameLine.FromUnityVersion(Platform.GameEngine.Version(Path.Combine(serverDir, GameInstall.ExeName)));

    public int? Line => LineOf(ServerDir);

    private static bool HasServer(string dir) =>
        File.Exists(Path.Combine(dir, "LocalAdmin.exe")) && File.Exists(Path.Combine(dir, GameInstall.ExeName));

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>
    /// The dedicated server the benchmark runs on: --server-dir; else the first of the one used last, Steam's own
    /// (Library, Tools) and the tool's own SteamCMD install that is of the game's SCP:SL line, since the game only joins
    /// a server of its own version; else the tool's own install, which is then installed or put on the game's branch.
    /// </summary>
    public static string ResolveDir(string? overrideDir, ToolState state, int? gameLine)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return Path.GetFullPath(overrideDir);
        var candidates = new List<string>();
        if (state.ServerDir.Length > 0) candidates.Add(state.ServerDir);
        if (SteamServerDir() is string steam) candidates.Add(steam);
        candidates.Add(AppPaths.ServerRoot);
        foreach (var dir in candidates)
        {
            if (!HasServer(dir)) continue;
            if (GameLine.Mismatch(gameLine, LineOf(dir)) == null) return dir;
        }
        return AppPaths.ServerRoot;
    }

    /// <summary>Where Steam has the dedicated server (Library, Tools), or null.</summary>
    public static string? SteamServerDir()
    {
        try
        {
            var found = GameInstall.FindApp(GameInstall.ServerAppId, ServerFolderName);
            return found != null && HasServer(found.Value.Dir) && !SamePath(found.Value.Dir, AppPaths.ServerRoot) ? found.Value.Dir : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    // ---- install ----------------------------------------------------------------------------------

    /// <summary>
    /// Makes sure the server is there and of the game's SCP:SL line. Another folder (Steam's, --server-dir) is used as
    /// it is. The tool's own install is installed, put on the game's branch, or brought up to date after a game update,
    /// with SteamCMD. False when the benchmark cannot run (the reason is shown).
    /// </summary>
    public async Task<bool> EnsureInstalledAsync(GameInstall game, ToolState state, CancellationToken ct)
    {
        int? gameLine = game.Line;
        if (!IsOwn)
        {
            if (!IsInstalled)
            {
                _ui.Error($"No dedicated server found in {ServerDir} (LocalAdmin.exe or {GameInstall.ExeName} is missing).");
                return false;
            }
            if (GameLine.Mismatch(gameLine, Line) is string why)
            {
                _ui.Error($"The benchmark cannot use the dedicated server in {ServerDir}: {why}.");
                _ui.Note("Put that server on the game's branch (Steam: Library, Tools, SCP: Secret Laboratory Dedicated Server, Properties, Betas), " +
                         "or leave --server-dir out: the tool then sets up a server of the right version itself.");
                return false;
            }
            return true;
        }

        string branch = game.Branch;
        bool installed = IsInstalled;
        bool fits = installed && GameLine.Mismatch(gameLine, Line) == null;
        bool branchChanged = installed && state.OwnServerForGameBuild.Length > 0 && !string.Equals(state.OwnServerBranch, branch, StringComparison.OrdinalIgnoreCase);
        // A game update since the server's last update (or a server from before the tool kept track): SteamCMD checks it.
        bool behindGame = installed && game.BuildId.Length > 0 && state.OwnServerForGameBuild != game.BuildId;
        if (fits && !branchChanged && !behindGame) return true;

        string branchText = branch.Length > 0 ? $"branch '{branch}', the same as your game" : "the public branch, the same as your game";
        if (!installed || !fits)
        {
            _ui.Info(!installed
                ? "The benchmark runs on a local SCP:SL dedicated server (Steam app 996560)."
                : $"The benchmark server in {ServerDir} is SCP:SL {GameLine.Name(Line ?? GameLine.L14)} and your game {GameLine.Name(gameLine ?? GameLine.L15)}: " +
                  "the game only joins a server of its own version.");
            if (SteamServerDir() is string steam && LineOf(steam) is int steamLine && gameLine is int gl && steamLine != gl)
                _ui.Note($"Steam's dedicated server ({steam}) is SCP:SL {GameLine.Name(steamLine)}. Put it on the game's branch in Steam " +
                         "(Library, Tools, SCP: Secret Laboratory Dedicated Server, Properties, Betas) and the tool uses it instead, with nothing to download.");
            else if (SteamServerDir() == null)
                _ui.Note("Instead of a download here, you can install 'SCP: Secret Laboratory Dedicated Server' in Steam (Library, Tools) on the " +
                         "game's branch: the tool then uses Steam's copy.");
            if (!_ui.AskYesNo($"{(installed ? "Switch" : "Install")} the dedicated server in {ServerDir} to {branchText}, with Valve's SteamCMD? " +
                              "It is a large download and can take a while.", defaultYes: true))
                return false;
        }
        else
        {
            _ui.Info(branchChanged
                ? $"Your game changed branch since the benchmark server was set up: putting the server on {branchText}..."
                : "Checking the benchmark server is as up to date as your game (SteamCMD)...");
        }

        bool ok = await SteamCmd.InstallServerAsync(ServerDir, branch, () => IsInstalled, _ui, ct);
        if (IsInstalled && GameLine.Mismatch(gameLine, Line) is string after)
        {
            _ui.Error($"The dedicated server is installed, but {after}." +
                      (branch.Length > 0 ? $" The server's branch '{branch}' is not the same version as the game's branch of that name." : ""));
            _ui.Note("Install 'SCP: Secret Laboratory Dedicated Server' in Steam (Library, Tools) and choose the game's version for it there " +
                     "(Properties, Betas): the tool then uses Steam's copy.");
            return false;
        }
        if (!IsInstalled) return false;
        if (!ok)
        {
            // An update that failed: the server that is there still fits the game's line.
            _ui.Warn("The benchmark server could not be updated: going on with the one it has. If the game does not join it, update it " +
                     "again later (it is retried on the next session).");
            return true;
        }
        state.OwnServerForGameBuild = game.BuildId;
        state.OwnServerBranch = branch;
        state.Save();
        return true;
    }

    // ---- plugin & config --------------------------------------------------------------------------

    public static byte[]? EmbeddedPlugin()
    {
        using var s = typeof(ServerManager).Assembly.GetManifestResourceStream(PluginFileName);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public void DeployPlugin(byte[] dll)
    {
        Directory.CreateDirectory(PluginDir);
        var target = Path.Combine(PluginDir, PluginFileName);
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(dll)) return;
        File.WriteAllBytes(target, dll);
        _ui.Detail($"plugin deployed to {target}");
    }

    /// <summary>Creates the port's configs on first start, then sets a fixed map seed and idle mode off.</summary>
    public async Task EnsureConfiguredAsync(CancellationToken ct)
    {
        if (!File.Exists(GameplayConfig))
        {
            _ui.Info($"First start of port {Port}: creating server configs...");
            await StartProcessAsync(passive: true, ct);
            var sw = Stopwatch.StartNew();
            while (!File.Exists(GameplayConfig) && sw.Elapsed < TimeSpan.FromMinutes(5))
            {
                if (!IsRunning) throw new InvalidOperationException($"Dedicated server exited during first start. See {Path.Combine(LogDir, "localadmin.log")}.");
                await Task.Delay(1000, ct);
            }
            await Task.Delay(3000, ct);
            await StopAsync();
            if (!File.Exists(GameplayConfig))
                throw new InvalidOperationException($"Server did not create {GameplayConfig}.");
        }
        var bytes = File.ReadAllBytes(GameplayConfig);
        var (patched, changed) = ServerConfigEditor.Apply(bytes, ServerConfigEditor.BenchSettings);
        if (changed)
        {
            File.WriteAllBytes(GameplayConfig, patched);
            _ui.Detail($"config_gameplay.txt: idle_mode_enabled false, map_seed {ServerConfigEditor.BenchMapSeed}");
        }
    }

    // ---- start / stop -----------------------------------------------------------------------------

    public async Task StartAsync(ScenarioSettings settings, CancellationToken ct)
    {
        Directory.CreateDirectory(IoDir);
        if (File.Exists(StatusLogPath))
        {
            try { File.Copy(StatusLogPath, Path.Combine(IoDir, "status.prev.log"), true); File.WriteAllText(StatusLogPath, ""); } catch { }
        }
        File.WriteAllText(ControlPath, settings.ToControlFile());
        var tail = new StatusLogTail(StatusLogPath);
        await StartProcessAsync(passive: false, ct, settings);
        _ui.Info($"Waiting for the benchmark server on port {Port}...");
        var waiting = await tail.WaitForAsync(l => l.Event == "waiting", TimeSpan.FromMinutes(5), ct,
            onLine: l => { if (l.Event == "warn") _ui.Warn("plugin: " + l.Args); },
            abort: () => IsRunning ? null : "dedicated server exited");
        if (waiting == null)
        {
            string log = Path.Combine(LogDir, "localadmin.log");
            string? loader = PluginLoadProblem(log);
            throw new InvalidOperationException("The bench plugin never reported 'waiting'." +
                (loader != null ? " LabAPI said: " + loader : $" Check {log} and that LabAPI loads {PluginFileName} from {PluginDir}."));
        }
        _ui.Ok($"Benchmark server ready (port {Port}).");
    }

    /// <summary>What LabAPI's loader said about the bench plugin in the server's log (a version it refuses, a load error), or null.</summary>
    public static string? PluginLoadProblem(string logPath)
    {
        try
        {
            if (!File.Exists(logPath)) return null;
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var lines = new List<string>();
            string? line;
            int follow = 0;
            while ((line = reader.ReadLine()) != null)
            {
                // The loader's message about a plugin spans several lines: "[LOADER] ... SLAutoTuneBench ...", then e.g.
                // "It was built for an outdated major version of LabAPI", "Current LabAPI version: ...", "Required by plugin: ...".
                if (line.Contains("[LOADER]", StringComparison.Ordinal))
                    follow = line.Contains("SLAutoTuneBench", StringComparison.OrdinalIgnoreCase) ? 5 : 0;
                if (follow > 0 && line.Trim().Length > 0)
                {
                    lines.Add(line.Trim());
                    follow--;
                }
            }
            if (lines.Count == 0) return null;
            string text = string.Join(" ", lines.TakeLast(5));
            return text.Length > 400 ? text[..400] + "..." : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task StartProcessAsync(bool passive, CancellationToken ct, ScenarioSettings? s = null)
    {
        if (IsRunning) return;
        Directory.CreateDirectory(LogDir);
        var psi = new ProcessStartInfo(LocalAdminExe)
        {
            WorkingDirectory = ServerDir,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { Port.ToString(CultureInfo.InvariantCulture), "--useDefault", "--acceptEULA", "--dismissPluginManagerSecurityWarning", "--noSetCursor" })
            psi.ArgumentList.Add(a);
        foreach (var k in new[] { "SLAT_DIR", "SLAT_SCENARIO", "SLAT_BOTS", "SLAT_WARMUP", "SLAT_MEASURE", "SLAT_HCZROOM", "SLAT_SEED" })
            psi.Environment.Remove(k);
        if (!passive && s != null)
        {
            psi.Environment["SLAT_DIR"] = IoDir;
            psi.Environment["SLAT_SCENARIO"] = s.Scenario;
            psi.Environment["SLAT_BOTS"] = s.Bots.ToString(CultureInfo.InvariantCulture);
            psi.Environment["SLAT_WARMUP"] = s.WarmupSec.ToString(CultureInfo.InvariantCulture);
            psi.Environment["SLAT_MEASURE"] = s.MeasureSec.ToString(CultureInfo.InvariantCulture);
            psi.Environment["SLAT_HCZROOM"] = s.HczRoom;
            psi.Environment["SLAT_SEED"] = s.Seed.ToString(CultureInfo.InvariantCulture);
        }
        _log = new StreamWriter(new FileStream(Path.Combine(LogDir, "localadmin.log"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
        _process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start LocalAdmin.exe");
        RestoreGuard.TrackServer(_process.Id, _process.StartTime.ToUniversalTime());
        _process.OutputDataReceived += (_, e) => LogLine(e.Data);
        _process.ErrorDataReceived += (_, e) => LogLine(e.Data);
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
        await Task.Delay(500, ct);
    }

    private void LogLine(string? line)
    {
        if (line == null) return;
        if (IsIncoming(line)) LastIncomingUtc = DateTime.UtcNow;
        lock (_logLock)
        {
            try { _log?.WriteLine(Privacy.ServerLine(line)); } catch { }
        }
    }

    /// <summary>A server log line about a client connecting ("Requested challenge for incoming connection from endpoint ...").</summary>
    public static bool IsIncoming(string line)
        => line.Contains("incoming connection from endpoint", StringComparison.OrdinalIgnoreCase) ||
           line.Contains("preauthenticated from endpoint", StringComparison.OrdinalIgnoreCase);

    public async Task StopAsync()
    {
        var p = _process;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                try
                {
                    await p.StandardInput.WriteLineAsync("exit");
                    await p.StandardInput.FlushAsync();
                }
                catch { }
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                if (!p.HasExited)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    p.WaitForExit(10000);
                }
            }
        }
        finally
        {
            p.Dispose();
            _process = null;
            lock (_logLock)
            {
                try { _log?.Dispose(); } catch { }
                _log = null;
            }
        }
        // A dedicated server child can outlive LocalAdmin when killed: clean up inside the tool's own server folder.
        if (string.Equals(Path.GetFullPath(ServerDir).TrimEnd('\\'), Path.GetFullPath(AppPaths.ServerRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            RestoreGuard.ServerProcessCleanup(ServerDir);
    }

    /// <summary>Synchronous emergency stop (console closing).</summary>
    public void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); } catch { }
    }

    public void WriteControl(ScenarioSettings s)
    {
        Directory.CreateDirectory(IoDir);
        File.WriteAllText(ControlPath, s.ToControlFile());
    }

    public async ValueTask DisposeAsync() => await StopAsync();
}
