using System.Globalization;
using System.Text.Json.Serialization;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Config;

/// <summary>When a fine-tuning check runs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExtraTier>))]
public enum ExtraTier
{
    /// <summary>Part of every tune.</summary>
    Default,
    /// <summary>Only with --extras all, or when named (checks that never measured a gain in the tunes users sent in).</summary>
    All,
}

[JsonConverter(typeof(JsonStringEnumConverter<ExtrasLevel>))]
public enum ExtrasLevel { None, Default, All }

/// <summary>Which fine-tuning checks a tune runs: a level, or an explicit list of check ids.</summary>
public sealed record ExtrasSelection
{
    public ExtrasLevel Level { get; init; }
    public IReadOnlyList<string> Ids { get; init; } = Array.Empty<string>();

    public static ExtrasSelection None => new() { Level = ExtrasLevel.None };
    public static ExtrasSelection Default => new() { Level = ExtrasLevel.Default };
    public static ExtrasSelection AllParams => new() { Level = ExtrasLevel.All };

    public bool IsNone => Level == ExtrasLevel.None && Ids.Count == 0;

    public bool Includes(ExtraParam p) => Ids.Count > 0
        ? Ids.Contains(p.Id, StringComparer.OrdinalIgnoreCase)
        : Level switch { ExtrasLevel.All => true, ExtrasLevel.Default => p.Tier == ExtraTier.Default, _ => false };

    public string Text => Ids.Count > 0 ? string.Join(",", Ids) : Level.ToString().ToLowerInvariant();

    public override string ToString() => Text;

    /// <summary>"none", "default", "all", or a comma-separated list of check ids ("batching", "flip").</summary>
    public static ExtrasSelection Parse(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        switch (t)
        {
            case "" or "none" or "off" or "no" or "0": return None;
            case "default" or "on" or "yes" or "1": return Default;
            case "all": return AllParams;
        }
        var ids = t.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        var unknown = ids.Where(i => !ExtraParameters.ById.ContainsKey(i)).ToList();
        if (unknown.Count > 0)
            throw new FormatException($"unknown fine-tuning check(s): {string.Join(", ", unknown)}. Known: {string.Join(", ", ExtraParameters.All.Select(p => p.Id))}");
        return new ExtrasSelection { Level = ExtrasLevel.None, Ids = ids };
    }
}

/// <summary>What the tuner knows when it builds the candidates of a fine-tuning check.</summary>
public sealed class ExtraContext
{
    public ExtrasSelection Selection { get; init; } = ExtrasSelection.None;
    /// <summary>
    /// Value of each key in the file the session starts from, after tool-written leftovers are reverted
    /// (null = absent). Null map = assume every extra key is absent.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? BaseValues { get; init; }

    /// <summary>The value <paramref name="key"/> will have when <paramref name="c"/> is applied (null = absent).</summary>
    public string? Effective(TuneConfig c, string key)
    {
        key = ExtraSet.NormalizeKey(key);
        foreach (var s in c.ExtraSettings)
            if (s.Key == key) return s.Value;
        if (ManagedKeys.All.Contains(key))
        {
            if (c.IsCurrent) return Base(key);
            foreach (var (k, v) in c.CoreValues())
                if (k == key) return v;
            return null;
        }
        return c.IsCurrent ? null : Base(key);
    }

    private string? Base(string key) => BaseValues != null && BaseValues.TryGetValue(key, out var v) ? v : null;
}

/// <summary>One candidate setting of a fine-tuning check.</summary>
public sealed record ExtraOption(string Token, IReadOnlyList<KeySetting> Settings)
{
    public string Describe() => string.Join(", ", Settings.Where(s => s.Value != null).Select(s => $"{s.Key}={s.Value}")) is { Length: > 0 } set
        ? set
        : "keys removed (engine default)";
}

