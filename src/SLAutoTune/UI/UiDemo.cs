using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.UI;

/// <summary>
/// ui-demo [apitest|bench|affinity|record|priority] [--full] [--api X] [--borderless] [--game-settings] [--measure ms] (not
/// listed in help): plays a simulated tune (--borderless: of a game set to exclusive full screen; --game-settings: with the
/// game settings step), API test, A/B test, CPU affinity and priority test or match recording, or shows Game priority's card,
/// with made-up numbers so the console UI can be previewed without the game. It launches nothing and touches no files.
/// </summary>
public static class UiDemo
{
    public static async Task<int> RunAsync(App app, CancellationToken ct)
    {
        var ui = app.Ui;
        bool full = app.Args.Has("full");
        int delayMs = app.Args.GetInt("measure", 150);
        var api = app.Args.Get("api") is string a ? Commands.TuneCommand.ParseApi(a) : ApiChoice.Vulkan;
        var profile = DemoProfile();
        bool borderless = app.Args.Has("borderless");
        // --game-settings, or with only one of the two left to change: --game-settings=icons, --game-settings=animation.
        var tweaks = !app.Args.Has("game-settings") ? null : new GameTweakState(
            app.Args.Get("game-settings") == "icons" ? GameTweaks.AnimationVeryLow : GameTweaks.AnimationDefault, 6, app.Args.Get("game-settings") == "animation" ? 0 : 6);
        if (borderless || tweaks != null)
            profile.Game = new GameInfo { Screen = borderless ? ScreenMode.Exclusive : ScreenMode.Borderless, LastLogWidth = 2560, LastLogHeight = 1440, Tweaks = tweaks };
        string what = app.Args.Positionals.FirstOrDefault()?.ToLowerInvariant() ?? "";
        if (what is "apitest" or "bench")
            return await CompareDemoAsync(app, profile, delayMs, what == "apitest", ct);
        if (what == "record")
            return await RecordDemoAsync(app, delayMs, ct);
        if (what == "affinity")
            return await AffinityDemoAsync(app, delayMs, ct);
        if (what == "priority")
            return PriorityDemo(app);
        if (what == "menu")
        {
            // The main menu as it looks now, without waiting for a choice.
            Entry.DrawMenu(app, null);
            return 0;
        }
        if (what == "hooks")
        {
            // The real check (it may close programs, as it asks): programs that hook into games, and DLLs in a folder.
            ui.Title($"programs that hook into the game {ui.G.Dot} check", "SCPSL Auto-Tune " + App.Version);
            var closed = Commands.HookCheck.BeforeSession(app, app.Args.Get("game-dir") ?? Environment.CurrentDirectory);
            ui.Info(closed.Count > 0 ? "Closed: " + string.Join(", ", closed) : "Nothing closed.");
            return 0;
        }
        ui.Title($"{(full ? "full" : "quick")} tune {ui.G.Dot} demo with made-up numbers", "SCPSL Auto-Tune " + App.Version);
        ui.Warn("Demo: nothing is launched and no file is changed; the numbers are simulated.");
        var state = new TuneState { SessionId = "ui-demo", SessionDir = Path.GetTempPath(), Profile = profile, CreatedUtc = DateTime.UtcNow, ToolVersion = App.Version };
        // --current vulkan|dx12: the API the game uses now (a quick tune with --api auto then measures it against DirectX 11).
        GraphicsApi? current = app.Args.Get("current")?.ToLowerInvariant() switch
        {
            "vulkan" => GraphicsApi.Vulkan,
            "dx12" => GraphicsApi.DX12,
            _ => null,
        };
        var options = new TuneOptions
        {
            Mode = full ? TuneMode.Full : TuneMode.Quick, Api = full ? ApiChoice.Auto : api, CurrentApi = current, ShaderCacheWarm = !full, AssumeYes = true,
            TryBorderless = borderless, TryTweaks = tweaks?.Open ?? GameTweak.None,
        };
        if (borderless)
        {
            profile.Monitor = new MonitorInfo(2560, 1440, 165, 165);
            var (text, yes, _) = Commands.ScreenModeStep.Words(profile, "About 5-10 minutes more");
            ui.Choose("Your game runs in exclusive full screen. Measure borderless full screen too?",
                new[] { ("Yes, use the faster one", yes), ("No, keep exclusive full screen", "DirectX 11 is measured the way your game runs now") }, 0, text, allowBack: true);
        }
        if (tweaks != null)
        {
            var (question, detail, answers) = Commands.GameSettingsStep.Words(tweaks);
            ui.Choose(question, answers.Select(x => (x.Label, x.Note)).ToArray(), 0, detail, allowBack: true);
        }
        ui.Heading("Ready check");
        foreach (var item in new[]
                 {
                     ReadyRules.Limits(new FrameLimits(true, null)), ReadyRules.Driver(null), ReadyRules.Power(false, false),
                     ReadyRules.Monitor(new MonitorInfo(2560, 1440, 60, 165)), ReadyRules.Background(0.31, "Discord 0.12", Bench.BenchRunner.QuietLimitCores),
                 })
            Commands.ReadyCheck.Show(ui, item);
        var tuner = new Tuner(options, state, new DemoExecutor(delayMs, ui) { Exclusive = borderless }, ui, new NullStore());
        try
        {
            await tuner.RunAsync(ct);
        }
        catch (TuneAbortedException ex)
        {
            state.Aborted = true;
            state.AbortReason = ex.Message;
        }
        profile.Game = new GameInfo { Limits = new FrameLimits(true, null), Screen = borderless ? ScreenMode.Exclusive : null, Tweaks = tweaks };
        profile.Monitor = new MonitorInfo(2560, 1440, 165, 165);
        ResultView.Tune(ui, state, Path.Combine(Path.GetTempPath(), "ui-demo"));
        return 0;
    }

