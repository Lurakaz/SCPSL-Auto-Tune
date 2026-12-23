using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Tests;

/// <summary>Noise model for simulated runs.</summary>
public sealed record NoiseModel(string Name, double AvgSd, double LowSd, double Low01Sd, bool Uniform, Func<double, double> Drift);

/// <summary>A fake executor: each "run" takes 2 simulated minutes and returns truth x drift x noise.</summary>
public sealed class SimExecutor : IRunExecutor
{
    private readonly Func<TuneConfig, (double Avg, double Low1, double Low01)> _truth;
    private readonly NoiseModel _noise;
    private readonly Random _rng;
    private readonly DateTime _t0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private double _minutes;
    public int MeasuredRuns { get; private set; }
    public int Launches { get; private set; }
    public int ShaderWarmups { get; private set; }
    public double RunMinutes { get; init; } = 2.0;
    public int FailEveryNth { get; init; }
    public int? ThrowAfterRuns { get; init; }
    /// <summary>Configs the simulated game cannot start with (every launch fails).</summary>
    public Func<TuneConfig, bool>? FailWhen { get; init; }
    /// <summary>Configs the simulated game runs differently than asked (another API or threading mode).</summary>
    public Func<TuneConfig, bool>? RejectWhen { get; init; }
    /// <summary>Configs whose measured runs come out pinned at a frame-rate cap.</summary>
    public Func<TuneConfig, bool>? CapWhen { get; init; }
    /// <summary>
    /// A failed outcome for launch n (1-based) of a config and purpose (a crash through a capture hook, a freeze...), or
    /// null to run it as usual. Its times are filled in.
    /// </summary>
    public Func<int, TuneConfig, RunPurpose, RunOutcome?>? OutcomeOnLaunch { get; init; }
    /// <summary>Every launch, in order.</summary>
    public List<(TuneConfig Config, RunPurpose Purpose)> Launched { get; } = new();
    /// <summary>Measured runs carry a per-second course (the real scene's shape at the run's average, 2% noise per second).</summary>
    public bool Traces { get; init; }
    /// <summary>Noise of the course per second (fraction; the reference PC: about 0.02).</summary>
    public double TraceNoise { get; init; } = 0.02;
    /// <summary>A dip in the course of launch n (1-based, every launch counted): start second, length, drop (fraction).</summary>
    public Func<int, (int Start, int Length, double Drop)?>? DipOnLaunch { get; init; }
    /// <summary>CPU cores other programs use during launch n (null: not reported).</summary>
    public Func<int, double?>? BackgroundOnLaunch { get; init; }
    /// <summary>Calls of <see cref="WaitForQuietPcAsync"/>.</summary>
    public int QuietChecks { get; private set; }
    private Random? _traceRng;
    /// <summary>Unmeasured launches (the first launch of each graphics API).</summary>
    public int ThrowawayLaunches { get; private set; }

    private readonly int _seed;

    public SimExecutor(Func<TuneConfig, (double, double, double)> truth, NoiseModel noise, int seed)
    {
        _truth = truth;
        _noise = noise;
        _rng = new Random(seed);
        _seed = seed;
    }

    public double ElapsedMinutes => _minutes;

