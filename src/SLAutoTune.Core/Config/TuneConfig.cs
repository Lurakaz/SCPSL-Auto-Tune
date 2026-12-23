using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SLAutoTune.Core.Config;

/// <summary>Values stored in registry.txt for the graphics API.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GraphicsApi>))]
public enum GraphicsApi
{
    DX11 = 1,
    DX12 = 2,
    Vulkan = 3,
}

public static class GraphicsApiExtensions
{
    public static string Id(this GraphicsApi api) => api switch
    {
        GraphicsApi.DX11 => "dx11",
        GraphicsApi.DX12 => "dx12",
        GraphicsApi.Vulkan => "vulkan",
        _ => api.ToString().ToLowerInvariant(),
    };

    public static string DisplayName(this GraphicsApi api) => api switch
    {
        GraphicsApi.DX11 => "DirectX 11",
        GraphicsApi.DX12 => "DirectX 12",
        GraphicsApi.Vulkan => "Vulkan",
        _ => api.ToString(),
    };

    /// <summary>Unity command-line switch that forces the API.</summary>
    public static string UnityForceArg(this GraphicsApi api) => api switch
    {
        GraphicsApi.DX11 => "-force-d3d11",
        GraphicsApi.DX12 => "-force-d3d12",
        GraphicsApi.Vulkan => "-force-vulkan",
        _ => "",
    };

    /// <summary>The device name Unity prints in Player.log ("Forcing GfxDevice: ...").</summary>
    public static string PlayerLogDeviceName(this GraphicsApi api) => api switch
    {
        GraphicsApi.DX11 => "Direct3D 11",
        GraphicsApi.DX12 => "Direct3D 12",
        GraphicsApi.Vulkan => "Vulkan",
        _ => api.ToString(),
    };

    public static bool TryParse(string? s, out GraphicsApi api)
    {
        switch (s?.Trim().ToLowerInvariant())
        {
            case "dx11" or "d3d11" or "directx11" or "1": api = GraphicsApi.DX11; return true;
            case "dx12" or "d3d12" or "directx12" or "2": api = GraphicsApi.DX12; return true;
            case "vulkan" or "vk" or "3": api = GraphicsApi.Vulkan; return true;
            default: api = default; return false;
        }
    }

    /// <summary>Vulkan and DX12 share the "modern API" rules in the spec.</summary>
    public static bool IsModern(this GraphicsApi api) => api is GraphicsApi.Vulkan or GraphicsApi.DX12;
}

/// <summary>The boot.config keys this tool manages. Everything else in the file is left untouched.</summary>
public static class ManagedKeys
{
    public const string GfxEnableGfxJobs = "gfx-enable-gfx-jobs";
    public const string GfxThreadingMode = "gfx-threading-mode";
    public const string JobWorkerCount = "job-worker-count";
    public const string BackgroundJobWorkerCount = "background-job-worker-count";
    public const string GfxJobsSync = "gfx-jobs-sync";
    public const string JobSystemWaitSpinTimeNs = "job-system-wait-spin-time-ns";
    public const string JobBatching = "job-batching";

    public static readonly string[] All =
    {
        GfxEnableGfxJobs, GfxThreadingMode, JobWorkerCount, BackgroundJobWorkerCount,
        GfxJobsSync, JobSystemWaitSpinTimeNs, JobBatching,
    };

    public const string LateUpdateSync = "after-script-late-update";

    /// <summary>
    /// Keys the tool never adds and offers to remove: measured useless or harmful on the reference PC, or not read
    /// from boot.config by this game build at all (only the command line can set them).
    /// </summary>
    public static readonly (string Key, string Reason)[] Harmful =
    {
        ("max-async-pso-job-count", "measured -2.6%; not read from boot.config by this build"),
        ("vulkan-disable-secondary-commandbuffers", "measured noise; not read from boot.config by this build"),
        ("force-vulkan-onscreen-swapchain", "+1.3% alone, worse with gfx-threading-mode 6"),
        ("disable-vulkan-command-buffer-recycling", "not read from boot.config by this build"),
        ("force-d3d11-nothreads", "measured -1...-3%; not read from boot.config by this build"),
    };