    /// <summary>
    /// A match recording ("ui-demo record") with made-up numbers: started at a round restart, two rounds, half a minute
    /// unfocused, stopped by hand.
    /// </summary>
    private static async Task<int> RecordDemoAsync(App app, int delayMs, CancellationToken ct)
    {
        var ui = app.Ui;
        ui.Title($"match recording {ui.G.Dot} demo with made-up numbers", "SCPSL Auto-Tune " + App.Version);
        ui.Warn("Demo: nothing is launched or recorded; the numbers are simulated.");
        const string Map = "SceneLoaded 2. Facility", Restart = "Server is performing a full round restart. Reconnection time: 5.";
        var session = new MatchSession(MatchStart.Restart, MatchStop.Manual);
        session.Replay(Map);
        session.ReplayDone(0);
        var timeline = new (double At, string? Line, bool Focused)[]
        {
            (40, null, true), (100, Restart, true), (112, null, true), (118, Map, true), (125, null, true), (300, null, true),
            (410, null, false), (900, Restart, true), (915, Map, true), (1200, null, true),
        };
        foreach (var (at, line, focused) in timeline)
        {
            if (line != null && session.Line(line, at) is string said) ui.Ok(said);
            ui.Status(Commands.RecordCommand.StatusText(1234, session, at, at < session.SettledAt, focused, 141, Math.Max(0, at - 128 - (at > 430 ? 32 : 0))));
            await Task.Delay(delayMs * 4, ct);
        }
        session.UserStop(1500);
        ui.Line();
        var rng = new Random(7);
        var presents = new List<double>();
        for (double t = 0; t < 1500;)
        {
            bool loading = (t >= 100 && t < 118) || (t >= 900 && t < 915);
            double fps = loading ? 20 : t < 900 ? 140 + 12 * Math.Sin(t / 37) : 118 + 10 * Math.Sin(t / 29);
            t += 1 / fps * (1 + 0.08 * (rng.NextDouble() - 0.5)) + (rng.NextDouble() < 0.00002 ? 0.11 : 0);
            presents.Add(t);
        }
        var focus = new List<(double, bool)>();
        for (int i = 0; i < 15000; i++) focus.Add((i / 10.0, !(i >= 4000 && i < 4300)));
        var summary = session.Analyze(presents, focus, "DXGI Present_Start/Stop");
        Commands.RecordCommand.ShowSummary(ui, summary, "Vulkan", "4 job workers, threading mode 6", Path.Combine(Path.GetTempPath(), "ui-demo-record"), "CPUs 2-15 (of 0-15)", limits: "VSync (165 Hz)");
        return 0;
    }