/// <summary>Options to test for a parameter, or why there is nothing to test.</summary>
public sealed record ExtraPlan(IReadOnlyList<ExtraOption> Options, string? Evidence = null, string? Skip = null);

/// <summary>One built candidate: the option and the full config it produces.</summary>
public sealed record ExtraCandidate(ExtraOption Option, TuneConfig Config);

/// <summary>A boot.config setting the fine-tuning step checks after the core search.</summary>
public sealed class ExtraParam
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Category { get; init; }
    /// <summary>Every key this parameter writes (first = the main key).</summary>
    public required string[] Keys { get; init; }
    /// <summary>Default as shown to the user: the engine default, or what the game runs without the key.</summary>
    public required string Default { get; init; }
    /// <summary>Human description of the values tried.</summary>
    public required string Tested { get; init; }
    public required string What { get; init; }
    public required string Why { get; init; }
    /// <summary>For a check only --extras all runs: why a tune leaves it out, in one line (the report's "not tested").</summary>
    public string? LeftOut { get; init; }
    public ExtraTier Tier { get; init; } = ExtraTier.Default;
    /// <summary>APIs the parameter means anything on; null = all.</summary>
    public GraphicsApi[]? Apis { get; init; }
    /// <summary>The engine's own value for the main key: writing it is the same as leaving the key out.</summary>
    public string? DefaultValue { get; init; }
    /// <summary>Boolean key: 1/true/yes and 0/false/off are the same value (Unity parses them case-insensitively).</summary>
    public bool IsBool { get; init; }
    /// <summary>Also test "keys removed" when the parameter is already set in the starting config.</summary>
    public bool OffOption { get; init; } = true;
    /// <summary>Token of the "keys removed" candidate (default: "-key", or "id-off" for several keys).</summary>
    public string? OffToken { get; init; }
    /// <summary>
    /// For parameters whose keys are aliases of one setting: maps the keys' values (null = absent) to that setting
    /// ("flip", "default"...). Candidates that leave the setting unchanged are not tested. Null = compare key by key.
    /// </summary>
    public Func<Func<string, string?>, string>? State { get; init; }
    public required Func<ExtraContext, ExtraParam, ExtraPlan> Plan { get; init; }
    /// <summary>Why the check means nothing for this config (graphics jobs off for the sync check), or null.</summary>
    public Func<TuneConfig, string?>? SkipWhen { get; init; }

    public bool AppliesTo(GraphicsApi api) => Apis == null || Apis.Contains(api);

    public string ApiText => Apis == null ? "all" : string.Join("/", Apis.Select(a => a.Id()));

    /// <summary>Canonical form of a value of this parameter's main key; null = same as absent (engine default).</summary>
    public string? Normalize(string? value)
    {
        if (value == null) return null;
        value = value.Trim();
        if (IsBool && ExtraParameters.ParseBool(value) is bool b) value = b ? "1" : "0";
        return DefaultValue != null && value == DefaultValue ? null : value;
    }

    /// <summary>Candidates to compare with <paramref name="best"/>: options that change something, plus "off" when set.</summary>
    public (List<ExtraCandidate> Candidates, string? Evidence, string? Skip) Build(TuneConfig best, ExtraContext ctx)
    {
        var plan = Plan(ctx, this);
        var list = new List<ExtraCandidate>();
        string? baseState = State?.Invoke(k => ctx.Effective(best, k));
        foreach (var opt in plan.Options)
        {
            var cfg = ExtraParameters.Apply(best, opt.Settings);
            bool noop = State != null
                ? State(k => ctx.Effective(cfg, k)) == baseState
                : opt.Settings.All(s => Same(s.Key, ctx.Effective(best, s.Key), s.Value));
            if (!noop) list.Add(new ExtraCandidate(opt, cfg));
        }
        bool active = State != null
            ? baseState != State(_ => null)
            : Keys.Any(k => !ManagedKeys.All.Contains(k) && Norm(k, ctx.Effective(best, k)) != null);
        if (OffOption && active)
        {
            var off = new ExtraOption(OffToken ?? (Keys.Length > 1 ? Id + "-off" : "-" + Keys[0]), Keys.Select(k => new KeySetting(k, null)).ToList());
            list.Add(new ExtraCandidate(off, ExtraParameters.Apply(best, off.Settings)));
        }
        var unique = list.Where(c => c.Config.Hash != best.Hash).DistinctBy(c => c.Config.Hash).ToList();
        string? skip = unique.Count == 0 ? plan.Skip ?? "already set to every tested value" : null;
        return (unique, plan.Evidence, skip);
    }

    private string? Norm(string key, string? value) => key == Keys[0] ? Normalize(value) : value;

    private bool Same(string key, string? a, string? b) => Norm(key, a) == Norm(key, b);
}

