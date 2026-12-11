using System.Globalization;
using System.Text.Json.Serialization;

namespace SLAutoTune.Core.Config;

/// <summary>What the tool does with a boot.config key.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<KeyRole>))]
public enum KeyRole
{
    /// <summary>Searched or fixed by the core tune (spec section 3).</summary>
    Core,
    /// <summary>Checked by the fine-tuning step (see <see cref="ExtraParameters"/>).</summary>
    Extra,
    /// <summary>Read by the game but not tested, with a reason (allowed in a manual bench).</summary>
    NotTested,
    /// <summary>Never written by the tool, not even in a manual bench (hangs, breaks the run, or loads code).</summary>
    Blocked,
    /// <summary>Not read by this game build at all (no consumer): editing it changes nothing.</summary>
    NoEffect,
}

public sealed record BootKeyInfo(string Key, string Type, string Default, string Group, KeyRole Role, string Note);

/// <summary>
/// Every key SCP:SL's UnityPlayer.dll (Unity 6000.0.43f1, Windows x64 IL2CPP) reads from boot.config: 71 registered
/// parameters and 17 inline lookups, from the "boot.config complete key reference". Descriptions are short
/// paraphrases; <see cref="BootKeyInfo.Role"/> says how this tool treats each key.
/// </summary>
public static class BootKeys
{
    public static readonly IReadOnlyList<BootKeyInfo> All = new BootKeyInfo[]
    {
        // ---- graphics and render threading (14) ----
        new("debug-d3d12-null-geometry", "bool", "0", "graphics", KeyRole.NotTested, "D3D12 debug switch for null / degenerate geometry submission; inert unless running on D3D12."),
        new("disable-gpu-skinning", "bool", "0", "graphics", KeyRole.NotTested, "Skinning on the CPU instead of the GPU: more CPU work for a CPU-bound game whose GPU idles. A 1.1 extra; it did not win."),
        new("force-gfx-direct", "bool", "0", "graphics", KeyRole.Blocked, "Forces Direct mode (rendering on the main thread). Overrides gfx-threading-mode; use m0 in a bench spec instead."),
        new("force-gfx-jobs", "int64/size", "0", "graphics", KeyRole.Blocked, "Forces graphics jobs on despite the per-API auto-detection. They are already on (every run checks the active mode in Player.log); it would only override the mode the tool verifies."),
        new("force-gfx-mt", "bool", "0", "graphics", KeyRole.Blocked, "Forces a separate render thread (mode 2). Use m2 in a bench spec instead."),
        new("force-gfx-st", "bool", "0", "graphics", KeyRole.Blocked, "Forces single-threaded rendering. Overrides gfx-threading-mode."),
        new("gfx-disable-mt-rendering", "bool", "0", "graphics", KeyRole.Blocked, "Disables the render thread (main thread renders). Overrides gfx-threading-mode."),
        new("gfx-enable-gfx-jobs", "bool", "0 (ships 1)", "graphics", KeyRole.Core, "Graphics jobs: job workers write part of the graphics commands. Kept at 1 (0 measured -3%); the full tune turns it off only to test threading mode 2, which needs it off."),
        new("gfx-enable-native-gfx-jobs", "bool", "0", "graphics", KeyRole.NotTested, "Native graphics-job path (D3D12/Vulkan). The threading-mode search covers native jobs as modes 4/5/6 (4 measured -3...-4%, 5 noise)."),
        new("gfx-jobs-sync", "int64/size", "0 = end-of-frame", "graphics", KeyRole.Core, "Where the render thread waits for graphics jobs: end-of-frame (default), after-script-update, after-script-late-update, wait-for-present. All four measured."),
        new("gfx-threading-mode", "int32", "0 (ships 6)", "graphics", KeyRole.Core, "Render threading model 0-6 or legacy/native/split/off. Searched on Vulkan/DX12 (3 vs 6; the full tune also tests 2 with graphics jobs off). With graphics jobs on Unity runs 0/1/2 as 3; D3D11 runs 4/5/6 as 3."),
        new("max-chunks-per-shader", "int32", "0 (unlimited)", "graphics", KeyRole.NotTested, "Decompressed shader-variant chunks kept per shader. Default 0 (unlimited) is already the fastest; a cap only makes evicted chunks decompress again. A 1.1 extra; it did not win."),
        new("strict-shader-variant-matching", "bool", "0", "graphics", KeyRole.NotTested, "Diagnostic: a missing shader variant becomes a visible error instead of a substitute. Nothing to gain."),
        new("video-allow-hw-acceleration", "bool", "1", "graphics", KeyRole.NotTested, "Hardware video decode for VideoPlayer; 1 (default) is already the fastest, 0 decodes in software."),

        // ---- Vulkan (7) ----
        new("force-vulkan-onscreen-swapchain", "bool", "0", "vulkan", KeyRole.NotTested, "Onscreen swapchain instead of the offscreen / composited path. Measured: +1.3% alone, worse with gfx-threading-mode 6."),
        new("vulkan-force-disable-ASTC-support", "string", "none", "vulkan", KeyRole.NotTested, "Pretends ASTC textures are unsupported (mobile format; nothing to gain on desktop)."),
        new("vulkan-force-disable-ETC-support", "string", "none", "vulkan", KeyRole.NotTested, "Pretends ETC/ETC2 textures are unsupported (mobile format; nothing to gain on desktop)."),
        new("vulkan-layers-printf", "bool", "0", "vulkan", KeyRole.NotTested, "Shader debugPrintf through the validation layer; debugging only."),
        new("vulkan-suballocator-blocks", "int32", "0 (engine)", "vulkan", KeyRole.NotTested, "Vulkan memory suballocator block count. Not measured; it governs fragmentation under VRAM pressure, so there is nothing to gain while VRAM isn't full."),
        new("vulkan-suballocator-threshold", "int32", "0 (engine)", "vulkan", KeyRole.NotTested, "Size above which an allocation gets its own device-memory object. Not measured; it changes memory layout and the cost of creating resources, not per-frame work."),
        new("vulkan-vertex-input-dynamic-state", "int32", "1", "vulkan", KeyRole.NotTested, "VK_EXT_vertex_input_dynamic_state, on (1) by default. 0 (layouts baked into the pipelines) was tested by version 1.2: no gain on the reference PC."),

        // ---- job system (7) ----
        new("background-job-worker-count", "int32", "16", "jobs", KeyRole.Core, "Threads for low-priority background jobs (async loading). Tuned: starts at 2 (best on the reference PC, where 1 measured noise); the quick tune tries doubling steps (1, 2, 4, 8), the full tune single steps, both up to half the CPU's threads (at most 8)."),
        new("enlighten-job-worker-count", "int32", "auto (-1)", "jobs", KeyRole.NotTested, "Workers for Enlighten realtime GI; inert unless the game uses realtime GI (not measured)."),
        new("job-batching", "bool", "1", "jobs", KeyRole.Core, "Batches small jobs to cut scheduling overhead (default 1). The fine-tuning step checks 0 on every tune."),
        new("job-system-wait-spin-time-ns", "int64/size", "500000", "jobs", KeyRole.Core, "How long a worker spins before sleeping. Tuned: starts at 500000 (0.5 ms, the default; on the reference PC 0 measured -4%, 250 µs and 2 ms noise); the quick tune tries steps of x4 (none, 125 µs, 0.5 ms, 2 ms), the full tune steps of x2 (none, 62.5 µs ... 4 ms)."),
        new("job-worker-count", "int32", "auto (-1)", "jobs", KeyRole.Core, "Job-system worker threads."),
        new("no-main-thread-job-stealing", "bool", "0", "jobs", KeyRole.NotTested, "Measured: -1.1% avg, -2% 1% low, -13% 0.1% low. Don't use."),
        new("preload-manager-thread-stack-size", "int32", "0 (engine)", "jobs", KeyRole.NotTested, "Stack size of the loading thread: no frame-rate effect, a bad value can crash."),

        // ---- memory and allocators (30) ----
        new("memorysetup-allocator-temp-initial-block-size-main", "int64/size", "256 KiB", "memory", KeyRole.NotTested, "Initial block of the main thread's temp allocator (startup). The memorysetup family measured neutral as a set."),
        new("memorysetup-allocator-temp-initial-block-size-worker", "int64/size", "256 KiB", "memory", KeyRole.NotTested, "Initial temp block per worker; already equal to the job workers' 256 KiB maximum."),
        new("memorysetup-bucket-allocator-block-count", "int64/size", "1", "memory", KeyRole.NotTested, "Blocks of the shared bucket allocator (small allocations). The memorysetup family measured neutral as a set."),
        new("memorysetup-bucket-allocator-block-size", "int64/size", "4 MiB", "memory", KeyRole.NotTested, "Size of each bucket-allocator block."),
        new("memorysetup-bucket-allocator-bucket-count", "int64/size", "8", "memory", KeyRole.NotTested, "Size classes of the bucket allocator. The memorysetup family measured neutral as a set."),
        new("memorysetup-bucket-allocator-granularity", "int64/size", "16", "memory", KeyRole.NotTested, "Byte step between bucket size classes."),
        new("memorysetup-cache-allocator-block-size", "int64/size", "4 MiB", "memory", KeyRole.NotTested, "File/streaming cache used by asset reads (loading)."),
        new("memorysetup-gfx-main-allocator-block-size", "int64/size", "16 MiB", "memory", KeyRole.NotTested, "Block size for the main thread's graphics allocations; only matters while memory grows."),
        new("memorysetup-gfx-thread-allocator-block-size", "int64/size", "16 MiB", "memory", KeyRole.NotTested, "Block size for the render thread's graphics allocations; only matters while memory grows."),
        new("memorysetup-job-temp-allocator-block-size", "int64/size", "2 MiB", "memory", KeyRole.NotTested, "Per-frame scratch block for job workers. The memorysetup family measured neutral as a set."),
        new("memorysetup-job-temp-allocator-block-size-background", "int64/size", "1 MiB", "memory", KeyRole.NotTested, "Same for background (loading) jobs."),
        new("memorysetup-job-temp-allocator-reduction-small-platforms", "int64/size", "256 KiB", "memory", KeyRole.NotTested, "Only used on memory-constrained platforms."),
        new("memorysetup-main-allocator-block-size", "int64/size", "16 MiB", "memory", KeyRole.NotTested, "Block size of the engine's main heap; only matters while memory grows."),
        new("memorysetup-profiler-allocator-block-size", "int64/size", "16 MiB", "memory", KeyRole.NotTested, "Profiler heap; only used while profiling."),
        new("memorysetup-profiler-bucket-allocator-block-count", "int64/size", "1", "memory", KeyRole.NotTested, "Profiler only."),
        new("memorysetup-profiler-bucket-allocator-block-size", "int64/size", "4 MiB", "memory", KeyRole.NotTested, "Profiler only."),
        new("memorysetup-profiler-bucket-allocator-bucket-count", "int64/size", "8", "memory", KeyRole.NotTested, "Profiler only."),
        new("memorysetup-profiler-bucket-allocator-granularity", "int64/size", "16", "memory", KeyRole.NotTested, "Profiler only."),
        new("memorysetup-profiler-editor-allocator-block-size", "int64/size", "1 MiB", "memory", KeyRole.NotTested, "Editor profiler allocator; nothing in a player uses it."),
        new("memorysetup-temp-allocator-size-audio-worker", "int64/size", "64 KiB", "memory", KeyRole.NotTested, "Temp stack of Unity's audio worker threads."),
        new("memorysetup-temp-allocator-size-background-worker", "int64/size", "32 KiB", "memory", KeyRole.NotTested, "Temp stack of background workers (off the frame's critical path)."),
        new("memorysetup-temp-allocator-size-cloud-worker", "int64/size", "32 KiB", "memory", KeyRole.NotTested, "Temp stack of cloud/service workers."),
        new("memorysetup-temp-allocator-size-gfx", "int64/size", "256 KiB", "memory", KeyRole.NotTested, "Temp stack of the render thread; an overflow falls back to the heap."),
        new("memorysetup-temp-allocator-size-job-worker", "int64/size", "256 KiB", "memory", KeyRole.NotTested, "Temp stack of each job worker; an overflow falls back to the heap."),
        new("memorysetup-temp-allocator-size-main", "int64/size", "4 MiB", "memory", KeyRole.NotTested, "Temp stack of the main thread (4 MiB); an overflow falls back to the heap. The memorysetup family measured neutral as a set."),
        new("memorysetup-temp-allocator-size-nav-mesh-worker", "int64/size", "64 KiB", "memory", KeyRole.NotTested, "Temp stack of NavMesh workers."),
        new("memorysetup-temp-allocator-size-preload-manager", "int64/size", "256 KiB", "memory", KeyRole.NotTested, "Temp stack of the loading thread."),
        new("memorysetup-thread-allocator-block-size", "int64/size", "16 MiB", "memory", KeyRole.NotTested, "Block size of per-thread heaps; only matters while memory grows."),
        new("memorysetup-typetree-allocator-block-size", "int64/size", "2 MiB", "memory", KeyRole.NotTested, "TypeTree (serialisation) data, used while loading."),
        new("native-leak-detection", "int64/size", "0 (off)", "memory", KeyRole.NotTested, "Native leak tracking; expensive when on."),

        // ---- profiling, logging and debuggers (10) ----
        new("capture-startup-logs", "bool", "0", "profiling", KeyRole.NotTested, "Buffers early log output; diagnostics only."),
        new("enable-file-read-metrics", "bool", "0", "profiling", KeyRole.NotTested, "File-I/O instrumentation; costs time."),
        new("managed-debugger-fixed-port", "int32", "0 (dynamic)", "profiling", KeyRole.NotTested, "Managed debugger port."),
        new("profiler-capture-frame-count", "int32", "auto (-1)", "profiling", KeyRole.NotTested, "Profiler ring buffer size."),
        new("profiler-enable-deep-profiling-support", "bool", "0", "profiling", KeyRole.Blocked, "Deep-profiling instrumentation: a large, unconditional performance cost."),
        new("profiler-log-file", "int64/size", "0", "profiling", KeyRole.Blocked, "Writes a raw profiler stream to disk from startup."),
        new("wait-for-managed-debugger", "bool", "0", "profiling", KeyRole.Blocked, "The game would wait at startup for a managed debugger."),
        new("wait-for-managed-debugger-ondemand-workers", "bool", "0", "profiling", KeyRole.Blocked, "Worker threads would wait for a managed debugger."),
        new("wait-for-native-debugger", "bool", "0 (ships 0)", "profiling", KeyRole.Blocked, "The game would wait at startup for a native debugger."),
        new("wait-for-native-debugger-ondemand-workers", "bool", "0", "profiling", KeyRole.Blocked, "Worker threads would wait for a native debugger."),

        // ---- PhysX visual debugger (3) ----
        new("physics-sdk-debugger-connection-ip", "string", "none", "physx", KeyRole.Blocked, "Connects to a PhysX Visual Debugger at startup."),
        new("physics-sdk-debugger-connection-port", "int32", "5425", "physx", KeyRole.NotTested, "PhysX Visual Debugger port."),
        new("physics-sdk-visual-debugger-connection-timeout-ms", "int32", "10", "physx", KeyRole.NotTested, "PhysX Visual Debugger connect timeout."),

        // ---- inline: D3D11 presentation model (5) ----
        new("force-d3d11-flip-mode", "bool", "player setting", "d3d11", KeyRole.Extra, "Forces the DXGI flip presentation model (also -force-d3d11-flip-mode). The fine-tuning step checks it when a tune runs on DX11."),
        new("force-d3d11-flip-model", "bool", "player setting", "d3d11", KeyRole.Extra, "Alternate spelling of force-d3d11-flip-mode; the flip check treats both as one setting."),
        new("force-d3d11-bitblt-mode", "bool", "player setting", "d3d11", KeyRole.Extra, "Forces the legacy BitBlt presentation model (an extra copy per frame). Not tested automatically (the bench token 'bitblt' tests it by hand); a winning flip check removes it."),
        new("force-d3d11-bitblt-model", "bool", "player setting", "d3d11", KeyRole.Extra, "Alternate spelling of force-d3d11-bitblt-mode (handled with the flip check)."),
        new("force-d3d11-bltblt-mode", "bool", "player setting", "d3d11", KeyRole.Extra, "The engine's own misspelling of the BitBlt switch, still accepted (handled with the flip check)."),

        // ---- inline: process and runtime (6) ----
        new("build-guid", "string", "(ships)", "runtime", KeyRole.Blocked, "The build's identity, read as plain text: the game shows it as \"Build:\" in its debug info panel and in the buildinfo command; Unity adds it to crash reports. No effect on performance. Benchmarks never write it; the build name editor (menu 12) can put a name there."),
        new("disableaudio", "bool", "0", "runtime", KeyRole.NotTested, "Skips audio initialisation: no sound and no voice chat. Audio is ~9% of main-thread time, so it would likely gain FPS, but it is never tested automatically."),
        new("gc-helper-count", "int32", "engine", "runtime", KeyRole.NotTested, "GC marking helper threads. Measured neutral; the GC does not run during play, so the benchmark cannot see it."),
        new("headless", "bool", "0", "runtime", KeyRole.Blocked, "No window or graphics device."),
        new("log-memory-performance-stats", "bool", "0", "runtime", KeyRole.NotTested, "Diagnostic: dumps allocator statistics into the player log at quit."),
        new("nolog", "bool", "0", "runtime", KeyRole.Blocked, "No log file; the tool verifies every run from the log (as -nolog it measured noise)."),

        // ---- inline: XR (6) ----
        new("xrsdk-pre-init-library", "string", "none", "xr", KeyRole.Blocked, "Loads a library into the game before the graphics device (never inject DLLs)."),
        new("xr-latelatching-enabled", "bool", "0", "xr", KeyRole.NotTested, "XR only; SCP:SL is not an XR title."),
        new("xr-latelatchingdebug-enabled", "bool", "0", "xr", KeyRole.NotTested, "XR only."),
        new("xr-request-additional-vulkan-graphics-queue", "bool", "0", "xr", KeyRole.NotTested, "XR only."),
        new("xr-require-backbuffer-textures", "bool", "0", "xr", KeyRole.NotTested, "XR only."),
        new("xr-use-vulkan-offscreen-swapchain-no-main-display-buffer", "bool", "0", "xr", KeyRole.NotTested, "XR only."),
    };

