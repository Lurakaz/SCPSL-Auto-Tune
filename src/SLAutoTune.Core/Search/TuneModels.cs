using System.Text.Json.Serialization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Core.Search;

[JsonConverter(typeof(JsonStringEnumConverter<TuneMode>))]
public enum TuneMode { Quick, Full }

[JsonConverter(typeof(JsonStringEnumConverter<ApiChoice>))]
public enum ApiChoice { Auto, Vulkan, DX11, DX12 }

/// <summary>Whether a tune measures the game kept on some of the CPUs (see <see cref="Config.CpuAffinity.Plan"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AffinityCheck>))]
public enum AffinityCheck
{
    /// <summary>Quick and full tunes, on CPUs with two CCDs, Intel hybrid CPUs and every other CPU with 6 or more cores.</summary>
    Auto,
    /// <summary>Also on CPUs with 4 or 5 cores (--affinity-check).</summary>
    On,
    /// <summary>Never (--no-affinity-check).</summary>
    Off,
}

[JsonConverter(typeof(JsonStringEnumConverter<RunPurpose>))]
public enum RunPurpose
{
    /// <summary>Unmeasured warm-up launch after a cold start; never counted.</summary>
    Throwaway,
    /// <summary>Measured benchmark run.</summary>
    Measure,
}

public sealed record TuneOptions
{
    public TuneMode Mode { get; init; } = TuneMode.Quick;
    /// <summary>
    /// The API to tune. Auto: the full tune measures all three; a quick tune uses <see cref="CurrentApi"/>. The tool
    /// never picks an API from the reference PC's results.
    /// </summary>
    public ApiChoice Api { get; init; } = ApiChoice.Auto;
    /// <summary>The API the game uses now (null = not set: the game's default, DirectX 11). The full tune's API step uses it as the baseline, so a tie keeps it.</summary>
    public GraphicsApi? CurrentApi { get; init; }
    /// <summary>Pause before retrying a failed run, so a crashed game and its crash handler are gone.</summary>
    public double RetryCooldownSeconds { get; init; } = 5;
    public bool AssumeYes { get; init; }
    public int Rounds { get; init; } = 2;
    /// <summary>Managed keys present in this UnityPlayer.dll. Null = assume all.</summary>
    public HashSet<string>? SupportedKeys { get; init; }
    /// <summary>True when the NVIDIA shader cache is known to be warm for this driver and game build.</summary>
    public bool ShaderCacheWarm { get; init; }
    public bool SkipShaderWarmup { get; init; }
    public DecisionOptions Decision { get; init; } = new();
    /// <summary>Simulations only: use this noise instead of measuring it.</summary>
    public NoiseEstimate? FixedNoise { get; init; }
    /// <summary>Estimated seconds per run, used for the ETA before real durations exist.</summary>
    public double EstimatedRunSeconds { get; init; } = Util.BenchScene.RunMinutes * 60;

    /// <summary>Fine-tuning checks after the core search (job batching, sync, DX11 flip model...): since 1.7 only with --extras all.</summary>
    public ExtrasSelection Extras { get; init; } = ExtrasSelection.Default;
    /// <summary>Key values of the file the session starts from, tool leftovers reverted (see ExtraLedger.BaseValues).</summary>
    public IReadOnlyDictionary<string, string?>? BaseExtraValues { get; init; }
    /// <summary>
    /// The managed and fine-tuning keys of the user's boot.config as it is, nothing reverted (null = not known): what
    /// the game had before the tune. The final check measures the result against it when it differs from the configs it
    /// measures anyway, and the result replaces it only when it is clearly faster.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? CurrentValues { get; init; }
    /// <summary>One-round screen: a candidate goes on to a full comparison if its average is at least this much better...</summary>
    public double ScreenAvgPct { get; init; } = 0.5;
    /// <summary>...or its 1% low is at least this much better with the average not worse than -1%.</summary>
    public double ScreenLow1Pct { get; init; } = 3.0;
    /// <summary>The CPU affinity check after the final check (informational: it never changes the result).</summary>
    public AffinityCheck AffinityCheck { get; init; } = AffinityCheck.Auto;
    /// <summary>The high priority check after the CPU affinity check (informational; off with --no-priority-check).</summary>
    public bool PriorityCheck { get; init; } = true;
    /// <summary>
    /// The game runs in exclusive full screen and the player agreed to switch it to borderless full screen if that is
    /// faster on this PC: DirectX 11 is measured in both (<see cref="ScreenModes"/>), and goes on in the faster one.
    /// </summary>
    public bool TryBorderless { get; init; }
    /// <summary>
    /// The game settings the player agreed to measure and to change if that is faster (<see cref="GameTweaks"/>); only ones
    /// that are not that way already.
    /// </summary>
    public GameTweak TryTweaks { get; init; }
}