/// <summary>boot.config keys used by the fine-tuning step (from the boot.config reference for Unity 6000.0.43f1).</summary>
public static class ExtraKeys
{
    public const string VulkanVertexInputDynamicState = "vulkan-vertex-input-dynamic-state";

    public const string D3D11FlipMode = "force-d3d11-flip-mode";
    public const string D3D11FlipModel = "force-d3d11-flip-model";
    public const string D3D11BitbltMode = "force-d3d11-bitblt-mode";
    public const string D3D11BitbltModel = "force-d3d11-bitblt-model";
    public const string D3D11BltbltMode = "force-d3d11-bltblt-mode";

    /// <summary>The five D3D11 presentation-model keys (two flip spellings, three BitBlt spellings, typo included).</summary>
    public static readonly string[] D3D11Present = { D3D11FlipMode, D3D11FlipModel, D3D11BitbltMode, D3D11BitbltModel, D3D11BltbltMode };

    public const string PresentDefault = "default";

    /// <summary>
    /// The D3D11 presentation model the keys select: "flip", "bitblt", "mixed" (both forced) or "default" (none forced:
    /// the game's player setting decides).
    /// </summary>
    public static string PresentState(Func<string, string?> get)
    {
        bool On(string k) => ExtraParameters.ParseBool(get(k)) == true;
        bool flip = On(D3D11FlipMode) || On(D3D11FlipModel);
        bool blt = On(D3D11BitbltMode) || On(D3D11BitbltModel) || On(D3D11BltbltMode);
        return flip && blt ? "mixed" : flip ? "flip" : blt ? "bitblt" : PresentDefault;
    }

    /// <summary>
    /// Fingerprint of the boot.config settings that change which Vulkan pipelines the game compiles. A shader-cache
    /// warm-up only covers the fingerprint it ran with. "" = engine defaults.
    /// </summary>
    public static string PipelineKey(Func<string, string?> get)
    {
        var v = get(VulkanVertexInputDynamicState)?.Trim();
        return v == null || v == "1" ? "" : "vertex-input-dynamic-state=" + v;
    }

    public static string PipelineKey(BootConfigDocument doc) => PipelineKey(doc.Get);
}

/// <summary>The fine-tuning checks, in test order.</summary>
public static class ExtraParameters
{
    public const long KiB = 1024;
    public const long MiB = 1024 * 1024;

    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    private static ExtraOption Opt(string token, string key, string value) => new(token, new[] { new KeySetting(key, value) });

    /// <summary>The "flip" setting: force-d3d11-flip-mode=1, every other presentation key removed.</summary>
    public static ExtraOption FlipOption()
        => new("flip", ExtraKeys.D3D11Present.Select(k => new KeySetting(k, k == ExtraKeys.D3D11FlipMode ? "1" : null)).ToList());

    /// <summary>Unity's boolean spellings: 1/true/yes and 0/false/off, case-insensitive.</summary>
    public static bool? ParseBool(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" => true,
        "0" or "false" or "off" => false,
        _ => null,
    };

