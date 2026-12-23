using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>
/// What the Intel tunes showed (1.6): on an i7-14700K every Vulkan launch crashed inside two capture hooks (OBS Studio's
/// and Overwolf's) and every DirectX launch froze while connecting, and the tune stopped blaming Vulkan alone.
/// </summary>
public static class FailureTests
{
    private static TuneOptions Opts(TuneMode mode, GraphicsApi current) => new()
    {
        Mode = mode,
        Api = ApiChoice.Auto,
        CurrentApi = current,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off,
        PriorityCheck = false,
    };

    private static TuneState NewState() => new() { SessionId = "sim", Profile = ProfileTests.Ryzen7600X(), CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

    private static TuneResult Run(TuneOptions o, TuneState s, SimExecutor e)
        => new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static readonly List<string> Hooks = new() { "OBS Studio (game capture)", "Overwolf (game capture)" };

    /// <summary>A launch that crashed inside the two capture hooks, as the i7-14700K's Vulkan launches did.</summary>
    private static RunOutcome HookCrash() => new()
    {
        Ok = false,
        StartupFailure = true,
        Hooks = new List<string>(Hooks),
        CrashHooks = new List<string>(Hooks),
        FailReason = "the game crashed while starting (exit code 0xC0000005, an access violation) (the crash went through OBS Studio's game capture " +
                     "and Overwolf's game capture: close them or turn them off for SCP:SL) (simulated)",
    };

    /// <summary>A crash as the game starts, before it connects, inside a GPU driver (Vulkan on two AMD Radeon PCs, 1.6).</summary>
    private static RunOutcome DriverCrash() => new()
    {
        Ok = false,
        StartupFailure = true,
        BeforeConnect = true,
        ExitCode = unchecked((int)0xC0000005),
        CrashModule = "amdvlk64.dll",
        CrashCode = unchecked((int)0xC0000005),
        CrashSource = "Windows",
        FailReason = "the game crashed while starting (exit code 0xC0000005, an access violation; Windows recorded it in amdvlk64.dll) (simulated)",
    };

    /// <summary>The game ran, but no frame of it could be read (Vulkan on an Intel Arc B580, 1.6).</summary>
    private static RunOutcome NoFrames() => new()
    {
        Ok = false,
        NoFrames = true,
        FailReason = "no frames were captured: Windows reported 900 frames of other programs but none of the game (simulated)",
    };

    public static void All()
    {
        T.Section("a graphics API the game cannot run");

        T.Run("a GPU driver that crashes as the game starts with an API: set aside after two launches, not retried for minutes", () =>
        {
            // Warm-up launches: Vulkan crashes in amdvlk64.dll every time (1.6: an RX 6600 tried it 7 times in 5.5 minutes).
            var warm = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6050)
            {
                OutcomeOnLaunch = (_, c, _) => c.Api == GraphicsApi.Vulkan ? DriverCrash() : null,
            };
            var s1 = NewState();
            var r1 = Run(Opts(TuneMode.Full, GraphicsApi.DX11), s1, warm);
            T.True(s1.Finished && r1.Final.Api != GraphicsApi.Vulkan, r1.Final.ShortName);
            T.Eq(2, warm.Launched.Count(l => l.Config.Api == GraphicsApi.Vulkan), "two launches with Vulkan");
            T.True(s1.Comparisons.Single(c => c.Phase == "api").Candidates.All(c => c.Config.Api != GraphicsApi.Vulkan || c.FailReason != null),
                "Vulkan is not measured");

            // The warm-up got through, the measured runs crash: dropped after the second crash in a row.
            var measured = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6060)
            {
                OutcomeOnLaunch = (_, c, purpose) => c.Api == GraphicsApi.Vulkan && purpose == RunPurpose.Measure ? DriverCrash() : null,
            };
            var s2 = NewState();
            var ui = new SilentUi();
            var r2 = new Tuner(Opts(TuneMode.Full, GraphicsApi.DX11), s2, measured, ui, new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(s2.Finished && r2.Final.Api != GraphicsApi.Vulkan, r2.Final.ShortName);
            T.Eq(2, measured.Launched.Count(l => l.Config.Api == GraphicsApi.Vulkan && l.Purpose == RunPurpose.Measure), "two measured launches, then dropped");
            T.True(!s2.Runs.Any(r => r.Role == "control"), "no check launch needed: DirectX 11 had just started fine");
            var vk = s2.Comparisons.Single(c => c.Phase == "api").Candidates.Single(c => c.Config.Api == GraphicsApi.Vulkan);
            T.True(vk.FailReason != null, "marked failed");
            T.True(ui.Warnings.Any(w => w.Contains("failed twice in a row as it started with Vulkan", StringComparison.Ordinal) &&
                                        w.Contains("while DirectX 11 started fine", StringComparison.Ordinal)), string.Join(" | ", ui.Warnings));

            // DirectX 11 crashed as it started too (the first launch): not only Vulkan's driver, so Vulkan gets the usual retries.
            var all = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6070)
            {
                OutcomeOnLaunch = (n, c, _) => n == 1 || c.Api == GraphicsApi.Vulkan && n < 14 ? DriverCrash() : null,
            };
            var s3 = NewState();
            Run(Opts(TuneMode.Full, GraphicsApi.DX11), s3, all);
            T.True(s3.Finished, "finished");
            T.True(all.Launched.Count(l => l.Config.Api == GraphicsApi.Vulkan) > 2, "DirectX 11 failed to start too: Vulkan gets the usual tries");
        });

