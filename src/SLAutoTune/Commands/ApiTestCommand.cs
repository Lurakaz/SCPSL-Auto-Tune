using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// apitest: warms up the Vulkan shader cache, then measures Vulkan vs DirectX 11 vs DirectX 12 in one interleaved
/// session, each API with the settings that suit it on this PC. Offers to switch to the winner afterwards. A game in exclusive
/// full screen, which holds DirectX 11 back, gets borderless full screen measured too if the user agrees (<see cref="ScreenModeStep"/>).
/// </summary>
public static class ApiTestCommand
{
    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        var a = app.Args;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game) || BenchSession.RefuseIf15(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;

        var profile = Detector.Detect(game, app.Tool);
        var files = new GameFiles(game);
        var keys = UnityKeyScanner.Scan(game, app.Tool);
        var current = files.CurrentApi();
        int rounds = Math.Max(2, a.GetInt("rounds", 2));

        ui.Title($"graphics API test {ui.G.Dot} Vulkan vs DX11 vs DX12", "SCPSL Auto-Tune " + App.Version);
        ui.Info("  " + profile.OneLine());
        foreach (var w in profile.Warnings) ui.Warn(w);

        // DirectX 11 in borderless full screen: a comparison of its own first when it is the baseline, else it runs borderless.
        bool dx11Now = (current ?? GraphicsApi.DX11) == GraphicsApi.DX11;
        bool tryBorderless = ScreenModeStep.Ask(app, profile, dx11Now ? "About 5-10 minutes more" : null);

        // The API you play with now is the baseline (each other API is compared with it, and a tie keeps it).
        // Not set means the game's default, DirectX 11.
        var configs = Tuner.ApiOrder(current ?? GraphicsApi.DX11)
            .Select(x => PriorRules.For(x, profile, keys).Config with { Borderless = tryBorderless && !dx11Now && x == GraphicsApi.DX11 }).ToList();

        var bootNow = BootConfigDocument.Parse(files.ReadBoot());
        var baseValues = ExtraLedger.BaseValues(bootNow, app.Tool.ExtraKeys);
        string pipelineKey = ExtraKeys.PipelineKey(k => baseValues.GetValueOrDefault(k));
        bool warm = BenchSession.ShaderCacheWarm(app, profile, game, pipelineKey);
        bool skipWarmup = a.Has("skip-shader-warmup");
        if (warm && !skipWarmup)
            warm = !ui.AskYesNo($"The Vulkan shader cache is already warm for driver {profile.Gpu.DriverDisplay} and this game build. Warm it up again anyway (~8 min)?",
                defaultYes: false, allowBack: true);

        ui.Card("Plan", Tone.Info, new[]
        {
            new[] { S("APIs      ", Dim), S(string.Join(", ", configs.Select(c => $"{c.Api.DisplayName()} ({c.ShortName})")), Strong) },
            new[] { S("Settings  ", Dim), S("each API with the settings that suit it on this PC (rule-based, as the tune would start)", Text) },
            new[] { S("Steps     ", Dim), S((tryBorderless && dx11Now ? "DirectX 11 in borderless vs exclusive full screen (about 5-10 minutes), " : "") +
                                             (warm || skipWarmup ? "" : "Vulkan shader warm-up (~8 min), ") + "one unmeasured launch per API, then " +
                                             $"up to {1 + 2 * rounds * (configs.Count - 1)} measured runs in turns ({ApiTestMinutes(warm || skipWarmup, rounds, configs.Count)}; " +
                                             "an API that is clearly slower after the first round gets no more)", Text) },
            new[] { S("Baseline  ", Dim), S($"{configs[0].Api.DisplayName()} ({(current == null ? "the game's default, which it uses now" : "the API you play with now")}): " +
                                             "every other API is compared with it, and a tie keeps it", Text) },
            new[] { S("Files     ", Dim), S("Your boot.config and API setting are restored after the test; nothing changes unless you say so at the end", Text) },
        });

        await ReadyCheck.RunAsync(app, game, profile, ct, screenAsked: true);
        ui.ConfirmStart("start the graphics API test");
        app.ClosedForSession = HookCheck.BeforeSession(app, game);

        // ---- nothing was written before this point ----
        string dir = BenchSession.NewSessionDir("apitest");
        var state = new TuneState
        {
            Kind = "apitest",
            SessionId = Path.GetFileName(dir),
            SessionDir = dir,
            CreatedUtc = DateTime.UtcNow,
            Profile = profile,
            Rounds = rounds,
            Prior = configs[0],
            GameApi = current,
            TryBorderless = tryBorderless,
            ToolVersion = App.Version,
            SceneVersion = SLAutoTune.Core.Util.BenchScene.Version,
        };
        (state.MeasureSec, state.WarmupSec) = BenchSession.ScenarioFor(a);
        var store = new FileSessionStore(dir);
        app.Tool.RememberSession(dir);
        var options = new TuneOptions
        {
            Rounds = rounds,
            CurrentApi = current,
            SupportedKeys = keys,
            AssumeYes = a.Has("yes"),
            ShaderCacheWarm = warm,
            SkipShaderWarmup = skipWarmup,
            BaseExtraValues = baseValues,
            TryBorderless = tryBorderless,
            Decision = new DecisionOptions { ConfirmMarginalWins = !a.Has("strict-spec-rule") },
        };
        var session = new BenchSession { App = app, Game = game, Profile = profile, SessionDir = dir };
        ComparisonRecord? rec = null;
        int rc;
        try
        {
            rc = await session.RunAsync("apitest", async (ctx, runner, token) =>
            {
                var tuner = new Tuner(options, state, runner, ui, store);
                try
                {
                    if (tryBorderless && dx11Now) state.Prior = configs[0] = await tuner.ScreenPhaseAsync(configs[0], token);
                    ui.Phase("Graphics API test", string.Join(" vs ", configs.Select(c => c.Api.DisplayName() + (c.Borderless ? " in borderless full screen" : ""))));
                    rec = await tuner.CompareAsync("apitest", "graphics API", configs[0], configs.Skip(1).ToList(), token, tolerateCandidateFailures: true);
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
            }, afterRestore: () =>
            {
                if (rec == null) return Task.CompletedTask;
                app.Tool.RecordApiMeasurement(state, "graphics API test");
                ResultView.ApiTest(ui, state, dir);
                var pick = rec.Winner ?? rec.Baseline;
                bool sameApi = (current ?? GraphicsApi.DX11) == pick.Api;
                if (sameApi && pick.Borderless)
                {
                    // DirectX 11 stays, and it was faster in borderless full screen: only the display mode changes.
                    if (a.Has("no-apply")) return Task.CompletedTask;
                    var gain = state.Comparisons.Last(c => c.Phase == Tuner.ScreenPhase).Candidates[0].Decision.MeanAvgPct;
                    if (ui.AskYesNo($"Switch the game to borderless full screen? DirectX 11 was {ReportBuilder.Pct(gain).TrimStart('+')} faster in it. Your boot.config stays as it is.", defaultYes: true))
                    {
                        ui.Section("Switching the screen mode", ScreenModes.Words(ScreenMode.Borderless));
                        state.AppliedChanges = ApplyService.ApplyBorderless(game, ui, app.Tool);
                        state.Applied = true;
                        ui.Info(SLAutoTune.Core.Util.UiText.Cap(TuneSummary.BorderlessNote(profile.Monitor, profile.Gpu.Vendor)) + ".");
                        store.Save(state);
                    }
                    return Task.CompletedTask;
                }
                if (sameApi)
                {
                    ui.Line(S("    " + ui.G.Arrow + " ", Accent), S($"You already play with {pick.Api.DisplayName()}: nothing to change.", Strong));
                    return Task.CompletedTask;
                }
                if (a.Has("no-apply")) return Task.CompletedTask;
                if (pick.Api == GraphicsApi.DX12) ui.Warn(ConfigText.Dx12Caveat);
                bool decisive = rec.Winner != null;
                bool yes = ui.AskYesNo($"Switch the game to {pick.Api.DisplayName()}{(pick.Borderless ? " in borderless full screen" : "")} with the settings it was measured with ({pick.ShortName})? " +
                                       $"A quick tune on {pick.Api.DisplayName()} can refine them later.", defaultYes: decisive && pick.Api != GraphicsApi.DX12);
                var layers = new List<string>();
                if (yes && VulkanLayersStep.BeforeApply(app, pick.Api, current ?? GraphicsApi.DX11, layers))
                {
                    ui.Section("Switching the graphics API", ConfigText.Describe(pick));
                    var applied = ApplyService.Apply(game, pick, ui, keys, removeHarmful: false, app.Tool);
                    state.Applied = true;
                    state.AppliedChanges = applied.Changes.Concat(layers).ToList();
                    if (pick.Borderless) ui.Info(SLAutoTune.Core.Util.UiText.Cap(TuneSummary.BorderlessNote(profile.Monitor, profile.Gpu.Vendor)) + ".");
                    store.Save(state);
                }
                return Task.CompletedTask;
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Setup problems (Steam not running, server install...) or a failed switch: the files are already restored.
            ui.Error(ex.Message);
            if (!state.Finished)
            {
                state.Aborted = true;
                state.AbortReason = ex.Message;
            }
            rc = 1;
        }
        finally
        {
            store.Save(state);
            SessionFiles.WriteReports(state, dir, html: true);
        }
        if (rec == null)
        {
            if (state.Aborted && state.Runs.Count > 0) ResultView.ApiTest(ui, state, dir);
            return rc;
        }
        app.JsonResult = new
        {
            session = dir,
            ranking = TuneSummary.RankApis(state, rec).Select(r => new { api = r.Api.Id(), config = r.Config.ShortName, r.AvgFps, r.Low1Fps, vsPickPct = r.VsPickPct, r.Verdict, r.IsPick }),
            headline = TuneSummary.Headline(state).Text,
            applied = state.Applied,
            changes = state.AppliedChanges,
        };
        if (state.Finished && rc == 0) Priority.GamePriorityOffer.AfterTuning(app, game, state);
        return rc;
    }

    /// <summary>
    /// The test's length (<see cref="SLAutoTune.Core.Util.BenchScene.RunMinutes"/> a measured run), from every other API
    /// stopped after its first round to every round measured and one run repeated.
    /// </summary>
    public static string ApiTestMinutes(bool noWarmup, int rounds, int apis)
    {
        int most = 1 + 2 * rounds * (apis - 1), least = 1 + 2 * (apis - 1);
        const double Run = SLAutoTune.Core.Util.BenchScene.RunMinutes;
        double fixedMin = apis * SLAutoTune.Core.Util.BenchScene.UnmeasuredRunMinutes + (noWarmup ? 0 : 8);
        int lo = (int)Math.Floor(least * Run + fixedMin), hi = (int)Math.Ceiling((most + 1) * Run + fixedMin);
        return $"about {lo}-{hi} minutes";
    }
}
