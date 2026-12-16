using System.Globalization;
using System.Text.Json.Serialization;
using SLAutoTune.Core.Search;

namespace SLAutoTune.Core.Config;

/// <summary>
/// What Game priority's background task sets each time the game starts (game-priority.json, next to the task's copy of
/// the tool in Program Files): high priority (<see cref="GamePriority"/>), the CPUs to keep the game on, and the tuned
/// boot.config lines it keeps after game updates (<see cref="BootConfig"/>).
/// </summary>
public sealed class GamePrioritySettings
{
    public int Version { get; set; } = 1;

    /// <summary>The game's exe (the client): only processes started from exactly this file are changed.</summary>
    public string GameExe { get; set; } = "";

    /// <summary>High priority: CPU, GPU and I/O priority High, priority boost on.</summary>
    public bool HighPriority { get; set; }

    /// <summary>The CPUs to keep the game on, as a hexadecimal affinity mask ("FFFC"), or null to leave them to Windows.</summary>
    public string? Cpus { get; set; }

    /// <summary>
    /// The job worker count set in boot.config with <see cref="Cpus"/> (a set of only a few cores is measured with a
    /// count of its own), or null. <see cref="WorkersBefore"/> is job-worker-count before it ("" when the line was
    /// absent): put back when the game is no longer kept on those CPUs.
    /// </summary>
    public int? CpusWorkers { get; set; }
    public string? WorkersBefore { get; set; }

    /// <summary>
    /// Set them again whenever another program changes them back (the user chose to override that program), instead
    /// of giving up after <see cref="NormalRetries"/> tries.
    /// </summary>
    public bool Insist { get; set; }

    /// <summary>
    /// Keep boot.config: the tuned lines (<see cref="KeptBootConfig"/>) the task sets again when the game's boot.config
    /// lost them (a game update, Steam's file check); null when off.
    /// </summary>
    public List<BootLine>? BootConfig { get; set; }

    /// <summary>
    /// The game engine (UnityPlayer.dll's version) <see cref="BootConfig"/> was tuned on: after an update to another
    /// engine the lines are not set again (they were measured on the old one), until a new tune or Apply.
    /// </summary>
    public string? BootConfigEngine { get; set; }

    public string ToolVersion { get; set; } = "";
    public DateTime ChangedUtc { get; set; }

    /// <summary>The game's boot.config (SCPSL_Data next to <see cref="GameExe"/>).</summary>
    [JsonIgnore]
    public string BootConfigPath
    {
        get
        {
            string exe = Normal(GameExe);
            int slash = exe.LastIndexOf('\\');
            return slash < 0 ? "" : exe[..slash] + @"\SCPSL_Data\boot.config";
        }
    }

    /// <summary>Keep boot.config is on.</summary>
    [JsonIgnore]
    public bool KeepsBootConfig => BootConfig is { Count: > 0 };

    /// <summary>How often the task sets the priorities again when they changed back, unless <see cref="Insist"/>.</summary>
    public const int NormalRetries = 2;

    /// <summary>How often with <see cref="Insist"/> (per game start; a program that keeps changing them back wins in the end).</summary>
    public const int InsistRetries = 30;

    [JsonIgnore]
    public ulong CpuMask => Cpus != null && CpuAffinity.TryParseHex(Cpus, out var m) ? m : 0;

    /// <summary>The settings change something.</summary>
    [JsonIgnore]
    public bool DoesAnything => HighPriority || CpuMask != 0 || KeepsBootConfig;

    /// <summary>"high priority (CPU, GPU and I/O priority High, priority boost on), the game kept on CPUs 2-15".</summary>
    [JsonIgnore]
    public string Words
    {
        get
        {
            var parts = new List<string>();
            if (HighPriority) parts.Add($"{GamePriority.Title} ({GamePriority.Words})");
            if (CpuMask != 0) parts.Add("the game kept on " + CpuAffinity.Words(CpuMask) +
                                        (CpusWorkers is int w ? $" (with {w} job worker{(w == 1 ? "" : "s")})" : ""));
            if (KeepsBootConfig) parts.Add("your tuned boot.config kept after game updates");
            return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
        }
    }