    private double N(double sd)
    {
        if (_noise.Uniform) return (_rng.NextDouble() * 2 - 1) * sd * Math.Sqrt(3);
        double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return sd * Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    public Task<RunOutcome> RunAsync(TuneConfig config, RunRequest request, CancellationToken ct)
    {
        if (ThrowAfterRuns is int n && Launches >= n) throw new OperationCanceledException("simulated crash");
        Launches++;
        Launched.Add((config, request.Purpose));
        var start = _t0.AddMinutes(_minutes);
        double len = request.Purpose == RunPurpose.Throwaway ? RunMinutes * 0.6 : RunMinutes;
        _minutes += len;
        var mid = start.AddMinutes(len * 0.6);
        if (request.Purpose == RunPurpose.Measure) MeasuredRuns++;
        if (OutcomeOnLaunch?.Invoke(Launches, config, request.Purpose) is { } custom)
        {
            custom.StartUtc = start;
            custom.EndUtc = start.AddMinutes(0.5);
            return Task.FromResult(custom);
        }
        if (FailEveryNth > 0 && Launches % FailEveryNth == 0)
            return Task.FromResult(new RunOutcome { Ok = false, StartupFailure = true, FailReason = "benchmark did not start (simulated no-join)", StartUtc = start, EndUtc = start.AddMinutes(len) });
        if (StartupFailOnLaunch?.Invoke(Launches) == true)
            return Task.FromResult(new RunOutcome { Ok = false, StartupFailure = MarkStartupFailures, FailReason = "the game closed while loading the map without an error message (simulated)", StartUtc = start, EndUtc = start.AddMinutes(0.5) });
        if (request.Purpose == RunPurpose.Measure && FocusLostOnLaunch?.Invoke(Launches, config) == true)
            return Task.FromResult(new RunOutcome { Ok = false, FocusLost = true, FocusLostTo = "Discord", FocusPct = 40,
                FailReason = "the game window lost focus to Discord during the measurement (simulated)", StartUtc = start, EndUtc = start.AddMinutes(1.2) });
        if (FailWhen != null && FailWhen(config))
            return Task.FromResult(new RunOutcome { Ok = false, StartupFailure = true, FailReason = "the game exited before its window appeared (simulated)", StartUtc = start, EndUtc = start.AddMinutes(0.5) });
        if (RejectWhen != null && RejectWhen(config))
            return Task.FromResult(new RunOutcome { Ok = false, Rejected = true, FailReason = "the game ran another mode (simulated)", StartUtc = start, EndUtc = start.AddMinutes(1) });
        if (CapWhen != null && CapWhen(config) && request.Purpose == RunPurpose.Measure)
            return Task.FromResult(new RunOutcome { Ok = false, Fatal = true, Capped = true, FailReason = "frame rate is pinned at ~144 FPS (simulated)", StartUtc = start, EndUtc = start.AddMinutes(len) });
        if (request.Purpose == RunPurpose.Throwaway) ThrowawayLaunches++;
        var (a, l, l01) = _truth(config);
        double drift = _noise.Drift((mid - _t0).TotalMinutes);
        double common = N(_noise.AvgSd);
        var stats = new FrameStats
        {
            Frames = (int)(a * 60),
            AvgFps = a * drift * (1 + common),
            Low1Fps = l * drift * (1 + 0.5 * common + N(_noise.LowSd)),
            Low01Fps = l01 * drift * (1 + 0.5 * common + N(_noise.Low01Sd)),
        };
        int[]? trace = null;
        if (Traces && request.Purpose == RunPurpose.Measure)
        {
            _traceRng ??= new Random(_seed ^ 0x5A5A);
            trace = DisturbanceTests.Course(stats.AvgFps, _traceRng, TraceNoise);
            if (DipOnLaunch?.Invoke(Launches) is var (ds, dl, dd))
                for (int k = ds; k < ds + dl && k < trace.Length; k++) trace[k] = (int)Math.Round(trace[k] * (1 - dd));
        }
        return Task.FromResult(new RunOutcome
        {
            Ok = true,
            Stats = stats,
            FocusPct = 100,
            MainThreadCpuPct = MainThreadPct,
            GpuBusyPct = GpuPct,
            StartUtc = start,
            EndUtc = start.AddMinutes(len),
            MeasureMidUtc = mid,
            FramesPerSecond = trace,
            BackgroundCores = request.Purpose == RunPurpose.Measure ? BackgroundOnLaunch?.Invoke(Launches) : null,
            ServerCores = request.Purpose == RunPurpose.Measure ? ServerCores : null,
            ProcessCpuCores = request.Purpose == RunPurpose.Measure ? GameCores : null,
            GameVersion = GameVersion,
            CpuLimit = config.AffinityMask == 0 ? CpuLimit : null,
            PriorityOther = config.HighPriority ? null : PriorityOther,
            PriorityBy = config.HighPriority ? null : PriorityBy,
            PriorityResets = config.HighPriority || PriorityOther == null ? null : PriorityResets,
            PriorityPartial = config.HighPriority ? PriorityPartial : null,
            CpuMhz = request.Purpose == RunPurpose.Measure ? ClockOnLaunch?.Invoke(Launches, stats.AvgFps) : null,
            PriorityLeft = config.HighPriority ? null : PriorityLeft,
            Screen = ScreenOf?.Invoke(config) ?? "",
            ScreenFellBack = FellBackOnLaunch?.Invoke(Launches, config) == true,
        });
    }

    /// <summary>The screen mode the simulated game's log names for a config (null: it does not say).</summary>
    public Func<TuneConfig, string>? ScreenOf { get; init; }
    /// <summary>Launch n (1-based, every launch counted) could not switch to exclusive full screen.</summary>
    public Func<int, TuneConfig, bool>? FellBackOnLaunch { get; init; }

    /// <summary>Launch n with this config loses the game window's focus (someone used the PC).</summary>
    public Func<int, TuneConfig, bool>? FocusLostOnLaunch { get; init; }
    /// <summary>What another program kept setting of the priority, which the runs at normal priority left to it (null: nothing).</summary>
    public string? PriorityLeft { get; init; }
    /// <summary>Calls of <see cref="WaitForIdleUserAsync"/>.</summary>
    public int IdleWaits { get; private set; }

    public Task WaitForIdleUserAsync(CancellationToken ct)
    {
        IdleWaits++;
        return Task.CompletedTask;
    }

    /// <summary>The CPUs another program (such as Process Lasso) keeps the simulated game on ("0-5"; null: every CPU).</summary>
    public string? CpuLimit { get; init; }
    /// <summary>What another program changed of the simulated game's priorities in runs at normal priority (null: nothing).</summary>
    public string? PriorityOther { get; init; }
    /// <summary>What may have done it (null: not found, or as in older versions).</summary>
    public string? PriorityBy { get; init; }
    /// <summary>How often each such run set its priority back during the measurement (null: as in older versions).</summary>
    public int? PriorityResets { get; init; }
    /// <summary>The parts of high priority Windows did not keep in runs at high priority (null: all of it held).</summary>
    public string? PriorityPartial { get; init; }
    /// <summary>The CPU clock (MHz) of launch n with the frame rate it measured (null: not reported).</summary>
    public Func<int, double, double?>? ClockOnLaunch { get; init; }

    /// <summary>CPU cores the simulated benchmark server uses in each measured run (null: not recorded).</summary>
    public double? ServerCores { get; init; }
    /// <summary>CPU cores the simulated game uses in each measured run (null: not recorded).</summary>
    public double? GameCores { get; init; }
    /// <summary>How busy the simulated game's main thread and the GPU are in each run (null: not measured).</summary>
    public double? MainThreadPct { get; init; } = 98.5;
    public double? GpuPct { get; init; } = 56;
    /// <summary>The game version the simulated runs' Player.log reports.</summary>
    public string GameVersion { get; init; } = "";
    /// <summary>Launch n (1-based, every launch counted) fails before the benchmark starts, whatever the settings.</summary>
    public Func<int, bool>? StartupFailOnLaunch { get; init; }
    /// <summary>
    /// False: those failures are not marked as startup failures, so the tuner treats them like any failure (the rules
    /// of version 1.1.0, for comparison).
    /// </summary>
    public bool MarkStartupFailures { get; init; } = true;

    public Task WaitForQuietPcAsync(CancellationToken ct)
    {
        QuietChecks++;
        return Task.CompletedTask;
    }

    public Task<bool> ShaderWarmupAsync(TuneConfig config, CancellationToken ct)
    {
        ShaderWarmups++;
        _minutes += 8;
        return Task.FromResult(true);
    }

    /// <summary>What the shader warm-up says about reading the game's frames (null: not checked).</summary>
    public bool? WarmupReadFrames { get; init; }
}

public sealed class SilentUi : ITunerUi
{
    public List<string> Notes { get; } = new();
    public void Phase(string title, string detail) { }
    public void Section(string title, string detail) { }
    public void Note(string message) => Notes.Add(message);
    public void Outcome(string message) => Notes.Add(message);
    public List<string> Warnings { get; } = new();
    public void Warn(string message) => Warnings.Add(message);
    public void RunStarted(RunProgress progress) { }
    public void RunFinished(RunProgress progress, RunOutcome outcome, double? provisionalDeltaPct) { }
    public void ComparisonDone(ComparisonRecord comparison) { }
}

public sealed class NullStore : ISessionStore
{
    public int Saves;
    public void Save(TuneState state) => Saves++;
}

public static class SimulationTests
{
    /// <summary>
    /// Truth model of the reference PC (Ryzen 5 7600X, RTX 4070 SUPER, DDR5-6000) from the spec's measurements.
    /// Vulkan w4 m6 no-sync is the known best; DX11 w2 m3 late-update is the DX11 best.
    /// </summary>
    public static (double, double, double) ReferenceTruth(TuneConfig c)
    {
        if (c.Api == GraphicsApi.Vulkan || c.Api == GraphicsApi.DX12)
        {
            double avg = 133.8, low = 72, low01 = 45;
            if (c.IsStock) return (avg / 1.053, low / 1.06, low01 / 1.06);
            avg *= c.Workers switch { 4 => 1.0, 3 => 0.973, 5 => 0.989, 2 => 0.95, 6 => 0.978, 7 => 0.965, _ => 0.94 };
            // Unity runs 0-2 as mode 3 while graphics jobs are on; graphics jobs off (render thread) measured -3%.
            int mode = c.GfxJobs == 1 && c.ThreadingMode is 0 or 1 or 2 ? 3 : c.ThreadingMode;
            (double ma, double ml) = c.GfxJobs == 0 ? (0.97, 1 / 1.06) : mode switch { 6 => (1.0, 1.0), 3 => (1.0, 1 / 1.06), _ => (0.965, 0.95) };
            avg *= ma; low *= ml; low01 *= ml;
            if (c.JobsSync != null) { avg *= 0.99; low *= 0.99; }
            if (c.Api == GraphicsApi.DX12) avg *= 0.95;
            // Measured on the reference PC: no spinning -4%; 250 µs, 2 ms and 1 background worker were noise.
            if (c.SpinTimeNs == 0) { avg *= 0.96; low *= 0.96; low01 *= 0.96; }
            return (avg, low, low01);
        }
        else
        {
            double avg = 116.7, low = 64, low01 = 40;
            if (c.IsStock) return (avg / 1.06, low / 1.06, low01 / 1.06);
            avg *= c.Workers switch { 2 => 1.0, 1 => 0.96, 3 => 0.98, 4 => 0.97, _ => 0.94 };
            if (c.ThreadingMode != 3) { avg *= 0.97; low *= 0.97; }
            if (c.JobsSync == null) { avg /= 1.019; low /= 1.03; low01 /= 1.03; }
            if (c.SpinTimeNs == 0) { avg *= 0.96; low *= 0.96; low01 *= 0.96; }
            return (avg, low, low01);
        }
    }