    public static readonly IReadOnlyList<ExtraParam> All = new ExtraParam[]
    {
        new()
        {
            Id = "batching", Title = "job batching", Category = "job system", OffOption = false, IsBool = true, DefaultValue = "1",
            Keys = new[] { ManagedKeys.JobBatching }, Default = "1 (on)", Tested = "the other value: on when the start has it off (DirectX 11), else off",
            What = "With job-batching=0, jobs go to the worker threads as soon as they are scheduled instead of being held " +
                   "back and started in batches.",
            Why = "Unity holds jobs back because waking worker threads is expensive. Started at once, they can finish sooner " +
                  $"and the main thread waits less for them. In the tunes users sent in, off was faster on DirectX 11 in all " +
                  $"{PriorRules.Evidence.BatchingDx11Full} full comparisons ({PriorRules.Evidence.BatchingDx11Range}; in " +
                  $"{PriorRules.Evidence.BatchingDx11Tunes - PriorRules.Evidence.BatchingDx11Full} more one quick round showed no gain), so it " +
                  "is the start there and this checks turning it back on; on DirectX 12 and Vulkan it made no difference, and this " +
                  "checks turning it off.",
            // Only the option that changes something is tested (Build drops the other).
            Plan = (_, _) => new ExtraPlan(new[] { Opt("nobatch", ManagedKeys.JobBatching, "0"), Opt("batch", ManagedKeys.JobBatching, "1") }),
        },
        new()
        {
            Id = "flip", Title = "DX11 flip model", Category = "presentation", Apis = new[] { GraphicsApi.DX11 }, Tier = ExtraTier.All,
            Keys = ExtraKeys.D3D11Present, Default = "player setting", Tested = "flip model forced (force-d3d11-flip-mode=1)",
            OffToken = "present-default", State = ExtraKeys.PresentState,
            What = "Forces the DXGI flip presentation model for the DX11 swap chain (force-d3d11-flip-mode=1). If your file " +
                   "already forces a presentation model, the check instead tests leaving it to the game.",
            Why = "With the older BitBlt model every frame is copied into the desktop compositor; the flip model hands it " +
                  "over without the copy and allows fullscreen optimisations. If the game already uses the flip model " +
                  "(Unity's default player setting), forcing it changes nothing. In the " +
                  $"{PriorRules.Evidence.FlipTunes} DirectX 11 tunes users sent in that checked it ({PriorRules.Evidence.FlipPcs} PCs) it was " +
                  $"never faster (the {PriorRules.Evidence.FlipFull} full comparisons after a promising quick round were all within " +
                  "run-to-run noise), so a tune checks it only with --extras all. DX11 only: Vulkan and DX12 ignore these keys.",
            LeftOut = $"never faster in the {PriorRules.Evidence.FlipTunes} DirectX 11 tunes users sent in that checked it; --extras all measures it",
            Plan = (_, _) => new ExtraPlan(new[] { FlipOption() }),
        },
        new()
        {
            Id = "sync", Title = "graphics-jobs sync", Category = "job system", OffOption = false,
            Keys = new[] { ManagedKeys.GfxJobsSync }, Default = "Unity's default",
            Tested = "late-update sync (Unity's default when the start has late-update sync)",
            What = "gfx-jobs-sync=after-script-late-update makes the graphics jobs wait until the game's scripts have run " +
                   "LateUpdate; without the key Unity picks the point itself.",
            Why = "It changes how early the graphics jobs can start. In " +
                  $"{PriorRules.Evidence.SyncNoDifference} of the {PriorRules.Evidence.SyncComparisons} comparisons in the tunes users sent in it " +
                  $"made no clear difference, and the {PriorRules.Evidence.SyncComparisons - PriorRules.Evidence.SyncNoDifference} that did went to " +
                  "Unity's default (neither repeated on its PC), so the start leaves it to Unity and this checks late-update sync in one " +
                  "quick round instead of a full comparison.",
            Plan = (_, _) => new ExtraPlan(new[]
            {
                Opt("late", ManagedKeys.GfxJobsSync, ManagedKeys.LateUpdateSync),
                new ExtraOption("nosync", new[] { new KeySetting(ManagedKeys.GfxJobsSync, null) }),
            }),
            SkipWhen = c => c.GfxJobs == 0 ? "graphics jobs are off (gfx-enable-gfx-jobs=0), so gfx-jobs-sync does nothing" : null,
        },
        new()
        {
            Id = "bg", Title = "background workers", Category = "job system", OffOption = false, Tier = ExtraTier.All,
            Keys = new[] { ManagedKeys.BackgroundJobWorkerCount }, Default = "2 (the start)", Tested = "1 and 4",
            What = "background-job-worker-count: threads for background work such as loading.",
            Why = $"No value was faster than 2 in any of the {PriorRules.Evidence.BgSpinTunes} tunes users sent in that measured it " +
                  $"({PriorRules.Evidence.BgSpinPcs} PCs), so a tune measures it only with --extras all.",
            LeftOut = $"no value beat 2 in the {PriorRules.Evidence.BgSpinTunes} tunes users sent in that measured it; --extras all measures it",
            Plan = (_, _) => new ExtraPlan(new[] { Opt("bg1", ManagedKeys.BackgroundJobWorkerCount, "1"), Opt("bg4", ManagedKeys.BackgroundJobWorkerCount, "4") }),
        },
        new()
        {
            Id = "spin", Title = "worker spin wait", Category = "job system", OffOption = false, Tier = ExtraTier.All,
            Keys = new[] { ManagedKeys.JobSystemWaitSpinTimeNs }, Default = "0.5 ms (Unity's default)", Tested = "125 µs and 2 ms",
            What = "job-system-wait-spin-time-ns: how long an idle job worker keeps looking for work before it sleeps.",
            Why = $"No value was faster than 0.5 ms in any of the {PriorRules.Evidence.BgSpinTunes} tunes users sent in that measured " +
                  $"it ({PriorRules.Evidence.BgSpinPcs} PCs), so a tune measures it only with --extras all.",
            LeftOut = $"no value beat 0.5 ms in the {PriorRules.Evidence.BgSpinTunes} tunes users sent in that measured it; --extras all measures it",
            Plan = (_, _) => new ExtraPlan(new[]
            {
                Opt("spin125000", ManagedKeys.JobSystemWaitSpinTimeNs, "125000"),
                Opt("spin2000000", ManagedKeys.JobSystemWaitSpinTimeNs, "2000000"),
            }),
        },
    };