    /// <summary>Why these settings cannot be used, or null.</summary>
    public string? Problem()
    {
        if (Version != 1) return $"settings version {Version.ToString(CultureInfo.InvariantCulture)} is not known to this version of SCPSL Auto-Tune";
        if (!IsFullWindowsPath(GameExe) || !FileName(GameExe).Equals("SCPSL.exe", StringComparison.OrdinalIgnoreCase))
            return "the game's path is missing or is not SCPSL.exe";
        if (Cpus != null && CpuMask == 0) return $"'{Cpus}' is not a set of CPUs";
        if (CpusWorkers is < PriorRules.MinWorkers or > 64) return "the job worker count of the CPUs is out of range";
        if (CpusWorkers != null && CpuMask == 0) return "a job worker count for CPUs, without CPUs";
        if (WorkersBefore is { Length: > 0 } before && !KeptBootConfig.IsSafeValue(before)) return "the job worker count to put back is not readable";
        if (BootConfig != null && KeptBootConfig.Problem(BootConfig) is string boot) return "boot.config: " + boot;
        if (BootConfigEngine != null && (BootConfigEngine.Length > 200 || BootConfigEngine.Any(char.IsControl)))
            return "boot.config: the game engine's version is not readable";
        if (!DoesAnything) return "nothing to set";
        return null;
    }

    /// <summary>Same game, same priorities, same CPUs.</summary>
    public bool SameAs(GamePrioritySettings other)
        => SamePath(GameExe, other.GameExe) && HighPriority == other.HighPriority && CpuMask == other.CpuMask && Insist == other.Insist &&
           CpusWorkers == other.CpusWorkers && WorkersBefore == other.WorkersBefore &&
           (BootConfig ?? new()).SequenceEqual(other.BootConfig ?? new()) && BootConfigEngine == other.BootConfigEngine;

    /// <summary>"C:\x\SCPSL.exe" and "c:/x/scpsl.exe" name the same file (Windows paths, compared on any OS).</summary>
    public static bool SamePath(string a, string b) => string.Equals(Normal(a), Normal(b), StringComparison.OrdinalIgnoreCase);

    private static string Normal(string p) => p.Trim().Replace('/', '\\').TrimEnd('\\');

    /// <summary>A drive or network path ("C:\...", "\\server\...").</summary>
    public static bool IsFullWindowsPath(string? p)
        => !string.IsNullOrWhiteSpace(p) && ((p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && p[2] is '\\' or '/') || p.StartsWith(@"\\", StringComparison.Ordinal));

    private static string FileName(string p)
    {
        int i = p.LastIndexOfAny(new[] { '\\', '/' });
        return i < 0 ? p : p[(i + 1)..];
    }
}

/// <summary>
/// What Game priority's background task last did (agent-status.json): written by the task, read by the tool to show
/// whether the settings held.
/// </summary>
public sealed class GamePriorityAgentStatus
{
    /// <summary>When Keep boot.config last set the tuned lines again, and what it changed (null: never).</summary>
    public DateTime? BootConfigSetUtc { get; set; }
    public List<string>? BootConfigChanges { get; set; }
    /// <summary>The game had already started with the file that lost them: they count from the next start.</summary>
    public bool BootConfigAfterStart { get; set; }
    /// <summary>Why Keep boot.config last could not set them (the game's engine changed, the file is a link...), and when; null when it could.</summary>
    public string? BootConfigNote { get; set; }
    public DateTime? BootConfigNoteUtc { get; set; }

    public string AgentVersion { get; set; } = "";
    public DateTime AgentStartedUtc { get; set; }
    /// <summary>The settings the task worked with ("high priority ..., the game kept on CPUs 2-15").</summary>
    public string Settings { get; set; } = "";
    public GameStart? LastGame { get; set; }
    /// <summary>The last problem with the task itself (a settings file it could not read), or null.</summary>
    public string? Problem { get; set; }

    public sealed class GameStart
    {
        public int Pid { get; set; }
        public DateTime StartedUtc { get; set; }
        /// <summary>The program that started the game ("steam.exe", "cmd.exe"), when known.</summary>
        public string StartedBy { get; set; } = "";
        /// <summary>Seconds after the game started that the task set its priorities.</summary>
        public double SetAfterSec { get; set; }
        /// <summary>What it set ("CPU priority High", "I/O priority High", "priority boost on", "CPUs 2-15", "GPU priority High").</summary>
        public List<string> Set { get; set; } = new();
        /// <summary>What it could not set, and why.</summary>
        public List<string> Problems { get; set; } = new();
        /// <summary>Changes another program made afterwards, with what the task did about them.</summary>
        public List<string> Changes { get; set; } = new();
        /// <summary>When the task last checked that the settings held.</summary>
        public DateTime? CheckedUtc { get; set; }
        public DateTime? EndedUtc { get; set; }
    }
}

