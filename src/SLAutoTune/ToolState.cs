using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune;

/// <summary>Small persistent state of the tool (not per session).</summary>
public sealed class ToolState
{
    public sealed class KeyScan
    {
        public long Size { get; set; }
        public DateTime MtimeUtc { get; set; }
        public List<string> Present { get; set; } = new();
        /// <summary>Fingerprint of the key list that was scanned; a different list forces a rescan.</summary>
        public string ListHash { get; set; } = "";
    }

    public sealed class WarmupRecord
    {
        public DateTime Utc { get; set; }
        public string Driver { get; set; } = "";
        public string GameBuild { get; set; } = "";
        public string Api { get; set; } = "";
        /// <summary>Pipeline-affecting boot.config settings the warm-up ran with ("" = engine defaults; see ExtraKeys.PipelineKey).</summary>
        public string PipelineKey { get; set; } = "";
        public List<string> GlCacheFolders { get; set; } = new();
        public string BackupDir { get; set; } = "";
    }

    public KeyScan? UnityKeys { get; set; }
    public List<WarmupRecord> Warmups { get; set; } = new();
    public string LastSessionDir { get; set; } = "";
    /// <summary>Every session folder the tool created (newest last), so the reports list finds them in any folder.</summary>
    public List<string> SessionHistory { get; set; } = new();
    public bool ServerConfigured { get; set; }
    public string ServerDir { get; set; } = "";
    /// <summary>The game's Steam build when the tool's own server (SteamCMD) was last updated: a game update since means the server is updated too.</summary>
    public string OwnServerForGameBuild { get; set; } = "";
    /// <summary>The Steam branch the tool's own server was last installed from ("" = public).</summary>
    public string OwnServerBranch { get; set; } = "";
    /// <summary>The SCP:SL folder set in the menu (Game folder, G) or with 'gamedir'; empty: found through Steam.</summary>
    public string GameDir { get; set; } = "";
    /// <summary>Extra-parameter keys the tool applied to boot.config (see ExtraLedger).</summary>
    public Dictionary<string, LedgerEntry> ExtraKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The last graphics API comparison measured on this PC (API test or full tune): the only basis for recommending an API.</summary>
    public ApiMeasurement? LastApiMeasurement { get; set; }
    /// <summary>
    /// The game's display mode setting before the tool set borderless full screen ("": the file had none, the game's default):
    /// what "restore" puts back. Null: the tool did not change it.
    /// </summary>
    public string? ScreenModeBefore { get; set; }
    /// <summary>
    /// Variables the tool set for the user's Windows account to keep capture layers out of Vulkan games ("NAME=1", see
    /// VulkanLayersStep): what "restore" takes away again.
    /// </summary>
    public List<string> VulkanLayersOff { get; set; } = new();
    /// <summary>The build name the tool wrote into boot.config's build-guid line (null: none).</summary>
    public BuildNameRecord? BuildName { get; set; }
    /// <summary>The last measurement of high priority on this PC (a tune's priority check, or the affinity and priority test).</summary>
    public PriorityMeasurement? LastPriorityMeasurement { get; set; }
    /// <summary>The last CPU affinity measurement on this PC: the set that was faster, or none.</summary>
    public CpuMeasurement? LastCpuMeasurement { get; set; }
    /// <summary>
    /// Image File Execution Options values for SCPSL.exe that Game priority removed with the user's consent (they set
    /// another priority): what "restore" puts back.
    /// </summary>
    public List<WindowsModule.SavedValue> IfeoRemoved { get; set; } = new();

    public sealed class BuildNameRecord
    {
        /// <summary>The build-guid value the name replaced: what "restore" puts back.</summary>
        public string OriginalGuid { get; set; } = "";
        /// <summary>The exact value the tool wrote.</summary>
        public string Value { get; set; } = "";
        public BuildNameDesign Design { get; set; } = new();
        public DateTime AppliedUtc { get; set; }
    }

    /// <summary>
    /// The game's own build-guid for a boot.config whose build-guid is <paramref name="current"/>: the value the
    /// tool's build name replaced while that name is in place, else the current value.
    /// </summary>
    public string? RealBuildGuid(string? current)
        => BuildName is { } b && current != null && current == b.Value && b.OriginalGuid.Length > 0 ? b.OriginalGuid : current;

    public static ToolState Load()
    {
        try
        {
            if (File.Exists(AppPaths.ToolStateFile))
                return Json.Deserialize<ToolState>(File.ReadAllText(AppPaths.ToolStateFile)) ?? new ToolState();
        }
        catch { }
        return new ToolState();
    }

    public void Save()
    {
        try { Json.WriteFileAtomic(AppPaths.ToolStateFile, Json.Serialize(this)); } catch { }
    }

    /// <summary>Stores the API comparison of <paramref name="s"/> (if it has one) as the latest measurement on this PC.</summary>
    public void RecordApiMeasurement(TuneState s, string source)
    {
        var m = ApiMeasurement.FromState(s, source);
        // A resumed older tune must not replace a newer API test.
        if (m == null || (LastApiMeasurement != null && m.MeasuredUtc < LastApiMeasurement.MeasuredUtc)) return;
        LastApiMeasurement = m;
        Save();
    }

    /// <summary>
    /// Stores the high priority and CPU affinity results of <paramref name="s"/> (those it has) as the latest
    /// measurements on this PC (a resumed older session never replaces a newer one).
    /// </summary>
    public void RecordLaunchMeasurements(TuneState s, string source)
    {
        bool changed = false;
        if (PriorityMeasurement.FromState(s, source) is { } p && (LastPriorityMeasurement == null || p.MeasuredUtc >= LastPriorityMeasurement.MeasuredUtc))
        {
            LastPriorityMeasurement = p;
            changed = true;
        }
        if (CpuMeasurement.FromState(s, source) is { } c && (LastCpuMeasurement == null || c.MeasuredUtc >= LastCpuMeasurement.MeasuredUtc))
        {
            LastCpuMeasurement = c;
            changed = true;
        }
        if (changed) Save();
    }

    /// <summary>Makes <paramref name="dir"/> the last session and adds it to the history, then saves.</summary>
    public void RememberSession(string dir)
    {
        LastSessionDir = dir;
        SessionHistory.RemoveAll(d => string.Equals(d, dir, StringComparison.OrdinalIgnoreCase));
        SessionHistory.Add(dir);
        if (SessionHistory.Count > 500) SessionHistory.RemoveRange(0, SessionHistory.Count - 500);
        Save();
    }

    /// <summary>A warm-up for this driver, game build, API and set of pipeline-affecting settings.</summary>
    public WarmupRecord? WarmFor(string driver, string gameBuild, string api, string pipelineKey) =>
        Warmups.LastOrDefault(w => w.Driver == driver && w.GameBuild == gameBuild && w.Api == api && w.PipelineKey == pipelineKey);
}
