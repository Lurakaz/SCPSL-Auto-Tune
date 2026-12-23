using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Config;

/// <summary>A rule-based starting config plus the human-readable reasons behind each value.</summary>
public sealed record PriorResult(TuneConfig Config, IReadOnlyList<string> Reasons);

/// <summary>
/// Rule-based priors: the starting config, from what measured best in the tunes users sent in (see <see cref="Evidence"/>).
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
            ? $"{sizing} cores of one {cpu.CcdWord}"
            : cpu.IsHybrid ? $"{sizing} P-cores" : $"{sizing} physical cores";

        int workers;
        string workersWhy;
        if (api == GraphicsApi.DX12 && cpu.IsHybrid)
        {
            // The main thread, the render thread and 6 workers fill all 8 P-cores; what else the game runs then pushes one of
            // them aside. On an i7-14700K, 5 workers were faster than 6 in all four rounds of two full tunes (+0.6% on
            // average, 1% lows +2.7%) and 4 in five of six (+0.7%, +2.4%), while 7 was 0.8% and 8 2.3% slower. On a Ryzen 7 7700,
            // whose cores are all alike, 4 to 6 measured the same, so the rule for such CPUs stays.
            workers = Math.Max(MinWorkers, sizing - 3);
            workersWhy = $"the {sizingText} minus 3 (at least {MinWorkers}) on DirectX 12: the main thread, the render thread and the " +
                         "workers fit on them with one to spare. On an i7-14700K, 5 were faster than 6 in every round of two tunes " +
                         "(+0.6%, 1% lows +2.7%), and 7 were slower.";
        }
        else if (api.IsModern())
        {
            workers = Math.Max(MinWorkers, sizing - 2);
            workersWhy = $"the {sizingText} minus 2 (at least {MinWorkers}) on {api.DisplayName()}. In the {Evidence.WorkerChecks} worker " +
                         "comparisons of the tunes users sent in, another count was clearly faster only on two PCs with Intel's P- and E-cores, " +
                         "which start elsewhere now" + (api == GraphicsApi.Vulkan ? " (on Vulkan the rule also comes from the PC the tool was built on)." : ".");
        }
        else if (cpu.SizingThreads > sizing)
        {
            workers = Math.Max(MinWorkers, (int)Math.Round(sizing / 3.0, MidpointRounding.AwayFromZero));
            workersWhy = $"a third of the {sizingText}, rounded (at least {MinWorkers}) on DirectX 11. With SMT (hyper-threading) no other " +
                         "count was clearly faster on any PC users sent in (2 on 6 cores, 3 on 8).";
        }
        else if (cpu.IsHybrid)
        {
            // Without hyper-threading every worker has a P-core of its own, and the E-cores take the game's other threads:
            // on an i9-13900KS (8 P-cores, hyper-threading off) 5 workers beat 3 by +3.5% and 4 by +1.5%; 6 was no better.
            workers = Math.Max(MinWorkers, sizing - 3);
            workersWhy = $"the {sizingText} minus 3 (at least {MinWorkers}) on DirectX 11 without hyper-threading: each worker gets a P-core " +
                         "of its own. Best on an i9-13900KS (5 workers: +3.5% over 3).";
        }
        else
        {
            // Without SMT the main thread, the render thread and the workers share the cores with nothing else: half of
            // them. On a Ryzen 7 7800X3D with SMT off, 3 workers beat 5 in all four rounds of two full tunes (+1.3, +1.5,
            // +1.6, +1.5%), 4 beat 3 (+1.4% over four rounds of two quick tunes) and 6 was 4.4% slower than 5; 5 had been
            // the start (the cores minus 3) and stayed, each time just inside the noise. Half the cores starts in the
            // middle, so the search measures both neighbours (on a Ryzen 7 7700 with SMT off 3 to 6 then measured the same).
            workers = Math.Max(MinWorkers, (int)Math.Round(sizing / 2.0, MidpointRounding.AwayFromZero));
            workersWhy = $"half the {sizingText} (at least {MinWorkers}) on DirectX 11 without SMT (hyper-threading). On a Ryzen 7 7800X3D " +
                         "with SMT off 3 and 4 were about 1.5% faster than 5, and 6 was 4% slower.";
        }
        workers = Math.Min(workers, MaxWorkers(p));
        reasons.Add($"job-worker-count {workers}: {workersWhy}");

        // Mode 6 (split graphics jobs) was the start on DirectX 12 and Vulkan with DDR5-6000 or faster, from the reference
        // PC (Vulkan: the same average, about 6% better 1% lows). On DirectX 12, mode 3 beat it in all four tunes that compared
        // them since (Ryzen 7 7700, DDR5-6000: 3.0% and 3.4% faster; i7-14700K: 3.8% and 4.5%), and the graphics API step compares each API with its own
        // starting config, so a weaker start there also cost DirectX 12 the comparison. Vulkan keeps the reference PC's
        // rule: the other tune that compared them on Vulkan (Ryzen 7 5800X, DDR4-3600) had mode 6 2.2% slower, as the rule
        // expects without DDR5.
        bool fastDdr5 = p.Ram.IsDdr5 && p.Ram.ConfiguredSpeed >= 6000;
        int mode;
        if (api == GraphicsApi.Vulkan && fastDdr5)
        {
            mode = 6;
            reasons.Add($"gfx-threading-mode 6 (split graphics jobs): Vulkan with DDR5-{p.Ram.ConfiguredSpeed}, best on the reference PC " +
                        "(about 6% better 1% lows). The tune measures mode 3 too.");
        }
        else
        {
            mode = 3;
            reasons.Add(api == GraphicsApi.DX12
                ? "gfx-threading-mode 3 (legacy graphics jobs): on DirectX 12 it beat mode 6 by 3-5% in all 4 tunes that compared them. " +
                  "The tune measures mode 6 too."
                : api == GraphicsApi.Vulkan
                    ? "gfx-threading-mode 3 (legacy graphics jobs): on Vulkan without DDR5-6000 or faster, mode 6 was 2% slower on the " +
                      "one PC that compared them. The tune measures mode 6 too."
                    : "gfx-threading-mode 3 (legacy graphics jobs): the only graphics-jobs mode DirectX 11 runs (it turns 6 into 3).");
        }

        // gfx-jobs-sync after-script-late-update was the DirectX 11 start until 1.5. In the tunes
        // users sent in it was never faster (see Evidence), and twice Unity's default was (DirectX 11 on a Ryzen 7 7800X3D:
        // +3.6%; DirectX 12 on a Ryzen 7 7700: late-update 1.9% slower), so the start writes no key; --extras all checks it.
        bool syncSupported = supportedKeys == null || supportedKeys.Contains(ManagedKeys.GfxJobsSync);
        reasons.Add(syncSupported
            ? $"gfx-jobs-sync: left to Unity. Late-update sync was never faster in {Evidence.SyncChecks} checks on {Evidence.SyncPcs} PCs."
            : "gfx-jobs-sync: this game's UnityPlayer.dll doesn't read it, so it stays at Unity's default.");

        reasons.Add("background-job-worker-count 2 and job-system-wait-spin-time-ns 500000 (0.5 ms, Unity's default): no other value " +
                    $"was faster in {Evidence.BgSpinChecks} checks on {Evidence.BgSpinPcs} PCs.");
        reasons.Add("gfx-enable-gfx-jobs 1: graphics jobs on (off only with threading mode 2, which needs them off).");
        int batching = BatchingFor(api);
        reasons.Add(batching == 0
            ? $"job-batching 0 (off): a little faster on DirectX 11 in the first tunes users sent in ({Evidence.BatchingDx11Range}); " +
              $"on was never faster in {Evidence.BatchingChecks} checks since."
            : $"job-batching 1 (Unity's default) on {api.DisplayName()}: turning it off was never faster.");

        if (cpu.IsMultiCcd)
            reasons.Add($"Two or more {cpu.CcdWord}s: job workers are sized to one {cpu.CcdWord}. boot.config can't keep the game on one " +
                        $"{cpu.CcdWord}; that needs CPU affinity set when the game starts.");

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
    /// What the tunes users sent in showed, quoted where a rule rests on it: 29 finished tunes (1.1 to 1.9) on 17 PCs,
    /// Ryzen 5 5600 to Ryzen 9 7900X and Ryzen 7 9800X3D and Intel Core i7-8086K, i7-14700K and i9-13900KS, with NVIDIA RTX 2070
    /// SUPER to RTX 5070 Ti, AMD Radeon RX 6600 to RX 7900 XTX and RX 9070 XT, and an Intel Arc B580. A 30th tune (Ryzen 5
    /// 3600, GTX 1660 SUPER) is left out: it was measured with VSync on, which held it at 80 FPS in all but the scene's
    /// heaviest moments.
    /// </summary>
    public static class Evidence
    {
        /// <summary>Finished tunes and the PCs they ran on.</summary>
        public const int Tunes = 29, Pcs = 17;
        /// <summary>The tool's slogan (menu, What gets tested, README, GitHub): where its rules come from.</summary>
        public static string Slogan => $"Player-tested: built on {Tunes} tunes from {Pcs} players' PCs";
        /// <summary>Finished tunes in which the result beat Northwood's stock config clearly, and by how much (average FPS).</summary>
        public const int BeatStock = 25;
        public const string BeatStockRange = "2.0% to 14.6%";
        /// <summary>
        /// Tunes that compared the graphics APIs (and their PCs), and those in which DirectX 11 was the fastest or tied. In the
        /// other four DirectX 12 won against a DirectX 11 in exclusive full screen (see <see cref="ScreenModes"/>).
        /// </summary>
        public const int ApiTunes = 25, ApiPcs = 16, ApiDx11FastestOrTied = 21;
        /// <summary>Of those, the tunes (and PCs) that ran DirectX 11 in borderless full screen: it was the fastest or tied in every one.</summary>
        public const int BorderlessApiTunes = 20, BorderlessApiPcs = 15;
        /// <summary>
        /// PCs on which DirectX 11 in exclusive full screen waited in every frame (0.7 to 1.1 ms, 9 to 12% of the frame) while
        /// DirectX 12 and Vulkan did not. A fourth PC that ran it is not counted: its graphics card was 90% busy, so it can
        /// have waited for that. All four have NVIDIA GPUs.
        /// </summary>
        public const int ExclusivePcs = 3;
        /// <summary>
        /// Tunes on NVIDIA GPUs that measured Vulkan against another API, and those in which Vulkan's 1% lows were worse
        /// (by <see cref="VulkanNvidiaLowsRange"/>).
        /// </summary>
        public const int VulkanNvidiaTunes = 13, VulkanNvidiaWorseLows = 12;
        public const string VulkanNvidiaLowsRange = "1.2-15%";
        /// <summary>Tunes on AMD Radeon GPUs that measured Vulkan: slower than DirectX 11 in every one (by <see cref="VulkanAmdRange"/>).</summary>
        public const int VulkanAmdTunes = 3;
        public const string VulkanAmdRange = "4-6%";
        /// <summary>
        /// Tunes (and PCs) in which the game crashed on Vulkan in a call that went through OBS Studio's capture layer, on AMD
        /// Radeon and NVIDIA GPUs alike; seven of them never got to measure Vulkan (see
        /// <see cref="SLAutoTune.Core.Util.VulkanLayer.KeptOut"/>). One other PC could not start the game on Vulkan at all (an RX 6600).
        /// </summary>
        public const int VulkanLayerCrashTunes = 8, VulkanLayerCrashPcs = 5;
        /// <summary>
        /// Tunes that measured DirectX 12 against DirectX 11, and those in which it was slower. It was faster in 4, each time
        /// against a DirectX 11 in exclusive full screen.
        /// </summary>
        public const int Dx12VsDx11Tunes = 25, Dx12Slower = 16;
        /// <summary>
        /// Job worker counts measured against the start: two PCs' starts were beaten, both with Intel's P- and E-cores (an
        /// i9-13900KS on DirectX 11, an i7-14700K on DirectX 12), and their rules changed since.
        /// </summary>
        public const int WorkerChecks = 86;
        /// <summary>
        /// Job batching: off was a little faster on DirectX 11 in the first tunes (7 full comparisons); since then the other
        /// value never won in <see cref="BatchingChecks"/> checks (quick rounds and full comparisons).
        /// </summary>
        public const int BatchingChecks = 33, BatchingTunes = 22, BatchingPcs = 14;
        public const string BatchingDx11Range = "+0.5% to +1.6%";
        /// <summary>Graphics-jobs sync checks: late-update sync never won (twice Unity's default did).</summary>
        public const int SyncChecks = 25, SyncTunes = 22, SyncPcs = 14;
        /// <summary>Background workers and the worker spin wait: no other value was faster in any of these checks.</summary>
        public const int BgSpinChecks = 82, BgSpinTunes = 14, BgSpinPcs = 9;
        /// <summary>DirectX 11 flip model checks: never faster.</summary>
        public const int FlipChecks = 18, FlipTunes = 13, FlipPcs = 10;
        /// <summary>PCs that measured high priority, and those on which it was faster (+3.0%, +3.5% and +4.3%).</summary>
        public const int PriorityPcs = 13, PriorityFaster = 3;
    }

    /// <summary>Warnings worth printing with the profile (RAM speed, multi-CCD, HVCI...).</summary>
    public static List<string> ProfileWarnings(SystemProfile p)
    {
        var w = new List<string>();
        if (p.Ram.BelowRated is int rated)
        {
            w.Add($"RAM runs at {p.Ram.Type}-{p.Ram.ConfiguredSpeed}" + (rated > 0 ? $", but its sticks are made for {rated}: EXPO/XMP is off, or the board fell back to its defaults. "
                      : ". That usually means EXPO/XMP is off, or the board fell back to its defaults. ") +
                  $"This game's frame rate depends on memory speed: enable EXPO/XMP in the BIOS{(rated > 0 ? "" : " if your sticks have it")}.");
        }
        if (p.Cpu.IsMultiCcd)
        {
            var ccd = CpuAffinity.Plan(p.Cpu, closer: false, out _);
            string word = p.Cpu.CcdWord;
            w.Add($"{p.Cpu.L3Domains.Count} {word}s, each with its own L3 cache: job workers are sized to one {word} ({p.Cpu.SizingCores} cores). " +
                  (ccd?.Kind == CpuAffinity.KindCcd
                      ? $"A tune ends by measuring the game kept on {ccd.Title} (CPU affinity); Game priority (menu 8) can keep it there."
                      : $"Keeping the game on one {word} (CPU affinity) must be done when it starts: boot.config cannot do it."));
        }
        if (p.Os.HvciRunning == true)
            w.Add("Memory Integrity (HVCI) is on: it costs CPU time in games like this one. It is a security trade-off; see 'scpsl-auto-tune windows scan'.");
        return w;
    }
}