    /// <summary>
    /// Keys Northwood's file ships that this game build never reads: the tool removes them whenever it writes a config
    /// (searched or stock, not "current"), unless UnityPlayer.dll turns out to contain them.
    /// </summary>
    public static readonly (string Key, string Reason)[] InertRemoved =
    {
        ("gc-max-time-slice", "not read by this game build, so it did nothing"),
    };

    /// <summary>Tweak-guide prefixes with nothing to gain here (the Vulkan memory suballocator only matters under VRAM pressure).</summary>
    public static readonly string[] HarmfulPrefixes = { "vulkan-suballocator-" };

    public static bool IsHarmful(string key, out string reason)
    {
        key = key.Trim().ToLowerInvariant();
        foreach (var (k, r) in Harmful)
            if (k == key) { reason = r; return true; }
        foreach (var p in HarmfulPrefixes)
            if (key.StartsWith(p, StringComparison.Ordinal)) { reason = "GPU memory suballocator override, nothing to gain without VRAM pressure"; return true; }
        reason = "";
        return false;
    }
}

/// <summary>
/// One candidate configuration: graphics API plus the managed boot.config keys.
/// <see cref="IsStock"/> means "Northwood's stock managed keys": only gfx-enable-gfx-jobs=1 and
/// gfx-threading-mode=6, all other managed keys absent.
/// <see cref="IsCurrent"/> means "the core keys as they are in the user's file": the core fields are not written.
/// <see cref="Extras"/> holds further boot.config keys (the fine-tuning step, bench specs); they are written on top.
/// </summary>
public sealed record TuneConfig
{
    public GraphicsApi Api { get; init; } = GraphicsApi.DX11;
    public int ThreadingMode { get; init; } = 3;
    public int Workers { get; init; } = 2;
    public int BackgroundWorkers { get; init; } = 2;
    /// <summary>Value of gfx-jobs-sync, or null for "absent" (Unity default).</summary>
    public string? JobsSync { get; init; }
    public int GfxJobs { get; init; } = 1;
    public long SpinTimeNs { get; init; } = 500000;
    public int JobBatching { get; init; } = 1;
    public bool IsStock { get; init; }
    /// <summary>Core keys are left as they are in the file (only <see cref="Extras"/> is written).</summary>
    public bool IsCurrent { get; init; }

    /// <summary>
    /// Extra boot.config assignments in canonical form ("key=value;key!", see <see cref="ExtraSet"/>). Empty for the
    /// core search. Keys not listed keep the value of the file the session started from.
    /// </summary>
    public string Extras { get; init; } = "";

    /// <summary>
    /// The logical processors the game is kept on (an affinity mask, bit n = CPU n), or 0 for every one, as Windows
    /// schedules it by default. Not a boot.config key: the tool sets it when it starts the game for a run (the CPU
    /// affinity check), and a Steam launch option can do the same (<see cref="CpuAffinity.LaunchOption"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong AffinityMask { get; init; }

    /// <summary>
    /// The game runs at high priority (<see cref="GamePriority"/>: CPU, GPU and I/O priority High, priority boost on)
    /// instead of Windows' defaults. Not a boot.config key: the tool sets it when it starts the game for a run (the
    /// priority check), and Game priority (a background task) does the same when you play.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HighPriority { get; init; }

    /// <summary>
    /// In-game video settings written into registry.txt for the run (the game settings test), in the form of
    /// <see cref="GameVideoSettings.Encode"/>: values the game itself wrote. Null: registry.txt as the session started
    /// (apart from the graphics API). Not a boot.config key.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameSettings { get; init; }

    /// <summary>
    /// The game runs in borderless full screen (<see cref="ScreenModes"/>: registry.txt's display mode 1) instead of the
    /// exclusive full screen the player has set. False: the player's own display mode. Not a boot.config key.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Borderless { get; init; }

    /// <summary>
    /// Game settings this config sets for speed (<see cref="GameTweaks"/>: animation quality Very low, hotkey icons hidden).
    /// None: the player's own. Not a boot.config key: written into registry.txt.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public GameTweak Tweaks { get; init; }

    public static TuneConfig Stock(GraphicsApi api) => new()
    {
        Api = api,
        IsStock = true,
        ThreadingMode = 6,
        Workers = 0,
        BackgroundWorkers = 0,
        JobsSync = null,
        GfxJobs = 1,
        SpinTimeNs = 0,
        JobBatching = 0,
    };