    /// <summary>The graphics API test ("ui-demo apitest") or an A/B test ("ui-demo bench") with made-up numbers.</summary>
    private static async Task<int> CompareDemoAsync(App app, SystemProfile profile, int delayMs, bool apitest, CancellationToken ct)
    {
        var ui = app.Ui;
        var state = new TuneState { Kind = apitest ? "apitest" : "bench", SessionId = "ui-demo", SessionDir = Path.GetTempPath(), Profile = profile, CreatedUtc = DateTime.UtcNow, Rounds = 2, ToolVersion = App.Version };
        var options = new TuneOptions { Rounds = 2, AssumeYes = true };
        var tuner = new Tuner(options, state, new DemoExecutor(delayMs, ui), ui, new NullStore());
        ComparisonRecord rec;
        if (apitest)
        {
            var configs = Tuner.ApiOrder(GraphicsApi.DX11).Select(x => PriorRules.For(x, profile).Config).ToList();
            state.Prior = configs[0];
            ui.Title($"graphics API test {ui.G.Dot} demo with made-up numbers", "SCPSL Auto-Tune " + App.Version);
            ui.Phase("Graphics API test", string.Join(" vs ", configs.Select(c => c.Api.DisplayName())));
            rec = await tuner.CompareAsync("apitest", "graphics API", configs[0], configs.Skip(1).ToList(), ct);
            state.Finished = true;
            ResultView.ApiTest(ui, state, Path.Combine(Path.GetTempPath(), "ui-demo"));
        }
        else
        {
            var a = PriorRules.For(GraphicsApi.Vulkan, profile).Config;
            var b = a with { Workers = 5 };
            state.Prior = a;
            ui.Title($"A/B test {ui.G.Dot} demo with made-up numbers", "SCPSL Auto-Tune " + App.Version);
            ui.Phase("A/B test", $"{a.ShortName} vs {b.ShortName}");
            rec = await tuner.CompareAsync("bench", "manual A/B", a, new[] { b }, ct);
            state.Finished = true;
            ResultView.Bench(ui, state, Path.Combine(Path.GetTempPath(), "ui-demo"));
        }
        return rec.Candidates.Count > 0 ? 0 : 1;
    }

    /// <summary>The CPU affinity test ("ui-demo affinity") on a Ryzen 7 7700 with made-up numbers.</summary>
    private static async Task<int> AffinityDemoAsync(App app, int delayMs, CancellationToken ct)
    {
        var ui = app.Ui;
        var profile = DemoProfile();
        var cores = Enumerable.Range(0, 8).Select(i => 3UL << (2 * i)).ToList();
        profile.Cpu = new CpuInfo
        {
            Name = "AMD Ryzen 7 7700 8-Core Processor", Vendor = CpuVendor.Amd, PhysicalCores = 8, Threads = 16, PerformanceCores = 8, ProcessorGroups = 1,
            AllMask = 0xFFFF, FirstCoreMask = 0x3, CoreMasks = cores,
            L3Domains = new() { new L3Domain { Index = 0, SizeBytes = 32L * 1024 * 1024, Cores = 8, Threads = 16, Mask = 0xFFFF } },
        };
        var sets = CpuAffinity.TestOptions(profile.Cpu, out _);
        var config = PriorRules.For(GraphicsApi.DX11, profile).Config;
        ui.Title($"CPU affinity test {ui.G.Dot} demo with made-up numbers", "SCPSL Auto-Tune " + App.Version);
        ui.Warn("Demo: nothing is launched and no file is changed; the numbers are simulated.");
        Commands.AffinityCommand.ShowPlan(ui, profile, sets, SLAutoTune.Core.Report.ConfigText.Describe(config), 3, warmup: false, named: false);
        var state = new TuneState { Kind = "affinity", SessionId = "ui-demo", SessionDir = Path.GetTempPath(), Profile = profile, CreatedUtc = DateTime.UtcNow, Rounds = 3, ToolVersion = App.Version, Prior = config };
        var tuner = new Tuner(new TuneOptions { Rounds = 3, AssumeYes = true }, state, new DemoExecutor(delayMs, ui), ui, new NullStore());
        ui.Phase("CPU affinity test", $"every CPU vs {string.Join("; ", sets.Select(o => o.Label))}");
        await tuner.AffinityTestAsync(config, sets, ct, runsAfter: 6);
        ui.Phase("High priority test", $"on every CPU: Windows' default priorities vs high priority ({GamePriority.Words})");
        await tuner.PriorityTestAsync(config, ct);
        state.Finished = true;
        ResultView.AffinityTest(ui, state, Path.Combine(Path.GetTempPath(), "ui-demo"));
        return 0;
    }

