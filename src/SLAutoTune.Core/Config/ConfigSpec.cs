using System.Globalization;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Config;

/// <summary>
/// Parses config specs for the bench command:
/// "vulkan,w4,m6", "dx11,w2,m3,late", "dx12 w5 m6 sync=wait-for-present", "stock", "stock,vulkan", "current",
/// "current,nobatch", "dx11 w2 m3 late flip", any "key=value" or "-key", or a path to a boot.config-style
/// file (optionally "path@vulkan"). Values that are not given come from the rule-based prior for that API (job
/// batching: on, unless "nobatch")
/// ("current": from the game's boot.config as it is). "cpus=2-11" (ranges joined with '+', "cpus=0-7+16-23") or
/// "aff=FFC" (a hexadecimal mask, as start /affinity takes it) keeps the game on those CPUs; "prio=high" runs it at
/// high priority (<see cref="GamePriority"/>); "borderless" runs it in borderless full screen (<see cref="ScreenModes"/>);
/// "noicons" hides the hotkey icons and "anim0" sets animation quality to Very low (<see cref="GameTweaks"/>).
/// </summary>
public static class ConfigSpec
{
    public static readonly string[] SyncValues = { "end-of-frame", "after-script-update", ManagedKeys.LateUpdateSync, "wait-for-present" };

    public static TuneConfig Parse(string spec, SystemProfile profile, byte[]? currentBoot, GraphicsApi? currentApi,
        IReadOnlySet<string>? supportedKeys = null)
    {
        var s = spec.Trim();
        string? apiSuffix = null;
        int at = s.LastIndexOf('@');
        if (at > 0 && GraphicsApiExtensions.TryParse(s[(at + 1)..], out _))
        {
            apiSuffix = s[(at + 1)..];
            s = s[..at];
        }

        GraphicsApi defaultApi = currentApi ?? GraphicsApi.DX11;   // not set: the game's default
        if (apiSuffix != null && GraphicsApiExtensions.TryParse(apiSuffix, out var sa)) defaultApi = sa;

        if (s.Length > 0 && File.Exists(s))
            return Validate(TuneConfig.FromFile(BootConfigDocument.Parse(File.ReadAllBytes(s)), defaultApi), spec);

        var tokens = s.Split(new[] { ',', ' ', ';', ':' }, StringSplitOptions.RemoveEmptyEntries)
                      .Select(t => t.ToLowerInvariant()).ToList();
        if (tokens.Count == 0) throw new FormatException("empty config spec");

        bool stock = tokens.Remove("stock");
        bool current = tokens.Remove("current");
        if (stock && current) throw new FormatException("'stock' and 'current' cannot be combined");
        GraphicsApi api = defaultApi;
        ulong affinity = 0;
        bool high = false;
        bool borderless = tokens.RemoveAll(t => t == TuneConfig.BorderlessToken) > 0;
        var tweaks = GameTweak.None;
        foreach (var t in tokens.ToList())
        {
            if (GraphicsApiExtensions.TryParse(t, out var a)) { api = a; tokens.Remove(t); }
            else if (GameTweaks.OfToken(t) is { } tweak) { tweaks |= tweak; tokens.Remove(t); }
            else if (AffinityToken(t, profile.Cpu) is ulong mask) { affinity = mask; tokens.Remove(t); }
            else if (PriorityToken(t) is bool h) { high = h; tokens.Remove(t); }
        }

        TuneConfig cfg;
        if (stock) cfg = TuneConfig.Stock(api);
        else if (current)
        {
            if (currentBoot == null) throw new FormatException("'current' needs the game's boot.config");
            cfg = TuneConfig.Current(api, BootConfigDocument.Parse(currentBoot));
        }
        // Names leave job batching out when it is on (Unity's default) and say "nobatch" when it is off, so a spec without
        // it means on, also on DirectX 11, whose rule-based start has it off: every name parses back to its config.
        else cfg = PriorRules.For(api, profile, supportedKeys).Config with { JobBatching = 1 };

        var settings = new List<KeySetting>();
        foreach (var t in tokens) settings.AddRange(Token(t, spec));
        cfg = cfg.WithSettings(settings) with { AffinityMask = affinity, HighPriority = high, Borderless = borderless, Tweaks = tweaks };
        return Validate(cfg, spec);
    }

    /// <summary>True for "prio=high" ("priority=high", "high-priority"), false for "prio=normal", null for any other token.</summary>
    private static bool? PriorityToken(string t)
    {
        if (t is "high-priority" or "highpriority") return true;
        if (t is "normal-priority") return false;
        if (!t.StartsWith("prio=", StringComparison.Ordinal) && !t.StartsWith("priority=", StringComparison.Ordinal)) return null;
        return t[(t.IndexOf('=') + 1)..] switch
        {
            "high" => true,
            "normal" => false,
            _ => throw new FormatException($"'{t}': the game's priority is prio=high or prio=normal"),
        };
    }