    /// <summary>
    /// Keys Northwood ships or that circulate in tweak guides but that this client build never reads from boot.config.
    /// Some exist in UnityPlayer.dll as command-line options, which the reference lists as a separate channel.
    /// </summary>
    public static readonly IReadOnlyList<BootKeyInfo> NoConsumer = new BootKeyInfo[]
    {
        new("hdr-display-enabled", "-", "(ships 0)", "runtime", KeyRole.NoEffect, "Written by the build pipeline, read by nothing."),
        new("gc-max-time-slice", "-", "(ships 3)", "runtime", KeyRole.NoEffect, "Not in the client engine (only Northwood's server boot.config has it). The tool removes it whenever it writes a config."),
        new("max-async-pso-job-count", "-", "-", "graphics", KeyRole.NoEffect, "Not one of the 88 boot.config keys (probably a command-line option). Measured -2.6%."),
        new("vulkan-disable-secondary-commandbuffers", "-", "-", "vulkan", KeyRole.NoEffect, "Not one of the 88 boot.config keys (probably a command-line option). Measured noise."),
        new("disable-vulkan-command-buffer-recycling", "-", "-", "vulkan", KeyRole.NoEffect, "Not one of the 88 boot.config keys (probably a command-line option). Reusing command buffers is the fast path."),
        new("force-d3d11-nothreads", "-", "-", "d3d11", KeyRole.NoEffect, "Not one of the 88 boot.config keys (a command-line option). Measured -1...-3%."),
    };

