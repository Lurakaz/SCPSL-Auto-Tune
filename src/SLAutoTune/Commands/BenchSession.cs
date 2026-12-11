using System.Diagnostics;
using SLAutoTune.Bench;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.Server;
using SLAutoTune.UI;

namespace SLAutoTune.Commands;

/// <summary>
/// Shared set-up and guaranteed tear-down for anything that launches the game: refuse if the client runs,
/// snapshot files + pending-restore marker, server up, Steam settled; afterwards server down and files restored
/// (also on exceptions and Ctrl+C; window close goes through the emergency path).
/// </summary>
public sealed class BenchSession
{
    public required App App { get; init; }
    public required GameInstall Game { get; init; }
    public required SystemProfile Profile { get; init; }
    public required string SessionDir { get; init; }
    public BenchContext? Context { get; private set; }

    public static GameInstall? LocateGameOrFail(App app)
    {
        var game = GameInstall.Locate(app.Args.Get("game-dir"));
        if (game == null)
        {
            app.Ui.Error("SCP: Secret Laboratory was not found. Pass --game-dir \"<...>\\steamapps\\common\\SCP Secret Laboratory\".");
            return null;
        }
        return game;
    }

    /// <summary>
    /// True (after an error message) when the game would read boot.config differently from the tool: a line without
    /// '=' hides the next line's setting, so runs would not measure what they say.
    /// </summary>
    public static bool RefuseIfMisread(App app, GameInstall game)
    {
        string? problem;
        try { problem = Core.Config.UnityBootReader.Problem(new GameFiles(game).ReadBoot()); }
        catch (IOException) { return false; }
        if (problem == null) return false;
        app.Ui.Error(problem);
        return true;
    }

    public static bool RefuseIfClientRunning(App app, GameInstall game)
    {
        var clients = GameProcesses.Clients(game, new[] { AppPaths.ServerRoot, app.Tool.ServerDir });
        if (clients.Count == 0) return false;
        app.Ui.Error($"SCP:SL is running (pid {string.Join(", ", clients.Select(c => c.Pid))}). Close the game first: its files can only be edited while it is closed.");
        return true;
    }

    /// <summary>Overlay and capture programs that hook into games (process name, display name).</summary>
    private static readonly (string Process, string Program)[] HookingPrograms =
    {
        ("obs64", "OBS Studio"),
        ("obs32", "OBS Studio"),
        ("CapFrameX", "CapFrameX"),
        ("HudSight", "HudSight"),
        ("RTSS", "RivaTuner Statistics Server"),
    };

    /// <summary>Overlay or capture programs running now that hook into the game.</summary>
    public static List<string> RunningHookPrograms()
    {
        var found = new List<string>();
        foreach (var (process, program) in HookingPrograms)
        {
            try
            {
                var procs = System.Diagnostics.Process.GetProcessesByName(process);
                if (procs.Length > 0 && !found.Contains(program)) found.Add(program);
                foreach (var p in procs) p.Dispose();
            }
            catch (InvalidOperationException) { }
        }
        return found;
    }

    /// <summary>Warns before a session when overlay or capture programs that hook into games are running.</summary>
    public static void WarnAboutHooks(ConsoleUi ui)
    {
        var running = RunningHookPrograms();
        if (running.Count == 0) return;
        ui.Warn($"Running now: {string.Join(", ", running)}. Overlay and capture programs hook into the game: they are a common cause of crashes " +
                "during runs and can add work to every frame. Close them for this session if you can (a crashed run is retried).");
    }

    /// <summary>
    /// True if a Vulkan shader warm-up ran for this GPU driver, game build and pipeline set, and the driver's cache
    /// folder still exists (a driver clean-install wipes it).
    /// </summary>
    public static bool ShaderCacheWarm(App app, SystemProfile profile, GameInstall game, string pipelineKey)
        => app.Tool.WarmFor(profile.Gpu.DriverDisplay, game.BuildId, GraphicsApi.Vulkan.Id(), pipelineKey) != null
           && (profile.Gpu.Vendor != GpuVendor.Nvidia || Directory.Exists(Bench.GlCache.Dir));