        T.Run("an API whose frames can't be read: set aside after two warm-up launches, the tune goes on and says why", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6080)
            {
                OutcomeOnLaunch = (_, c, _) => c.Api == GraphicsApi.Vulkan ? NoFrames() : null,
            };
            var state = NewState();
            var ui = new SilentUi();
            var res = new Tuner(Opts(TuneMode.Quick, GraphicsApi.Vulkan), state, exec, ui, new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(state.Finished && res.Final.Api == GraphicsApi.DX11, "the quick tune goes on with DirectX 11: " + res.Final.ShortName);
            T.Eq(2, exec.Launched.Count(l => l.Config.Api == GraphicsApi.Vulkan), "two launches");
            T.True(state.Notes.Any(n => n.Contains("could not measure Vulkan", StringComparison.Ordinal)), string.Join(" | ", state.Notes));
            T.True(!state.Runs.Any(r => r.Config.Api == GraphicsApi.Vulkan && r.Counted), "nothing counted for Vulkan");

            // After a shader warm-up that read no frames, Vulkan still gets its unmeasured launch, which finds it out.
            var cold = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6085)
            {
                WarmupReadFrames = false,
                OutcomeOnLaunch = (_, c, _) => c.Api == GraphicsApi.Vulkan ? NoFrames() : null,
            };
            var cs = NewState();
            var cr = Run(Opts(TuneMode.Full, GraphicsApi.Vulkan) with { ShaderCacheWarm = false }, cs, cold);
            T.True(cs.Finished && cr.Final.Api != GraphicsApi.Vulkan, cr.Final.ShortName);
            T.Eq(1, cold.ShaderWarmups, "one shader warm-up");
            T.Eq(2, cold.Launched.Count(l => l.Config.Api == GraphicsApi.Vulkan), "then two short launches, no measured run");
            var warm = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6086) { WarmupReadFrames = true };
            Run(Opts(TuneMode.Full, GraphicsApi.Vulkan) with { ShaderCacheWarm = false }, NewState(), warm);
            T.True(warm.Launched.First(l => l.Config.Api == GraphicsApi.Vulkan).Purpose == RunPurpose.Measure, "frames read: the warm-up was Vulkan's first launch");

            var none = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6090) { OutcomeOnLaunch = (_, _, _) => NoFrames() };
            string? message = null;
            try { Run(Opts(TuneMode.Quick, GraphicsApi.Vulkan), NewState(), none); }
            catch (TuneAbortedException ex) { message = ex.Message; }
            T.True(message != null && message.StartsWith("no graphics API could be run and measured: Vulkan: no frames", StringComparison.Ordinal), message ?? "it should stop");
            T.Eq(4, none.Launches, "two launches each");
        });

        T.Run("the API the game uses now crashes every time: the tune goes on with DirectX 11 and says so", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6100)
            {
                OutcomeOnLaunch = (_, c, _) => c.Api == GraphicsApi.Vulkan ? HookCrash() : null,
            };
            var state = NewState();
            var res = Run(Opts(TuneMode.Full, GraphicsApi.Vulkan), state, exec);
            T.True(state.Finished && res.Final.Api != GraphicsApi.Vulkan, "finished on an API that runs: " + res.Final.ShortName);
            int vulkanLaunches = exec.Launched.Count(l => l.Config.Api == GraphicsApi.Vulkan);
            T.Eq(3, vulkanLaunches, "three tries, no retries for a spell: a crash through a hook happens every time");
            T.True(state.Notes.Any(n => n.Contains("could not run Vulkan", StringComparison.Ordinal) && n.Contains("started from DirectX 11", StringComparison.Ordinal)),
                string.Join(" | ", state.Notes));
            var api = state.Comparisons.Single(c => c.Phase == "api");
            T.Eq(GraphicsApi.DX11, api.Baseline.Api, "DirectX 11 took the baseline's place");
            T.True(api.Candidates.Select(c => c.Config.Api).SequenceEqual(new[] { GraphicsApi.DX12 }), "Vulkan is not tried again");
        });

        T.Run("only one API runs: it is tuned; none runs: the tune stops naming each with its reason", () =>
        {
            var only = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6200)
            {
                OutcomeOnLaunch = (_, c, _) => c.Api != GraphicsApi.DX12 ? HookCrash() : null,
            };
            var s1 = NewState();
            var r1 = Run(Opts(TuneMode.Full, GraphicsApi.Vulkan), s1, only);
            T.True(s1.Finished && r1.Final.Api == GraphicsApi.DX12, "DirectX 12, the one that runs: " + r1.Final.ShortName);
            T.True(!s1.Comparisons.Any(c => c.Phase == "api"), "nothing to compare");

            var none = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6300) { OutcomeOnLaunch = (_, _, _) => HookCrash() };
            string? message = null;
            try { Run(Opts(TuneMode.Full, GraphicsApi.Vulkan), NewState(), none); }
            catch (TuneAbortedException ex) { message = ex.Message; }
            T.True(message != null && message.StartsWith("no graphics API could be run and measured: Vulkan: ", StringComparison.Ordinal) &&
                   message.Contains("; DirectX 12: ", StringComparison.Ordinal) && message.Contains("; DirectX 11: ", StringComparison.Ordinal), message ?? "it should stop");
            T.Eq(9, none.Launches, "three tries each, nothing more");
        });

        T.Run("a quick tune on Vulkan that crashes: DirectX 11 is tuned", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6400)
            {
                OutcomeOnLaunch = (_, c, _) => c.Api == GraphicsApi.Vulkan ? HookCrash() : null,
            };
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, GraphicsApi.Vulkan), state, exec);
            T.True(state.Finished && res.Final.Api == GraphicsApi.DX11, res.Final.ShortName);
        });

        T.Section("overlay and capture hooks");

        T.Run("after their programs are closed, a failed run is tried again and not held against the setting", () =>
        {
            int closedOn = 0;
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 6500)
            {
                // The first launch of 3 workers crashes through the hooks; the user agrees to close them (HooksClosed).
                OutcomeOnLaunch = (n, c, p) =>
                {
                    if (closedOn != 0 || p != RunPurpose.Measure || c.IsStock || c.Workers != 3) return null;
                    closedOn = n;
                    var o = HookCrash();
                    o.HooksClosed = true;
                    return o;
                },
            };
            var state = NewState();
            Run(Opts(TuneMode.Quick, GraphicsApi.DX11), state, exec);
            T.True(closedOn > 0 && state.Finished, "it happened, and the tune finished");
            var w3 = state.Comparisons.First(c => c.Phase == "workers").Candidates.Single(c => c.Config.Workers == 3);
            T.True(w3.FailReason == null && w3.Rounds.Count >= 1, "3 workers measured, not dropped");
            var failed = state.Runs.Single(r => r.CrashHooks != null);
            T.True(!failed.Counted && failed.Hooks!.SequenceEqual(Hooks), "the failed run is kept with its hooks, not counted");
        });

        T.Run("what a failed run says about the hooks in the game", () =>
        {
            var crash = new RunOutcome { Hooks = new() { "OBS Studio (game capture)", "Overwolf (game capture)", "NVIDIA's in-game overlay (capture)" },
                                         CrashHooks = new() { "OBS Studio (game capture)", "Overwolf (game capture)" } };
            T.Eq(" (the crash went through OBS Studio's game capture and Overwolf's game capture: close them or turn them off for SCP:SL)",
                FailureText.Hooks(crash, crashed: true), "the hooks the crash went through");
            var frozen = new RunOutcome { Frozen = true, Hooks = new() { "OBS Studio (game capture)", "NVIDIA's in-game overlay (capture)" } };
            T.Eq(" (loaded into the game: OBS Studio (game capture); overlay and capture hooks are a common cause of freezes: close them if it happens again)",
                FailureText.Hooks(frozen, crashed: false), "NVIDIA's overlay (on most NVIDIA PCs) is left out of the list");
            T.Eq("", FailureText.Hooks(new RunOutcome { Hooks = new() { "NVIDIA's in-game overlay (capture)" } }, crashed: true), "only the common one: nothing");
            T.Eq("NVIDIA's in-game overlay", PlayerLogParser.Possessive("NVIDIA's in-game overlay (capture)"), "possessive of a possessive");
        });

        T.Run("a Vulkan crash inside implicit layers: named as layers, with the variables that turn them off", () =>
        {
            // OBS Studio's manifest as it installs it (C:\ProgramData\obs-studio-hook\obs-vulkan64.json), Steam's overlay
            // (only when Steam turns it on), and a manifest with two layers (its names and variable made up), one a meta
            // layer without a DLL.
            const string obs = "{ \"file_format_version\": \"1.1.2\", \"layer\": { \"name\": \"VK_LAYER_OBS_HOOK\", \"type\": \"GLOBAL\", " +
                               "\"library_path\": \".\\\\graphics-hook64.dll\", \"api_version\": \"1.3.0\", \"implementation_version\": \"1\", " +
                               "\"description\": \"Open Broadcaster Software hook\", \"functions\": { \"vkNegotiateLoaderLayerInterfaceVersion\": \"OBS_Negotiate\" }, " +
                               "\"disable_environment\": { \"DISABLE_VULKAN_OBS_CAPTURE\": \"1\" } } }";
            const string steam = "{ \"file_format_version\": \"1.0.0\", \"layer\": { \"name\": \"VK_LAYER_VALVE_steam_overlay_64\", " +
                                 "\"library_path\": \"SteamOverlayVulkanLayer64.dll\", \"enable_environment\": { \"ENABLE_VK_LAYER_VALVE_steam_overlay_1\": \"1\" }, " +
                                 "\"disable_environment\": { \"DISABLE_VK_LAYER_VALVE_steam_overlay_1\": \"1\" } } }";
            const string two = "{ \"file_format_version\": \"1.0.1\", \"layers\": [ { \"name\": \"VK_LAYER_OW_HOOK\", \"library_path\": " +
                               "\"C:/Program Files (x86)/Overwolf/0.169.0.22/obs/data/obs-plugins/win-capture/ow-graphics-hook64.dll\", " +
                               "\"disable_environment\": { \"DISABLE_VULKAN_OW_OBS_CAPTURE\": \"1\" } }, { \"name\": \"VK_LAYER_META\", \"component_layers\": [ \"x\" ] } ] }";
            var layers = VulkanLayer.Parse(obs).Concat(VulkanLayer.Parse(steam)).Concat(VulkanLayer.Parse(two)).ToList();
            T.Eq(3, layers.Count, "the meta layer (no DLL) is left out");
            T.Eq("graphics-hook64.dll", layers[0].LibraryFile, "a relative library path: its file name");
            T.Eq("DISABLE_VULKAN_OBS_CAPTURE=1", layers[0].Off, "OBS's variable");
            T.True(layers[0].AlwaysOn && !layers[1].AlwaysOn, "Steam's overlay loads only when Steam turns it on");
            T.Eq("ow-graphics-hook64.dll", layers[2].LibraryFile, "a full path with forward slashes: its file name");

            var hooks = new List<string> { "OBS Studio (game capture)", "Overwolf (game capture)" };
            var matched = VulkanLayer.Match(hooks, layers);
            T.Eq(2, matched.Count, "both crash hooks are layers");
            T.Eq(0, VulkanLayer.Match(hooks, layers.Take(2).Skip(1).ToList()).Count, "an enable-only layer does not count");

            var crash = new RunOutcome
            {
                Hooks = hooks, CrashHooks = hooks, CrashLayers = matched.Select(m => m.Hook).ToList(),
                LayersOff = matched.Select(m => m.Layer.Off!).ToList(),
            };
            T.True(crash.CrashOnlyInLayers, "every crash hook is a layer");
            T.Eq(" (the crash went through OBS Studio's game capture and Overwolf's game capture: on Vulkan they load into every game as layers, with their " +
                 "programs closed too; to play SCP:SL on Vulkan, set the environment variables DISABLE_VULKAN_OBS_CAPTURE=1 and DISABLE_VULKAN_OW_OBS_CAPTURE=1 " +
                 "(Windows: \"Edit environment variables for your account\") or uninstall them)", FailureText.Hooks(crash, crashed: true), "layers");
            var one = new RunOutcome { CrashHooks = new() { "OBS Studio (game capture)" }, CrashLayers = new() { "OBS Studio (game capture)" } };
            T.Eq(" (the crash went through OBS Studio's game capture: on Vulkan it loads into every game as a layer, with its program closed too; to play " +
                 "SCP:SL on Vulkan, uninstall it)", FailureText.Hooks(one, crashed: true), "no variable known");
            var mixed = new RunOutcome { CrashHooks = hooks, CrashLayers = new() { "OBS Studio (game capture)" } };
            T.True(!mixed.CrashOnlyInLayers && FailureText.Hooks(mixed, crashed: true).EndsWith("close them or turn them off for SCP:SL)", StringComparison.Ordinal),
                "one hook is not a layer: closing may help");

            // Overwolf's own manifests: its capture layer is another DLL than the hook in the crash, which it loads; its overlay is a layer too.
            const string overwolf = "{ \"file_format_version\": \"1.1.2\", \"layer\": { \"name\": \"VK_LAYER_OW_OBS_HOOK\", \"library_path\": \".\\\\ow-graphics-vulkan.dll\", " +
                                    "\"disable_environment\": { \"DISABLE_VULKAN_OW_OBS_CAPTURE\": \"1\" } } }";
            const string overlay = "{ \"file_format_version\": \"1.1.2\", \"layer\": { \"name\": \"VK_LAYER_OW_OVERLAY\", \"library_path\": \"..\\\\owclient.dll\", " +
                                   "\"disable_environment\": { \"DISABLE_VULKAN_OW_OVERLAY_LAYER\": \"1\" } } }";
            var real = VulkanLayer.Parse(obs).Concat(VulkanLayer.Parse(overwolf)).Concat(VulkanLayer.Parse(overlay)).ToList();
            T.Eq("DISABLE_VULKAN_OBS_CAPTURE=1,DISABLE_VULKAN_OW_OBS_CAPTURE=1", string.Join(",", VulkanLayer.Match(hooks, real).Select(m => m.Layer.Off)), "the hook in the crash is found through its layer");

            // What a run on Vulkan starts the game without: capture and overlay layers that are always on and name a variable. Not
            // the graphics driver's own layers, not Steam's overlay, not ReShade, and not one without a variable.
            VulkanLayer L(string name, string dll, string? off, bool on = true) => new(name, dll, off, off == null ? null : "1", on);
            var installed = real.Concat(VulkanLayer.Parse(steam)).Concat(new[]
            {
                L("VK_LAYER_OBS_HOOK", "graphics-hook64.dll", "DISABLE_VULKAN_OBS_CAPTURE"), L("VK_LAYER_NV_optimus", "nvoglv64.dll", "DISABLE_LAYER_NV_OPTIMUS_1"),
                L("VK_LAYER_AMD_switchable_graphics", "amdvlk64.dll", "DISABLE_LAYER_AMD_SWITCHABLE_GRAPHICS_1"), L("VK_LAYER_reshade", "ReShade64.dll", "DISABLE_VK_LAYER_reshade_1"),
                L("VK_LAYER_CFX", "cfx_osd_vklayer.dll", null), L("VK_LAYER_MEDAL", "medal-hook64-v2.dll", "DISABLE_MEDAL", on: false),
            }).ToList();
            T.Eq("OBS Studio DISABLE_VULKAN_OBS_CAPTURE=1|Overwolf DISABLE_VULKAN_OW_OBS_CAPTURE=1|Overwolf DISABLE_VULKAN_OW_OVERLAY_LAYER=1",
                string.Join("|", VulkanLayer.KeptOut(installed).Select(k => k.Program + " " + k.Layer.Off)), "what is kept out, every variable once");
        });

        T.Run("Vulkan without capture layers: said in the report, with what playing on it needs when it is the result", () =>
        {
            var vk = new TuneConfig { Api = GraphicsApi.Vulkan, Workers = 4 };
            RunRecord R(int i, TuneConfig c, bool layers) => new()
            {
                Index = i, Counted = true, Valid = true, Config = c, ConfigHash = c.Hash,
                LayersKeptOut = layers ? new() { "OBS Studio", "Overwolf" } : null, LayersKeptOutBy = layers ? new() { "DISABLE_VULKAN_OBS_CAPTURE=1", "DISABLE_VULKAN_OW_OBS_CAPTURE=1" } : null,
            };
            var s = new TuneState { Kind = "tune", Profile = ProfileTests.Ryzen7600X(), GameApi = GraphicsApi.DX11, Finished = true, Final = vk with { Api = GraphicsApi.DX11 } };
            s.Runs.Add(R(1, s.Final, false));
            T.True(TuneSummary.VulkanLayers(s) == null, "no Vulkan run with layers: nothing to say");
            s.Runs.Add(R(2, vk, true));
            const string measured = "the Vulkan runs left out the capture layers of OBS Studio and Overwolf: they load into every Vulkan game, also with the program closed, and on 5 users' " +
                                    "PCs SCP:SL crashed in a call that went through such a layer";
            T.Eq(measured, TuneSummary.VulkanLayers(s), "another result: only how it was measured");
            s.Final = vk;
            T.Eq(measured + ". To play on Vulkan, keep them out too: set the environment variables DISABLE_VULKAN_OBS_CAPTURE=1 and DISABLE_VULKAN_OW_OBS_CAPTURE=1 (Windows: \"Edit " +
                 "environment variables for your account\"), then restart Steam", TuneSummary.VulkanLayers(s), "Vulkan won: what it needs");
            s.AppliedChanges.Add("Windows account: OBS Studio and Overwolf's capture layers off for Vulkan games (DISABLE_VULKAN_OBS_CAPTURE=1, DISABLE_VULKAN_OW_OBS_CAPTURE=1)");
            T.Eq(measured, TuneSummary.VulkanLayers(s), "the tool turned them off: nothing left to do");
            s.AppliedChanges.Clear();
            s.GameApi = GraphicsApi.Vulkan;
            T.Eq(measured, TuneSummary.VulkanLayers(s), "a game that ran on Vulkan already runs with them");
            T.True(ReportBuilder.Html(s).Contains("left out the capture layers", StringComparison.Ordinal) && ReportBuilder.Text(s).Contains("Vulkan   The Vulkan runs left out", StringComparison.Ordinal),
                "in both reports");
        });

        T.Section("join failures in words");

        T.Run("where the game got stuck, whether the server saw it, and the --join-timeout hint only when it may be slow", () =>
        {
            var q = TimeSpan.FromSeconds(41);
            var w = TimeSpan.FromSeconds(62);
            // The i7-14700K's DirectX launches: "Connection IP set", then nothing; the server never saw it; the window hung.
            T.Eq("the game froze while connecting (it had begun, but the benchmark server never saw it arrive): its window stopped responding and its log had not changed for 41 s",
                FailureText.Join(JoinStage.LoadingMap, reachedServer: false, frozen: true, stalled: true, q, w), "frozen");
            T.Eq("benchmark did not start: the client did not join within 62 s (it was still connecting: it had begun, but the benchmark server never saw it arrive, and its log had not changed for 41 s)",
                FailureText.Join(JoinStage.LoadingMap, reachedServer: false, frozen: false, stalled: true, q, w), "stuck: no hint");
            T.Eq("benchmark did not start: the client did not join within 62 s (it was still loading the map; raise the limit with --join-timeout if this PC is just slow)",
                FailureText.Join(JoinStage.LoadingMap, reachedServer: true, frozen: false, stalled: false, q, w), "still loading: maybe slow");
            T.True(FailureText.Join(JoinStage.LoggingIn, true, false, true, q, w).EndsWith("for 41 s; raise the limit with --join-timeout if this PC is just slow)", StringComparison.Ordinal),
                "logging in: the login servers can be slow");
        });
    }
}