    /// <summary>Game priority's card ("ui-demo priority") as it looks when it is on, with made-up history and conflicts.</summary>
    private static int PriorityDemo(App app)
    {
        var ui = app.Ui;
        ui.Title($"Game priority {ui.G.Dot} demo with made-up numbers", "SCPSL Auto-Tune " + App.Version);
        ui.Warn("Demo: nothing is installed or changed; the state is made up.");
        string exe = @"C:\Program Files (x86)\Steam\steamapps\common\SCP Secret Laboratory\SCPSL.exe";
        var settings = new GamePrioritySettings
        {
            GameExe = exe, HighPriority = true, Cpus = "FFFC",
            BootConfig = new() { new BootLine("job-worker-count", "3"), new BootLine("gfx-threading-mode", "3") }, BootConfigEngine = "6000.0.43f1",
        };
        var started = DateTime.UtcNow.AddMinutes(-42);
        var status = new GamePriorityAgentStatus
        {
            AgentVersion = App.Version,
            Settings = settings.Words,
            LastGame = new GamePriorityAgentStatus.GameStart
            {
                Pid = 12345, StartedUtc = started, StartedBy = "steam.exe", SetAfterSec = 0.6,
                Set = { "CPU priority High", "I/O priority High", "priority boost on", "CPUs 2-15", "GPU priority High (4 s after the game started)" },
                Changes = { "CPU priority Normal 31 s after the game started (another program, or the game itself, changed it): set again" },
                CheckedUtc = DateTime.UtcNow.AddMinutes(-2),
            },
            BootConfigSetUtc = DateTime.UtcNow.AddHours(-20),
            BootConfigChanges = new() { "job-worker-count: (absent) -> 3", "job-batching: (absent) -> 0" },
        };
        var state = new Priority.GamePriorityService.State(true, true, settings, true, status, null);
        var measured = new PriorityMeasurement { MeasuredUtc = DateTime.UtcNow.AddDays(-1), Source = "quick tune", Outcome = AffinityOutcome.NoGain, AvgPct = 0.4, Low1Pct = 1.2, Rounds = 2 };
        var cpus = new CpuMeasurement { MeasuredUtc = DateTime.UtcNow.AddDays(-1), Source = "CPU affinity and priority test", Faster = true, Title = "every core but the first", Cpus = "2-15", Mask = "FFFC" };
        Commands.PriorityCommand.StatusCard(ui, state, exe, measured, cpus);
        Commands.PriorityCommand.Conflicts(ui, new List<Priority.GamePriorityConflicts.Conflict>
        {
            Priority.GamePriorityConflicts.LassoConflict(new[]
            {
                new Core.Util.ForeignPriorityRules.Rule("CPU priority", "DefaultPriorities", "normal", true, false),
                new Core.Util.ForeignPriorityRules.Rule("CPU affinity", "DefaultAffinitiesEx", "0,0-15", false, true),
            }, running: true),
            Priority.GamePriorityConflicts.LaunchCpusConflict("", 0xFFFF, 0xFFFC),
        });
        return 0;
    }

    private static SystemProfile DemoProfile() => new()
    {
        Cpu = new CpuInfo
        {
            Name = "AMD Ryzen 5 7600X 6-Core Processor", Vendor = CpuVendor.Amd, PhysicalCores = 6, Threads = 12, PerformanceCores = 6, ProcessorGroups = 1,
            AllMask = 0xFFF, FirstCoreMask = 0x3, CoreMasks = Enumerable.Range(0, 6).Select(i => 3UL << (2 * i)).ToList(),
            L3Domains = new() { new L3Domain { Index = 0, SizeBytes = 32L * 1024 * 1024, Cores = 6, Threads = 12, Mask = 0xFFF } },
        },
        Ram = new RamInfo { Modules = { new MemoryModule { Type = "DDR5", SizeMB = 16384, ConfiguredSpeed = 6000 }, new MemoryModule { Type = "DDR5", SizeMB = 16384, ConfiguredSpeed = 6000 } } },
        Gpu = new GpuInfo { Name = "NVIDIA GeForce RTX 4070 SUPER", Vendor = GpuVendor.Nvidia, DriverDisplay = "621.01" },
        Os = new OsInfo { Name = "Windows 11", Build = 26200 },
    };

    private sealed class NullStore : ISessionStore
    {
        public void Save(TuneState state) { }
    }

    /// <summary>A rough model of a PC with 1% noise per run.</summary>
    private sealed class DemoExecutor : IRunExecutor
    {
        private readonly int _delayMs;
        private readonly ConsoleUi _ui;
        private readonly Random _rng = new(20261201);
        private DateTime _clock = DateTime.UtcNow;

        public DemoExecutor(int delayMs, ConsoleUi ui) => (_delayMs, _ui) = (Math.Max(0, delayMs), ui);

        /// <summary>The demo's game is set to exclusive full screen (its log then says so).</summary>
        public bool Exclusive { get; init; }