    /// <summary>The mask of a "cpus=2-11" or "aff=FFC" token, or null for any other token.</summary>
    private static ulong? AffinityToken(string t, CpuInfo cpu)
    {
        ulong mask;
        if (t.StartsWith("cpus=", StringComparison.Ordinal))
        {
            if (!CpuAffinity.TryParseList(t["cpus=".Length..], out mask))
                throw new FormatException($"'{t}': give CPU numbers as Task Manager counts them, e.g. cpus=2-11 or cpus=0-7+16-23");
        }
        else if (t.StartsWith("aff=", StringComparison.Ordinal) || t.StartsWith("affinity=", StringComparison.Ordinal))
        {
            if (!CpuAffinity.TryParseHex(t[(t.IndexOf('=') + 1)..], out mask))
                throw new FormatException($"'{t}': give the affinity mask in hexadecimal, as start /affinity takes it, e.g. aff=FFC");
        }
        else return null;
        if (CpuAffinity.Problem(mask, cpu) is string problem) throw new FormatException($"'{t}': {problem}");
        return mask;
    }

    private static TuneConfig Validate(TuneConfig cfg, string spec)
    {
        if (!cfg.IsCurrent && !cfg.IsStock)
        {
            if (cfg.Workers < 1 || cfg.Workers > 64) throw new FormatException("workers must be 1..64");
            if (cfg.ThreadingMode < 0 || cfg.ThreadingMode > 6) throw new FormatException("gfx-threading-mode must be 0..6");
        }
        foreach (var x in cfg.ExtraSettings)
        {
            if (x.Value != null && BootKeys.IsBlocked(x.Key, out var why))
                throw new FormatException($"'{x.Key}' is never written by this tool: {(why.Length > 0 ? char.ToLowerInvariant(why[0]) + why[1..] : why)}");
            if (x.Key == ManagedKeys.GfxThreadingMode && x.Value != null && GfxThreadingModes.Parse(x.Value) == null)
                throw new FormatException($"gfx-threading-mode '{x.Value}' is not 0..6 or legacy/native/split/off");
        }
        return cfg;
    }

    private static IEnumerable<KeySetting> Token(string t, string spec)
    {
        var ci = CultureInfo.InvariantCulture;
        string Num(string prefix)
        {
            string n = t[prefix.Length..];
            if (!long.TryParse(n, NumberStyles.Integer, ci, out var v)) throw new FormatException($"'{t}' needs a number in config spec '{spec}'");
            return v.ToString(ci);
        }
        bool Digit(int i) => t.Length > i && char.IsDigit(t[i]);

        if (t[0] == 'w' && Digit(1)) return One(ManagedKeys.JobWorkerCount, Num("w"));
        if (t.StartsWith("workers=", StringComparison.Ordinal)) return One(ManagedKeys.JobWorkerCount, Num("workers="));
        if (t[0] == 'm' && Digit(1)) return One(ManagedKeys.GfxThreadingMode, Num("m"));
        if (t.StartsWith("mode=", StringComparison.Ordinal))
        {
            var v = t["mode=".Length..];
            if (GfxThreadingModes.Parse(v) == null) throw new FormatException($"'{t}': gfx-threading-mode must be 0..6 or legacy/native/split/off");
            return One(ManagedKeys.GfxThreadingMode, v);
        }
        if (t.StartsWith("bg", StringComparison.Ordinal) && Digit(2)) return One(ManagedKeys.BackgroundJobWorkerCount, Num("bg"));
        if (t.StartsWith("spin", StringComparison.Ordinal) && Digit(4)) return One(ManagedKeys.JobSystemWaitSpinTimeNs, Num("spin"));
        if (t is "late" or "late-update") return One(ManagedKeys.GfxJobsSync, ManagedKeys.LateUpdateSync);
        if (t is "nosync" or "default-sync" or "sync=default") return One(ManagedKeys.GfxJobsSync, null);
        if (t.StartsWith("sync=", StringComparison.Ordinal)) return One(ManagedKeys.GfxJobsSync, t["sync=".Length..]);
        if (SyncValues.Contains(t)) return One(ManagedKeys.GfxJobsSync, t);
        if (t == "nogfxjobs") return One(ManagedKeys.GfxEnableGfxJobs, "0");
        if (t == "nobatch") return One(ManagedKeys.JobBatching, "0");
        if (t is "batch" or "batching") return One(ManagedKeys.JobBatching, "1");
        if (t.StartsWith("batch", StringComparison.Ordinal) && Digit(5)) return One(ManagedKeys.JobBatching, Num("batch"));
        if (t.StartsWith("gfxjobs", StringComparison.Ordinal) && Digit(7)) return One(ManagedKeys.GfxEnableGfxJobs, Num("gfxjobs"));

        if (ExtraTokens.TryDecode(t, out var extra)) return extra;

        int eq = t.IndexOf('=');
        if (eq > 0)
        {
            var key = t[..eq].Trim();
            var value = t[(eq + 1)..].Trim();
            if (!ExtraSet.IsValidKey(key)) throw new FormatException($"'{key}' is not a valid boot.config key");
            if (!ExtraSet.IsValidValue(value)) throw new FormatException($"invalid value '{value}' for {key}");
            return One(key, value);
        }
        throw new FormatException($"unknown token '{t}' in config spec '{spec}'. Examples: \"vulkan,w4,m6\", \"dx11,w2,m3,late,flip\", \"current,nobatch\", \"current,borderless\", \"current,noicons\"; " +
                                  "any boot.config key=value or -key works too ('scpsl-auto-tune params --all' lists them).");
    }

    private static IEnumerable<KeySetting> One(string key, string? value) => new[] { new KeySetting(key, value) };
}