    public static readonly IReadOnlyDictionary<string, ExtraParam> ById =
        All.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

    /// <summary>Keys the fine-tuning step may write that are not core managed keys (tracked by the ledger).</summary>
    public static readonly IReadOnlyList<string> OwnedKeys =
        All.SelectMany(p => p.Keys).Where(k => !ManagedKeys.All.Contains(k)).Distinct().ToList();

    /// <summary>
    /// Applies <paramref name="settings"/> to a config. Core keys of a searched config go to their fields; everything
    /// else (and core keys of "current"/"stock" configs, whose fields are not written) goes to <see cref="TuneConfig.Extras"/>.
    /// </summary>
    public static TuneConfig Apply(TuneConfig c, IEnumerable<KeySetting> settings)
    {
        var rest = new List<KeySetting>();
        foreach (var s0 in settings)
        {
            var s = s0 with { Key = ExtraSet.NormalizeKey(s0.Key) };
            if (!c.IsCurrent && !c.IsStock && TryCoreField(c, s, out var updated))
            {
                c = updated with { Extras = ExtraSet.Without(updated.Extras, s.Key) };
                continue;
            }
            rest.Add(s);
        }
        return rest.Count == 0 ? c : c with { Extras = ExtraSet.Merge(c.Extras, rest) };
    }

