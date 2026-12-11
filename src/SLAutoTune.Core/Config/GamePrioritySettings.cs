using System.Globalization;
using System.Text.Json.Serialization;
using SLAutoTune.Core.Search;

namespace SLAutoTune.Core.Config;

/// <summary>
/// What Game priority's background task sets each time the game starts (game-priority.json, next to the task's copy of
/// the tool in Program Files): high priority (<see cref="GamePriority"/>) and/or the CPUs to keep the game on.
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
    /// Set them again whenever another program changes them back (the user chose to override that program), instead
    /// of giving up after <see cref="NormalRetries"/> tries.
    /// </summary>
    public bool Insist { get; set; }

    public string ToolVersion { get; set; } = "";
    public DateTime ChangedUtc { get; set; }

    /// <summary>How often the task sets the priorities again when they changed back, unless <see cref="Insist"/>.</summary>
    public const int NormalRetries = 2;

    /// <summary>How often with <see cref="Insist"/> (per game start; a program that keeps changing them back wins in the end).</summary>
    public const int InsistRetries = 30;

    [JsonIgnore]
    public ulong CpuMask => Cpus != null && CpuAffinity.TryParseHex(Cpus, out var m) ? m : 0;

    /// <summary>The settings change something.</summary>
    [JsonIgnore]
    public bool DoesAnything => HighPriority || CpuMask != 0;

    /// <summary>"high priority (CPU, GPU and I/O priority High, priority boost on), the game kept on CPUs 2-15".</summary>
    [JsonIgnore]
    public string Words
    {
        get
        {
            var parts = new List<string>();
            if (HighPriority) parts.Add($"{GamePriority.Title} ({GamePriority.Words})");
            if (CpuMask != 0) parts.Add("the game kept on " + CpuAffinity.Words(CpuMask));
            return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
        }
    }

    /// <summary>Why these settings cannot be used, or null.</summary>
    public string? Problem()
    {
        if (Version != 1) return $"settings version {Version.ToString(CultureInfo.InvariantCulture)} is not known to this version of SL Auto-Tune";
        if (!IsFullWindowsPath(GameExe) || !FileName(GameExe).Equals("SCPSL.exe", StringComparison.OrdinalIgnoreCase))
            return "the game's path is missing or is not SCPSL.exe";
        if (Cpus != null && CpuMask == 0) return $"'{Cpus}' is not a set of CPUs";
        if (!DoesAnything) return "nothing to set";
        return null;
    }

    /// <summary>Same game, same priorities, same CPUs.</summary>
    public bool SameAs(GamePrioritySettings other)
        => SamePath(GameExe, other.GameExe) && HighPriority == other.HighPriority && CpuMask == other.CpuMask && Insist == other.Insist;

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