    private static TuneState NewState(SystemProfile p) => new() { SessionId = "sim", Profile = p };

    public static readonly NoiseModel Gauss1 = new("gauss sd 1.0%, no drift", 0.010, 0.025, 0.06, false, _ => 1.0);

    public static IEnumerable<NoiseModel> NoiseModels()
    {
        yield return Gauss1;
        yield return new NoiseModel("uniform +/-2%", 0.02 / Math.Sqrt(3), 0.025, 0.06, true, _ => 1.0);
        yield return new NoiseModel("gauss 1.0% + linear drift 3%/h", 0.010, 0.025, 0.06, false, t => 1.0 + 0.03 * t / 60.0);
        yield return new NoiseModel("gauss 1.0% + warm-up drift 3% (tau 10 min)", 0.010, 0.025, 0.06, false, t => 1.0 - 0.03 * Math.Exp(-t / 10.0));
        yield return new NoiseModel("gauss 1.25%", 0.0125, 0.03, 0.07, false, _ => 1.0);
    }

    /// <summary>Runs one A/A comparison (identical truth, different hashes); returns the verdict.</summary>
    public static (Verdict Verdict, int Runs) RunAA(NoiseModel noise, int seed)
    {
        var p = ProfileTests.Ryzen7600X();
        var a = PriorRules.For(GraphicsApi.DX11, p).Config;
        var a2 = a with { BackgroundWorkers = 3 }; // different hash, identical truth below
        var exec = new SimExecutor(_ => (116.7, 64, 40), noise, seed);
        var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true }, NewState(p), exec, new SilentUi(), new NullStore());
        var rec = tuner.CompareAsync("aa", "A/A", a, new[] { a2 }, CancellationToken.None).GetAwaiter().GetResult();
        return (rec.Candidates[0].Decision.Verdict, exec.MeasuredRuns);
    }

    public static void All()
    {
        T.Section("A/A false-positive rate (acceptance criterion 3: no winner in >= 95% of trials)");
        const int trials = 4000;
        foreach (var noise in NoiseModels())
        {
            var model = noise;
            T.Run($"A/A under {model.Name}", () =>
            {
                int wins = 0, extra = 0;
                for (int i = 0; i < trials; i++)
                {
                    var (v, runs) = RunAA(model, 1000 + i);
                    if (v == Verdict.Win) wins++;
                    if (runs > 5) extra++;
                }
                double fp = 100.0 * wins / trials;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        false winners {fp:0.00}% ({wins}/{trials}), extra rounds {100.0 * extra / trials:0.0}%"));
                T.True(fp <= 5.0, $"false-positive rate {fp:0.00}% must be <= 5%");
            });
        }

        T.Run("a noisy PC (2% per run): measured noise keeps false winners and tune errors down", () =>
        {
            var noisy = Experiments.Gauss(2.0);
            var fixedRule = new DecisionOptions { NoiseReferenceAvgPct = 1e9, NoiseReferenceLow1Pct = 1e9 };
            int n = 1500, wins = 0, winsFixed = 0;
            for (int i = 0; i < n; i++)
            {
                if (Experiments.Trial(noisy, new DecisionOptions(), 1.0, 3, 60000 + i) == Verdict.Win) wins++;
                if (Experiments.Trial(noisy, fixedRule, 1.0, 3, 60000 + i) == Verdict.Win) winsFixed++;
            }
            double fp = 100.0 * wins / n, fpFixed = 100.0 * winsFixed / n;
            var tunes = Experiments.QuickTunes(noisy, new DecisionOptions(), 100, 61000);
            var tunesFixed = Experiments.QuickTunes(noisy, fixedRule, 100, 61000);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"        identical configs, 4th comparison of a session: false winners {fpFixed:0.0}% -> {fp:0.0}%; quick tunes on the known best {tunesFixed.Best:0}% -> {tunes.Best:0}% (fixed -> noise-scaled thresholds)"));
            T.True(fp <= 9.0 && fp < 0.6 * fpFixed, $"false winners {fp:0.0}% (fixed thresholds: {fpFixed:0.0}%)");
            T.True(tunes.Best >= 93 && tunes.Best > tunesFixed.Best, $"known best in {tunes.Best:0}% of tunes (fixed thresholds: {tunesFixed.Best:0}%)");
        });

        T.Run("a quiet PC (0.5% per run): thresholds go down from earlier comparisons, so smaller real gains are found", () =>
        {
            var quiet = Experiments.Gauss(0.5);
            // What the lowered thresholds add by themselves: without the small but certain gains, which find some of these too.
            var on = DecisionOptions.Before;
            var off = on with { MinAvgScale = 1.0 };
            int n = 800;
            int aaOn = 0, gOn = 0, gOff = 0, sameFirst = 0;
            for (int i = 0; i < n; i++)
            {
                if (Experiments.Trial(quiet, on, 1.0, 3, 90000 + i) == Verdict.Win) aaOn++;
                if (i < n / 2)
                {
                    if (Experiments.Trial(quiet, on, 1.0125, 7, 91000 + i) == Verdict.Win) gOn++;
                    if (Experiments.Trial(quiet, off, 1.0125, 7, 91000 + i) == Verdict.Win) gOff++;
                }
                if (i < 300 && Experiments.Trial(quiet, on, 1.0125, 0, 92000 + i) == Experiments.Trial(quiet, off, 1.0125, 0, 92000 + i)) sameFirst++;
            }
            double fp = 100.0 * aaOn / n, found = 200.0 * gOn / n, foundOff = 200.0 * gOff / n;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"        identical configs (4th comparison): false winners {fp:0.0}%; a real +1.25% gain (8th comparison) found in {foundOff:0}% -> {found:0}%"));
            T.True(fp <= 2.5, $"false winners {fp:0.0}% at 0.5% noise");
            T.True(found >= 50 && found >= 2 * foundOff, $"+1.25% found in {found:0}% (thresholds not lowered: {foundOff:0}%)");
            T.Eq(300, sameFirst, "the first comparison of a session decides as before (no earlier data to lower them)");

            var tOn = Experiments.PlantedTunes(quiet, on, 120, 93000);
            var tOff = Experiments.PlantedTunes(quiet, off, 120, 93000);
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"        full tunes with planted +1.2% / +1.0% gains: found {tOff.Bg:0}% / {tOff.Spin:0}% -> {tOn.Bg:0}% / {tOn.Spin:0}%, a value without a gain adopted in {tOn.Wrong:0}%"));
            T.True(tOn.Bg >= 40 && tOn.Bg + tOn.Spin > tOff.Bg + tOff.Spin + 30, "full tunes find small real gains far more often");
            T.True(tOn.Wrong <= 5, $"values without a gain adopted in {tOn.Wrong:0}% of tunes");
        });

        T.Run("lowered thresholds keep false winners low at 1% noise and with warm-up drift", () =>
        {
            var on = new DecisionOptions();
            int n = 600, w1 = 0, wd = 0;
            var drift = Experiments.Gauss(0.5) with { Drift = t => 1.0 - 0.03 * Math.Exp(-t / 10.0) };
            for (int i = 0; i < n; i++)
            {
                if (Experiments.Trial(Experiments.Gauss(1.0), on, 1.0, 7, 94000 + i) == Verdict.Win) w1++;
                if (Experiments.Trial(drift, on, 1.0, 7, 95000 + i) == Verdict.Win) wd++;
            }
            double f1 = 100.0 * w1 / n, fd = 100.0 * wd / n;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        8th comparison, identical configs: false winners {f1:0.0}% (1% noise), {fd:0.0}% (0.5% noise + 3% warm-up drift)"));
            T.True(f1 <= 5 && fd <= 5, "at most 5%");
        });

        T.Run("the session noise estimate follows the real noise and is in the report", () =>
        {
            foreach (var (sd, lo, hi) in new[] { (1.0, 0.7, 1.35), (2.0, 1.5, 2.5) })
            {
                var est = new List<double>();
                for (int i = 0; i < 40; i++)
                {
                    var state = NewState(ProfileTests.Ryzen7600X());
                    new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, state,
                        new SimExecutor(ReferenceTruth, Experiments.Gauss(sd), 62000 + i), new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                    est.Add(state.NoiseAvgPct ?? double.NaN);
                    // Fewer than before 1.9's last change: what starts slower gets one round.
                    T.True(state.NoiseSamples >= 2, $"{state.NoiseSamples} observations");
                    T.True(state.Comparisons.All(c => c.NoiseAvgPct is > 0), "every comparison records the noise it was decided with");
                }
                est.Sort();
                double median = est[est.Count / 2];
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        real noise {sd:0.0}%: estimated {median:0.00}% (median of 40 quick tunes, range {est[0]:0.00}-{est[^1]:0.00}%)"));
                T.True(median >= lo && median <= hi, $"median estimate {median:0.00}% for {sd:0.0}% noise");
            }
        });

        T.Section("simulated quick tune on the reference PC (acceptance criterion 2)");
        T.Run("quick tune lands on Vulkan w4 m6 (no gfx-jobs-sync) within the time budget", () =>
        {
            int ok = 0, within1 = 0, n = 300;
            double bestAvg = ReferenceTruth(new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 4 }).Item1;
            var minutes = new List<double>();
            var runCounts = new List<int>();
            var finals = new Dictionary<string, int>();
            for (int i = 0; i < n; i++)
            {
                var p = ProfileTests.Ryzen7600X();
                var exec = new SimExecutor(ReferenceTruth, Gauss1, 7 + i);
                var state = NewState(p);
                // The criterion is about the boot.config search; the informational CPU affinity and priority checks after it are
                // timed in ExtrasTests.
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Quick, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true,
                    AffinityCheck = AffinityCheck.Off, PriorityCheck = false }, state, exec, new SilentUi(), new NullStore());
                var res = tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                finals[res.Final.ShortName] = finals.GetValueOrDefault(res.Final.ShortName) + 1;
                if (res.Final.ShortName == "vulkan w4 m6") ok++;
                if (ReferenceTruth(res.Final).Item1 >= bestAvg * 0.99) within1++;
                minutes.Add(exec.ElapsedMinutes);
                runCounts.Add(exec.MeasuredRuns);
            }
            minutes.Sort();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"        known best in {ok}/{n}, within 1% of it in {within1}/{n}; measured runs median {runCounts.OrderBy(x => x).ElementAt(n / 2)}, max {runCounts.Max()}; " +
                $"simulated time (2 min/run) median {minutes[n / 2]:0} min, 95th pct {minutes[(int)(n * 0.95)]:0} min"));
            Console.WriteLine("        finals: " + string.Join(", ", finals.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} x{kv.Value}")));
            T.True(within1 >= n * 0.95, "within 1% of the known best in >= 95% of trials");
            T.True(ok >= n * 0.9, "exactly the known best in >= 90% of trials");
            T.True(minutes[n / 2] <= 80, "median duration <= 80 min at 2 min per run");
        });

        T.Run("forced DX11 tune lands on DX11 w2 m3 (job batching off, the DX11 start: no effect in this truth); with --extras, late-update sync found where it is faster", () =>
        {
            // Users' PCs: late-update sync made no difference (1.6 starts without it, 1.7 checks it only with --extras). The
            // reference PC measured +1.9% with it: that truth here, where the sync check (one quick round, then a full
            // comparison when promising) must find it.
            int ok = 0, late = 0, n = 200;
            var sync = ExtrasSelection.Parse("sync");
            for (int i = 0; i < n; i++)
            {
                var exec = new SimExecutor(ReferenceTruth, Gauss1, 99 + i);
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.DX11, ShaderCacheWarm = true, AssumeYes = true, Extras = sync }, NewState(ProfileTests.Ryzen7600X()), exec, new SilentUi(), new NullStore());
                var res = tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                if (res.Final.ShortName is "dx11 w2 m3 late nobatch" or "dx11 w2 m3 nobatch") ok++;
                if (res.Final.ShortName == "dx11 w2 m3 late nobatch") late++;
            }
            int plain = 0;
            for (int i = 0; i < 40; i++)
            {
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.DX11, ShaderCacheWarm = true, AssumeYes = true }, NewState(ProfileTests.Ryzen7600X()),
                    new SimExecutor(ReferenceTruth, Gauss1, 2099 + i), new SilentUi(), new NullStore());
                if (tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult().Final.ShortName == "dx11 w2 m3 nobatch") plain++;
            }
            T.True(plain >= 38, $"without --extras: the DX11 start, sync left to Unity, in {plain}/40");
            Console.WriteLine($"        late-update sync (+1.9% in this truth) found in {late}/{n}");
            T.True(ok >= n * 0.95, $"the DX11 start's workers, mode and batching in {ok}/{n}");
            T.True(late >= n * 0.5, $"late-update sync found in {late}/{n}");
            // Without the effect (users' PCs), the check rarely adopts it.
            int adopted = 0;
            for (int i = 0; i < n; i++)
            {
                var exec = new SimExecutor(c => ReferenceTruth(c with { JobsSync = ManagedKeys.LateUpdateSync }), Gauss1, 1099 + i);
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.DX11, ShaderCacheWarm = true, AssumeYes = true, Extras = sync }, NewState(ProfileTests.Ryzen7600X()), exec, new SilentUi(), new NullStore());
                if (tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult().Final.JobsSync != null) adopted++;
            }
            T.True(adopted <= n * 0.05, $"late-update sync without an effect adopted in {adopted}/{n}");
        });

        T.Run("full tune compares Vulkan, DX12 and DX11 (the game's API as baseline), leaves mode 2 and the fine-tuning checks out, lands within 1% of the known best", () =>
        {
            int ok = 0, n = 100;
            double bestAvg = ReferenceTruth(new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 4 }).Item1;
            var finals = new Dictionary<string, int>();
            var minutes = new List<double>();
            for (int i = 0; i < n; i++)
            {
                var exec = new SimExecutor(ReferenceTruth, Gauss1, 300 + i);
                var state = NewState(ProfileTests.Ryzen7600X());
                // Half the trials play on DX11 (also what an unset API means), half on Vulkan.
                GraphicsApi? current = i % 2 == 0 ? null : GraphicsApi.Vulkan;
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Full, CurrentApi = current, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore());
                var res = tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                finals[res.Final.ShortName] = finals.GetValueOrDefault(res.Final.ShortName) + 1;
                if (ReferenceTruth(res.Final).Item1 >= bestAvg * 0.99) ok++;
                minutes.Add(exec.ElapsedMinutes);
                T.True(state.ExtraResults.Any(r => r.Id == "sync" && r.Outcome == ExtraOutcome.Skipped) &&
                       state.ExtraResults.Any(r => r.Id == "batching" && r.Outcome == ExtraOutcome.Skipped),
                    "job batching and sync left out, and listed as not tested (--extras all runs them since 1.7)");
                T.True(state.Runs.All(r => r.Config.IsStock || r.Config.ThreadingMode != 2), "6 cores: mode 2 left out (slower in every tune that measured it)");
                var api = state.Comparisons.Single(c => c.Phase == "api");
                var expectedBase = current ?? GraphicsApi.DX11;
                T.True(api.Baseline.Api == expectedBase && api.Candidates.Count == 2 && api.Candidates.All(k => k.Config.Api != expectedBase),
                    "all three APIs, the game's API as baseline");
            }
            minutes.Sort();
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        simulated time median {minutes[n / 2]:0} min, 95th pct {minutes[(int)(n * 0.95)]:0} min"));
            Console.WriteLine("        finals: " + string.Join(", ", finals.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} x{kv.Value}")));
            T.True(ok >= n * 0.9, $"within 1% of the known best in {ok}/{n}");
        });

        T.Run("every API gets one unmeasured launch before its first measured run; quick tunes compare no APIs", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 401);
            var state = NewState(ProfileTests.Ryzen7600X());
            new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Full, CurrentApi = GraphicsApi.Vulkan, ShaderCacheWarm = false, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.Eq(1, exec.ShaderWarmups, "one Vulkan shader warm-up");
            foreach (var api in new[] { GraphicsApi.DX11, GraphicsApi.DX12 })
            {
                var first = state.Runs.First(r => r.Config.Api == api);
                T.True(first.Role == "throwaway" && !first.Counted, $"{api}: first launch not measured");
            }
            T.True(state.Runs.First(r => r.Config.Api == GraphicsApi.Vulkan).Counted, "Vulkan: the shader warm-up was its first launch");
            T.Eq(2, exec.ThrowawayLaunches, "one unmeasured launch each for DX11 and DX12");

            var quick = NewState(ProfileTests.Ryzen7600X());
            var qe = new SimExecutor(ReferenceTruth, Gauss1, 402);
            var res = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Quick, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, quick, qe, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(quick.Comparisons.All(c => c.Phase != "api"), "quick tune: no API comparison");
            T.True(quick.Runs.All(r => r.Config.Api == GraphicsApi.Vulkan || r.Config.IsStock), "quick tune stays on the chosen API");
            T.Eq(GraphicsApi.Vulkan, res.Final.Api, "the chosen API");

            var auto = NewState(ProfileTests.Ryzen7600X());
            var ae = new SimExecutor(ReferenceTruth, Gauss1, 403);
            var autoRes = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Quick, ShaderCacheWarm = true, AssumeYes = true }, auto, ae, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.Eq(GraphicsApi.DX11, autoRes.Final.Api, "a quick tune without a chosen API stays on the game's API (DX11 when not set), never the reference PC's");
            T.Eq(1, qe.ThrowawayLaunches, "one unmeasured launch (cold start)");
        });

        T.Run("failed runs are retried and never counted", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 11) { FailEveryNth = 4 };
            var state = NewState(ProfileTests.Ryzen7600X());
            var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore());
            tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            var failed = state.Runs.Where(r => r.FailReason != null).ToList();
            T.True(failed.Count > 0, "some runs failed");
            T.True(failed.All(r => !r.Counted && !r.Valid), "failed runs not counted");
            foreach (var c in state.Comparisons)
                T.True(c.RunIndexes.All(i => state.Runs[i - 1].Valid), "comparisons use only valid runs");
        });

        T.Run("a candidate the game keeps failing with is dropped and the tune goes on", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 13) { FailWhen = c => !c.IsStock && c.Workers == 5 };
            var state = NewState(ProfileTests.Ryzen7600X());
            var res = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(state.Finished, "the tune finished");
            var workers = state.Comparisons.First(c => c.Phase == "workers");
            var w5 = workers.Candidates.Single(c => c.Config.Workers == 5);
            T.True(w5.FailReason != null, "the failing candidate is marked failed");
            T.Eq(3, exec.Launched.Count(l => l.Config.Workers == 5 && !l.Config.IsStock), "a candidate that fails to start gets two tries, then one last try after a check launch without it");
            T.True(res.Final.Workers != 5, "never adopted");
        });

        T.Run("a candidate the game does not run as asked is dropped at once (the 1.2 full-tune abort)", () =>
        {
            // A 4-core CPU: a full tune measures mode 2 there, the way Unity runs it (without graphics jobs), in a quick round.
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 14) { RejectWhen = c => !c.IsStock && c.ThreadingMode == 2 };
            var state = NewState(AffinityTests.Prof(AffinityTests.I12100()));
            new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Full, CurrentApi = GraphicsApi.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(state.Finished, "the tune finished");
            var mode = state.Comparisons.First(c => c.Phase == "mode-screen");
            T.True(mode.Candidates.Single(c => c.Config.ThreadingMode == 2).FailReason != null, "mode 2 marked failed");
            T.True(mode.Candidates.All(c => c.Config.ThreadingMode != 2 || c.Config.GfxJobs == 0), "never with graphics jobs on (Unity runs that as mode 3)");
            T.Eq(1, exec.Launched.Count(l => l.Config.ThreadingMode == 2), "no retry for a config the game does not run");
        });

        T.Run("a candidate that pins the frame rate is dropped; a pinned baseline stops the tune", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 17) { CapWhen = c => !c.IsStock && c.Workers == 5 };
            var state = NewState(ProfileTests.Ryzen7600X());
            new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(state.Finished, "the tune finished");
            var w5 = state.Comparisons.First(c => c.Phase == "workers").Candidates.Single(c => c.Config.Workers == 5);
            T.True(w5.FailReason != null, "the pinned candidate is dropped");
            T.Eq(1, exec.Launched.Count(l => !l.Config.IsStock && l.Config.Workers == 5 && l.Purpose == RunPurpose.Measure), "dropped at once");

            var pinned = new SimExecutor(ReferenceTruth, Gauss1, 18) { CapWhen = _ => true };
            var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, NewState(ProfileTests.Ryzen7600X()), pinned, new SilentUi(), new NullStore());
            T.Throws<TuneAbortedException>(() => tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult(), "a pinned baseline (VSync) stops the tune");
            T.Eq(1, pinned.Launched.Count(l => l.Purpose == RunPurpose.Measure), "at once, without retries");
        });

        T.Run("an API the game cannot run is left out of the API comparison", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 15) { RejectWhen = c => c.Api == GraphicsApi.DX12 };
            var state = NewState(ProfileTests.Ryzen7600X());
            var res = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Mode = TuneMode.Full, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            var api = state.Comparisons.First(c => c.Phase == "api");
            T.True(api.Candidates.Single(c => c.Config.Api == GraphicsApi.DX12).FailReason != null, "DX12 failed");
            T.Eq(1, exec.Launched.Count(l => l.Config.Api == GraphicsApi.DX12), "one launch, no measured DX12 runs");
            T.Eq(GraphicsApi.Vulkan, res.Final.Api, "Vulkan still wins");
            var m = SLAutoTune.Core.Report.ApiMeasurement.FromState(state, "full tune")!;
            T.True(m.Clear && m.Fastest == GraphicsApi.Vulkan && m.For(GraphicsApi.DX12)!.Failed, "measurement: Vulkan clearly fastest, DX12 failed");
            T.Eq<GraphicsApi?>(GraphicsApi.Vulkan, m.Recommended, "recommended from the measurement");
        });

        T.Run("a baseline that keeps failing stops the tune", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 12) { FailEveryNth = 1 };
            var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true }, NewState(ProfileTests.Ryzen7600X()), exec, new SilentUi(), new NullStore());
            T.Throws<TuneAbortedException>(() => tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult(), "abort");
        });

        T.Run("resume after a crash replays finished comparisons without re-running them", () =>
        {
            var state = NewState(ProfileTests.Ryzen7600X());
            // A quick DX11 tune on this PC: 1 unmeasured launch, the worker comparison (5 runs), the final check (5): crash in the final check.
            var crashing = new SimExecutor(ReferenceTruth, Gauss1, 21) { ThrowAfterRuns = 8 };
            var t1 = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true }, state, crashing, new SilentUi(), new NullStore());
            T.Throws<OperationCanceledException>(() => t1.RunAsync(CancellationToken.None).GetAwaiter().GetResult(), "crash");
            int doneComparisons = state.Comparisons.Count;
            T.True(doneComparisons >= 1, "at least one comparison finished before the crash");
            int runsBefore = state.Runs.Count;
            var doneIds = state.Comparisons.Select(c => c.Id).ToHashSet();
            var json = SLAutoTune.Core.Util.Json.Serialize(state);
            var restored = SLAutoTune.Core.Util.Json.Deserialize<TuneState>(json)!;
            var resumed = new SimExecutor(ReferenceTruth, Gauss1, 22);
            var t2 = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true }, restored, resumed, new SilentUi(), new NullStore());
            var res = t2.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            T.True(res.Final != null, "finished");
            T.True(restored.Comparisons.Take(doneComparisons).All(c => c.Candidates.Count > 0 || c.Summary.Length > 0), "old comparisons kept");
            var again = restored.Runs.Skip(runsBefore).Where(r => doneIds.Contains(r.ComparisonId)).ToList();
            T.Eq(0, again.Count, "no comparison that finished before the crash is measured again");
            T.True(restored.Comparisons.Count(c => doneIds.Contains(c.Id)) == doneComparisons, "each kept once");
        });

        T.Run("session state survives JSON round trip", () =>
        {
            var exec = new SimExecutor(ReferenceTruth, Gauss1, 31);
            var state = NewState(ProfileTests.Ryzen7600X());
            new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
            var back = SLAutoTune.Core.Util.Json.Deserialize<TuneState>(SLAutoTune.Core.Util.Json.Serialize(state))!;
            T.Eq(state.Final!.Hash, back.Final!.Hash, "final");
            T.Eq(state.Runs.Count, back.Runs.Count, "runs");
            T.Eq(state.Comparisons[0].Candidates[0].Decision.Verdict, back.Comparisons[0].Candidates[0].Decision.Verdict, "verdict");
            var txt = SLAutoTune.Core.Report.ReportBuilder.Text(back);
            T.True(txt.Contains("RESULT") && txt.Contains("WHAT WAS TESTED") && txt.Contains("Job workers"), "report sections");
            T.True(txt.Contains("vs Northwood's stock boot.config") || txt.Contains("rule-based config is kept"), "headline");
            T.True(txt.Contains("scpsl-auto-tune restore"), "undo command in report");
            T.True(txt.Contains("STARTING POINT", StringComparison.Ordinal) && back.PriorReasons.Count > 1 &&
                   back.PriorReasons.All(r => string.Join(" ", txt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Contains(r[..Math.Min(40, r.Length)], StringComparison.Ordinal)),
                "the starting point's reasons are in the report");
            T.True(SLAutoTune.Core.Report.ReportBuilder.Html(back).Contains("<h2>Starting point</h2>", StringComparison.Ordinal), "and in the html report");
            var html = SLAutoTune.Core.Report.ReportBuilder.Html(back);
            T.True(html.StartsWith("<!DOCTYPE html>"), "html");
        });
    }
}