/// <summary>
/// The last CPU affinity measurement on this PC (a tune's check, or the affinity test): the set that was faster, or
/// none; kept so that Game priority can offer the CPUs later.
/// </summary>
public sealed class CpuMeasurement
{
    public DateTime MeasuredUtc { get; set; }
    public string Source { get; set; } = "";
    /// <summary>A set was faster (the fields below describe it); false when none was.</summary>
    public bool Faster { get; set; }
    public string Title { get; set; } = "";
    public string Cpus { get; set; } = "";
    /// <summary>Hexadecimal affinity mask ("FFFC").</summary>
    public string Mask { get; set; } = "";
    /// <summary>The job worker count measured with these CPUs (a set of only a few cores), or null.</summary>
    public int? Workers { get; set; }
    public string Note { get; set; } = "";

    /// <summary>What the session found about the game's CPUs, or null when it measured no set.</summary>
    public static CpuMeasurement? FromState(TuneState s, string source)
    {
        var measured = new List<AffinityResult>();
        if (s.Affinity != null) measured.Add(s.Affinity);
        measured.AddRange(s.AffinityResults);
        measured = measured.Where(r => r.Outcome is AffinityOutcome.Faster or AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed or AffinityOutcome.Slower).ToList();
        if (measured.Count == 0) return null;
        var best = s.Affinity is { Outcome: AffinityOutcome.Faster } a ? a : s.AffinityResults.FirstOrDefault(r => r.Best && r.Outcome == AffinityOutcome.Faster);
        var hashes = measured.Select(r => r.ConfigHash).ToHashSet();
        var runs = s.Runs.Where(r => r.Counted && hashes.Contains(r.ConfigHash)).ToList();
        return new CpuMeasurement
        {
            MeasuredUtc = runs.Count > 0 ? runs.Max(r => r.EndUtc) : s.CreatedUtc,
            Source = source,
            Faster = best != null,
            Title = best?.Title ?? "",
            Cpus = best?.Cpus ?? "",
            Mask = best?.Mask ?? "",
            Workers = best?.Workers,
            Note = best?.Note ?? "",
        };
    }

    public ulong MaskValue => CpuAffinity.TryParseHex(Mask, out var m) ? m : 0;
}

/// <summary>
/// The last measurement of high priority on this PC (a tune's priority check, or the CPU affinity and priority test),
/// kept so that Game priority can say what it measured when it is offered after a session that did not measure it.
/// </summary>
public sealed class PriorityMeasurement
{
    public DateTime MeasuredUtc { get; set; }
    /// <summary>"quick tune", "full tune", "CPU affinity and priority test".</summary>
    public string Source { get; set; } = "";
    public AffinityOutcome Outcome { get; set; }
    public double? AvgPct { get; set; }
    public double? Low1Pct { get; set; }
    public int Rounds { get; set; }
    public string Note { get; set; } = "";

    /// <summary>The session's high priority result, or null when it did not measure it.</summary>
    public static PriorityMeasurement? FromState(TuneState s, string source)
    {
        if (s.Priority is not { } p || p.Outcome is AffinityOutcome.Pending or AffinityOutcome.Skipped) return null;
        var runs = s.Runs.Where(r => r.ConfigHash == p.ConfigHash && r.Counted).ToList();
        return new PriorityMeasurement
        {
            MeasuredUtc = runs.Count > 0 ? runs.Max(r => r.EndUtc) : s.CreatedUtc,
            Source = source,
            Outcome = p.Outcome,
            AvgPct = p.ConfirmAvgPct ?? p.ScreenAvgPct,
            Low1Pct = p.ConfirmLow1Pct ?? p.ScreenLow1Pct,
            Rounds = p.ConfirmAvgPct != null ? p.Rounds : p.ScreenAvgPct != null ? 1 : 0,
            Note = p.Note,
        };
    }

    /// <summary>"+0.4% average FPS, -0.3% 1% lows: no clear difference (quick tune, Dec 11)".</summary>
    public string Words()
    {
        string when = MeasuredUtc == default ? "" : ", " + MeasuredUtc.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);
        string nums = AvgPct is double a ? $"{Stats.DecisionRule.Fmt(a)} average FPS, {Stats.DecisionRule.Fmt(Low1Pct ?? 0)} 1% lows: " : "";
        string verdict = Outcome switch
        {
            AffinityOutcome.Faster => "faster",
            AffinityOutcome.Slower => "slower",
            AffinityOutcome.NoGain when Rounds <= 1 => "no gain in the quick check",
            AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed => "no clear difference",
            AffinityOutcome.Failed => "could not be measured",
            _ => "not measured",
        };
        return $"{nums}{verdict} ({Source}{when})";
    }
}
