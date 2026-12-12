using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Config;

/// <summary>A rule-based starting config plus the human-readable reasons behind each value.</summary>
public sealed record PriorResult(TuneConfig Config, IReadOnlyList<string> Reasons);

/// <summary>
/// Rule-based priors from spec section 3 (measured on the reference PC).
/// </summary>
public static class PriorRules
{
    public const int MinWorkers = 2;

    /// <summary>Upper bound for job-worker-count during the search.</summary>
    public static int MaxWorkers(SystemProfile p) => Math.Max(MinWorkers, p.Cpu.SizingThreads - 1);

    public static PriorResult For(GraphicsApi api, SystemProfile p, IReadOnlySet<string>? supportedKeys = null)
    {
        var reasons = new List<string>();
        var cpu = p.Cpu;
        int sizing = cpu.SizingCores;
        string sizingText = cpu.IsMultiCcd
            ? $"{sizing} cores of one CCD"
            : cpu.IsHybrid ? $"{sizing} P-cores" : $"{sizing} physical cores";

        int workers;
        string workersWhy;
        if (api.IsModern())
        {
            workers = Math.Max(MinWorkers, sizing - 2);
            workersWhy = $"{sizingText} minus 2 (at least {MinWorkers}) on {api.DisplayName()}. On the reference PC (6 cores) 4 measured best " +
                         "and Unity's automatic count was 5% slower.";
        }
        else if (cpu.SizingThreads > sizing)
        {
            workers = Math.Max(MinWorkers, (int)Math.Round(sizing / 3.0, MidpointRounding.AwayFromZero));
            workersWhy = $"a third of the {sizingText}, rounded (at least {MinWorkers}) on DirectX 11. On the reference PC (6 cores, SMT) " +
                         "2 measured best, on an 8-core CPU with SMT 3 (2 and 4 were slower).";
        }
        else if (cpu.IsHybrid)
        {
            // Without hyper-threading every worker has a P-core of its own, and the E-cores take the game's other threads:
            // on an i9-13900KS (8 P-cores, hyper-threading off) 5 workers beat 3 by +3.5% and 4 by +1.5%; 6 was no better.
            workers = Math.Max(MinWorkers, sizing - 3);
            workersWhy = $"the {sizingText} minus 3 (the main thread, the render thread and one for the rest; at least {MinWorkers}) on " +
                         "DirectX 11 without hyper-threading: each worker gets a P-core of its own. On an i9-13900KS with hyper-threading off " +
                         "5 workers measured best (+3.5% over 3; 6 was no better).";
        }
        else
        {
            // Without SMT the main thread, the render thread and the workers share the cores with nothing else: half of
            // them. On a Ryzen 7 7800X3D with SMT off, 3 workers beat 5 in all four rounds of two full tunes (+1.3, +1.5,
            // +1.6, +1.5%), 4 beat 3 (+1.4% over four rounds of two quick tunes) and 6 was 4.4% slower than 5; 5 had been
            // the start (the cores minus 3) and stayed, each time just inside the noise. Half the cores starts in the
            // middle, so the search measures both neighbours.
            workers = Math.Max(MinWorkers, (int)Math.Round(sizing / 2.0, MidpointRounding.AwayFromZero));
            workersWhy = $"half the {sizingText} (at least {MinWorkers}) on DirectX 11 without SMT (hyper-threading): the main thread, the " +
                         "render thread and the workers then share the cores with nothing else. On a Ryzen 7 7800X3D with SMT off 3 and 4 " +
                         "workers measured about 1.5% faster than 5, and 6 was 4% slower.";
        }
        workers = Math.Min(workers, MaxWorkers(p));
        reasons.Add($"job-worker-count {workers}: {workersWhy}");

        bool fastDdr5 = p.Ram.IsDdr5 && p.Ram.ConfiguredSpeed >= 6000;
        int mode;
        if (api.IsModern() && fastDdr5)
        {
            mode = 6;
            reasons.Add($"gfx-threading-mode 6 (split graphics jobs): {api.DisplayName()} with DDR5-{p.Ram.ConfiguredSpeed}. On the reference PC it " +
                        "kept the average and gave about 6% better 1% and 0.1% lows.");
        }
        else
        {
            mode = 3;
            reasons.Add(api.IsModern()
                ? $"gfx-threading-mode 3 (legacy graphics jobs): {api.DisplayName()} without DDR5-6000 or faster; mode 6 measured 3% slower with DDR5-4800."
                : "gfx-threading-mode 3 (legacy graphics jobs): the DirectX 11 rule.");
        }

        string? sync = null;
        bool syncSupported = supportedKeys == null || supportedKeys.Contains(ManagedKeys.GfxJobsSync);
        if (api == GraphicsApi.DX11 && syncSupported)
        {
            sync = ManagedKeys.LateUpdateSync;
            reasons.Add("gfx-jobs-sync after-script-late-update: measured +1.9% average and +3% 1% lows on DirectX 11.");
        }
        else if (api == GraphicsApi.DX11)
        {
            reasons.Add("gfx-jobs-sync: this game's UnityPlayer.dll doesn't read it, so it stays at Unity's default.");
        }
        else
        {
            reasons.Add($"gfx-jobs-sync: Unity's default; on {api.DisplayName()} the default measured best.");
        }

        reasons.Add("background-job-worker-count 2 and job-system-wait-spin-time-ns 500000 (0.5 ms, Unity's default): the starting " +
                    "values, best on the reference PC; the tune measures the values around them on this PC.");
        reasons.Add("gfx-enable-gfx-jobs 1: graphics jobs on (off only with threading mode 2, which needs them off).");
        reasons.Add("job-batching 1 (Unity's default): the fine-tuning step tests turning it off.");

        if (cpu.IsMultiCcd)
            reasons.Add("Multi-CCD CPU: job workers are sized to one CCD. boot.config can't keep the game on one CCD; that needs CPU " +
                        "affinity set when the game starts.");

        var cfg = new TuneConfig
        {
            Api = api,
            ThreadingMode = mode,
            Workers = workers,
            BackgroundWorkers = 2,
            JobsSync = sync,
            GfxJobs = 1,
            SpinTimeNs = 500000,
            JobBatching = 1,
        };
        return new PriorResult(cfg, reasons);
    }

