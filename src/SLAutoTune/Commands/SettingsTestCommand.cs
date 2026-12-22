using System.Diagnostics;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// settingstest: what in-game video settings cost in FPS on this PC. The game starts so you change, in its own
/// settings menu, the settings you want to measure; the tool then runs the benchmark with your settings from before
/// (A) and the changed ones (B) in turns (A B A B A) and shows the difference. Only values the game itself wrote are
/// used, so nothing about a setting's values has to be guessed. Your files are restored after the test, and you choose
/// which settings to keep.
/// </summary>
public static class SettingsTestCommand
{
    public const string Title = "Game settings test";

    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        var a = app.Args;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game) || BenchSession.RefuseIf15(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;
        var files = new GameFiles(game);

        ui.Title($"game settings test {ui.G.Dot} what a setting costs in FPS", "SCPSL Auto-Tune " + App.Version);
        ui.Card("How it works", Tone.Info, new[]
        {
            new[] { S("1  ", Accent), S("SCP:SL starts. In its settings (Video), change what you want to measure, for example Shadows off, then quit the game.", Text) },
            new[] { S("2  ", Accent), S("The benchmark runs with your settings from before (A) and the changed ones (B) in turns: A, B, A, B, A.", Text) },
            new[] { S("3  ", Accent), S("You see how much faster or slower B is, and choose which settings to keep.", Text) },
        });
        ui.Term("Tested", "The game's video settings.");
        ui.Term("Not tested", "VSync and the FPS limiter (they cap the frame rate, so the runs switch them off), and the graphics API (menu 3 tests it).");
        ui.Term("Keep in mind", "The benchmark is a busy match. A setting that mostly costs GPU time can show little difference on a PC " +
                                "whose CPU sets the frame rate: that is what it costs you in such a match.", Dim);

        // ---- step 1: the settings to test, changed in the game itself --------------------------------------------
        byte[]? beforeBytes = files.ReadRegistry();
        if (!ui.AskYesNo("Start SCP:SL now to change the settings?", defaultYes: true, allowBack: true)) return 2;
        await BenchSession.EnsureSteamSettledAsync(app, ct);
        if (!await LetUserChangeSettingsAsync(app, game, ct)) return 2;
        await Task.Delay(TimeSpan.FromSeconds(2), ct);   // the game writes registry.txt as it closes
        byte[]? afterBytes = files.ReadRegistry();
        if (afterBytes == null)
        {
            ui.Error("registry.txt (the game's settings file) is not there after the game closed. Start the game once, then try again.");
            return 1;
        }
        var before = beforeBytes == null ? RegistryTxtDocument.Empty() : RegistryTxtDocument.Parse(beforeBytes);
        var after = RegistryTxtDocument.Parse(afterBytes);
        var changes = GameVideoSettings.Diff(before, after);
        var tested = changes.Where(c => c.Setting.Testable).ToList();
        var notTested = changes.Where(c => !c.Setting.Testable).ToList();

        ui.Line();
        if (changes.Count == 0)
        {
            ui.Info("  No video setting was changed in the game, so there is nothing to test. Run the test again and change a setting in the " +
                    "game's Video settings before you quit it.");
            return 0;
        }
        ui.Heading("Your changes");
        foreach (var c in tested) ui.Bullet(Arrow(ui, GameVideoSettings.ChangeWords(c)));
        foreach (var c in notTested)
            ui.Bullet(Arrow(ui, GameVideoSettings.ChangeWords(c)) + $": not tested ({c.Setting.NotTested})", Dim);
        if (tested.Count == 0)
        {
            ui.Line();
            ui.Info("  None of these can be tested, so the test stops here. Your settings stay as you set them in the game.");
            return 0;
        }

        // A: the file as it is now, with every video setting you changed back to its value from before (other changes,
        // to sound or controls, stay). B: A with the tested changes. Nothing is written before the start is confirmed.
        var aDoc = RegistryTxtDocument.Parse(afterBytes);
        GameVideoSettings.ApplyTo(aDoc, GameVideoSettings.Encode(changes.Select(c => (c.Setting.Key, c.Before))));
        byte[] aBytes = aDoc.ToBytes();
        string bSettings = GameVideoSettings.Encode(tested.Select(c => (c.Setting.Key, c.After)));
        string allAfter = GameVideoSettings.Encode(changes.Select(c => (c.Setting.Key, c.After)));

        var profile = Detector.Detect(game, app.Tool);
        var keys = UnityKeyScanner.Scan(game, app.Tool);
        var api = GameFiles.ApiOf(aBytes);
        TuneConfig cfgA;
        try
        {
            cfgA = ConfigSpec.Parse("current", profile, files.ReadBoot(), api, keys);
        }
        catch (FormatException fe)
        {
            ui.Error(fe.Message);
            return 1;
        }
        var cfgB = cfgA with { GameSettings = bSettings };
        int rounds = Math.Max(2, a.GetInt("rounds", 2));
        bool skipWarmup = a.Has("skip-shader-warmup");
        bool warm = BenchSession.ShaderCacheWarm(app, profile, game, ExtraKeys.PipelineKey(BootConfigDocument.Parse(files.ReadBoot())));
        bool vulkan = cfgA.Api == GraphicsApi.Vulkan;
        int minutes = (int)Math.Round((1 + 2 * rounds) * BenchScene.RunMinutes + BenchScene.UnmeasuredRunMinutes) + (vulkan && !warm && !skipWarmup ? 8 : 0) + 1;
        ui.Line();
        ui.Card("Plan", Tone.Info, new[]
        {
            new[] { S("A (baseline) ", Dim), S("your settings from before", Strong), S($"  ({ConfigText.Describe(cfgA)})", Dim) },
            new[] { S("B            ", Dim), S(Arrow(ui, string.Join(", ", tested.Select(GameVideoSettings.ChangeWords))), Strong) },
            new[] { S("Runs         ", Dim), S($"A, B, A, B, A ({rounds} rounds, about {minutes}-{minutes + 4} minutes" +
                                               (vulkan && !warm && !skipWarmup ? " with a Vulkan shader warm-up first" : "") +
                                               "); every B run is compared with the A runs before and after it", Text) },
            new[] { S("Files        ", Dim), S("Your registry.txt and boot.config are restored after the test; then you choose A or B", Text) },
        });
        await ReadyCheck.RunAsync(app, game, profile, ct);
        ui.ConfirmStart("start the game settings test");
        app.ClosedForSession = HookCheck.BeforeSession(app, game);

        // ---- the test ---------------------------------------------------------------------------------------------
        files.WriteRegistry(aBytes);
        string dir = BenchSession.NewSessionDir("settings");
        var state = new TuneState
        {
            Kind = "bench",
            SessionId = Path.GetFileName(dir),
            SessionDir = dir,
            CreatedUtc = DateTime.UtcNow,
            Profile = profile,
            Rounds = rounds,
            Prior = cfgA,
            GameApi = api,
            ToolVersion = App.Version,
            SceneVersion = BenchScene.Version,
        };
        (state.MeasureSec, state.WarmupSec) = BenchSession.ScenarioFor(a);
        var store = new FileSessionStore(dir);
        app.Tool.RememberSession(dir);
        var options = new TuneOptions
        {
            Rounds = rounds,
            SupportedKeys = keys,
            AssumeYes = a.Has("yes"),
            SkipShaderWarmup = skipWarmup,
            ShaderCacheWarm = warm,
            Decision = new DecisionOptions { ConfirmMarginalWins = !a.Has("strict-spec-rule") },
        };
        var session = new BenchSession { App = app, Game = game, Profile = profile, SessionDir = dir };
        ComparisonRecord? rec = null;
        int rc;
        try
        {
            rc = await session.RunAsync("settingstest", async (ctx, runner, token) =>
            {
                var tuner = new Tuner(options, state, runner, ui, store);
                ui.Phase(Title, "your settings (A) vs the changed ones (B)");
                try
                {
                    rec = await tuner.CompareAsync("bench", "game settings A/B", cfgA, new[] { cfgB }, token);
                    state.Finished = true;
                    return 0;
                }
                catch (TuneAbortedException ex)
                {
                    state.Aborted = true;
                    state.AbortReason = ex.Message;
                    ui.Error(ex.Message);
                    return 1;
                }
            }, null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ui.Error(ex.Message);
            if (!state.Finished)
            {
                state.Aborted = true;
                state.AbortReason = ex.Message;
            }
            rc = 1;
        }
        catch (OperationCanceledException)
        {
            rc = 2;
        }
        finally
        {
            store.Save(state);
            SessionFiles.WriteReports(state, dir, html: true);
        }
        if (rec != null) ResultView.Bench(ui, state, dir);

        // ---- which settings stay ------------------------------------------------------------------------------------
        if (RestoreGuard.ReadMarker() != null)
        {
            ui.Warn("Your files are not restored yet (see above), so the settings were not changed. The changes you made in the game " +
                    "can be set again in the game's settings.");
            return rc == 0 ? 1 : rc;
        }
        var ab = rec != null ? TuneSummary.Ab(state) : null;
        bool bFaster = ab != null && rec!.Candidates[0].Decision.Verdict == Verdict.Win;
        ui.Line();
        bool keepB = a.Has("keep-b") || (!a.Has("keep-a") && !a.Has("yes") &&
                     ui.AskYesNo(ab == null
                         ? "The test did not finish. Keep the settings you set in the game (B) anyway? No: your settings from before (A)."
                         : $"Keep the settings you set in the game (B)? No: your settings from before (A). {Capitalize(ab.Sentence)}.",
                         defaultYes: bFaster, ignoreAssumeYes: true));
        if (keepB)
        {
            if (BenchSession.RefuseIfClientRunning(app, game)) return 1;
            var reg = files.ReadRegistry();
            var doc = reg == null ? RegistryTxtDocument.Empty() : RegistryTxtDocument.Parse(reg);
            // Everything you set in the game, the settings that were not tested included.
            GameVideoSettings.ApplyTo(doc, allAfter);
            files.WriteRegistry(doc.ToBytes());
            ui.Ok("The settings you set in the game (B) are set" + (notTested.Count > 0 ? ", the ones that were not tested included." : "."));
        }
        else
        {
            ui.Ok("Your video settings from before (A) are set" + (notTested.Count > 0 ? " (the changes that were not tested are undone too)" : "") +
                  ". Change them in the game's settings at any time.");
        }
        app.JsonResult = new { a = cfgA, b = cfgB, changes = changes.Select(c => new { setting = c.Setting.Name, before = c.Before, after = c.After, tested = c.Setting.Testable }),
            verdict = ab?.Verdict, avgPct = ab?.AvgPct, low1Pct = ab?.Low1Pct, kept = keepB ? "B" : "A", session = dir };
        return rc;
    }

    private static string Arrow(ConsoleUi ui, string text) => text.Replace(" -> ", " " + ui.G.To + " ", StringComparison.Ordinal);

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>
    /// Starts the game (to its main menu) and waits until it is closed again. Started from Steam instead when it cannot
    /// be started here. False when stopped (Ctrl+C) or the game never ran.
    /// </summary>
    private static async Task<bool> LetUserChangeSettingsAsync(App app, GameInstall game, CancellationToken ct)
    {
        var ui = app.Ui;
        var servers = new[] { AppPaths.ServerRoot, app.Tool.ServerDir };
        try
        {
            var psi = new ProcessStartInfo(game.ExePath) { WorkingDirectory = game.Dir, UseShellExecute = false };
            psi.Environment["SteamAppId"] = GameInstall.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            psi.Environment["SteamGameId"] = GameInstall.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var p = Process.Start(psi);
            if (p == null) throw new InvalidOperationException("SCPSL.exe did not start");
            ui.Info("  SCP:SL is starting. Change the settings you want to test (Settings, Video), then quit the game.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ui.Warn($"The game could not be started from here ({ex.Message}). Start SCP:SL from Steam, change the settings you want to test, then quit it.");
            var sw = Stopwatch.StartNew();
            while (GameProcesses.Clients(game, servers).Count == 0)
            {
                if (sw.Elapsed > TimeSpan.FromMinutes(10))
                {
                    ui.Error("SCP:SL was not started within 10 minutes.");
                    return false;
                }
                ui.Status($"Waiting for SCP:SL to start ({(int)sw.Elapsed.TotalMinutes}:{sw.Elapsed.Seconds:00})", "start");
                await Task.Delay(1000, ct);
            }
        }
        var wait = Stopwatch.StartNew();
        int gone = 0;
        try
        {
            // Closed means no game process for 3 seconds in a row (the game can restart itself through Steam).
            while (gone < 3)
            {
                await Task.Delay(1000, ct);
                gone = GameProcesses.Clients(game, servers).Count == 0 ? gone + 1 : 0;
                ui.Status($"Waiting for you to quit SCP:SL after changing its settings ({(int)wait.Elapsed.TotalMinutes}:{wait.Elapsed.Seconds:00}, Ctrl+C stops)", "quit");
            }
        }
        catch (OperationCanceledException)
        {
            ui.Line();
            ui.Warn("Stopped. Nothing was changed by the tool; the game is left as it is.");
            return false;
        }
        ui.Line();
        ui.Ok("SCP:SL is closed.");
        return true;
    }
}