    private static bool TryCoreField(TuneConfig c, KeySetting s, out TuneConfig updated)
    {
        updated = c;
        string? v = s.Value;
        bool Int(out int i) { i = 0; return v != null && int.TryParse(v, NumberStyles.Integer, Ci, out i); }
        switch (s.Key)
        {
            case ManagedKeys.GfxJobsSync:
                updated = c with { JobsSync = v };
                return true;
            case ManagedKeys.JobBatching when Int(out var b):
                updated = c with { JobBatching = b };
                return true;
            case ManagedKeys.JobWorkerCount when Int(out var w):
                updated = c with { Workers = w };
                return true;
            case ManagedKeys.BackgroundJobWorkerCount when Int(out var bg):
                updated = c with { BackgroundWorkers = bg };
                return true;
            case ManagedKeys.GfxEnableGfxJobs when Int(out var g):
                updated = c with { GfxJobs = g };
                return true;
            case ManagedKeys.JobSystemWaitSpinTimeNs when v != null && long.TryParse(v, NumberStyles.Integer, Ci, out var spin):
                updated = c with { SpinTimeNs = spin };
                return true;
            case ManagedKeys.GfxThreadingMode when GfxThreadingModes.Parse(v) is int mode:
                updated = c with { ThreadingMode = mode };
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// Short tokens for extra settings, used in config names ("dx11 w2 m3 late flip", "vulkan w4 m6 nobatch") and
/// accepted back by bench specs.
/// </summary>
public static class ExtraTokens
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    private sealed record Rule(string Prefix, string Key, char Kind, string? Fixed = null);

    // Kind: 'f' fixed value, 'i' integer suffix, 's' size suffix (k/m/g).
    private static readonly Rule[] Rules =
    {
        new("novtxdyn", ExtraKeys.VulkanVertexInputDynamicState, 'f', "0"),
        new("nobatch", ManagedKeys.JobBatching, 'f', "0"),
        new("nogfxjobs", ManagedKeys.GfxEnableGfxJobs, 'f', "0"),
        new("late", ManagedKeys.GfxJobsSync, 'f', ManagedKeys.LateUpdateSync),
        new("batch", ManagedKeys.JobBatching, 'i'),
        new("gfxjobs", ManagedKeys.GfxEnableGfxJobs, 'i'),
        new("spin", ManagedKeys.JobSystemWaitSpinTimeNs, 'i'),
        new("bg", ManagedKeys.BackgroundJobWorkerCount, 'i'),
        new("w", ManagedKeys.JobWorkerCount, 'i'),
        new("m", ManagedKeys.GfxThreadingMode, 'i'),
    };

    public static string FormatSize(long bytes)
    {
        if (bytes > 0 && bytes % (1024L * 1024 * 1024) == 0) return (bytes / (1024L * 1024 * 1024)).ToString(Ci) + "g";
        if (bytes > 0 && bytes % (1024L * 1024) == 0) return (bytes / (1024L * 1024)).ToString(Ci) + "m";
        if (bytes > 0 && bytes % 1024 == 0) return (bytes / 1024).ToString(Ci) + "k";
        return bytes.ToString(Ci);
    }

    public static long? ParseSize(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s.Length == 0) return null;
        long mul = 1;
        char last = s[^1];
        if (last is 'k' or 'm' or 'g')
        {
            mul = last switch { 'k' => 1024L, 'm' => 1024L * 1024, _ => 1024L * 1024 * 1024 };
            s = s[..^1];
        }
        return long.TryParse(s, NumberStyles.Integer, Ci, out var n) && n >= 0 && n < long.MaxValue / mul ? n * mul : null;
    }

    /// <summary>Tokens describing the extra settings of a config.</summary>
    public static List<string> Encode(IReadOnlyList<KeySetting> settings)
    {
        var map = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var s in settings) map[s.Key] = s.Value;
        var tokens = new List<string>();

        // The D3D11 presentation keys as one setting: "flip", "bitblt" or "present-default" (all five removed).
        var present = ExtraKeys.D3D11Present;
        if (present.All(map.ContainsKey) && present.All(k => map[k] == null))
        {
            tokens.Add("present-default");
            foreach (var k in present) map.Remove(k);
        }
        foreach (var (lead, token) in new[] { (ExtraKeys.D3D11FlipMode, "flip"), (ExtraKeys.D3D11BitbltMode, "bitblt") })
        {
            if (map.TryGetValue(lead, out var v) && v == "1" && present.Where(k => k != lead).All(k => map.ContainsKey(k) && map[k] == null))
            {
                tokens.Add(token);
                foreach (var k in present) map.Remove(k);
            }
        }

        foreach (var key in map.Keys.ToList())
        {
            var value = map[key];
            string? token = null;
            if (value == null)
            {
                token = "-" + key;
            }
            else if (key == ManagedKeys.GfxJobsSync)
            {
                token = value == ManagedKeys.LateUpdateSync ? "late" : "sync=" + value;
            }
            else
            {
                foreach (var r in Rules)
                {
                    if (r.Key != key) continue;
                    if (r.Kind == 'f' && value == r.Fixed) { token = r.Prefix; break; }
                    if (r.Kind == 'i' && long.TryParse(value, NumberStyles.Integer, Ci, out _)) { token = r.Prefix + value; break; }
                    if (r.Kind == 's' && long.TryParse(value, NumberStyles.Integer, Ci, out var bytes)) { token = r.Prefix + FormatSize(bytes); break; }
                }
                token ??= key + "=" + value;
            }
            tokens.Add(token);
            map.Remove(key);
        }
        return tokens;
    }