    /// <summary>The user's file as it is: core keys untouched, the given extra keys (if any) written on top.</summary>
    public static TuneConfig Current(GraphicsApi api) => new()
    {
        Api = api,
        IsCurrent = true,
        ThreadingMode = 0,
        Workers = 0,
        BackgroundWorkers = 0,
        GfxJobs = 0,
        SpinTimeNs = 0,
        JobBatching = 0,
    };

    /// <summary>
    /// The user's file as it is, with the extra-parameter keys it already contains made explicit (so the config's
    /// name and hash show them).
    /// </summary>
    public static TuneConfig Current(GraphicsApi api, BootConfigDocument doc)
        => Current(api).WithSettings(ExtraParameters.OwnedKeys.Where(k => doc.Get(k) != null).Select(k => new KeySetting(k, doc.Get(k))));

    /// <summary>
    /// Exactly the managed keys of another boot.config file (core and extra keys, absent ones removed), on top of the
    /// user's file.
    /// </summary>
    public static TuneConfig FromFile(BootConfigDocument doc, GraphicsApi api)
        => Current(api).WithSettings(ManagedKeys.All.Concat(ExtraParameters.OwnedKeys).Distinct().Select(k => new KeySetting(k, doc.Get(k))));

    public IReadOnlyList<KeySetting> ExtraSettings => ExtraSet.Parse(Extras);

    public TuneConfig WithSettings(IEnumerable<KeySetting> settings) => ExtraParameters.Apply(this, settings);

    public TuneConfig WithSettings(params KeySetting[] settings) => ExtraParameters.Apply(this, settings);

    /// <summary>
    /// Canonical text form, used for hashing and caching. Unchanged for configs without extras, a screen mode, game settings,
    /// an affinity or high priority.
    /// </summary>
    public string Canonical
    {
        get
        {
            string core = IsStock
                ? $"api={Api.Id()};stock=1"
                : IsCurrent
                    ? $"api={Api.Id()};current=1"
                    : string.Create(CultureInfo.InvariantCulture,
                        $"api={Api.Id()};mode={ThreadingMode};w={Workers};bg={BackgroundWorkers};sync={JobsSync ?? "-"};gfxjobs={GfxJobs};spin={SpinTimeNs};batch={JobBatching}");
            string text = Extras.Length == 0 ? core : core + ";x=" + Extras;
            if (Borderless) text += ";screen=" + BorderlessToken;
            if (Tweaks != GameTweak.None) text += ";game=" + string.Join("+", GameTweaks.Each(Tweaks).Select(GameTweaks.Token));
            if (AffinityMask != 0) text += ";aff=" + CpuAffinity.Hex(AffinityMask);
            if (HighPriority) text += ";" + GamePriority.Token;
            return string.IsNullOrEmpty(GameSettings) ? text : text + ";gs=" + GameSettings;
        }
    }