    private static readonly Dictionary<string, BootKeyInfo> ByKey =
        All.Concat(NoConsumer).GroupBy(k => k.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

    public static BootKeyInfo? Find(string key) => ByKey.TryGetValue(key, out var k) ? k : null;

    /// <summary>The Unity build this reference was read from.</summary>
    public const string ReferenceUnityVersion = "6000.0.43f1";

    /// <summary>True when the game runs the Unity build this reference describes (unknown counts as yes: it is the current build).</summary>
    public static bool ReferenceApplies(string? unityVersion)
        => string.IsNullOrWhiteSpace(unityVersion) || unityVersion.Trim().StartsWith("6000.0.43", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Why writing <paramref name="key"/> to boot.config would change nothing, or null if this build reads it. Many
    /// strings in UnityPlayer.dll are command-line switches, which boot.config cannot set. On another Unity build the
    /// reference may be out of date, so only the known no-consumer keys are rejected there.
    /// </summary>
    public static string? NotABootConfigKey(string key, string? unityVersion)
    {
        var info = Find(key);
        if (info is { Role: KeyRole.NoEffect }) return info.Note;
        if (info != null) return null;
        return ReferenceApplies(unityVersion)
            ? $"it is not one of the 88 keys Unity {ReferenceUnityVersion} reads from boot.config (it may be a command-line switch, which boot.config cannot set)"
            : null;
    }

    /// <summary>True if the tool must never write <paramref name="key"/>, even in a manual bench.</summary>
    public static bool IsBlocked(string key, out string reason)
    {
        if (ByKey.TryGetValue(key, out var info) && info.Role == KeyRole.Blocked)
        {
            reason = info.Note;
            return true;
        }
        if (key.StartsWith("wait-for-", StringComparison.OrdinalIgnoreCase) || key.StartsWith("xrsdk-", StringComparison.OrdinalIgnoreCase))
        {
            reason = "would block startup or load code into the game";
            return true;
        }
        reason = "";
        return false;
    }

    /// <summary>Keys worth looking for in UnityPlayer.dll: the reference keys plus the no-consumer and harmful ones.</summary>
    public static IEnumerable<string> ScanList()
        => All.Select(k => k.Key)
              .Concat(NoConsumer.Select(k => k.Key))
              .Concat(ManagedKeys.Harmful.Select(h => h.Key))
              .Distinct(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Values of gfx-threading-mode: integers 0-6 or the symbolic names Unity accepts.</summary>
public static class GfxThreadingModes
{
    public static readonly IReadOnlyDictionary<string, int> Symbolic = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["legacy"] = 3,
        ["native"] = 4,
        ["split"] = 6,
        ["off"] = 2,
    };

    public static int? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v is >= 0 and <= 6 ? v : null;
        return Symbolic.TryGetValue(value, out var s) ? s : null;
    }

    /// <summary>
    /// Modes Player.log may report for a requested mode. Unity replaces some: D3D11 cannot run the native/split job
    /// modes (4, 5, 6) and reverts to ClientWorkerJobs (3); with graphics jobs on, the modes without graphics jobs
    /// (0, 1, 2) run as ClientWorkerJobs (a 1.2 full tune asked for 2 and the game reported 3); with graphics jobs off,
    /// a job mode can fall back to the render thread (2). <paramref name="gfxJobs"/> null = gfx-enable-gfx-jobs not set.
    /// </summary>
    public static IReadOnlyList<int> Accepted(GraphicsApi api, int requested, bool? gfxJobs)
    {
        var accepted = new List<int> { requested };
        if (api == GraphicsApi.DX11 && requested is 4 or 5 or 6) accepted.Add(3);
        if (gfxJobs != false && requested is 0 or 1 or 2) accepted.Add(3);
        if (gfxJobs != true && requested >= 3) accepted.Add(2);
        return accepted.Distinct().ToList();
    }

    /// <summary>
    /// A note for a run where Unity replaced the requested mode, or null when the replacement is the documented D3D11
    /// one (it happens on every D3D11 run with Northwood's mode 6 and needs no note).
    /// </summary>
    public static string? SubstitutionNote(GraphicsApi api, int requested, int reported)
    {
        if (requested == reported || (api == GraphicsApi.DX11 && requested is 4 or 5 or 6 && reported == 3)) return null;
        string why = reported == 3 && requested is 0 or 1 or 2
            ? "Unity does that while graphics jobs are on (gfx-enable-gfx-jobs=1)"
            : reported == 2 ? "Unity does that while graphics jobs are off" : "Unity chose another mode";
        return $"the game ran gfx-threading-mode {reported} instead of {requested}: {why}";
    }
}
