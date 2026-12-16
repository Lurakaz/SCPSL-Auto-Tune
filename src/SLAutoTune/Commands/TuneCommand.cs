using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.Priority;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

public sealed class FileSessionStore : ISessionStore
{
    private readonly string _path;
    public FileSessionStore(string sessionDir) => _path = SessionFiles.StatePath(sessionDir);
    /// <summary>Writes session.json without personal details (paths that name the Windows user: see <see cref="PersonalData"/>).</summary>
    public void Save(TuneState state) => Json.WriteFileAtomic(_path, PersonalData.Clean(Json.Serialize(state)));
}

public static class TuneCommand
{
    /// <summary>Parses --api; throws ArgumentException for unknown values.</summary>
    public static ApiChoice ParseApi(string? value) => (value ?? "auto").Trim().ToLowerInvariant() switch
    {
        "auto" => ApiChoice.Auto,
        "vulkan" or "vk" => ApiChoice.Vulkan,
        "dx11" or "d3d11" => ApiChoice.DX11,
        "dx12" or "d3d12" => ApiChoice.DX12,
        var other => throw new ArgumentException($"--api must be auto, vulkan, dx11 or dx12 (got '{other}')"),
    };

    public static ApiChoice ToChoice(GraphicsApi api) => QuickApi.ToChoice(api);

    /// <summary>
    /// The quick tune's API question. A recommendation comes only from the last API comparison measured on this PC
    /// (graphics API test or full tune). Without one, a game on DirectX 12 or Vulkan gets a fourth option, the default:
    /// measure it against DirectX 11 first (<see cref="ApiChoice.Auto"/>, about 10-15 minutes more). DirectX 11 was the fastest
    /// or tied in 9 of the 12 tunes users sent in that compared the APIs, so that is the comparison most worth the time,
    /// but Vulkan won on the reference PC and DirectX 12 on another, so nothing is picked without measuring it on this one.
    /// </summary>
    public static ApiChoice AskApi(ConsoleUi ui, SystemProfile profile, GraphicsApi? current, ApiMeasurement? measured)
    {
        var apis = new[] { GraphicsApi.Vulkan, GraphicsApi.DX11, GraphicsApi.DX12 };
        var now = current ?? GraphicsApi.DX11;
        var recommended = measured?.Recommended;
        bool offerCompare = QuickApi.CompareWithDx11(current, measured);
        string Note(GraphicsApi a)
        {
            string n;
            if (measured == null)
            {
                n = a switch
                {
                    GraphicsApi.DX11 => $"the game's default; the fastest or tied in {PriorRules.Evidence.ApiDx11FastestOrTied} of the " +
                                        $"{PriorRules.Evidence.ApiTunes} tunes users sent in that compared the APIs",
                    GraphicsApi.Vulkan => $"on NVIDIA GPUs its 1% lows were {PriorRules.Evidence.VulkanNvidiaLowsRange} worse in " +
                                          $"{PriorRules.Evidence.VulkanNvidiaWorseLows} of {PriorRules.Evidence.VulkanNvidiaTunes} tunes users sent in " +
                                          "(the tune warms its shaders up first)",
                    _ => "compiles shaders the first time it needs them",
                };
            }
            else
            {
                var e = measured.For(a);
                n = e == null ? "not in that test"
                    : e.Failed ? "the game could not run it in that test"
                    : a == measured.Fastest
                        ? (measured.Clear ? "fastest in that test" : "no API was clearly faster in that test")
                        : $"{ReportBuilder.Pct(e.VsFastestPct)} average FPS vs {measured.Fastest.DisplayName()} in that test";
            }
            var tags = new List<string>();
            if (a == recommended) tags.Add("recommended");
            if (a == now) tags.Add(current == null ? "current (game default)" : "current");
            return n + (tags.Count > 0 ? $"  [{string.Join(", ", tags)}]" : "");
        }
        var options = apis.Select(a => (a.DisplayName(), Note(a))).ToList();
        var choices = apis.Select(ToChoice).ToList();
        int def = Array.IndexOf(apis, recommended ?? now);
        if (offerCompare)
        {
            options.Add(($"{now.DisplayName()} or DirectX 11, whichever is faster",
                         $"measures both first (about 10-15 minutes more), then tunes the faster; a tie keeps {now.DisplayName()}"));
            choices.Add(ApiChoice.Auto);
            def = options.Count - 1;
        }
        string basis = measured == null
            ? "Not measured on this PC yet, so nothing is recommended: the graphics API test (menu 3) or a full tune compares all three."
            : $"From your {measured.Source} on {measured.When}" + (measured.IsOutdated(profile) ? " (before the last GPU driver or game update)" : "") + ".";
        int idx = ui.Choose("Which graphics API should the quick tune use?", options, def, basis, allowBack: true);
        return choices[idx];
    }

    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        var a = app.Args;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;

