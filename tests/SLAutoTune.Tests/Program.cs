using SLAutoTune.Tests;

if (args.Length >= 2 && args[0] == "--write-session")
{
    // Writes a simulated finished session (for testing the report/apply commands of the real exe).
    // Third argument: "quick" (default: quick Vulkan tune), "extras" (quick DX11 tune where the flip model wins +3%),
    // "full" (full tune: Vulkan vs DX12 vs DX11), "bench" (an A/B test), "apitest" (the graphics API test),
    // "disturbed" (a quiet PC with disturbed runs that are measured again), "startup" (launches that fail before the
    // benchmark starts: one by one, and a spell that leaves a setting not measured), "affinity" (a quick DX11 tune on
    // an i9-13900K that is 4% faster on its P-cores), "affinity-test" (the CPU affinity test on a Ryzen 7 7700), "screen" (a
    // full tune of a game set to exclusive full screen, 10% faster borderless), "screen-apitest" (the same, graphics API test)
    // or "game" (a full tune in which animation quality and the hotkey icons are measured, and win).
    string kind = args.Length > 2 ? args[2] : "quick";
    if (kind is "screen" or "screen-apitest" or "game")
    {
        var sc = kind == "game" ? GameSettingsTests.Session() : ScreenModeTests.Session(kind == "screen-apitest");
        sc.SessionId = "simulated-" + kind;
        sc.SessionDir = args[1];
        sc.CreatedUtc = DateTime.UtcNow;
        Directory.CreateDirectory(args[1]);
        File.WriteAllText(Path.Combine(args[1], "session.json"), SLAutoTune.Core.Util.Json.Serialize(sc));
        Console.WriteLine($"wrote {args[1]}: {kind}, final {sc.Final?.ShortName ?? "-"}, {sc.Runs.Count} runs");
        return 0;
    }
    if (kind == "affinity-test")
    {
        // The CPU affinity test on a Ryzen 7 7700: CPUs 4-15 are 3.5% faster, CPUs 2-15 only smoother, one thread per core slower.
        var at = AffinityTests.AffinityTestState(AffinityTests.R7700());
        at.SessionId = "simulated-affinity-test";
        at.SessionDir = args[1];
        at.ToolVersion = "1.0.0";
        at.SceneVersion = SLAutoTune.Core.Util.BenchScene.Version;
        at.CreatedUtc = DateTime.UtcNow;
        var ae = new SimExecutor(AffinityTests.PerMask(new Dictionary<ulong, (double, double, double)>
        {
            [0xFFFC] = (1.0, 1.06, 1.4), [0xFFF0] = (1.035, 1.03, 1.1), [0x5554] = (0.95, 0.97, 1.0),
        }), SimulationTests.Gauss1, 42) { ServerCores = 0.7, GameCores = 2.5 };
        AffinityTests.RunAffinityTest(at, ae, out _);
        Directory.CreateDirectory(args[1]);
        File.WriteAllText(Path.Combine(args[1], "session.json"), SLAutoTune.Core.Util.Json.Serialize(at));
        Console.WriteLine($"wrote {args[1]}: {kind}, {at.Runs.Count} runs, best {at.AffinityResults.FirstOrDefault(r => r.Best)?.Cpus ?? "-"}");
        return 0;
    }
    var C = SLAutoTune.Core.Config.GraphicsApi.Vulkan;
    var p = kind == "affinity" ? AffinityTests.Prof(AffinityTests.I13900K()) : ProfileTests.Ryzen7600X();
    var state = new SLAutoTune.Core.Search.TuneState { SessionId = "simulated-" + kind, SessionDir = args[1], Profile = p, ToolVersion = "1.0.0", SceneVersion = SLAutoTune.Core.Util.BenchScene.Version, CreatedUtc = DateTime.UtcNow };
    var exec = new SimExecutor(kind == "extras" ? ExtrasTests.Truth(ExtrasTests.RealEffects) : kind == "affinity" ? AffinityTests.WithAffinity(1.04) : SimulationTests.ReferenceTruth,
        kind == "noisy" ? Experiments.Gauss(2.2) : kind == "disturbed" ? Experiments.Gauss(0.5) : SimulationTests.Gauss1, 42)
    {
        // "disturbed": a quiet PC (0.5%) where every 7th launch is slowed down for 5 s and one run has a CPU burst.
        Traces = kind == "disturbed",
        DipOnLaunch = kind == "disturbed" ? k => k % 7 == 0 ? (5 + (k * 11) % 45, 5, 0.25) : null : null,
        BackgroundOnLaunch = kind == "disturbed" ? k => k == 12 ? 1.9 : 0.2 + 0.01 * (k % 5) : kind == "startup" ? _ => 0.24 : null,
        ServerCores = kind is "disturbed" or "startup" ? 0.63 : null,
        GameCores = kind is "disturbed" or "startup" ? 2.3 : null,
        StartupFailOnLaunch = kind == "startup" ? k => k is 6 or 11 or (>= 15 and <= 21) : null,
    };
    var options = new SLAutoTune.Core.Search.TuneOptions
    {
        ShaderCacheWarm = true,
        AssumeYes = true,
        Mode = kind == "full" ? SLAutoTune.Core.Search.TuneMode.Full : SLAutoTune.Core.Search.TuneMode.Quick,
        Api = kind is "extras" or "affinity" ? SLAutoTune.Core.Search.ApiChoice.DX11 : kind == "full" ? SLAutoTune.Core.Search.ApiChoice.Auto : SLAutoTune.Core.Search.ApiChoice.Vulkan,
        CurrentApi = SLAutoTune.Core.Config.GraphicsApi.DX11,
        RetryCooldownSeconds = 0,
    };
    var tuner = new SLAutoTune.Core.Search.Tuner(options, state, exec, new SilentUi(), new NullStore());
    if (kind is "bench" or "apitest")
    {
        state.Kind = kind;
        var a = SLAutoTune.Core.Config.PriorRules.For(C, p).Config;
        var cands = kind == "bench"
            ? new[] { a with { Workers = 5 } }
            : new[] { SLAutoTune.Core.Config.GraphicsApi.DX12, SLAutoTune.Core.Config.GraphicsApi.DX11 }.Select(x => SLAutoTune.Core.Config.PriorRules.For(x, p).Config).ToArray();
        tuner.CompareAsync(kind, kind == "bench" ? "manual A/B" : "graphics API", a, cands, CancellationToken.None, tolerateCandidateFailures: kind == "apitest").GetAwaiter().GetResult();
        state.Finished = true;
    }
    else
    {
        tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
    }
    Directory.CreateDirectory(args[1]);
    File.WriteAllText(Path.Combine(args[1], "session.json"), SLAutoTune.Core.Util.Json.Serialize(state));
    Console.WriteLine($"wrote {args[1]}: {kind}, final {state.Final?.ShortName ?? "-"}, {state.Runs.Count} runs");
    return 0;
}
if (args.Length >= 2 && args[0] == "--report")
{
    // The text report of a session.json (what 'scpsl-auto-tune report' writes as report.txt).
    var st = SLAutoTune.Core.Util.Json.Deserialize<SLAutoTune.Core.Search.TuneState>(File.ReadAllText(args[1]))!;
    // With a second path: the HTML report there.
    if (args.Length >= 3) File.WriteAllText(args[2], SLAutoTune.Core.Report.ReportBuilder.Html(st));
    else Console.WriteLine(SLAutoTune.Core.Report.ReportBuilder.Text(st));
    return 0;
}
if (args.Length >= 2 && args[0] == "--analyze")
{
    // Noise and bottleneck of a real session.json (any version).
    var st = SLAutoTune.Core.Util.Json.Deserialize<SLAutoTune.Core.Search.TuneState>(File.ReadAllText(args[1]))!;
    var n = SLAutoTune.Core.Search.Tuner.MeasureNoise(st);
    Console.WriteLine($"noise: avg {n.AvgPct:0.00}%, 1% low {n.Low1Pct:0.00}% from {n.Samples} observations ({n.Level})");
    st.NoiseAvgPct = n.AvgPct; st.NoiseLow1Pct = n.Low1Pct; st.NoiseSamples = n.Samples;
    Console.WriteLine("noise text: " + SLAutoTune.Core.Report.TuneSummary.Noise(st)?.Value + ": " + SLAutoTune.Core.Report.TuneSummary.Noise(st)?.Meaning);
    Console.WriteLine("limit: " + SLAutoTune.Core.Report.TuneSummary.Bottleneck(st)?.Text);
    return 0;
}
if (args.Length >= 1 && args[0] == "--experiment")
{
    Experiments.Run(args);
    return 0;
}
Console.WriteLine("SCPSL Auto-Tune core tests");
FileFormatTests.All();
ProfileTests.All();
StatsTests.All();
DisturbanceTests.All();
StartupFailureTests.All();
CrashTests.All();
MiscTests.All();
SimulationTests.All();
LadderTests.All();
RobustnessTests.All();
FailureTests.All();
KeepTests.All();
ExtrasTests.All();
AffinityTests.All();
PriorityTests.All();
BuildNameTests.All();
LineTests.All();
SettingsTestTests.All();
LimitTests.All();
ScreenModeTests.All();
GameSettingsTests.All();
ReportTests.All();
return T.Summary();