/// <summary>What the tuner asks the executor to do for one run.</summary>
public sealed record RunRequest
{
    public int Index { get; init; }
    public RunPurpose Purpose { get; init; }
    public string Phase { get; init; } = "";
    public string Role { get; init; } = "";
    public int Attempt { get; init; } = 1;
}

/// <summary>Result of one launch of the game.</summary>
public sealed class RunOutcome
{
    public bool Ok { get; set; }
    public string? FailReason { get; set; }
    /// <summary>A failure of the environment that stops the whole session (frame rate capped, files not writable...).</summary>
    public bool Fatal { get; set; }
    /// <summary>
    /// The game did not run the requested config (another graphics API or threading mode): retrying will not change
    /// that, but other configs can still be measured, so the tuner drops the candidate instead of stopping.
    /// </summary>
    public bool Rejected { get; set; }
    /// <summary>
    /// A frame-rate limit held the run (also <see cref="Fatal"/>; see <see cref="FrameMath.FindCap"/>). With the baseline
    /// it comes from outside the game (the GPU driver, RivaTuner) and stops the session; with a candidate whose baseline
    /// runs faster than the limit it is that setting's own, and the candidate is dropped.
    /// </summary>
    public bool Capped { get; set; }
    /// <summary>The limit's frame rate, about; also on a run that counts in spite of it (--ignore-cap). Null: no limit found.</summary>
    public double? CapFps { get; set; }
    public FrameStats? Stats { get; set; }
    public double FocusPct { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    /// <summary>Middle of the measurement window (UTC).</summary>
    public DateTime MeasureMidUtc { get; set; }
    public string RunDir { get; set; } = "";
    public double? GpuBusyPct { get; set; }
    public double? MainThreadCpuPct { get; set; }
    public double? ProcessCpuCores { get; set; }
    public string CaptureSource { get; set; } = "";
    public string VerifiedApi { get; set; } = "";
    public string VerifiedThreadingMode { get; set; } = "";
    /// <summary>The screen mode the game got, as its log names it ("ExclusiveFullScreen", "FullScreenWindow"), or "".</summary>
    public string Screen { get; set; } = "";
    /// <summary>
    /// A DirectX 11 run that was meant for exclusive full screen but could not switch to it (another window was in front as
    /// the game started, "Failed to change display to ExclusiveFullscreen"): it measured borderless full screen, which is
    /// about 10% faster on some PCs, so the tuner measures it again.
    /// </summary>
    public bool ScreenFellBack { get; set; }
    public List<string> Notes { get; set; } = new();
    /// <summary>Frames in each second of the measurement (the run's course, see <see cref="Disturbance"/>).</summary>
    public int[]? FramesPerSecond { get; set; }
    /// <summary>
    /// CPU time other programs used during the measurement, in cores (everything except the game, the benchmark server
    /// and this tool; Windows' own work for the game, such as composing its frames, is part of it). Null if unknown.
    /// </summary>
    public double? BackgroundCores { get; set; }
    /// <summary>The programs that used the most of <see cref="BackgroundCores"/> ("MsMpEng 1.1, chrome 0.3").</summary>
    public string? BackgroundTop { get; set; }
    /// <summary>
    /// CPU time the local benchmark server (LocalAdmin and its SCPSL.exe) used during the measurement, in cores. In a
    /// real match the server runs elsewhere, so this is CPU the game competes for only in the benchmark. Null if unknown.
    /// </summary>
    public double? ServerCores { get; set; }
    /// <summary>
    /// How much of the disturbance limits the run's worst stretch used, before the session's own calibration (set by the
    /// tuner when the run could be compared; see <see cref="Disturbance.Calibration"/>).
    /// </summary>
    public double? CourseRatio { get; set; }
    /// <summary>
    /// The run measured fine but something outside the game slowed it down (set by the tuner): not counted, measured
    /// again. <see cref="FailReason"/> says what.
    /// </summary>
    public bool Disturbed { get; set; }
    /// <summary>
    /// The run failed before the benchmark scene was ready: the game closed or crashed while starting, loading the map
    /// or joining, or it did not join in time. On some PCs that happens now and then with any settings (see
    /// <see cref="Tuner"/>), so it is not held against a setting that otherwise runs.
    /// </summary>
    public bool StartupFailure { get; set; }
    /// <summary>
    /// A <see cref="StartupFailure"/> before the game began to connect to the benchmark server: while it was starting
    /// (its graphics device, its shaders), where a graphics API the GPU driver can't run fails; a spell of failed launches
    /// (Steam, the login servers) mostly hits later, while loading the map or logging in.
    /// </summary>
    public bool BeforeConnect { get; set; }
    /// <summary>The run read no frames of the game (or too few to measure): the game ran, but its frames could not be measured.</summary>
    public bool NoFrames { get; set; }
    /// <summary>The game and Unity versions the run's own Player.log reports (empty when it did not say).</summary>
    public string GameVersion { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    /// <summary>The game's exit code when it closed or crashed during the run (null otherwise, or unknown).</summary>
    public int? ExitCode { get; set; }
    /// <summary>
    /// Where the game crashed, as Windows' event log or Unity's crash report recorded it: the module, the exception
    /// code and which of the two said so (null when neither did).
    /// </summary>
    public string? CrashModule { get; set; }
    public int? CrashCode { get; set; }
    public string? CrashSource { get; set; }
    /// <summary>
    /// The CPUs the game could use when another program had limited it to some of them ("0-7"; such as Process Lasso);
    /// null when it could use every CPU or the run kept it on CPUs of its own (<see cref="TuneConfig.AffinityMask"/>).
    /// </summary>
    public string? CpuLimit { get; set; }
    /// <summary>Why no crash record was found for a crash, when that is known ("Windows Error Reporting is turned off ...").</summary>
    public string? CrashNote { get; set; }
    /// <summary>
    /// What another program (such as Process Lasso, or Windows' Image File Execution Options) had changed of the game's
    /// priorities in a run at normal priority ("CPU priority High"), or lowered of high priority in a run at high
    /// priority; null when nothing did. The run sets its own priority back (<see cref="PriorityResets"/>).
    /// </summary>
    public string? PriorityOther { get; set; }
    /// <summary>What may have done it (<see cref="PriorityOther"/>): "Process Lasso (running)" and the like, or null.</summary>
    public string? PriorityBy { get; set; }
    /// <summary>
    /// How often the run set the game's priority back during the measurement after another program changed it (it
    /// looks once a second); null in older versions, which only looked at the start and the end. From
    /// <see cref="PriorityContestedResets"/> on the run did not measure the priority it was meant to.
    /// </summary>
    public int? PriorityResets { get; set; }
    /// <summary>See <see cref="PriorityResets"/>: a run that had to set its priority back this often measured a mix.</summary>
    public const int PriorityContestedResets = 3;
    /// <summary>
    /// In a run at high priority: the parts of it Windows did not keep or refused ("GPU priority Normal"); the run then
    /// measured the rest of high priority. Null when everything was set, and for runs at normal priority.
    /// </summary>
    public string? PriorityPartial { get; set; }
    /// <summary>
    /// The CPU's average effective clock during the measurement while its cores worked, in MHz (each logical processor's
    /// "% Processor Performance" weighted by its busy time, times the base clock; 1.3 recorded the plain average over all
    /// cores, Task Manager's Speed). Null when Windows did not report it.
    /// </summary>
    public double? CpuMhz { get; set; }
    /// <summary>
    /// The game window lost focus during the measurement: someone used the PC or another program came to the front. Not
    /// the setting's doing, so the tuner measures the run again (after the PC is left alone) and never holds it against it.
    /// </summary>
    public bool FocusLost { get; set; }
    /// <summary>The program that had the front when the game lost it ("Discord"), or null when unknown.</summary>
    public string? FocusLostTo { get; set; }
    /// <summary>
    /// The run left the game's priority as another program kept setting it (see BenchContext.PriorityLeftToOther):
    /// what that program set ("CPU priority High, I/O priority High"). Null for runs that set Windows' defaults or high priority.
    /// </summary>
    public string? PriorityLeft { get; set; }
    /// <summary>
    /// Overlay, capture and clip-recording programs whose DLLs were loaded into the game during the run ("OBS Studio
    /// (game capture)"): read from the game itself, and from the module list of a crash report. Null when none.
    /// </summary>
    public List<string>? Hooks { get; set; }
    /// <summary>The ones of <see cref="Hooks"/> the crash ran through (frames of its stack trace). Null when none.</summary>
    public List<string>? CrashHooks { get; set; }
    /// <summary>The game stopped responding (its window hung, its log stopped) before the benchmark started.</summary>
    public bool Frozen { get; set; }
    /// <summary>
    /// Of <see cref="CrashHooks"/>, on Vulkan, those that are implicit Vulkan layers (<see cref="SLAutoTune.Core.Util.VulkanLayer"/>): in the
    /// game whether their program runs or not, so closing it does not help. Null when none.
    /// </summary>
    public List<string>? CrashLayers { get; set; }
    /// <summary>The variables that turn <see cref="CrashLayers"/> off ("DISABLE_VULKAN_OBS_CAPTURE=1"); null when none is known.</summary>
    public List<string>? LayersOff { get; set; }
    /// <summary>
    /// On Vulkan: the programs whose always-on capture and overlay layers this run started the game without ("OBS Studio"; see
    /// <see cref="SLAutoTune.Core.Util.VulkanLayer.KeptOut"/>), and the variables that did it. Null when there were none.
    /// </summary>
    public List<string>? LayersKeptOut { get; set; }
    public List<string>? LayersKeptOutBy { get; set; }
    /// <summary>
    /// The programs behind <see cref="Hooks"/> were closed after this run (the user agreed): the next try runs without
    /// them, so the tuner tries once more without holding the failure against the settings.
    /// </summary>
    public bool HooksClosed { get; set; }

    /// <summary>Every hook the crash went through is an implicit Vulkan layer.</summary>
    [JsonIgnore]
    public bool CrashOnlyInLayers => CrashHooks is { Count: > 0 } c && CrashLayers is { Count: > 0 } l && c.All(l.Contains);
}

public sealed class RunRecord
{
    public int Index { get; set; }
    public string Phase { get; set; } = "";
    public string ComparisonId { get; set; } = "";
    public string Role { get; set; } = "";
    public TuneConfig Config { get; set; } = new();
    public string ConfigHash { get; set; } = "";
    public bool Valid { get; set; }
    public bool Counted { get; set; }
    public string? FailReason { get; set; }
    public int Attempt { get; set; }
    public double TimeSec { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public FrameStats? Stats { get; set; }
    public double FocusPct { get; set; }
    public double? GpuBusyPct { get; set; }
    public double? MainThreadCpuPct { get; set; }
    public double? ProcessCpuCores { get; set; }
    public string CaptureSource { get; set; } = "";
    public string RunDir { get; set; } = "";
    public string ContinuityToken { get; set; } = "";
    /// <summary>Frames in each second of the measurement (null in older sessions).</summary>
    public int[]? FramesPerSecond { get; set; }
    /// <summary>CPU cores other programs used during the measurement (null in older sessions or when unknown).</summary>
    public double? BackgroundCores { get; set; }
    /// <summary>CPU cores the local benchmark server used during the measurement (see <see cref="RunOutcome.ServerCores"/>).</summary>
    public double? ServerCores { get; set; }
    /// <summary>Measured, but slowed down by something outside the game, so not counted (see <see cref="RunOutcome.Disturbed"/>).</summary>
    public bool Disturbed { get; set; }
    /// <summary>See <see cref="RunOutcome.CourseRatio"/> (null when the run could not be compared, and in older sessions).</summary>
    public double? CourseRatio { get; set; }
    /// <summary>See <see cref="RunOutcome.StartupFailure"/> (false in older sessions).</summary>
    public bool StartupFailure { get; set; }
    /// <summary>See <see cref="RunOutcome.ExitCode"/> and <see cref="RunOutcome.CrashModule"/> (null in older sessions).</summary>
    public int? ExitCode { get; set; }
    public string? CrashModule { get; set; }
    public int? CrashCode { get; set; }
    public string? CrashSource { get; set; }
    /// <summary>See <see cref="RunOutcome.CpuLimit"/> (null in older sessions).</summary>
    public string? CpuLimit { get; set; }
    /// <summary>See <see cref="RunOutcome.CrashNote"/>.</summary>
    public string? CrashNote { get; set; }
    /// <summary>See <see cref="RunOutcome.PriorityOther"/> (null in older sessions).</summary>
    public string? PriorityOther { get; set; }
    /// <summary>See <see cref="RunOutcome.PriorityBy"/> (null in older sessions).</summary>
    public string? PriorityBy { get; set; }
    /// <summary>See <see cref="RunOutcome.PriorityResets"/> (null in older sessions, and with no change seen).</summary>
    public int? PriorityResets { get; set; }

    /// <summary>
    /// Another program changed the game's priority in this run and it did not stay set back: older versions, which did
    /// not set it back during the run, or <see cref="RunOutcome.PriorityContestedResets"/> resets or more.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool PriorityContested => PriorityOther != null && (PriorityResets is not int n || n >= RunOutcome.PriorityContestedResets);
    /// <summary>See <see cref="RunOutcome.PriorityPartial"/> (null in older sessions).</summary>
    public string? PriorityPartial { get; set; }
    /// <summary>See <see cref="RunOutcome.CpuMhz"/> (null in older sessions).</summary>
    public double? CpuMhz { get; set; }
    /// <summary>See <see cref="RunOutcome.FocusLost"/> (false in older sessions, which counted it as a failure of the setting).</summary>
    public bool FocusLost { get; set; }
    /// <summary>See <see cref="RunOutcome.FocusLostTo"/>.</summary>
    public string? FocusLostTo { get; set; }
    /// <summary>See <see cref="RunOutcome.PriorityLeft"/> (null in older sessions).</summary>
    public string? PriorityLeft { get; set; }
    /// <summary>See <see cref="RunOutcome.Hooks"/> (null in older sessions).</summary>
    public List<string>? Hooks { get; set; }
    /// <summary>See <see cref="RunOutcome.CrashHooks"/> (null in older sessions).</summary>
    public List<string>? CrashHooks { get; set; }
    /// <summary>See <see cref="RunOutcome.LayersKeptOut"/> (null in older sessions).</summary>
    public List<string>? LayersKeptOut { get; set; }
    public List<string>? LayersKeptOutBy { get; set; }
    /// <summary>See <see cref="RunOutcome.Frozen"/> (false in older sessions).</summary>
    public bool Frozen { get; set; }
    /// <summary>See <see cref="RunOutcome.CapFps"/> (null in older sessions, which did not look for a partial limit).</summary>
    public double? CapFps { get; set; }
    /// <summary>See <see cref="RunOutcome.Screen"/> (null in older sessions, and when the log did not say).</summary>
    public string? Screen { get; set; }
}

public sealed class CandidateResult
{
    public TuneConfig Config { get; set; } = new();
    /// <summary>Per round: candidate vs the interpolated baseline.</summary>
    public List<RoundDelta> Rounds { get; set; } = new();
    public DecisionResult Decision { get; set; } = new(Verdict.Tie, "", 0, 0, 0);
    /// <summary>
    /// True in the confirm phase: <see cref="Decision"/> then answers "does the baseline (final) beat this
    /// candidate", computed on inverted deltas.
    /// </summary>
    public bool DecisionIsInverted { get; set; }
    /// <summary>Set when the game failed with this candidate (fine-tuning checks only); never adopted.</summary>
    public string? FailReason { get; set; }
    /// <summary>
    /// The candidate could not be measured because the game kept failing to start on this PC, also with settings that
    /// run fine: not a verdict on the setting (with <see cref="FailReason"/>).
    /// </summary>
    public bool EnvironmentFailure { get; set; }
    /// <summary>
    /// 95% margin (plus or minus, percent) of the mean average-FPS and 1% low deltas, from the session's noise and the
    /// runs this candidate was compared with (null in older sessions).
    /// </summary>
    public double? MarginAvgPct { get; set; }
    public double? MarginLow1Pct { get; set; }
    /// <summary>
    /// Slower in a one-round quick check, and not just by chance: by as much as a gain must have to count, and by more than the
    /// round's own margin. Settings without any effect come out 1.5% slower in one quick round in nine at 1% noise.
    /// </summary>
    [JsonIgnore]
    public bool SlowerInQuickRound => FailReason == null && Rounds.Count > 0 && Rounds[0].DAvgPct <= -Math.Max(DecisionOptions.LeastGainPct, MarginAvgPct ?? 0);
    /// <summary>
    /// In the final check: the tuned config against your settings over these rounds and the ones earlier steps measured of the
    /// same two, when that is what decided (see Tuner.WithEarlierRounds). Null otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public PooledRounds? WithEarlier { get; set; }
}

/// <summary>A difference over the rounds of several comparisons of the same two settings, with its 95% margins (percent).</summary>
/// <param name="Rounds">All rounds.</param>
/// <param name="Earlier">Those from the steps before.</param>
public sealed record PooledRounds(int Rounds, int Earlier, double AvgPct, double MarginAvgPct, double Low1Pct, double MarginLow1Pct);

public sealed class ComparisonRecord
{
    public string Id { get; set; } = "";
    public string Phase { get; set; } = "";
    public string Title { get; set; } = "";
    public TuneConfig Baseline { get; set; } = new();
    public List<CandidateResult> Candidates { get; set; } = new();
    public List<int> RunIndexes { get; set; } = new();
    /// <summary>
    /// The one candidate ran first and after every baseline run (A B A B A) instead of the baseline around it: the baseline
    /// runs are then compared with the candidate's course (see Tuner.CompareAsync). The rounds read the same either way.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CandidateAround { get; set; }
    public TuneConfig? Winner { get; set; }
    public string Summary { get; set; } = "";
    public DateTime CompletedUtc { get; set; }
    /// <summary>The session's per-run noise (percent) when this comparison was decided (null in older sessions).</summary>
    public double? NoiseAvgPct { get; set; }
    public double? NoiseLow1Pct { get; set; }
    /// <summary>
    /// The noise of the comparisons before this one when it lowered the thresholds (a quiet PC, see
    /// <see cref="DecisionOptions.QuietAvgPct"/>); null when they were not lowered, and in older sessions.
    /// </summary>
    public double? QuietAvgPct { get; set; }
}

public sealed class TuneState
{
    public int Version { get; set; } = 1;
    /// <summary>"tune", "bench", "apitest" or "affinity" ("" in older sessions: see TuneSummary.KindOf).</summary>
    public string Kind { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string SessionDir { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime TimeZeroUtc { get; set; }
    public TuneMode Mode { get; set; }
    public ApiChoice ApiChoice { get; set; }
    /// <summary>The graphics API the game used when the tune started (null = not set, the game's default).</summary>
    public GraphicsApi? GameApi { get; set; }
    /// <summary>
    /// The player agreed to borderless full screen if it is faster (see <see cref="TuneOptions.TryBorderless"/>), kept for a
    /// resumed session.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TryBorderless { get; set; }
    /// <summary>The game settings the player agreed to (see <see cref="TuneOptions.TryTweaks"/>), kept for a resumed session.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public GameTweak TryTweaks { get; set; }
    /// <summary>Run-to-run noise measured over the session (percent per run; null in older sessions or before any comparison).</summary>
    public double? NoiseAvgPct { get; set; }
    public double? NoiseLow1Pct { get; set; }
    /// <summary>How many repeated-run observations <see cref="NoiseAvgPct"/> rests on (besides the assumed 1%).</summary>
    public int NoiseSamples { get; set; }
    /// <summary>The decisions scaled their thresholds with the noise (false with --strict-spec-rule).</summary>
    public bool NoiseScaled { get; set; } = true;
    public int Rounds { get; set; } = 2;
    public SystemProfile Profile { get; set; } = new();
    public TuneConfig Prior { get; set; } = new();
    public List<string> PriorReasons { get; set; } = new();
    public TuneConfig? Best { get; set; }
    public string CurrentPhase { get; set; } = "";
    public List<RunRecord> Runs { get; set; } = new();
    public List<ComparisonRecord> Comparisons { get; set; } = new();
    public bool ShaderWarmupDone { get; set; }
    public bool Finished { get; set; }
    public bool Aborted { get; set; }
    public string? AbortReason { get; set; }
    public TuneConfig? Final { get; set; }
    public string FinalReason { get; set; } = "";
    public double? FinalVsStockPct { get; set; }
    public double? FinalVsStockLow1Pct { get; set; }
    public double? FinalVsPriorPct { get; set; }
    /// <summary>
    /// The tuned config vs the game as it was before the tune (your boot.config and graphics API), when the final check
    /// measured that (it differed from stock): average and 1% lows. Null otherwise.
    /// </summary>
    public double? FinalVsCurrentPct { get; set; }
    public double? FinalVsCurrentLow1Pct { get; set; }
    /// <summary>
    /// The game keeps the settings it had before the tune (<see cref="Final"/> is your boot.config as it is): the tuned
    /// config was not clearly faster than them.
    /// </summary>
    public bool KeptCurrent { get; set; }
    /// <summary>
    /// Northwood's stock config replaces settings of your own: it was clearly faster than the tuned config, which was
    /// clearly faster than them (or was them).
    /// </summary>
    public bool StockReplacesYours { get; set; }
    public bool Applied { get; set; }
    public List<string> AppliedChanges { get; set; } = new();
    public List<string> Notes { get; set; } = new();
    /// <summary>Answers to interactive questions, replayed when a session is resumed.</summary>
    public Dictionary<string, bool> Answers { get; set; } = new();
    public string ToolVersion { get; set; } = "";
    /// <summary>The benchmark scene the runs were measured in (<c>BenchScene.Version</c>; 0 in older sessions).</summary>
    public int SceneVersion { get; set; }
    /// <summary>
    /// The seconds a run measured, and warmed up in the scene before that (0 in sessions before 1.9: 60 and 20 unless
    /// --measure said otherwise). A resumed tune goes on with them.
    /// </summary>
    public int MeasureSec { get; set; }
    public int WarmupSec { get; set; }
    /// <summary>
    /// Fingerprint of the scene layout the plugin built for the session's first run (null in older sessions, or before the
    /// first run): every later run, also after a resume, must have the same.
    /// </summary>
    public string? SceneFingerprint { get; set; }

    /// <summary>Fine-tuning selection ("none", "default", "all" or check ids).</summary>
    public string Extras { get; set; } = "none";
    /// <summary>The best config before the fine-tuning checks.</summary>
    public TuneConfig? BeforeExtras { get; set; }
    public List<ExtraResult> ExtraResults { get; set; } = new();
    /// <summary>Final (with the adopted fine-tuning settings) vs the config before them, from the combined check.</summary>
    public double? ExtrasGainPct { get; set; }
    public double? ExtrasGainLow1Pct { get; set; }
    public string ExtrasSummary { get; set; } = "";

    /// <summary>The CPU affinity check after the final check (null when the tune did not get there, and in older sessions).</summary>
    public AffinityResult? Affinity { get; set; }

    /// <summary>The CPU affinity test (sessions of kind "affinity"): every CPU set it measured, in order.</summary>
    public List<AffinityResult> AffinityResults { get; set; } = new();

    /// <summary>
    /// The high priority check after the CPU affinity check in a tune, or the high priority comparison of the CPU affinity
    /// and priority test: the config at Windows' default priorities vs at high priority (<see cref="Config.GamePriority"/>).
    /// Kind "priority"; null when not measured, and in older sessions.
    /// </summary>
    public AffinityResult? Priority { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<AffinityOutcome>))]
public enum AffinityOutcome
{
    Pending,
    /// <summary>Won its full comparison: the Steam launch option is worth using.</summary>
    Faster,
    /// <summary>
    /// Promising in the quick check, not confirmed by the full comparison (the CPU affinity test: faster in its first
    /// comparison, not in the second).
    /// </summary>
    NotConfirmed,
    /// <summary>No gain in the quick check, or no clear difference in the full comparison.</summary>
    NoGain,
    /// <summary>Slower in the quick check or in the full comparison.</summary>
    Slower,
    /// <summary>The game failed with it, or did not stay on the CPUs.</summary>
    Failed,
    /// <summary>Could not be measured (the game kept failing to start, or another program limits its CPUs).</summary>
    NotMeasured,
    /// <summary>Not run on this CPU or in this tune (see <see cref="AffinityResult.Note"/>).</summary>
    Skipped,
}

/// <summary>
/// What the CPU affinity check (or one set of the CPU affinity test) found: the config on every CPU (Windows' own
/// scheduling) vs the game kept on <see cref="Cpus"/>. Informational: boot.config cannot set it, so it never changes
/// the result; when it is faster, <see cref="LaunchOption"/> (or Game priority) does it. The high priority check
/// (<see cref="TuneState.Priority"/>, kind "priority") uses the same record: the config at normal priority vs at high
/// priority, with no CPUs and no launch option.
/// </summary>
public sealed class AffinityResult
{
    /// <summary>
    /// "ccd", "p-cores", "reserve", "reserve-2", "one-per-core" or "custom" (see <see cref="Config.CpuAffinity"/>),
    /// or "priority" for the high priority check; empty when skipped.
    /// </summary>
    public string Kind { get; set; } = "";
    /// <summary>"the 3D V-Cache CCD", "the P-cores", "every core but the first".</summary>
    public string Title { get; set; } = "";
    public string Why { get; set; } = "";
    /// <summary>The CPU numbers ("2-11") and the mask in hexadecimal ("FFC").</summary>
    public string Cpus { get; set; } = "";
    public string Mask { get; set; } = "";
    public string LaunchOption { get; set; } = "";
    /// <summary>The job worker count measured with these CPUs (a set of only a few cores), or null for the config's own.</summary>
    public int? Workers { get; set; }
    /// <summary>The config measured on every CPU (the tune's result) and its hash with the CPUs set.</summary>
    public string BaselineHash { get; set; } = "";
    public string ConfigHash { get; set; } = "";
    public AffinityOutcome Outcome { get; set; }
    public string Note { get; set; } = "";
    public double? ScreenAvgPct { get; set; }
    public double? ScreenLow1Pct { get; set; }
    public double? ConfirmAvgPct { get; set; }
    public double? ConfirmLow1Pct { get; set; }
    /// <summary>The 0.1% lows' mean change in the full comparison (percent; null in older sessions).</summary>
    public double? ConfirmLow01Pct { get; set; }
    public double? ConfirmMarginAvgPct { get; set; }
    /// <summary>
    /// Rounds of the full comparison (0: none); in the CPU affinity test, of both comparisons for a set that won the
    /// first one (the Confirm* means are then over both).
    /// </summary>
    public int Rounds { get; set; }
    public string? FailReason { get; set; }
    /// <summary>The set the CPU affinity test recommends: the fastest of the sets that were clearly faster than every CPU.</summary>
    public bool Best { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<ExtraOutcome>))]
public enum ExtraOutcome
{
    Pending,
    /// <summary>Won its full comparison and is part of the final config.</summary>
    Adopted,
    /// <summary>Looked better in the screen, but the full comparison did not confirm it.</summary>
    NotConfirmed,
    /// <summary>No gain in the one-round screen.</summary>
    NoGain,
    /// <summary>Clearly slower in the screen (average -1.5% or worse).</summary>
    Slower,
    /// <summary>Lost its full comparison.</summary>
    Loss,
    /// <summary>The game could not run this setting: it failed twice, or ran something else instead.</summary>
    Failed,
    Skipped,
    /// <summary>Won alone, but the combined check of all adopted settings did not hold up, so it was dropped.</summary>
    Reverted,
    /// <summary>Could not be measured: the game kept failing to start on this PC, also with settings that run fine.</summary>
    NotMeasured,
}

/// <summary>What the fine-tuning step found for one check.</summary>
public sealed class ExtraResult
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Keys { get; set; } = "";
    public ExtraOutcome Outcome { get; set; }
    public string Note { get; set; } = "";
    public string? Evidence { get; set; }
    public string? AdoptedToken { get; set; }
    /// <summary>The value the check started from, in a few words ("off", "late-update"); null in older sessions.</summary>
    public string? Kept { get; set; }
    /// <summary>Not run because this tune leaves it out (only --extras all runs it, 1.7): the report lists these in one row.</summary>
    public bool LeftOut { get; set; }
    public List<ExtraCandidateResult> Candidates { get; set; } = new();
}

public sealed class ExtraCandidateResult
{
    public string Token { get; set; } = "";
    public string Settings { get; set; } = "";
    public string ConfigHash { get; set; } = "";
    public double? ScreenAvgPct { get; set; }
    public double? ScreenLow1Pct { get; set; }
    public double? ScreenLow01Pct { get; set; }
    public bool Promising { get; set; }
    public Verdict? ConfirmVerdict { get; set; }
    public double? ConfirmAvgPct { get; set; }
    public double? ConfirmLow1Pct { get; set; }
    public string? FailReason { get; set; }
    /// <summary>See <see cref="CandidateResult.EnvironmentFailure"/>.</summary>
    public bool EnvironmentFailure { get; set; }
}

public sealed record TuneResult(TuneConfig Final, string Reason, double? VsStockPct, double? VsPriorPct, bool KeptCurrent = false);

public sealed class TuneAbortedException : Exception
{
    public TuneAbortedException(string message) : base(message) { }
}

public interface IRunExecutor
{
    Task<RunOutcome> RunAsync(TuneConfig config, RunRequest request, CancellationToken ct);

    /// <summary>Plays the warm-up scenario once so the driver's shader cache holds every pipeline.</summary>
    Task<bool> ShaderWarmupAsync(TuneConfig config, CancellationToken ct);

    /// <summary>
    /// After <see cref="ShaderWarmupAsync"/>: whether the frame capture could read the game's frames during it (false: it
    /// read none, so the API's frames may not be measurable on this PC), or null when it was not checked.
    /// </summary>
    bool? WarmupReadFrames => null;

    /// <summary>
    /// Called before every launch, before the run is announced: waits (a limited time) while other programs keep the PC
    /// busy, such as Windows writing a crash report after a crashed run. Nothing to wait for by default.
    /// </summary>
    Task WaitForQuietPcAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Called after a run lost the game window's focus (<see cref="RunOutcome.FocusLost"/>): waits until nobody has used
    /// the keyboard or mouse for a few seconds (a limited time), so the run measured again is not interrupted the same
    /// way. Nothing to wait for by default.
    /// </summary>
    Task WaitForIdleUserAsync(CancellationToken ct) => Task.CompletedTask;
}

public sealed record RunProgress(
    string Phase,
    int IndexInBlock,
    int BlockTotal,
    TuneConfig Config,
    string Role,
    int Round,
    int Rounds,
    int Attempt,
    TimeSpan? Eta)
{
    /// <summary>Measured runs finished in the whole session so far.</summary>
    public int OverallDone { get; init; }
    /// <summary>Estimated measured runs of the whole session (done + this block + later phases).</summary>
    public int OverallTotal { get; init; }
    /// <summary>The comparison's baseline (null for unmeasured launches).</summary>
    public TuneConfig? Baseline { get; init; }
}

public interface ITunerUi
{
    /// <summary>A main step of the tune ("Job workers", "Threading mode"...).</summary>
    void Phase(string title, string detail);
    /// <summary>A smaller step inside a main step (shader warm-up, one fine-tuning check...).</summary>
    void Section(string title, string detail);
    /// <summary>A short note inside a step (why something is skipped, a reused run...).</summary>
    void Note(string message);
    /// <summary>The conclusion of a step that is not shown by a comparison result.</summary>
    void Outcome(string message);
    void Warn(string message);
    /// <summary>A run starts. <see cref="RunProgress.Role"/> "warmup" marks an unmeasured warm-up launch.</summary>
    void RunStarted(RunProgress progress);
    void RunFinished(RunProgress progress, RunOutcome outcome, double? provisionalDeltaPct);
    void ComparisonDone(ComparisonRecord comparison);
}

public interface ISessionStore
{
    void Save(TuneState state);
}