        var mode = a.Has("full") ? TuneMode.Full : TuneMode.Quick;
        ApiChoice apiChoice;
        try { apiChoice = ParseApi(a.Get("api")); }
        catch (ArgumentException ex) { ui.Error(ex.Message); return 1; }
        int rounds = Math.Max(2, a.GetInt("rounds", 2));
        if (a.Has("affinity-check") && a.Has("no-affinity-check"))
        {
            ui.Error("--affinity-check and --no-affinity-check cannot be combined.");
            return 1;
        }
        if (a.Has("priority-check") && a.Has("no-priority-check"))
        {
            ui.Error("--priority-check and --no-priority-check cannot be combined.");
            return 1;
        }
        var affinityCheck = a.Has("no-affinity-check") ? AffinityCheck.Off : a.Has("affinity-check") ? AffinityCheck.On : AffinityCheck.Auto;
        // High priority never changes the boot.config result. Every tune checks it (1.6; --priority-check is still accepted):
        // it was faster on 2 of the 5 PCs that could measure it (+3% and +4%), and costs one quick round when it is not.
        bool priorityCheck = !a.Has("no-priority-check");
        // --extras: none, default (job batching, graphics-jobs sync), all (also the DX11 flip model, background workers and
        // the spin wait), or a list of check ids.
        ExtrasSelection extras;
        try { extras = ExtrasSelection.Parse(a.Get("extras") ?? "default"); }
        catch (FormatException ex) { ui.Error("--extras: " + ex.Message); return 1; }

        // Detected before the resume question: a tune measured with another game build or GPU driver is not resumed.
        var profile = Detector.Detect(game, app.Tool);

        // ---- resume? ----
        TuneState? state = null;
        string? sessionDir = null;
        bool resumed = false;
        if (!a.Has("fresh") && File.Exists(AppPaths.ActiveSessionFile))
        {
            var prev = File.ReadAllText(AppPaths.ActiveSessionFile).Trim();
            var prevState = Directory.Exists(prev) ? SessionFiles.Load(prev) : null;
            if (prevState is { Finished: false } && prevState.Runs.Any(r => r.Counted))
            {
                var block = ResumeRules.Check(prevState, App.Version, profile);
                if (block == ResumeRules.Block.Version)
                {
                    ui.Warn($"An unfinished tune from version {prevState.ToolVersion} was found ({prev}). This version searches differently, so it cannot be resumed. It stays in Reports.");
                    try { File.Delete(AppPaths.ActiveSessionFile); } catch { }
                }
                else if (block == ResumeRules.Block.Scene)
                {
                    ui.Warn($"An unfinished tune from version {prevState.ToolVersion} was found ({prev}). This version benchmarks a different scene, so its runs can't be mixed with new ones and it cannot be resumed. It stays in Reports.");
                    try { File.Delete(AppPaths.ActiveSessionFile); } catch { }
                }
                else if (block == ResumeRules.Block.Environment)
                {
                    ui.Warn($"An unfinished tune was found ({prev}), but {ResumeRules.EnvironmentChange(prevState.Profile, profile)} since it started, so its runs can't be mixed with new ones and it cannot be resumed. It stays in Reports.");
                    try { File.Delete(AppPaths.ActiveSessionFile); } catch { }
                }
                else
                {
                    int runs = prevState.Runs.Count(r => r.Counted);
                    bool resume = a.Has("resume") || ui.AskYesNo(
                        $"An unfinished {prevState.Mode.ToString().ToLowerInvariant()} tune from {prevState.CreatedUtc.ToLocalTime():g} was found ({prevState.Comparisons.Count} comparisons, {runs} runs). Resume it?", defaultYes: true);
                    if (resume)
                    {
                        resumed = true;
                        state = prevState;
                        sessionDir = prev;
                        // session.json keeps the folder without the Windows user's name: the real one comes from where it is.
                        state.SessionDir = prev;
                        mode = prevState.Mode;
                        apiChoice = prevState.ApiChoice;
                        rounds = prevState.Rounds;
                        try { extras = ExtrasSelection.Parse(prevState.Extras); }
                        catch (FormatException) { extras = ExtrasSelection.Default; }
                        ui.Info($"Resuming {prev}: finished comparisons are reused, the interrupted one is run again.");
                    }
                }
            }
        }

