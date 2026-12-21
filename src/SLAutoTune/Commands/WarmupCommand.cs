using SLAutoTune.Bench;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.Server;

using SLAutoTune.UI;

namespace SLAutoTune.Commands;

/// <summary>
/// Vulkan shader-cache warm-up (spec section 9): one session that draws every room, role, item, effect and
/// grenade once, so NVIDIA's driver cache (GLCache) holds every pipeline. Re-run after driver or game updates.
/// </summary>
public static class WarmupCommand
{
    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        var profile = Detector.Detect(game, app.Tool, includeGame: false);
        string driver = profile.Gpu.DriverDisplay;

        if (app.Args.Has("restore-cache"))
        {
            var rec = app.Tool.Warmups.LastOrDefault(w => w.Driver == driver && w.GlCacheFolders.Count > 0);
            if (rec == null) { ui.Warn($"No GLCache backup for driver {driver}. (Backups are per driver; a driver update needs a new warm-up.)"); return 1; }
            int n = GlCache.Restore(driver, rec.GlCacheFolders);
            ui.Ok(n > 0 ? $"Restored {n} cache folder(s) for driver {driver}." : "The cache is already complete.");
            return 0;
        }
        if (app.Args.Has("backup-cache"))
        {
            var b = GlCache.Backup(DateTime.UtcNow.AddDays(-30), driver);
            ui.Ok($"Backed up {b.Folders.Count} folder(s) to {b.BackupDir}");
            var last = app.Tool.Warmups.LastOrDefault(w => w.Driver == driver);
            if (last != null) { last.GlCacheFolders = b.Folders; last.BackupDir = b.BackupDir; app.Tool.Save(); }
            return 0;
        }

        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game) || BenchSession.RefuseIf15(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;
        var files = new GameFiles(game);
        var api = files.CurrentApi() ?? GraphicsApi.DX11;
        if (!api.IsModern())
        {
            if (!ui.AskYesNo($"Your game uses {api.DisplayName()}; the warm-up matters for Vulkan. Run it on Vulkan (your settings are restored afterwards)?",
                    defaultYes: true, allowBack: true))
            {
                if (ui.InMenu) throw new BackToMenuException();
                return 2;
            }
            api = GraphicsApi.Vulkan;
        }
        if (profile.Gpu.Vendor != GpuVendor.Nvidia)
            ui.Warn("The warm-up was measured on NVIDIA's driver cache. Other drivers may or may not keep a persistent Vulkan cache.");

        // The user's boot.config as it is, only the API forced for the warm-up launch.
        var cfg = TuneConfig.Current(api);
        ui.Title($"shader warm-up {ui.G.Dot} {api.DisplayName()}", "SCPSL Auto-Tune " + App.Version);
        ui.Card("Plan", Core.Report.Tone.Info, new[]
        {
            new[] { ConsoleUi.S("What      ", ConsoleUi.Dim), ConsoleUi.S("one pass over every room, role, item and effect, so the driver caches every shader the game needs", ConsoleUi.Text) },
            new[] { ConsoleUi.S("Time      ", ConsoleUi.Dim), ConsoleUi.S("about 8 minutes; don't touch the mouse or keyboard meanwhile", ConsoleUi.Text) },
            new[] { ConsoleUi.S("When      ", ConsoleUi.Dim), ConsoleUi.S("after GPU driver or game updates (the cache is per driver and per game build)", ConsoleUi.Text) },
            new[] { ConsoleUi.S("Files     ", ConsoleUi.Dim), ConsoleUi.S("Your boot.config and registry.txt are restored afterwards", ConsoleUi.Text) },
        });
        ui.ConfirmStart("start the shader warm-up");
        app.ClosedForSession = HookCheck.BeforeSession(app, game);
        string dir = BenchSession.NewSessionDir("warmup");
        var session = new BenchSession { App = app, Game = game, Profile = profile, SessionDir = dir };
        return await session.RunAsync("warmup", async (ctx, runner, token) =>
        {
            bool ok = await runner.ShaderWarmupAsync(cfg, token);
            return ok ? 0 : 1;
        }, null, ct, new ScenarioSettings { Scenario = "warmup" });
    }
}
