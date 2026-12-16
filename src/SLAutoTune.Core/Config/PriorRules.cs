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

        // Mode 6 (split graphics jobs) was the start on DirectX 12 and Vulkan with DDR5-6000 or faster, from the reference
        // PC (Vulkan: the same average, about 6% better 1% lows). On DirectX 12, mode 3 beat it in both tunes that compared
        // them since (Ryzen 7 7700, DDR5-6000: +3.4% and +3.1%), and the graphics API step compares each API with its own
        // starting config, so a weaker start there also cost DirectX 12 the comparison. Vulkan keeps the reference PC's
        // rule: the one other Vulkan tune (Ryzen 7 5800X, DDR4-3600) had mode 6 2.2% slower, as the rule expects without DDR5.
        bool fastDdr5 = p.Ram.IsDdr5 && p.Ram.ConfiguredSpeed >= 6000;
        int mode;
        if (api == GraphicsApi.Vulkan && fastDdr5)
        {
            mode = 6;
            reasons.Add($"gfx-threading-mode 6 (split graphics jobs): Vulkan with DDR5-{p.Ram.ConfiguredSpeed}. On the reference PC it kept the " +
                        "average and gave about 6% better 1% and 0.1% lows; the tune measures mode 3 too.");
        }
        else
        {
            mode = 3;
            reasons.Add(api == GraphicsApi.DX12
                ? "gfx-threading-mode 3 (legacy graphics jobs) on DirectX 12: it beat mode 6 by about 3% in both tunes users sent in that " +
                  "compared them (one PC, with DDR5-6000); the tune measures mode 6 too."
                : api == GraphicsApi.Vulkan
                    ? "gfx-threading-mode 3 (legacy graphics jobs): Vulkan without DDR5-6000 or faster, where mode 6 measured 2-3% slower (the " +
                      "reference PC with DDR5-4800, a user's PC with DDR4); the tune measures mode 6 too."
                    : "gfx-threading-mode 3 (legacy graphics jobs): DirectX 11 runs no other graphics-jobs mode (it turns 6 into 3).");
        }

        // gfx-jobs-sync after-script-late-update was the DirectX 11 start (+1.9% on the reference PC) until 1.5. In the tunes
        // users sent in it was never clearly faster in 15 comparisons, and the two that differed went to Unity's default
        // (DirectX 11 on a Ryzen 7 7800X3D: +3.6%; DirectX 12 on a Ryzen 7 7700: late-update 1.9% slower), so the start
        // writes no key and the fine-tuning step checks late-update sync in one quick round.
        bool syncSupported = supportedKeys == null || supportedKeys.Contains(ManagedKeys.GfxJobsSync);
        reasons.Add(syncSupported
            ? $"gfx-jobs-sync: Unity's default. In the tunes users sent in, late-update sync (+1.9% on the reference PC) was never clearly " +
              $"faster in {Evidence.SyncComparisons} comparisons, and the {Evidence.SyncComparisons - Evidence.SyncNoDifference} that differed " +
              "went to Unity's default; the fine-tuning step checks late-update sync in one quick round."
            : "gfx-jobs-sync: this game's UnityPlayer.dll doesn't read it, so it stays at Unity's default.");

        reasons.Add("background-job-worker-count 2 and job-system-wait-spin-time-ns 500000 (0.5 ms, Unity's default): no other value " +
                    $"was faster in any of the {Evidence.BgSpinTunes} tunes users sent in that measured them ({Evidence.BgSpinPcs} PCs), so the " +
                    "tune leaves them (--extras all measures them).");
        reasons.Add("gfx-enable-gfx-jobs 1: graphics jobs on (off only with threading mode 2, which needs them off).");
        int batching = BatchingFor(api);
        reasons.Add(batching == 0
            ? $"job-batching 0 (off): on DirectX 11 it was faster in all {Evidence.BatchingDx11Full} full comparisons in the tunes users " +
              $"sent in ({Evidence.BatchingDx11Range}, each time too little for one PC to confirm; in " +
              $"{Evidence.BatchingDx11Tunes - Evidence.BatchingDx11Full} more one quick round showed no gain); the fine-tuning step checks " +
              "turning it back on."
            : $"job-batching 1 (Unity's default) on {api.DisplayName()}: turning it off made no difference there in the tunes users sent in; " +
              "the fine-tuning step checks it.");

        if (cpu.IsMultiCcd)
            reasons.Add("Multi-CCD CPU: job workers are sized to one CCD. boot.config can't keep the game on one CCD; that needs CPU " +
                        "affinity set when the game starts.");

        var cfg = new TuneConfig
        {
            Api = api,
            ThreadingMode = mode,
            Workers = workers,
            BackgroundWorkers = 2,
            JobsSync = null,
            GfxJobs = 1,
            SpinTimeNs = 500000,
            JobBatching = batching,
        };
        return new PriorResult(cfg, reasons);
    }

    /// <summary>
    /// The starting job-batching value: off on DirectX 11, where it measured faster on every PC that compared it fully
    /// (see <see cref="Evidence"/>; the fine-tuning check measures on), Unity's default (on) on DirectX 12 and Vulkan,
    /// where it made no difference.
    /// </summary>
    public static int BatchingFor(GraphicsApi api) => api == GraphicsApi.DX11 ? 0 : 1;

    /// <summary>
    /// What the tunes users sent in showed, quoted where a rule rests on it: 18 tunes (1.1 to 1.4, 15 finished) on 12
    /// PCs, Ryzen 5600X to 9800X3D and Intel Core i7-8086K, i7-14700K and i9-13900KS, NVIDIA RTX 2070 SUPER to 5070 Ti
    /// and an Intel Arc B580.
    /// </summary>
    public static class Evidence
    {
        /// <summary>
        /// Tunes that compared the graphics APIs (10 PCs), and those in which DirectX 11 was the fastest or tied: Vulkan
        /// won on the reference PC, DirectX 12 in two tunes on one Ryzen 7 7700.
        /// </summary>
        public const int ApiTunes = 13, ApiDx11FastestOrTied = 10;
        /// <summary>
        /// Tunes on NVIDIA GPUs that compared Vulkan with another API, and those in which Vulkan's 1% lows were worse
        /// (by <see cref="VulkanNvidiaLowsRange"/>; on the reference PC they were better).
        /// </summary>
        public const int VulkanNvidiaTunes = 12, VulkanNvidiaWorseLows = 11;
        public const string VulkanNvidiaLowsRange = "1.2-15%";
        /// <summary>Tunes (and PCs) that measured background workers and the worker spin wait: no other value was faster in any of their 82 comparisons.</summary>
        public const int BgSpinTunes = 14, BgSpinPcs = 9;
        /// <summary>
        /// DirectX 11 tunes that checked job batching off, and those that compared it fully after a promising quick round:
        /// faster on average in all of them (never by enough for a win). In the others the quick round showed no gain.
        /// </summary>
        public const int BatchingDx11Tunes = 12, BatchingDx11Full = 7;
        public const string BatchingDx11Range = "+0.5% to +1.6%";
        /// <summary>
        /// Graphics-jobs sync comparisons, and those that made no clear difference. The two that did went to Unity's
        /// default (late-update sync was never the faster one), and neither repeated on its PC.
        /// </summary>
        public const int SyncComparisons = 15, SyncNoDifference = 13;
        /// <summary>
        /// DirectX 11 tunes (and PCs) that checked forcing the flip model, and the full comparisons after a promising quick
        /// round: all within run-to-run noise, so it was never faster.
        /// </summary>
        public const int FlipTunes = 12, FlipPcs = 9, FlipFull = 4;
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
            w.Add("Memory Integrity (HVCI) is on: measured -4.5% FPS / -9% 1% low on the reference PC. It is a security trade-off; see 'scpsl-auto-tune windows scan'.");
        return w;
    }
}