        if (a.Has("resume") && !resumed)
        {
            ui.Error("There is no unfinished tune that can be resumed. Start a new one with menu 1 or 2, or 'scpsl-auto-tune tune'.");
            return 1;
        }

        var files = new GameFiles(game);
        var currentApi = files.CurrentApi();
        var measured = app.Tool.LastApiMeasurement;

        ui.Title($"{mode.ToString().ToLowerInvariant()} tune", "SCPSL Auto-Tune " + App.Version);
        ui.Info("  " + profile.OneLine());
        foreach (var w in profile.Warnings) ui.Warn(w);

        string chosenHow = resumed ? "chosen when this tune started" : "chosen with --api";
        if (mode == TuneMode.Quick && apiChoice == ApiChoice.Auto && state == null)
        {
            if (a.Get("api") == null)
            {
                apiChoice = AskApi(ui, profile, currentApi, measured);
                chosenHow = "your choice";
            }
            else
            {
                // --api auto: the measured fastest, else the API the game uses now (measured against DirectX 11 first).
                apiChoice = QuickApi.Default(currentApi, measured);
                chosenHow = measured?.Recommended != null ? $"fastest in your {measured.Source} on {measured.When}" : "the API the game uses now";
            }
        }
        if (state != null) currentApi = state.GameApi ?? currentApi;

        var keys = UnityKeyScanner.Scan(game, app.Tool);
        var bootNow = BootConfigDocument.Parse(files.ReadBoot());
        var baseValues = ExtraLedger.BaseValues(bootNow, app.Tool.ExtraKeys);

        bool removeHarmful = false;
        var harmful = profile.Game?.HarmfulKeysPresent ?? new List<string>();
        bool askedHarmful = harmful.Count > 0 && !a.Has("keep-harmful");
        if (askedHarmful)
        {
            // A resumed tune keeps the answer it was given (yes or no).
            removeHarmful = a.Has("remove-harmful") ||
                            (state != null && state.Answers.TryGetValue("remove-harmful", out var earlier)
                                ? earlier
                                : ui.AskYesNo($"boot.config contains keys that measured useless or harmful, or that this game build ignores ({string.Join(", ", harmful)}). Remove them during tuning and in the result?",
                                    defaultYes: true, allowBack: true));
        }

        // The runs use your file with earlier tool leftovers reverted, so the cache check uses those values.
        string pipelineKey = ExtraKeys.PipelineKey(k => baseValues.GetValueOrDefault(k));
        bool warm = BenchSession.ShaderCacheWarm(app, profile, game, pipelineKey);
        bool vulkanInvolved = apiChoice == ApiChoice.Vulkan ||
                              (apiChoice == ApiChoice.Auto && (mode == TuneMode.Full || (currentApi ?? GraphicsApi.DX11) == GraphicsApi.Vulkan));
        ShowPlan(ui, mode, apiChoice, chosenHow, currentApi, measured, warm && vulkanInvolved, vulkanInvolved && !a.Has("skip-shader-warmup"), profile, keys,
            affinityCheck, priorityCheck, extras);
        ui.ConfirmStart($"{(resumed ? "resume" : "start")} the {mode.ToString().ToLowerInvariant()} tune");
        app.ClosedForSession = HookCheck.BeforeSession(app, game);