    public string Hash
    {
        get
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(Canonical));
            return Convert.ToHexString(bytes, 0, 5).ToLowerInvariant();
        }
    }

    /// <summary>Borderless full screen in a config's name and in A/B test specs ("dx11 w3 m3 nobatch borderless").</summary>
    public const string BorderlessToken = "borderless";

    /// <summary>
    /// Short label for progress lines, e.g. "vulkan w5 m6", "dx11 w2 m3 late flip", "vulkan w4 m6 nobatch",
    /// "dx11 w3 m3 nobatch borderless", "dx12 w5 m3 noicons anim0" (hotkey icons hidden, animation quality Very low),
    /// "dx11 w5 m3 aff=FFC" (kept on CPUs 2-11) or "dx11 w5 m3 prio=high" (at high priority).
    /// </summary>
    public string ShortName
    {
        get
        {
            StringBuilder sb;
            if (IsStock) sb = new StringBuilder($"{Api.Id()} stock");
            else if (IsCurrent) sb = new StringBuilder($"{Api.Id()} current");
            else
            {
                sb = new StringBuilder($"{Api.Id()} w{Workers} m{ThreadingMode}");
                if (JobsSync == ManagedKeys.LateUpdateSync) sb.Append(" late");
                else if (JobsSync != null) sb.Append(" sync=").Append(JobsSync);
                if (BackgroundWorkers != 2) sb.Append(" bg").Append(BackgroundWorkers);
                if (GfxJobs != 1) sb.Append(" nogfxjobs");
                if (SpinTimeNs != 500000) sb.Append(" spin").Append(SpinTimeNs);
                if (JobBatching != 1) sb.Append(JobBatching == 0 ? " nobatch" : " batch" + JobBatching);
            }
            foreach (var t in ExtraTokens.Encode(ExtraSettings)) sb.Append(' ').Append(t);
            if (Borderless) sb.Append(' ').Append(BorderlessToken);
            foreach (var t in GameTweaks.Each(Tweaks)) sb.Append(' ').Append(GameTweaks.Token(t));
            if (AffinityMask != 0) sb.Append(" aff=").Append(CpuAffinity.Hex(AffinityMask));
            if (HighPriority) sb.Append(' ').Append(GamePriority.Token);
            if (!string.IsNullOrEmpty(GameSettings)) sb.Append(" +").Append(GameVideoSettings.Short(GameSettings));
            return sb.ToString();
        }
    }

    public override string ToString() => ShortName;

    /// <summary>The core managed keys this config writes (null = key must be absent). Empty for <see cref="IsCurrent"/>.</summary>
    public IReadOnlyList<(string Key, string? Value)> CoreValues()
    {
        if (IsCurrent) return Array.Empty<(string, string?)>();
        if (IsStock)
        {
            return new (string, string?)[]
            {
                (ManagedKeys.GfxEnableGfxJobs, "1"),
                (ManagedKeys.GfxThreadingMode, "6"),
                (ManagedKeys.JobWorkerCount, null),
                (ManagedKeys.BackgroundJobWorkerCount, null),
                (ManagedKeys.GfxJobsSync, null),
                (ManagedKeys.JobSystemWaitSpinTimeNs, null),
                (ManagedKeys.JobBatching, null),
            };
        }
        var ci = CultureInfo.InvariantCulture;
        return new (string, string?)[]
        {
            (ManagedKeys.GfxEnableGfxJobs, GfxJobs.ToString(ci)),
            (ManagedKeys.GfxThreadingMode, ThreadingMode.ToString(ci)),
            (ManagedKeys.JobWorkerCount, Workers.ToString(ci)),
            (ManagedKeys.BackgroundJobWorkerCount, BackgroundWorkers.ToString(ci)),
            (ManagedKeys.GfxJobsSync, JobsSync),
            (ManagedKeys.JobSystemWaitSpinTimeNs, SpinTimeNs.ToString(ci)),
            (ManagedKeys.JobBatching, JobBatching.ToString(ci)),
        };
    }

    /// <summary>
    /// Desired value of each key this config writes (null = key must be absent): the core keys, then the extra
    /// settings (an extra setting of a core key overrides it).
    /// </summary>
    public IReadOnlyList<(string Key, string? Value)> ManagedValues()
    {
        var list = CoreValues().ToList();
        foreach (var s in ExtraSettings)
        {
            int i = list.FindIndex(x => x.Key == s.Key);
            if (i >= 0) list[i] = (s.Key, s.Value);
            else list.Add((s.Key, s.Value));
        }
        return list;
    }

    /// <summary>
    /// Writes this config's keys into <paramref name="doc"/>. Keys not in <paramref name="supportedKeys"/> (not present
    /// in this Unity build's UnityPlayer.dll) are never written; if present they are left alone. Keys in
    /// <paramref name="revert"/> that this config does not set are put back to their value from before the tool wrote
    /// them, and <see cref="ManagedKeys.InertRemoved"/> keys are removed (neither for <see cref="IsCurrent"/>, which
    /// means the file as it is). Returns a description of each change.
    /// </summary>
    public List<string> ApplyTo(BootConfigDocument doc, IReadOnlySet<string>? supportedKeys = null,
        IReadOnlyDictionary<string, string?>? revert = null)
    {
        var changes = new List<string>();
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in ManagedValues())
        {
            written.Add(key);
            bool supported = supportedKeys == null || supportedKeys.Contains(key);
            Write(doc, key, value, supported, changes);
        }
        if (revert != null && !IsCurrent)
        {
            foreach (var (key, before) in revert)
                if (!written.Contains(key))
                    Write(doc, key, before, supported: true, changes, " (tool leftover reverted)");
        }
        if (!IsCurrent)
        {
            // Dead lines of the shipped file. Kept only if this UnityPlayer.dll contains the key after all.
            foreach (var (key, why) in ManagedKeys.InertRemoved)
                if (!written.Contains(key) && (supportedKeys == null || !supportedKeys.Contains(key)))
                    Write(doc, key, null, supported: true, changes, $" ({why})");
        }
        return changes;
    }

    private static void Write(BootConfigDocument doc, string key, string? value, bool supported, List<string> changes, string note = "")
    {
        string? before = doc.Get(key);
        if (value == null)
        {
            if (before != null && doc.Remove(key))
                changes.Add($"{key}: {before} -> (removed){note}");
        }
        else if (supported)
        {
            if (doc.Set(key, value))
                changes.Add($"{key}: {before ?? "(absent)"} -> {value}{note}");
        }
    }

    /// <summary>
    /// Reads the managed-key state of an existing boot.config into a searched config (API supplied separately), for
    /// display. Missing keys take the engine defaults from the boot.config reference (background workers 16, spin
    /// 500000, batching 1, graphics jobs 0; workers 0 meaning "Unity auto"). Use
    /// <see cref="Current(GraphicsApi, BootConfigDocument)"/> to run a file exactly as it is.
    /// </summary>
    public static TuneConfig FromDocument(BootConfigDocument doc, GraphicsApi api)
    {
        int I(string key, int dflt) => int.TryParse(doc.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : dflt;
        long L(string key, long dflt) => long.TryParse(doc.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : dflt;
        var extras = ExtraParameters.OwnedKeys.Where(k => doc.Get(k) != null).Select(k => new KeySetting(k, doc.Get(k))).ToList();
        bool isStockLike = doc.Get(ManagedKeys.JobWorkerCount) == null
                           && doc.Get(ManagedKeys.BackgroundJobWorkerCount) == null
                           && doc.Get(ManagedKeys.GfxJobsSync) == null
                           && doc.Get(ManagedKeys.JobSystemWaitSpinTimeNs) == null
                           && doc.Get(ManagedKeys.JobBatching) == null
                           && I(ManagedKeys.GfxThreadingMode, 6) == 6
                           && I(ManagedKeys.GfxEnableGfxJobs, 1) == 1;
        if (isStockLike)
            return Stock(api).WithSettings(extras);
        return new TuneConfig
        {
            Api = api,
            GfxJobs = I(ManagedKeys.GfxEnableGfxJobs, 0),
            ThreadingMode = GfxThreadingModes.Parse(doc.Get(ManagedKeys.GfxThreadingMode)) ?? 0,
            Workers = I(ManagedKeys.JobWorkerCount, 0),
            BackgroundWorkers = I(ManagedKeys.BackgroundJobWorkerCount, 16),
            JobsSync = doc.Get(ManagedKeys.GfxJobsSync),
            SpinTimeNs = L(ManagedKeys.JobSystemWaitSpinTimeNs, 500000),
            JobBatching = I(ManagedKeys.JobBatching, 1),
        }.WithSettings(extras);
    }

    /// <summary>
    /// The gfx-threading-mode Player.log should report after <paramref name="applied"/> was written for this config's
    /// API, or null when the file leaves the mode to the engine.
    /// </summary>
    public IReadOnlyList<int>? ExpectedThreadingModes(BootConfigDocument applied)
        => RequestedThreadingMode(applied) is int m ? GfxThreadingModes.Accepted(Api, m, GfxJobsOn(applied)) : null;

    /// <summary>The gfx-threading-mode <paramref name="applied"/> asks for, or null when it leaves it to the engine.</summary>
    public static int? RequestedThreadingMode(BootConfigDocument applied) => GfxThreadingModes.Parse(applied.Get(ManagedKeys.GfxThreadingMode));

    /// <summary>gfx-enable-gfx-jobs in <paramref name="applied"/>: true, false, or null when the file doesn't set it.</summary>
    public static bool? GfxJobsOn(BootConfigDocument applied)
    {
        var v = applied.Get(ManagedKeys.GfxEnableGfxJobs)?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        return v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase);
    }
}