        /// <summary>A run's stages as the live line shows them, over the demo's time per run (from about 5 s on a frame rate has time to appear).</summary>
        private async Task StagesAsync(double fps, CancellationToken ct)
        {
            await Task.Delay(_delayMs * 2 / 10, ct);
            _ui.RunStage("Joining");
            await Task.Delay(_delayMs * 2 / 10, ct);
            _ui.RunStage("Warm-up");
            await Task.Delay(_delayMs * 2 / 10, ct);
            double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
            double from = Now();
            _ui.RunStage("Measure", () => (1 + (long)((Now() - from) * fps * (1 + 0.03 * Math.Sin(Now()))), Now()));
            await Task.Delay(_delayMs * 4 / 10, ct);
        }

        private double N(double sd)
        {
            double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
            return sd * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
        }

        private static (double Avg, double Low) Truth(TuneConfig c)
        {
            double avg = 133.8, low = 72.0;
            // DirectX 11 waits in every frame in exclusive full screen: 10% faster borderless.
            double api = c.Api switch { GraphicsApi.DX11 => c.Borderless ? 1.0 : 0.905, GraphicsApi.DX12 => 0.95, _ => 0.97 };
            if (c.Tweaks.HasFlag(GameTweak.Animation)) { avg *= 1.08; low *= 1.06; }
            if (c.Tweaks.HasFlag(GameTweak.HotkeyIcons)) { avg *= 1.055; low *= 1.04; }
            if (c.IsStock) return (avg * api / 1.055, low * api / 1.065);
            int bestW = c.Api == GraphicsApi.DX11 ? 2 : 4;
            avg *= api * (1 - 0.025 * Math.Abs(c.Workers - bestW));
            low *= api * (1 - 0.02 * Math.Abs(c.Workers - bestW));
            if (c.Api.IsModern())
            {
                if (c.ThreadingMode == 3) low /= 1.06;
                if (c.ThreadingMode == 2) { avg *= 1.013; low *= 0.977; }
            }
            // As in the tunes users sent in: job batching off a little faster on DirectX 11; late-update sync and the flip
            // model no different.
            if (c.JobBatching == 0 && c.Api == GraphicsApi.DX11) { avg *= 1.008; low *= 1.005; }
            // The CPU affinity test: CPUs 4-15 faster, CPUs 2-15 smoother, one thread per core slower.
            if (c.AffinityMask == 0xFFF0) avg *= 1.035;
            if (c.AffinityMask == 0xFFFC) low *= 1.05;
            if (c.AffinityMask == 0x5554) { avg *= 0.95; low *= 0.97; }
            // High priority: within the noise.
            if (c.HighPriority) { avg *= 1.004; low *= 1.01; }
            return (avg, low);
        }

        private int _measured;

        public async Task<RunOutcome> RunAsync(TuneConfig config, RunRequest request, CancellationToken ct)
        {
            await StagesAsync(Truth(config).Avg, ct);
            var start = _clock;
            _clock = _clock.AddMinutes(1.8);
            // One run in which someone used the PC: not counted, measured again (what 1.5 does with it).
            if (request.Purpose == RunPurpose.Measure && ++_measured == 6)
                return new RunOutcome
                {
                    Ok = false, FocusLost = true, FocusLostTo = "Discord", FocusPct = 71, StartUtc = start, EndUtc = _clock,
                    FailReason = "the game window lost focus to Discord during the measurement (someone used the PC, or a program came to the front); stopped at once",
                };
            var (a, l) = Truth(config);
            double common = N(0.01);
            return new RunOutcome
            {
                Ok = true,
                FocusPct = 100,
                StartUtc = start,
                EndUtc = _clock,
                MeasureMidUtc = start.AddMinutes(1.3),
                Stats = new FrameStats { Frames = (int)(a * 60), AvgFps = a * (1 + common), Low1Fps = l * (1 + 0.5 * common + N(0.015)), Low01Fps = l * 0.7 * (1 + N(0.03)) },
                MainThreadCpuPct = config.Api == GraphicsApi.DX11 && !config.Borderless ? 90 : 98,
                GpuBusyPct = 45,
                CpuMhz = 5050 * (1 + N(0.002)),
                Screen = !Exclusive ? "" : config.Borderless || config.Api == GraphicsApi.Vulkan ? ScreenModes.LogBorderless : ScreenModes.LogExclusive,
            };
        }

        public async Task<bool> ShaderWarmupAsync(TuneConfig config, CancellationToken ct)
        {
            await Task.Delay(_delayMs * 3, ct);
            _clock = _clock.AddMinutes(8);
            return true;
        }
    }
}