        // ---- nothing was written before this point (going back to the menu leaves no trace) ----
        sessionDir ??= BenchSession.NewSessionDir("tune");
        state ??= new TuneState
        {
            SessionId = Path.GetFileName(sessionDir),
            SessionDir = sessionDir,
            CreatedUtc = DateTime.UtcNow,
            ToolVersion = App.Version,
            SceneVersion = BenchScene.Version,
        };
        state.Profile = profile;
        state.GameApi ??= currentApi;
        if (resumed)
        {
            // A tune that stopped (error or Ctrl+C) continues: its stop notes no longer apply.
            state.Notes.RemoveAll(n => n == InterruptedNote || n.StartsWith("Interrupted by the user", StringComparison.Ordinal));
            if (!state.Notes.Contains(ResumedNote)) state.Notes.Add(ResumedNote);
        }
        if (askedHarmful) state.Answers["remove-harmful"] = removeHarmful;
        state.Aborted = false;
        state.AbortReason = null;
        File.WriteAllText(AppPaths.ActiveSessionFile, sessionDir);
        app.Tool.RememberSession(sessionDir);
        var store = new FileSessionStore(sessionDir);
        store.Save(state);

        var options = new TuneOptions
        {
            Mode = mode,
            Api = apiChoice,
            CurrentApi = currentApi,
            AssumeYes = a.Has("yes"),
            Rounds = rounds,
            SupportedKeys = keys,
            ShaderCacheWarm = warm,
            SkipShaderWarmup = a.Has("skip-shader-warmup"),
            Decision = new DecisionOptions { ConfirmMarginalWins = !a.Has("strict-spec-rule") },
            Extras = extras,
            BaseExtraValues = baseValues,
            // What the game has now: the result replaces it only when it measures clearly faster.
            CurrentValues = ManagedKeys.All.Concat(ExtraParameters.OwnedKeys).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(k => k, k => bootNow.Get(k), StringComparer.OrdinalIgnoreCase),
            AffinityCheck = affinityCheck,
            PriorityCheck = priorityCheck,
        };

        var session = new BenchSession { App = app, Game = game, Profile = profile, SessionDir = sessionDir };
        TuneResult? result = null;
        int rc;
        try
        {
            rc = await session.RunAsync("tune", async (ctx, runner, token) =>
            {
                ctx.RemoveHarmfulKeys = removeHarmful;
                // A resumed tune keeps the scene it started with; a new one takes its first run's.
                ctx.SceneFingerprint = state.SceneFingerprint;
                ctx.SceneFingerprintSet = fp => state.SceneFingerprint ??= fp;
                var tuner = new Tuner(options, state, runner, ui, store);
                try
                {
                    result = await tuner.RunAsync(token);
                    return 0;
                }
                catch (TuneAbortedException ex)
                {
                    state.Aborted = true;
                    state.AbortReason = ex.Message;
                    store.Save(state);
                    ui.Error("Tune stopped: " + ex.Message);
                    return 1;
                }
            }, afterRestore: () =>
            {
                app.Tool.RecordApiMeasurement(state, "full tune");
                app.Tool.RecordLaunchMeasurements(state, TuneSummary.Title(state));
                if (result == null) return Task.CompletedTask;
                ApplyResult(result);
                // Offered after every finished tune, applied or not: it does not depend on boot.config.
                GamePriorityOffer.AfterTuning(app, game, state);
                return Task.CompletedTask;
            }, ct);

            void ApplyResult(TuneResult r)
            {
                if (r.KeptCurrent && r.Final.Api == (currentApi ?? GraphicsApi.DX11) && !removeHarmful)
                {
                    // Nothing was clearly faster than what the game had: there is nothing to write.
                    ui.Ok("Your settings stay: the tuned config was not clearly faster than them, so nothing was changed.");
                    return;
                }
                if (a.Has("no-apply"))
                {
                    ui.Info($"  --no-apply: nothing applied. Apply later with: scpsl-auto-tune apply --from \"{sessionDir}\"");
                    return;
                }
                if (r.Final.Api == GraphicsApi.DX12 && currentApi != GraphicsApi.DX12)
                {
                    ui.Warn(ConfigText.Dx12Caveat);
                    if (!ui.AskYesNo("Apply the DirectX 12 result anyway?", defaultYes: true))
                    {
                        ui.Info($"  Not applied. Apply later with: scpsl-auto-tune apply --from \"{sessionDir}\"");
                        return;
                    }
                }
                ui.Section("Applying the result", ConfigText.Describe(r.Final));
                var applied = ApplyService.Apply(game, r.Final, ui, keys, removeHarmful, app.Tool);
                state.Applied = true;
                state.AppliedChanges = applied.Changes;
                OfferGameSettings(app, game, state);
                store.Save(state);
            }
        }
        catch (OperationCanceledException)
        {
            if (state.Finished)
            {
                // Ctrl+C at a question after the tune (apply DX12? game settings?): the result is kept.
                try { File.Delete(AppPaths.ActiveSessionFile); } catch { }
                if (!state.Applied)
                    ui.Info($"Not applied. Apply later with: scpsl-auto-tune apply --from \"{sessionDir}\"");
            }
            else if (state.Runs.Any(r => r.Counted))
            {
                if (!state.Notes.Contains(InterruptedNote)) state.Notes.Add(InterruptedNote);
                ui.Info($"Stopped; your files are restored. {ResumeHint}");
            }
            else
            {
                // Nothing measured yet: nothing worth resuming.
                try { File.Delete(AppPaths.ActiveSessionFile); } catch { }
                ui.Info("Stopped; your files are restored.");
            }
            throw;
        }
        catch (Exception ex)
        {
            // Setup problems (Steam not running, server install...) and unexpected errors: the files are already restored.
            ui.Error(ex.Message);
            if (!state.Finished && state.Runs.Count == 0)
            {
                state.Aborted = true;
                state.AbortReason = "setup failed before the first run: " + ex.Message;
            }
            else if (!state.Finished)
            {
                state.Aborted = true;
                state.AbortReason = ex.Message;
            }
            rc = 1;
        }
        finally
        {
            if (!state.Finished && !state.Aborted && state.Runs.Count == 0 && !ct.IsCancellationRequested)
            {
                state.Aborted = true;
                state.AbortReason = "setup failed before the first run: " + (ui.LastError ?? "see the console output");
            }
            store.Save(state);
            SessionFiles.WriteReports(state, sessionDir, html: true);
        }

