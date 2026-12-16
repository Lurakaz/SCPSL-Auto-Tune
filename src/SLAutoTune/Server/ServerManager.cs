using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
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
    public int WarmupSec { get; init; } = 20;
    public int MeasureSec { get; init; } = 60;
    /// <summary>Empty: the plugin's own HCZ station room (the MicroHID room). A room name overrides it (testing only).</summary>
    public string HczRoom { get; init; } = "";
    public int Seed { get; init; } = 1922;
    public string RunId { get; init; } = "";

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
    private const string SteamCmdUrl = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip";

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

    /// <summary>--server-dir, then a Steam-installed dedicated server, then the tool's own SteamCMD install.</summary>
    public static string ResolveDir(string? overrideDir, ToolState state)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir)) return Path.GetFullPath(overrideDir);
        if (state.ServerDir.Length > 0 && File.Exists(Path.Combine(state.ServerDir, "LocalAdmin.exe"))) return state.ServerDir;
        var steam = GameInstall.FindApp(GameInstall.ServerAppId, "SCP Secret Laboratory Dedicated Server");
        if (steam != null && File.Exists(Path.Combine(steam.Value.Dir, "LocalAdmin.exe"))) return steam.Value.Dir;
        return AppPaths.ServerRoot;
    }

    // ---- install ----------------------------------------------------------------------------------

    public async Task<bool> EnsureInstalledAsync(CancellationToken ct)
    {
        if (IsInstalled) return true;
        if (!string.Equals(Path.GetFullPath(ServerDir).TrimEnd('\\'), Path.GetFullPath(AppPaths.ServerRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            _ui.Error($"No dedicated server found in {ServerDir} (LocalAdmin.exe missing).");
            return false;
        }
        _ui.Info("The benchmark runs on a local SCP:SL dedicated server (Steam app 996560).");
        if (!_ui.AskYesNo($"Download SteamCMD from Valve and install the dedicated server into {ServerDir}? (about 1-2 GB)", defaultYes: true))
            return false;

        string steamcmd = Path.Combine(AppPaths.SteamCmdDir, "steamcmd.exe");
        if (!File.Exists(steamcmd))
        {
            Directory.CreateDirectory(AppPaths.SteamCmdDir);
            _ui.Info($"Downloading {SteamCmdUrl} ...");
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                var zipPath = Path.Combine(AppPaths.SteamCmdDir, "steamcmd.zip");
                await using (var s = await http.GetStreamAsync(SteamCmdUrl, ct))
                await using (var f = File.Create(zipPath))
                    await s.CopyToAsync(f, ct);
                ZipFile.ExtractToDirectory(zipPath, AppPaths.SteamCmdDir, overwriteFiles: true);
                File.Delete(zipPath);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                _ui.Error($"Could not download SteamCMD ({ex.Message}). Check the internet connection, or install 'SCP: Secret Laboratory " +
                          "Dedicated Server' from Steam (Library -> Tools) and pass --server-dir.");
                return false;
            }
        }
        Directory.CreateDirectory(ServerDir);
        for (int attempt = 1; attempt <= 3 && !IsInstalled; attempt++)
        {
            _ui.Info($"SteamCMD: installing app 996560 (attempt {attempt}) - this can take several minutes...");
            var psi = new ProcessStartInfo(steamcmd)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppPaths.SteamCmdDir,
            };
            foreach (var a in new[] { "+force_install_dir", ServerDir, "+login", "anonymous", "+app_update", "996560", "validate", "+quit" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var reader = Task.Run(async () =>
            {
                string? line;
                while ((line = await p.StandardOutput.ReadLineAsync(ct)) != null)
                {
                    if (line.Contains("Update state", StringComparison.OrdinalIgnoreCase) || line.Contains("Success", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Error", StringComparison.OrdinalIgnoreCase))
                        _ui.Detail("steamcmd: " + line.Trim());
                }
            }, ct);
            await p.WaitForExitAsync(ct);
            await reader;
            _ui.Detail($"steamcmd exit code {p.ExitCode}");
        }
        if (!IsInstalled) _ui.Error("Dedicated server install failed. Install 'SCP: Secret Laboratory Dedicated Server' from Steam (Library -> Tools) and pass --server-dir.");
        return IsInstalled;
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
            throw new InvalidOperationException($"The bench plugin never reported 'waiting'. Check {Path.Combine(LogDir, "localadmin.log")} and that LabAPI loads {PluginFileName} from {PluginDir}.");
        _ui.Ok($"Benchmark server ready (port {Port}).");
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