    /// <summary>
    /// Decodes an extra-setting token ("flip", "present-default", "novtxdyn", "-key", ...).
    /// Core tokens (w4, m6, late, sync=...) are left to <see cref="ConfigSpec"/>.
    /// </summary>
    public static bool TryDecode(string token, out List<KeySetting> settings)
    {
        settings = new List<KeySetting>();
        var t = token.Trim().ToLowerInvariant();
        switch (t)
        {
            case "flip":
                settings.AddRange(ExtraParameters.FlipOption().Settings);
                return true;
            case "bitblt":
                settings.AddRange(ExtraKeys.D3D11Present.Select(k => new KeySetting(k, k == ExtraKeys.D3D11BitbltMode ? "1" : null)));
                return true;
            case "present-default":
                settings.AddRange(ExtraKeys.D3D11Present.Select(k => new KeySetting(k, null)));
                return true;
        }
        if (t.Length > 1 && t[0] == '-' && ExtraSet.IsValidKey(t[1..]))
        {
            settings.Add(new KeySetting(t[1..], null));
            return true;
        }
        foreach (var r in Rules)
        {
            // Core tokens are parsed by ConfigSpec, which knows whether they go to fields or extras.
            if (ManagedKeys.All.Contains(r.Key)) continue;
            if (r.Kind == 'f' && t == r.Prefix)
            {
                settings.Add(new KeySetting(r.Key, r.Fixed));
                return true;
            }
            if (!t.StartsWith(r.Prefix, StringComparison.Ordinal) || t.Length == r.Prefix.Length) continue;
            string rest = t[r.Prefix.Length..];
            if (r.Kind == 'i' && long.TryParse(rest, NumberStyles.Integer, Ci, out var n) && n >= 0)
            {
                settings.Add(new KeySetting(r.Key, n.ToString(Ci)));
                return true;
            }
            if (r.Kind == 's' && ParseSize(rest) is long size && size > 0)
            {
                settings.Add(new KeySetting(r.Key, size.ToString(Ci)));
                return true;
            }
        }
        return false;
    }
}
