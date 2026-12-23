using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.Platform;

namespace SLAutoTune.Detection;

/// <summary>Builds the system profile. Runs the independent probes in parallel to stay well under 3 s.</summary>
public static unsafe class Detector
{
    public static SystemProfile Detect(GameInstall? game, ToolState state, bool includeGame = true)
    {
        var sw = Stopwatch.StartNew();
        var p = new SystemProfile();
        var warnings = new List<string>();

        var cpuTask = Task.Run(() => Safe(() => DetectCpu(), new CpuInfo(), warnings, "CPU"));
        var ramTask = Task.Run(() => Safe(() => DetectRam(), new RamInfo(), warnings, "RAM"));
        var gpuTask = Task.Run(() => Safe(() => DetectGpus(), new List<GpuInfo>(), warnings, "GPU"));
        var osTask = Task.Run(() => Safe(() => DetectOs(), new OsInfo(), warnings, "OS"));
        Task.WaitAll(cpuTask, ramTask, gpuTask, osTask);
        p.Cpu = cpuTask.Result;
        p.Ram = ramTask.Result;
        p.Gpus = gpuTask.Result;
        p.Gpu = p.Gpus.FirstOrDefault() ?? new GpuInfo { Name = "unknown" };
        p.Os = osTask.Result;
        p.Monitor = Safe(() => Display.Primary(), null, warnings, "monitor");

        if (p.Gpu.Vendor == GpuVendor.Nvidia)
        {
            var v = Safe(() => NvApi.Read(NvApi.ShaderCacheSizeSetting, out _), null, warnings, "NVAPI");
            p.Os.NvShaderCacheSize = v is { Found: true } ? v.Current : null;
            p.Os.NvShaderCacheText = NvApi.DescribeShaderCache(v);
        }

        if (includeGame && game != null)
            p.Game = Safe(() => DetectGame(game, state), null, warnings, "game");
        if (p.Game != null && game != null && p.Gpus.Any(g => g.Vendor == GpuVendor.Nvidia)) p.Game.DriverLimit = NvidiaLimit(game);
        if (p.Game != null && game != null && GpuChoice.OtherGpuUsed(p, p.Game.LastLogRenderer) is string other &&
            !GpuChoice.IsHighPerformance(Safe(() => WindowsModule.GpuPreferenceFix.Current(Path.GetFullPath(game.ExePath)), null, warnings, "GPU setting")))
            warnings.Add(other + ". Windows chooses the GPU for each program: set SCPSL.exe to 'High performance' (Windows fixes, menu 9) " +
                         "and the game uses the faster one.");

        lock (warnings) p.Warnings.AddRange(warnings);
        p.Warnings.AddRange(PriorRules.ProfileWarnings(p));
        p.DetectSeconds = sw.Elapsed.TotalSeconds;
        return p;
    }

    /// <summary>
    /// What NVIDIA's driver limits the game's frame rate to (Vertical sync, Max Frame Rate; the game's own profile before
    /// the global settings), or null: no limit, or the driver did not say (then a run finds a limit by its frames).
    /// </summary>
    public static string? NvidiaLimit(GameInstall game)
    {
        try
        {
            var v = NvApi.ReadForProgram(Path.GetFullPath(game.ExePath), new[] { OutsideLimits.NvMaxFrameRate, OutsideLimits.NvVerticalSync }, out _);
            if (v == null) return null;
            uint? Of(uint id) => v.TryGetValue(id, out uint x) ? x : null;
            return OutsideLimits.NvidiaWords(Of(OutsideLimits.NvMaxFrameRate), Of(OutsideLimits.NvVerticalSync));
        }
        catch (Exception) { return null; }
    }

    private static T Safe<T>(Func<T> f, T fallback, List<string> warnings, string what)
    {
        try { return f(); }
        catch (Exception ex)
        {
            lock (warnings) warnings.Add($"{what} detection failed: {ex.Message}");
            return fallback;
        }
    }

    // ---- CPU --------------------------------------------------------------------------------------