        // A tune that stopped on an error keeps its finished comparisons: it stays resumable unless nothing was measured.
        if (state.Finished || state.Runs.Count(r => r.Counted) == 0)
        {
            try { File.Delete(AppPaths.ActiveSessionFile); } catch { }
        }
        if (state.Runs.Count == 0 && !state.Finished)
            return rc == 0 ? 1 : rc;    // nothing was measured: the error above says why
        ResultView.Tune(ui, state, sessionDir);
        app.JsonResult = new
        {
            session = sessionDir,
            final = state.Final,
            finalDescription = state.Final == null ? null : ConfigText.Describe(state.Final),
            finalReason = state.FinalReason,
            vsStockPct = state.FinalVsStockPct,
            vsPriorPct = state.FinalVsPriorPct,
            vsCurrentPct = state.FinalVsCurrentPct,
            keptCurrent = state.KeptCurrent,
            steps = TuneSummary.Steps(state),
            applied = state.Applied,
            changes = state.AppliedChanges,
            undo = ReportBuilder.UndoCommand,
            aborted = state.Aborted ? state.AbortReason : null,
            fineTuning = state.ExtraResults.Count > 0 ? state.ExtraResults : null,
            affinity = state.Affinity,
        };
        return rc;
    }

    public const string ResumeHint = "Continue later with menu R (resume) or 'scpsl-auto-tune tune --resume': finished comparisons are kept.";

    private const string InterruptedNote = "Interrupted with Ctrl+C; the finished comparisons were kept for a resume.";
    private const string ResumedNote = "Resumed after a stop: finished comparisons were reused, the interrupted one ran again.";

    /// <summary>
    /// After a tune is applied: offers the measured game settings that registry.txt does not have yet (AnimationQuality
    /// 0, hidden hotkey HUD icons). Settings that are already set are not asked about again.
    /// </summary>
    private static void OfferGameSettings(App app, GameInstall game, TuneState state)
    {
        var ui = app.Ui;
        var a = app.Args;
        var gs = ApplyService.ReadGameSettings(game);
        if (!gs.RegistryFound) return;
        var pending = new List<string>();
        var done = new List<string>();
        if (gs.AnimationQualityZero) done.Add("AnimationQuality is already 0");
        else pending.Add($"AnimationQuality 0 ({GameSettingsKeys.AnimationQualityGain})");
        if (gs.HotkeysHidden) done.Add("the hotkey HUD icons are already hidden");
        else if (gs.HotkeysApplicable) pending.Add($"hidden hotkey HUD icons ({GameSettingsKeys.HotkeyIconsGain})");
        if (pending.Count == 0)
        {
            ui.Ok("The game settings this tool offers are already set (" + string.Join("; ", done) + ").");
            return;
        }
        if (a.Has("no-game-settings") || (a.Has("yes") && !a.Has("game-settings"))) return;
        string already = done.Count > 0 ? " (" + string.Join("; ", done) + ")" : "";
        bool apply = a.Has("game-settings") ||
                     ui.AskYesNo($"Also apply the game setting{(pending.Count > 1 ? "s" : "")} {string.Join(" and ", pending)}{already}? " +
                                 "The tune did not measure them on this PC, and they change what you see in game.", defaultYes: false);
        if (apply) state.AppliedChanges.AddRange(ApplyService.ApplyGameSettings(game, ui));
    }

    /// <summary>
    /// How long a tune takes (the checks after the final check included for the full tune). From simulated tunes with
    /// the real sessions' run length (2.1-2.3 minutes a launch) and noise (0.4-1.4%): see '--experiment durations'.
    /// </summary>
    public static string TuneTime(bool full, bool versusDx11)
        => full ? TimeFull : versusDx11 ? TimeQuickVersusDx11 : TimeQuick;

    // From simulated tunes on six CPUs at 2.25 minutes a launch, as long as the launches took in the sessions users sent
    // in (10th-90th percentile; 'SLAutoTune.Tests --experiment durations'). The same simulation of 1.4 gave a median of
    // 69-84 launches for a full tune; users' full tunes took 46-86 (1.6: a median of 38-59). A quick tune's checks are
    // added in ShowPlan.
    public const string TimeFull = "about 1.5-2.5 hours";
    public const string TimeQuick = "about 40-90 minutes";
    public const string TimeQuickVersusDx11 = "about 55-95 minutes";

    /// <summary>What the tune is about to do, how long it takes, and what happens to the game files.</summary>
    private static void ShowPlan(ConsoleUi ui, TuneMode mode, ApiChoice api, string chosenHow, GraphicsApi? current, ApiMeasurement? measured,
        bool cacheWarm, bool shaderWarmup, SystemProfile profile, IReadOnlySet<string> keys, AffinityCheck affinityCheck, bool priorityCheck,
        ExtrasSelection extras)
    {
        bool full = mode == TuneMode.Full;
        var now = current ?? GraphicsApi.DX11;
        bool compare = full && api == ApiChoice.Auto;
        // A quick tune on DirectX 12 or Vulkan measures it against DirectX 11 (see Tuner.RunAsync).
        bool versusDx11 = !full && api == ApiChoice.Auto && now != GraphicsApi.DX11;
        var final = api switch
        {
            ApiChoice.Vulkan => GraphicsApi.Vulkan,
            ApiChoice.DX12 => GraphicsApi.DX12,
            ApiChoice.Auto when !full => now,
            _ => GraphicsApi.DX11,
        };
        string Measured() => measured == null ? ""
            : measured.Recommended is { } r ? $". Your {measured.Source} on {measured.When} found {r.DisplayName()} fastest"
            : $". Your {measured.Source} on {measured.When} found no clearly faster API";
        string apiRow = compare
            ? $"Vulkan, DirectX 12 and DirectX 11 are measured first and the fastest is tuned further (a tie keeps {now.DisplayName()}, which the game uses now)" + Measured()
            : versusDx11
                ? $"{now.DisplayName()}, which the game uses now, is measured against DirectX 11 first (the fastest on most PCs); the faster is tuned further, " +
                  $"a tie keeps {now.DisplayName()}" + Measured()
                : $"{final.DisplayName()} ({chosenHow})";
        var steps = new List<string>();
        if (compare || versusDx11) steps.Add("graphics API");
        steps.Add(full ? "job workers (up to 2 more and 2 fewer)" : "job workers (1 more and 1 fewer)");
        if (compare) steps.Add("threading mode (3, 6, and 2 with graphics jobs off; Vulkan and DirectX 12 only)");
        else if (versusDx11) steps.Add($"threading mode (if {now.DisplayName()} stays)");
        else if (final.IsModern()) steps.Add(full ? "threading mode (3, 6, and 2 with graphics jobs off)" : "threading mode (3 vs 6)");
        var fine = new List<string>();
        foreach (var p in ExtraParameters.All.Where(extras.Includes))
        {
            if (p.Keys.Any(k => !ManagedKeys.All.Contains(k)) && !keys.Contains(p.Keys[0])) continue;   // not read by this game build
            if (p.Id == "sync" && !keys.Contains(ManagedKeys.GfxJobsSync)) continue;
            if (p.Apis != null && !(compare || versusDx11) && !p.AppliesTo(final)) continue;
            fine.Add(p.Title + (p.Apis != null && (compare || versusDx11) ? $" (on {string.Join("/", p.Apis.Select(x => x.DisplayName()))})" : ""));
        }
        if (fine.Count > 0)
            steps.Add("fine-tuning: " + string.Join(", ", fine) + " (one quick round each; a full comparison only when one looks faster)");
        steps.Add("final check against Northwood's stock config, and against your settings before the tune when your boot.config has " +
                  "settings of its own (they stay unless the result is clearly faster)");
        var affinity = affinityCheck == AffinityCheck.Off ? null
            : CpuAffinity.Plan(profile.Cpu, closer: affinityCheck == AffinityCheck.On, out _);
        if (affinity != null)
            steps.Add($"then, for information, CPU affinity: the result on every CPU vs the game kept on {affinity.Title} ({CpuAffinity.Words(affinity.Mask)})");
        if (priorityCheck)
            steps.Add($"{(affinity != null ? "and" : "then, for information,")} high priority: the result at normal vs at high priority ({GamePriority.Words})");
        string time = TuneTime(full, versusDx11);
        string checks = affinity != null && priorityCheck ? "the CPU affinity and high priority checks"
            : affinity != null ? "the CPU affinity check" : priorityCheck ? "the high priority check" : "";
        if (checks.Length > 0 && !full) time += $", plus about {(affinity != null && priorityCheck ? "10-30" : "5-15")} minutes for {checks}";
        var rows = new List<Span[]>
        {
            new[] { S("API       ", Dim), S(apiRow, Strong) },
            new[] { S("Steps     ", Dim), S(string.Join(", ", steps), Text) },
            new[] { S("Time      ", Dim), S(time + " (each run is a 2-minute benchmark on a local server)", Text) },
        };
        if (shaderWarmup)
            rows.Add(new[] { S("Shaders   ", Dim), S(cacheWarm ? "the Vulkan shader cache is already warm for this driver and game build: no warm-up" : "one Vulkan shader warm-up first (about 8 minutes)", Text) });
        rows.Add(new[] { S("Your game ", Dim), S("boot.config is restored after every run; the winner is applied at the end", Text) });
        rows.Add(new[] { S("If a run  ", Dim), S("fails or the game crashes, it is retried; a setting the game keeps failing with is dropped and the tune goes on", Text) });
        rows.Add(new[] { S("Stop      ", Dim), S("Ctrl+C restores your files; resume later from the menu (R) or with 'scpsl-auto-tune tune --resume'", Text) });
        ui.Card("Plan", Tone.Info, rows);
    }
}

