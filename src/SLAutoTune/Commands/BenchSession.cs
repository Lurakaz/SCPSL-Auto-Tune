using System.Diagnostics;
using SLAutoTune.Bench;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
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
        var game = app.LocateGame();
        if (game != null) return game;
        string where = app.GameDirOverride is { } dir ? $" in {dir}" : "";
        // From the menu: choose the folder now, then go on.
        if (app.Ui.InMenu && !Console.IsInputRedirected)
        {
            app.Ui.Warn($"SCP: Secret Laboratory was not found{where}.");
            if (app.Ui.AskYesNo("Choose the game's folder now?", defaultYes: true, allowBack: true))
            {
                GameFolderCommand.Run(app);
                game = app.LocateGame();
                if (game != null) return game;
            }
            app.Ui.Error("The game folder is not set: choose it with G in the menu.");
            return null;
        }
        app.Ui.Error($"SCP: Secret Laboratory was not found{where}. Set its folder with G in the menu, or 'scpsl-auto-tune gamedir <folder>'.");
        return null;
    }

    /// <summary>
    /// SCP:SL 15.0 (the public beta) is not supported yet: its LabAPI 2 refuses the benchmark plugin. True, with the way
    /// back to 14.x, when the game is on it (read from its engine build, Unity 6000.4).
    /// </summary>
    public static bool RefuseIf15(App app, GameInstall game)
    {
        if (game.Line != GameLine.L15) return false;
        app.Ui.Error("Your game is on SCP:SL 15.0 (the public beta), which the benchmark does not support yet.");
        app.Ui.Note("To tune or test, put the game back on the public branch: in Steam, right-click SCP: Secret Laboratory, Properties, Betas: None.");
        return true;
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

    /// <summary>
    /// True (after saying why) when the tool runs as another Windows user than the one signed in, and the user does not
    /// go on: Windows asked for an administrator's password because the signed-in account is not one (seen in a user's
    /// tune: the tool and the game ran as the PC's other account). The game the tool starts then runs as that other user
    /// too, with that account's game settings (resolution, quality, FPS limit), and the graphics API it sets goes to that
    /// account, not to the one you play on: the results would not be yours. --other-account goes on without asking.
    /// </summary>
    public static bool RefuseIfOtherAccount(App app)
    {
        if (app.Args.Has("other-account")) return false;
        string? signedIn = Native.SessionUser();
        if (signedIn == null) return false;
        string Name(string u) => u[(u.LastIndexOf('\\') + 1)..];
        string me = Environment.UserName;
        if (string.Equals(Name(signedIn), me, StringComparison.OrdinalIgnoreCase)) return false;
        var ui = app.Ui;
        ui.Warn($"SCPSL Auto-Tune runs as the Windows user '{me}', but '{Name(signedIn)}' is signed in (Windows asked for another account's password " +
                $"to run it as an administrator). The game it starts would run as '{me}' too, with that account's game settings (resolution, quality, " +
                $"FPS limit), and the graphics API it picks would be set for '{me}' only: the results would not be how you play.");
        ui.Wrapped("  ", $"To tune the game you play: sign in to Windows with an administrator account you play on, or give '{Name(signedIn)}' " +
                         "administrator rights for the tune (Settings > Accounts > Other users), then start SCPSL Auto-Tune again.", ConsoleUi.Dim);
        return !ui.AskYesNo($"Go on anyway (only if you play SCP:SL as '{me}' too)?", defaultYes: false, ignoreAssumeYes: true);
    }

    public static bool RefuseIfClientRunning(App app, GameInstall game)
    {
        // SLPerf Bench (a separate tool that measures server plugins) launches the game too: never both at once.
        if (OtherBenchToolRunning())
        {
            app.Ui.Error("SLPerf Bench is running a test (it starts the game too). Let it finish or stop it first.");
            return true;
        }
        var clients = GameProcesses.Clients(game, new[] { AppPaths.ServerRoot, app.Tool.ServerDir });
        if (clients.Count == 0) return false;
        app.Ui.Error($"SCP:SL is running (pid {string.Join(", ", clients.Select(c => c.Pid))}). Close the game first: its files can only be edited while it is closed.");
        return true;
    }

    /// <summary>SLPerf Bench holds this mutex while it runs (see AppPaths.OtherToolMutex).</summary>
    public static bool OtherBenchToolRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(AppPaths.OtherToolMutex, out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }   // it exists, owned by another account
        catch (Exception) { return false; }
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

    /// <summary>
    /// Deletes game logs a run left in <see cref="AppPaths.ClientLogs"/> (the tool was closed mid-run): each run's copy
    /// without personal details is in its results folder.
    /// </summary>
    public static void ClearClientLogs()
    {
        try
        {
            if (!Directory.Exists(AppPaths.ClientLogs)) return;
            foreach (var f in Directory.EnumerateFiles(AppPaths.ClientLogs, "*.log"))
            {
                try { File.Delete(f); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// How long a run warms up and measures: the scene's own (<see cref="BenchScene"/>) unless --warmup-seconds or --measure
    /// says otherwise; a resumed tune keeps what it started with, so all its runs measure the same.
    /// </summary>
    public static ScenarioSettings ScenarioFor(Args a, Core.Search.TuneState? resumed = null) => new()
    {
        MeasureSec = resumed is { MeasureSec: > 0 } ? resumed.MeasureSec : Math.Clamp(a.GetInt("measure", BenchScene.MeasureSec), 5, 600),
        WarmupSec = resumed is { MeasureSec: > 0 } ? resumed.WarmupSec : Math.Clamp(a.GetInt("warmup-seconds", BenchScene.WarmupSec), 0, 600),
    };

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
        if (RefuseIf15(App, Game)) return 1;
        var files = new GameFiles(Game);
        string serverDir = ServerManager.ResolveDir(App.Args.Get("server-dir"), App.Tool, Game.Line);
        int port = App.Args.GetInt("port", ServerManager.DefaultPort);
        var server = new ServerManager(serverDir, port, ui, SessionDir);
        // One filter for the server's log and the game's: a name the one prints is hidden in the other too, and the
        // in-game nickname (registry.txt) from the start.
        var privacy = new PersonalData(Environment.UserName, Environment.MachineName);
        try { privacy.LearnName(PersonalData.RegistryNicknameOf(files.ReadRegistry())); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        server.Privacy = privacy;
        ClearClientLogs();

        if (!await server.EnsureInstalledAsync(Game, App.Tool, ct)) return 1;
        if (server.Line == GameLine.L15)
        {
            // --server-dir on a 15.0 server: its LabAPI 2 refuses the plugin.
            ui.Error($"The dedicated server in {serverDir} is SCP:SL 15.0, which the benchmark does not support yet. Use a 14.x server " +
                     "(Steam: Properties, Betas: None), or leave --server-dir out.");
            return 1;
        }
        App.Tool.ServerDir = serverDir;
        App.Tool.Save();
        var plugin = ServerManager.EmbeddedPlugin();
        if (plugin == null)
        {
            ui.Error("This build has no embedded SLAutoTuneBench.dll plugin.");
            return 1;
        }
        await EnsureSteamSettledAsync(App, ct);
        var started = Stopwatch.StartNew();
        // The state the session starts in: a run during which it changes is not counted (the ready check said if it is battery).
        var power = PowerState.Read();

        // Game priority's background task leaves the games of this session alone (each run sets the priority it measures)
        // and boot.config too (Keep boot.config): paused before the files are snapshotted.
        using var priorityPause = Priority.GamePriorityService.PauseForBenchmark();
        files.EnsureOriginalBackup();
        var guard = RestoreGuard.Begin(files, SessionDir, reason, serverDir);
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
                Privacy = privacy,
                Scenario = scenario ?? ScenarioFor(App.Args),
                GcLog = App.Args.Has("gc-log"),
                IgnoreCap = App.Args.Has("ignore-cap"),
                Power = power,
                JoinTimeout = TimeSpan.FromSeconds(App.Args.GetInt("join-timeout", 60)),
            };
            Context = ctx;
            ctx.CloseHooks = hooks => HookCheck.AfterFailure(App, hooks);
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
                ui.Error("Files could not be restored now; the restore marker is kept and will be retried on next start ('scpsl-auto-tune restore').");
            }
            App.EmergencyCleanup = null;
            if (App.ClosedForSession.Count > 0)
            {
                ui.Info($"Closed for this session: {string.Join(", ", App.ClosedForSession)}. Start them again when you need them.");
                App.ClosedForSession = new List<string>();
            }
            if (App.DriverLimitOff is string limit)
            {
                ui.Info($"You turned this off in NVIDIA's driver for the session: {limit}. Turn it on again if you want it when you play.");
                App.DriverLimitOff = null;
            }
            // Done (or stopped by itself) after a while alone: whoever left the PC to it can come back.
            if (started.Elapsed > TimeSpan.FromMinutes(2) && !ct.IsCancellationRequested) ui.Attention();
        }
        if (afterRestore != null && RestoreGuard.ReadMarker() == null)
            await afterRestore();
        return rc;
    }
}