    /// <summary>Warnings worth printing with the profile (RAM speed, multi-CCD, HVCI...).</summary>
    public static List<string> ProfileWarnings(SystemProfile p)
    {
        var w = new List<string>();
        if (p.Ram.IsDdr5 && p.Ram.ConfiguredSpeed > 0 && p.Ram.ConfiguredSpeed <= 4800)
        {
            w.Add($"RAM runs at DDR5-{p.Ram.ConfiguredSpeed}. That usually means EXPO/XMP is off or memory training failed and the board loaded defaults. " +
                  "On the reference PC DDR5-4800 -> 6000 EXPO was +12.7% FPS (6000 -> 6200 1:1 another +5.3%). Enable EXPO/XMP in the BIOS.");
        }
        else if (p.Ram.PartNumberSpeed > 0 && p.Ram.ConfiguredSpeed > 0 && p.Ram.ConfiguredSpeed < p.Ram.PartNumberSpeed - 100)
        {
            w.Add($"RAM runs at {p.Ram.ConfiguredSpeed} MT/s but the part number suggests {p.Ram.PartNumberSpeed}. Check EXPO/XMP in the BIOS.");
        }
        if (p.Cpu.IsMultiCcd)
        {
            var ccd = CpuAffinity.Plan(p.Cpu, closer: false, out _);
            w.Add($"Multi-CCD CPU ({p.Cpu.L3Domains.Count} L3 domains). Workers are sized to one CCD ({p.Cpu.SizingCores} cores). " +
                  (ccd?.Kind == CpuAffinity.KindCcd
                      ? $"A tune ends by measuring the game kept on {ccd.Title} (CPU affinity). boot.config cannot do that, so if it " +
                        "is faster, the result gives a Steam launch option that does."
                      : "Keeping the game on one CCD (CPU affinity) must be done at launch: boot.config cannot do it."));
        }
        if (p.Os.HvciRunning == true)
            w.Add("Memory Integrity (HVCI) is on: measured -4.5% FPS / -9% 1% low on the reference PC. It is a security trade-off; see 'slauto-tune windows scan'.");
        return w;
    }
}