public static class BenchCommand
{
    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        if (app.Args.Positionals.Count < 2)
        {
            ui.Error("Usage: scpsl-auto-tune bench <configA> <configB> [--rounds N]   e.g. bench \"vulkan,w4,m6\" \"vulkan,w5,m6\"");
            return 1;
        }
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game) || BenchSession.RefuseIfMisread(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;
        var profile = Detector.Detect(game, app.Tool);
        var files = new GameFiles(game);
        var keys = UnityKeyScanner.Scan(game, app.Tool);
        TuneConfig cfgA, cfgB;
        try
        {
            cfgA = ConfigSpec.Parse(app.Args.Positionals[0], profile, files.ReadBoot(), files.CurrentApi(), keys);
            cfgB = ConfigSpec.Parse(app.Args.Positionals[1], profile, files.ReadBoot(), files.CurrentApi(), keys);
        }
        catch (FormatException fe)
        {
            ui.Error(fe.Message);
            return 1;
        }
        if (cfgA.Hash == cfgB.Hash) { ui.Error("Both configs are identical."); return 1; }
        foreach (var x in cfgA.ExtraSettings.Concat(cfgB.ExtraSettings).Where(x => x.Value != null).Select(x => x.Key).Distinct())
        {
            if (BootKeys.NotABootConfigKey(x, profile.Game?.UnityVersion) is string inert)
            {
                ui.Error($"'{x}' would change nothing: {inert.TrimEnd('.')}. 'scpsl-auto-tune params --all' lists the keys boot.config reads.");
                return 1;
            }
            if (!keys.Contains(x))
            {
                if (!UnityKeyScanner.Contains(game, x))
                {
                    ui.Error($"'{x}' is not read by this game build (not in UnityPlayer.dll): it would change nothing. 'scpsl-auto-tune params --all' lists the keys it reads.");
                    return 1;
                }
                keys.Add(x);
            }
            var info = BootKeys.Find(x);
            if (ManagedKeys.IsHarmful(x, out var why)) ui.Warn($"{x}: {why}.");
            else if (info is { Role: KeyRole.NotTested }) ui.Info($"  {x}: {info.Note}");
        }
        int rounds = Math.Max(2, app.Args.GetInt("rounds", 2));
        bool skipWarmup = app.Args.Has("skip-shader-warmup");
        bool warm = BenchSession.ShaderCacheWarm(app, profile, game, ExtraKeys.PipelineKey(BootConfigDocument.Parse(files.ReadBoot())));
        bool vulkan = cfgA.Api == GraphicsApi.Vulkan || cfgB.Api == GraphicsApi.Vulkan;
        int apis = cfgA.Api == cfgB.Api ? 1 : 2;
        int minutes = 2 * (1 + 2 * rounds) + 2 * apis + (vulkan && !warm && !skipWarmup ? 8 : 0) + 1;
        ui.Title("A/B test", "SCPSL Auto-Tune " + App.Version);
        ui.Card("Plan", Tone.Info, new[]
        {
            new[] { S("A (baseline) ", Dim), S(cfgA.ShortName, Strong), S("  " + ConfigText.Describe(cfgA), Dim) },
            new[] { S("B            ", Dim), S(cfgB.ShortName, Strong), S("  changes: " + ConfigText.Change(cfgA, cfgB), Dim) },
            new[] { S("Runs         ", Dim), S($"A, B, A, B, A ({rounds} rounds, about {minutes}-{minutes + 4} minutes" +
                                               (vulkan && !warm && !skipWarmup ? " with a Vulkan shader warm-up first" : "") +
                                               "); every B run is compared with the A runs before and after it", Text) },
        });
        app.ClosedForSession = HookCheck.BeforeSession(app, game);

        string dir = BenchSession.NewSessionDir("bench");
        var state = new TuneState { Kind = "bench", SessionId = Path.GetFileName(dir), SessionDir = dir, CreatedUtc = DateTime.UtcNow, Profile = profile, Rounds = rounds, Prior = cfgA, ToolVersion = App.Version, SceneVersion = BenchScene.Version };
        var store = new FileSessionStore(dir);
        app.Tool.RememberSession(dir);
        var options = new TuneOptions
        {
            Rounds = rounds,
            SupportedKeys = keys,
            AssumeYes = app.Args.Has("yes"),
            SkipShaderWarmup = skipWarmup,
            ShaderCacheWarm = warm,
            Decision = new DecisionOptions { ConfirmMarginalWins = !app.Args.Has("strict-spec-rule") },
        };
        var session = new BenchSession { App = app, Game = game, Profile = profile, SessionDir = dir };
        ComparisonRecord? rec = null;
        int rc;
        try
        {
            rc = await session.RunAsync("bench", async (ctx, runner, token) =>
            {
                var tuner = new Tuner(options, state, runner, ui, store);
                ui.Phase("A/B test", $"{cfgA.ShortName} vs {cfgB.ShortName}");
                try
                {
                    rec = await tuner.CompareAsync("bench", "manual A/B", cfgA, new[] { cfgB }, token);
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
        finally
        {
            store.Save(state);
            SessionFiles.WriteReports(state, dir, html: true);
        }
        if (rec != null)
        {
            ResultView.Bench(ui, state, dir);
            var c = rec.Candidates[0];
            app.JsonResult = new { a = cfgA, b = cfgB, rounds = c.Rounds, decision = c.Decision, verdict = TuneSummary.Ab(state)?.Verdict, session = dir };
        }
        return rc;
    }
}