    /// <summary>Steam must be running and settled (its start-up caused 140 ms hitches).</summary>
    public static async Task EnsureSteamSettledAsync(App app, CancellationToken ct)
    {
        var steam = Process.GetProcessesByName("steam");
        if (steam.Length == 0)
        {
            var sp = GameInstall.SteamPath();
            string exe = sp != null ? Path.Combine(sp, "steam.exe") : "";
            if (File.Exists(exe))
            {
                app.Ui.Info("Starting Steam (not elevated, via Explorer)...");
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{exe}\"") { UseShellExecute = true }); } catch { }
            }
            var sw = Stopwatch.StartNew();
            while (Process.GetProcessesByName("steam").Length == 0 && sw.Elapsed < TimeSpan.FromSeconds(60))
                await Task.Delay(1000, ct);
            steam = Process.GetProcessesByName("steam");
            if (steam.Length == 0)
                throw new InvalidOperationException("Steam is not running. Start Steam, log in, then run the tool again.");
        }
        DateTime started = DateTime.MaxValue;
        foreach (var p in steam)
        {
            try { if (p.StartTime < started) started = p.StartTime; } catch { }
            p.Dispose();
        }
        if (started != DateTime.MaxValue)
        {
            var age = DateTime.Now - started;
            if (age < TimeSpan.FromSeconds(60))
            {
                var wait = TimeSpan.FromSeconds(60) - age;
                app.Ui.Info($"Steam started {age.TotalSeconds:0} s ago; waiting {wait.TotalSeconds:0} s for it to settle...");
                await Task.Delay(wait, ct);
            }
        }
    }

    public static string NewSessionDir(string kind)
    {
        string dir = Path.Combine(AppPaths.ResultsRoot, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}{(kind.Length > 0 ? "-" + kind : "")}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Runs <paramref name="body"/> with the server up and files snapshotted. <paramref name="afterRestore"/> runs
    /// after the snapshot is back in place (used to apply the winner).
    /// </summary>
    public async Task<int> RunAsync(string reason, Func<BenchContext, BenchRunner, CancellationToken, Task<int>> body,
        Func<Task>? afterRestore, CancellationToken ct, ScenarioSettings? scenario = null)
    {
        var ui = App.Ui;
        var files = new GameFiles(Game);
        string serverDir = ServerManager.ResolveDir(App.Args.Get("server-dir"), App.Tool);
        int port = App.Args.GetInt("port", ServerManager.DefaultPort);
        var server = new ServerManager(serverDir, port, ui, SessionDir);

        if (!await server.EnsureInstalledAsync(ct)) return 1;
        App.Tool.ServerDir = serverDir;
        App.Tool.Save();
        var plugin = ServerManager.EmbeddedPlugin();
        if (plugin == null)
        {
            ui.Error("This build has no embedded SLAutoTuneBench.dll plugin.");
            return 1;
        }
        await EnsureSteamSettledAsync(App, ct);
        var power = PowerState.Read();
        if (power is { OnBattery: true } or { BatterySaver: true })
            ui.Warn($"This PC runs {power.Words}: Windows lowers the CPU and GPU clocks then, so the results would not hold for play on " +
                    "mains power, and a run during which the power state changes is not counted. Plug the PC in (and turn battery saver off) " +
                    "for the session if you can.");

        files.EnsureOriginalBackup();
        var guard = RestoreGuard.Begin(files, SessionDir, reason, serverDir);
        // Game priority's background task leaves the games of this session alone: each run sets the priority it measures.
        using var priorityPause = Priority.GamePriorityService.PauseForBenchmark();
        BenchContext? ctx = null;
        int rc;
        try
        {
            var supported = UnityKeyScanner.Scan(Game, App.Tool);
            var revert = ExtraLedger.RevertMap(BootConfigDocument.Parse(RestoreGuard.SnapshotBoot(guard)), App.Tool.ExtraKeys);
            ctx = new BenchContext
            {
                ExtrasRevert = revert,
                Game = Game,
                Files = files,
                Server = server,
                Ui = ui,
                Tool = App.Tool,
                SessionDir = SessionDir,
                Guard = guard,
                SupportedKeys = supported,
                Profile = Profile,
                Scenario = scenario ?? new ScenarioSettings
                {
                    MeasureSec = App.Args.GetInt("measure", 60),
                    WarmupSec = App.Args.GetInt("warmup-seconds", 20),
                },
                GcLog = App.Args.Has("gc-log"),
                Power = power,
                JoinTimeout = TimeSpan.FromSeconds(App.Args.GetInt("join-timeout", 60)),
            };
            Context = ctx;
            App.EmergencyCleanup = ctx.EmergencyCleanup;
            server.DeployPlugin(plugin);
            await server.EnsureConfiguredAsync(ct);
            await server.StartAsync(ctx.Scenario, ct);
            ui.Warn("Don't use the mouse or keyboard while runs are in progress: the game window must stay focused.");
            rc = await body(ctx, new BenchRunner(ctx), ct);
        }
        finally
        {
            ui.Info("Stopping the benchmark server and restoring your files...");
            try { if (ctx?.CurrentClient != null) await ctx.CurrentClient.CloseAsync(TimeSpan.FromSeconds(15)); } catch { }
            try { await server.StopAsync(); } catch (Exception ex) { ui.Warn("server stop: " + ex.Message); }
            bool restored = false;
            try { restored = RestoreGuard.RestoreFiles(guard, ui); }
            catch (Exception ex) { ui.Error("Restore failed: " + ex.Message); }
            if (restored)
            {
                ui.Ok("boot.config and registry.txt are back to their pre-session bytes.");
                RestoreGuard.Complete();
            }
            else
            {
                ui.Error("Files could not be restored now; the restore marker is kept and will be retried on next start ('slauto-tune restore').");
            }
            App.EmergencyCleanup = null;
        }
        if (afterRestore != null && RestoreGuard.ReadMarker() == null)
            await afterRestore();
        return rc;
    }
}