    public static CpuInfo DetectCpu()
    {
        var cpu = new CpuInfo();
        using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
        {
            cpu.Name = (k?.GetValue("ProcessorNameString") as string ?? "").Trim();
            string vendor = k?.GetValue("VendorIdentifier") as string ?? "";
            cpu.Vendor = vendor.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? CpuVendor.Intel
                : vendor.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? CpuVendor.Amd
                : vendor.Length > 0 ? CpuVendor.Other : CpuVendor.Unknown;
        }
        uint len = 0;
        Native.GetLogicalProcessorInformationEx(Native.RelationAll, null, ref len);
        if (len == 0) throw new InvalidOperationException("GetLogicalProcessorInformationEx returned no data");
        var buf = new byte[len];
        fixed (byte* b = buf)
        {
            if (!Native.GetLogicalProcessorInformationEx(Native.RelationAll, b, ref len))
                throw new InvalidOperationException($"GetLogicalProcessorInformationEx failed ({System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})");
        }
        CpuTopologyParser.Apply(CpuTopologyParser.Parse(buf.AsSpan(0, (int)len)), cpu);
        return cpu;
    }

    // ---- RAM (SMBIOS type 17, the data behind Win32_PhysicalMemory) --------------------------------

    public static RamInfo DetectRam()
    {
        uint size = Native.GetSystemFirmwareTable(Native.RSMB, 0, null, 0);
        if (size == 0) throw new InvalidOperationException("SMBIOS table not available");
        var buf = new byte[size];
        fixed (byte* b = buf)
            size = Native.GetSystemFirmwareTable(Native.RSMB, 0, b, size);
        return new RamInfo { Modules = Smbios.ParseMemoryFromRsmb(buf) };
    }

    // ---- GPU (display adapter class key) ---------------------------------------------------------

    public static GpuInfo DetectGpu() => DetectGpus().FirstOrDefault() ?? new GpuInfo { Name = "unknown" };

    /// <summary>Every GPU Windows has a driver for, the fastest first (NVIDIA, then AMD, then Intel; most memory first).</summary>
    public static List<GpuInfo> DetectGpus()
    {
        var gpus = new List<GpuInfo>();
        using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls != null)
        {
            foreach (var sub in cls.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
            {
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    if (k == null) continue;
                    string desc = k.GetValue("DriverDesc") as string ?? "";
                    string provider = k.GetValue("ProviderName") as string ?? "";
                    string ver = k.GetValue("DriverVersion") as string ?? "";
                    string match = (k.GetValue("MatchingDeviceId") as string ?? "").ToLowerInvariant();
                    if (desc.Length == 0 || desc.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Remote", StringComparison.OrdinalIgnoreCase) || desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                        continue;
                    long vram = 0;
                    var mem = k.GetValue("HardwareInformation.qwMemorySize");
                    if (mem is long l) vram = l;
                    else if (mem is byte[] mb && mb.Length >= 8) vram = BitConverter.ToInt64(mb, 0);
                    else if (k.GetValue("HardwareInformation.MemorySize") is int i) vram = (uint)i;
                    else if (k.GetValue("HardwareInformation.MemorySize") is byte[] mb4 && mb4.Length >= 4) vram = BitConverter.ToUInt32(mb4, 0);
                    var vendor = match.Contains("ven_10de") || provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Nvidia
                        : match.Contains("ven_1002") || provider.Contains("Advanced Micro", StringComparison.OrdinalIgnoreCase) || provider.Equals("AMD", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Amd
                        : match.Contains("ven_8086") || provider.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Intel
                        : GpuVendor.Other;
                    gpus.Add(new GpuInfo
                    {
                        Name = desc,
                        Vendor = vendor,
                        DriverVersion = ver,
                        DriverDisplay = vendor == GpuVendor.Nvidia ? NvidiaDriverVersion(ver) : ver,
                        VramMB = vram / (1024 * 1024),
                    });
                }
                catch { }
            }
        }
        // Prefer the discrete GPU: NVIDIA, then AMD, then Intel; largest VRAM first.
        return gpus.OrderBy(g => g.Vendor switch { GpuVendor.Nvidia => 0, GpuVendor.Amd => 1, GpuVendor.Intel => 2, _ => 3 })
                   .ThenByDescending(g => g.VramMB)
                   .ToList();
    }

    /// <summary>"32.0.15.6201" -> "562.01".</summary>
    public static string NvidiaDriverVersion(string windowsVersion)
    {
        var parts = windowsVersion.Split('.');
        if (parts.Length != 4 || !int.TryParse(parts[2], out var a) || !int.TryParse(parts[3], out var b)) return windowsVersion;
        int v = (a * 10000 + b) % 100000;
        return string.Create(CultureInfo.InvariantCulture, $"{v / 100}.{v % 100:00}");
    }

    // ---- OS -----------------------------------------------------------------------------------------

    public static OsInfo DetectOs()
    {
        var os = new OsInfo();
        using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
        {
            string product = k?.GetValue("ProductName") as string ?? "Windows";
            int.TryParse(k?.GetValue("CurrentBuildNumber") as string ?? k?.GetValue("CurrentBuild") as string, out int build);
            os.Build = build;
            os.Ubr = k?.GetValue("UBR") is int ubr ? ubr : 0;
            os.DisplayVersion = k?.GetValue("DisplayVersion") as string ?? "";
            if (build >= 22000) product = product.Replace("Windows 10", "Windows 11");
            os.Name = product;
        }

        // Memory Integrity running: code-integrity flags from the kernel.
        try
        {
            uint* ci = stackalloc uint[2];
            ci[0] = 8; ci[1] = 0;
            if (Native.NtQuerySystemInformation(Native.SystemCodeIntegrityInformation, ci, 8, out _) == 0)
                os.HvciRunning = (ci[1] & Native.CODEINTEGRITY_OPTION_HVCI_KMCI_ENABLED) != 0;
        }
        catch { }
        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity"))
            if (k?.GetValue("Enabled") is int e) os.HvciConfigured = e != 0;
        try
        {
            var ss = Process.GetProcessesByName("Secure System");
            os.VbsRunning = ss.Length > 0 || os.HvciRunning == true;
            foreach (var x in ss) x.Dispose();
        }
        catch { }

        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
            if (k?.GetValue("HwSchMode") is int h) os.HagsMode = h;
        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\PriorityControl"))
            if (k?.GetValue("Win32PrioritySeparation") is int w) os.Win32PrioritySeparation = w;

        var scheme = Native.ActivePowerScheme();
        if (scheme is Guid g)
        {
            os.PowerPlanGuid = g.ToString();
            os.PowerPlanName = Native.PowerSchemeName(g);
        }

        using (var k = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore"))
            if (k?.GetValue("GameDVR_Enabled") is int dvr) os.GameDvrEnabled = dvr != 0;
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
        {
            if (k?.GetValue("AppCaptureEnabled") is int ac && os.GameDvrEnabled == null) os.GameDvrEnabled = ac != 0;
            if (k?.GetValue("HistoricalCaptureEnabled") is int hc) os.BackgroundRecording = hc != 0;
        }
        return os;
    }

    // ---- game -------------------------------------------------------------------------------------

    public static GameInfo DetectGame(GameInstall game, ToolState state)
    {
        var gi = new GameInfo { Directory = game.Dir, BuildId = game.BuildId };
        var files = new GameFiles(game);
        var registry = files.ReadRegistry();
        gi.RegistryApi = GameFiles.ApiOf(registry);
        if (registry != null)
        {
            gi.Limits = FrameLimits.Read(registry);
            gi.Screen = ScreenModes.Read(registry);
            var settings = RegistryTxtDocument.Parse(registry);
            gi.Tweaks = GameTweaks.Read(settings);
            gi.VideoSettings = GameVideoSettings.Named(settings);
        }
        var log = PlayerLogParser.ParseFile(AppPaths.PlayerLogDefault);
        gi.UnityVersion = log.UnityVersion;
        gi.GameVersion = log.GameVersion;
        gi.LastLogApi = log.Device;
        gi.LastLogRenderer = log.Renderer;
        (gi.LastLogWidth, gi.LastLogHeight) = (log.Resolution?.Width, log.Resolution?.Height);
        var supported = UnityKeyScanner.Scan(game, state);
        gi.SupportedManagedKeys = ManagedKeys.All.Where(supported.Contains).ToList();
        var doc = BootConfigDocument.Parse(files.ReadBoot());
        gi.CurrentConfig = TuneConfig.FromDocument(doc, gi.RegistryApi ?? GraphicsApi.DX11);
        foreach (var (k, _) in doc.Entries)
        {
            if (ManagedKeys.IsHarmful(k, out _)) gi.HarmfulKeysPresent.Add(k);
            else if (!ManagedKeys.All.Contains(k)) gi.OtherKeys.Add(k);
        }
        foreach (var (k, _) in ManagedKeys.InertRemoved)
            if (doc.Get(k) != null && !supported.Contains(k)) gi.InertKeysPresent.Add(k);
        return gi;
    }
}
