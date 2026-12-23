using System.Text.Json.Serialization;
using SLAutoTune.Core.Config;

namespace SLAutoTune.Core.Model;

[JsonConverter(typeof(JsonStringEnumConverter<GpuVendor>))]
public enum GpuVendor { Unknown, Nvidia, Amd, Intel, Other }

[JsonConverter(typeof(JsonStringEnumConverter<CpuVendor>))]
public enum CpuVendor { Unknown, Intel, Amd, Other }

public sealed class L3Domain
{
    public int Index { get; set; }
    public long SizeBytes { get; set; }
    public int Cores { get; set; }
    public int Threads { get; set; }
    public bool IsX3D { get; set; }
    /// <summary>The processor group and the logical processors sharing this L3 (an affinity mask; 0 in older sessions).</summary>
    public int Group { get; set; }
    public ulong Mask { get; set; }
}

public sealed class CpuInfo
{
    public string Name { get; set; } = "";
    public CpuVendor Vendor { get; set; }
    public int PhysicalCores { get; set; }
    public int Threads { get; set; }
    /// <summary>Performance cores on hybrid CPUs (equal to PhysicalCores otherwise).</summary>
    public int PerformanceCores { get; set; }
    public bool IsHybrid { get; set; }
    public string HybridSource { get; set; } = "";
    public List<L3Domain> L3Domains { get; set; } = new();
    public bool IsMultiCcd => Vendor == CpuVendor.Amd && L3Domains.Count > 1;

    /// <summary>
    /// What an AMD CPU's L3 domains are called: "CCX" (core complex) on Zen, Zen+ and Zen 2, whose CCXs have at most 4
    /// cores (a Ryzen 5 3600 has two of 3 cores in one CCD), else "CCD" (Zen 3 and later: one L3 per CCD of 6 or 8 cores).
    /// </summary>
    [JsonIgnore]
    public string CcdWord => L3Domains.Count > 1 && L3Domains.Max(d => d.Cores) <= 4 ? "CCX" : "CCD";
    public bool IsX3D { get; set; }
    /// <summary>
    /// Processor groups with logical processors: Windows puts at most 64 in one, and an affinity mask covers one group
    /// (0 when unknown, as in older sessions).
    /// </summary>
    public int ProcessorGroups { get; set; }
    /// <summary>Every logical processor of group 0 as an affinity mask: bit n is CPU n, as Task Manager numbers them (0 when unknown).</summary>
    public ulong AllMask { get; set; }
    /// <summary>The logical processors of the performance cores on hybrid CPUs (0 otherwise, or when unknown).</summary>
    public ulong PerformanceMask { get; set; }
    /// <summary>The logical processors of the first core, the one with CPU 0 (0 when unknown).</summary>
    public ulong FirstCoreMask { get; set; }
    /// <summary>
    /// The logical processors of each core of group 0, in CPU order (the first core first; empty when unknown, as in
    /// sessions before 1.3.0).
    /// </summary>
    public List<ulong> CoreMasks { get; set; } = new();

    /// <summary>
    /// Cores the job-worker rules are sized to: P-cores on hybrid, one CCD (the X3D one if any) on
    /// multi-CCD AMD, otherwise all physical cores.
    /// </summary>
    public int SizingCores
    {
        get
        {
            if (IsMultiCcd)
            {
                var ccd = L3Domains.FirstOrDefault(d => d.IsX3D) ?? L3Domains.OrderBy(d => d.Index).First();
                return Math.Max(1, ccd.Cores);
            }
            if (IsHybrid && PerformanceCores > 0)
                return PerformanceCores;
            return Math.Max(1, PhysicalCores);
        }
    }

    /// <summary>Logical processors in the sizing domain (upper bound for worker search).</summary>
    public int SizingThreads
    {
        get
        {
            if (IsMultiCcd)
            {
                var ccd = L3Domains.FirstOrDefault(d => d.IsX3D) ?? L3Domains.OrderBy(d => d.Index).First();
                return Math.Max(1, ccd.Threads);
            }
            if (IsHybrid && PerformanceCores > 0)
                return Math.Max(PerformanceCores, Threads - (PhysicalCores - PerformanceCores));
            return Math.Max(1, Threads);
        }
    }
}

public sealed class MemoryModule
{
    public string Locator { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string PartNumber { get; set; } = "";
    public long SizeMB { get; set; }
    public int RatedSpeed { get; set; }
    public int ConfiguredSpeed { get; set; }
    public string Type { get; set; } = "";
}

public sealed class RamInfo
{
    public List<MemoryModule> Modules { get; set; } = new();
    public long TotalMB => Modules.Sum(m => m.SizeMB);
    public string Type => Modules.Select(m => m.Type).FirstOrDefault(t => t.Length > 0) ?? "";
    public int ConfiguredSpeed => Modules.Count == 0 ? 0 : Modules.Min(m => m.ConfiguredSpeed);
    /// <summary>Highest speed suggested by the part numbers (e.g. "F5-6000J3038F16G" = 6000), or 0.</summary>
    public int PartNumberSpeed => Modules.Count == 0 ? 0 : Modules.Max(m => MemoryParsing.SpeedFromPartNumber(m.PartNumber));
    /// <summary>
    /// The RAM runs at a speed its board fell back to because EXPO or XMP is off: the speed the modules are made for, or 0 when
    /// their part numbers do not tell and DDR5 runs at 4800 or less. Null when nothing says so. Boards run RAM by themselves at
    /// up to 5600 (DDR5) or 2933 (DDR4) MT/s. Above that a profile or the player set the speed (6400 sticks at 6000 on a Ryzen
    /// 7000, say), and modules without a profile have none to turn on.
    /// </summary>
    [JsonIgnore]
    public int? BelowRated
    {
        get
        {
            bool ddr5 = Type.Equals("DDR5", StringComparison.OrdinalIgnoreCase);   // not LPDDR5: soldered on, its speed is fixed
            if (ConfiguredSpeed <= 0 || ConfiguredSpeed > (ddr5 ? 5600 : 2933) || Modules.Any(m => MemoryParsing.HasNoProfile(m.PartNumber))) return null;
            if (PartNumberSpeed > 0) return ConfiguredSpeed < PartNumberSpeed - 100 ? PartNumberSpeed : null;
            return ddr5 && ConfiguredSpeed <= 4800 ? 0 : null;
        }
    }
    public bool IsDdr5 => Type.Equals("DDR5", StringComparison.OrdinalIgnoreCase) || Type.Equals("LPDDR5", StringComparison.OrdinalIgnoreCase);
}

public static class MemoryParsing
{
    private static readonly int[] KnownSpeeds =
        { 3200, 3466, 3600, 3733, 3800, 4000, 4266, 4400, 4800, 5200, 5600, 6000, 6200, 6400, 6600, 6800, 7000, 7200, 7600, 8000, 8200, 8400 };

    /// <summary>
    /// Part numbers with the speed in two digits before the latency: Kingston FURY "KF560C36-16" (DDR5-6000) and "KF432C16BB"
    /// (DDR4-3200), Crucial "CT8G56C46S5" (5600), "CP16G60C36U5B" and Ballistix "BL16G36C16U4B".
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ShortSpeed =
        new(@"^(?:KF[45]|(?:CT|CP|BL)\d+G)(\d\d)C\d\d", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The speeds whose first two digits those part numbers use without standing for a round number.</summary>
    private static readonly Dictionary<int, int> OddSpeeds = new() { [26] = 2666, [29] = 2933, [33] = 3333, [37] = 3733, [42] = 4266, [51] = 5133, [53] = 5333 };

    /// <summary>
    /// Modules that come without an EXPO or XMP profile, by their part number: Crucial's standard ones ("CT8G56C46U5", not its
    /// Pro "CP..." and Ballistix "BL..."), Kingston ValueRAM ("KVR56U46BS8-16") and those PC makers buy (Samsung "M323R...",
    /// "M425R...", SK Hynix "HMC...", "HMA...", Micron "MTC...", "MTA...").
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex NoProfile =
        new(@"^(?:CT\d|KVR\d|M3[27]\d[AR]|M4[27]\d[AR]|HM[ACT]\w\d|MT[AC]\d)", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The module with this part number is known to have no EXPO or XMP profile.</summary>
    public static bool HasNoProfile(string? partNumber) => partNumber != null && NoProfile.IsMatch(partNumber.Trim());

    /// <summary>Best-effort rated speed from a module part number; 0 if none found.</summary>
    public static int SpeedFromPartNumber(string? partNumber)
    {
        if (string.IsNullOrWhiteSpace(partNumber)) return 0;
        int best = 0;
        var s = partNumber.Trim();
        if (ShortSpeed.Match(s) is { Success: true } m)
        {
            int digits = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            return digits is < 21 or > 90 ? 0 : OddSpeeds.TryGetValue(digits, out int odd) ? odd : digits * 100;
        }
        for (int i = 0; i + 4 <= s.Length; i++)
        {
            if (!char.IsDigit(s[i])) continue;
            if (i > 0 && char.IsDigit(s[i - 1])) continue;
            int j = i;
            while (j < s.Length && char.IsDigit(s[j])) j++;
            if (j - i == 4 && int.TryParse(s.AsSpan(i, 4), out var v) && KnownSpeeds.Contains(v))
                best = Math.Max(best, v);
        }
        return best;
    }
}

public sealed class GpuInfo
{
    public string Name { get; set; } = "";
    public GpuVendor Vendor { get; set; }
    public string DriverVersion { get; set; } = "";
    /// <summary>User-facing driver version, e.g. "621.01" for NVIDIA.</summary>
    public string DriverDisplay { get; set; } = "";
    public long VramMB { get; set; }
}

/// <summary>The main monitor as Windows drives it, and the highest refresh rate it offers at that resolution.</summary>
public sealed record MonitorInfo(int Width, int Height, int Hz, int MaxHz)
{
    /// <summary>
    /// A game that draws in <paramref name="width"/> x <paramref name="height"/> has another shape than the desktop (4:3 on
    /// a 16:9 one): borderless full screen then shows it with black bars, where exclusive full screen may stretch it. 1366 x
    /// 768 on a 16:9 desktop is the same shape.
    /// </summary>
    public bool OtherShape(int width, int height)
        => width > 0 && height > 0 && Width > 0 && Height > 0 && Math.Abs(width / (double)height / (Width / (double)Height) - 1) > 0.02;

    /// <summary>Clearly below what it can do (59 and 60, or 143 and 144, are the same mode to a monitor).</summary>
    [JsonIgnore]
    public bool BelowMax => Hz > 1 && MaxHz >= Hz + 10 && MaxHz >= Hz * 1.1;

    /// <summary>Where Windows sets it.</summary>
    public const string Where = "Settings, System, Display, Advanced display";
}

public sealed class OsInfo
{
    public string Name { get; set; } = "";
    public int Build { get; set; }
    public int Ubr { get; set; }
    public string DisplayVersion { get; set; } = "";
    public bool? HvciRunning { get; set; }
    public bool? HvciConfigured { get; set; }
    public bool? VbsRunning { get; set; }
    public int? HagsMode { get; set; }
    public string PowerPlanName { get; set; } = "";
    public string PowerPlanGuid { get; set; } = "";
    public bool? GameDvrEnabled { get; set; }
    public bool? BackgroundRecording { get; set; }
    /// <summary>NVIDIA "Shader Cache Size" raw value; null when unknown or not NVIDIA.</summary>
    public uint? NvShaderCacheSize { get; set; }
    public string NvShaderCacheText { get; set; } = "";
    public int? Win32PrioritySeparation { get; set; }
}

public sealed class GameInfo
{
    public string Directory { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public GraphicsApi? RegistryApi { get; set; }
    public string LastLogApi { get; set; } = "";
    /// <summary>The GPU the game rendered on when it last ran (Player.log), or "".</summary>
    public string LastLogRenderer { get; set; } = "";
    /// <summary>
    /// The game's own VSync and FPS limiter as you play (null: no settings file yet, and in older sessions). Every
    /// benchmark run switches them off (<see cref="FrameLimits"/>).
    /// </summary>
    public FrameLimits? Limits { get; set; }
    /// <summary>What NVIDIA's driver limits the game to (<see cref="OutsideLimits.NvidiaWords"/>); null: nothing, or not known.</summary>
    public string? DriverLimit { get; set; }
    /// <summary>The game's display mode as you play (<see cref="ScreenModes"/>); null: no settings file yet, and in older sessions.</summary>
    public ScreenMode? Screen { get; set; }
    /// <summary>Animation quality and the hotkey icons as you play (<see cref="GameTweaks"/>); null as above.</summary>
    public GameTweakState? Tweaks { get; set; }
    /// <summary>
    /// The video settings in the game's settings file by name, as the game wrote them ("Shadows": "1"); one that is missing is
    /// at the game's default. The frame rates of two tunes only compare when these are the same. Null as above.
    /// </summary>
    public Dictionary<string, string>? VideoSettings { get; set; }
    /// <summary>The resolution the game drew in when it last ran (Player.log), or null.</summary>
    public int? LastLogWidth { get; set; }
    public int? LastLogHeight { get; set; }
    public TuneConfig? CurrentConfig { get; set; }
    public List<string> HarmfulKeysPresent { get; set; } = new();
    /// <summary>Keys in boot.config that this game build does not read and that the tool removes when it writes the file.</summary>
    public List<string> InertKeysPresent { get; set; } = new();
    public List<string> OtherKeys { get; set; } = new();
    public List<string> SupportedManagedKeys { get; set; } = new();
}

public sealed class SystemProfile
{
    public CpuInfo Cpu { get; set; } = new();
    public RamInfo Ram { get; set; } = new();
    public GpuInfo Gpu { get; set; } = new();
    /// <summary>Every GPU Windows has (the fastest first, as <see cref="Gpu"/>); more than one on laptops with two GPUs.</summary>
    public List<GpuInfo> Gpus { get; set; } = new();
    public OsInfo Os { get; set; } = new();
    /// <summary>The main monitor (null when Windows did not say, and in older sessions).</summary>
    public MonitorInfo? Monitor { get; set; }
    public GameInfo? Game { get; set; }
    public List<string> Warnings { get; set; } = new();
    public double DetectSeconds { get; set; }

    public string OneLine()
    {
        string cpu = $"{Cpu.Name} ({Cpu.PhysicalCores}C/{Cpu.Threads}T" +
                     (Cpu.IsHybrid ? $", {Cpu.PerformanceCores}P" : "") +
                     (Cpu.L3Domains.Count > 1 ? $", {Cpu.L3Domains.Count} {Cpu.CcdWord}s" : Cpu.Vendor == CpuVendor.Amd ? ", 1 CCD" : "") + ")";
        string ram = Ram.Modules.Count > 0 ? $"{Ram.TotalMB / 1024} GB {Ram.Type}-{Ram.ConfiguredSpeed}" : "RAM unknown";
        string gpu = Gpu.Name + (Gpu.DriverDisplay.Length > 0 ? $" (driver {Gpu.DriverDisplay})" : "");
        string os = Os.Name.Length > 0 ? $"{Os.Name} {Os.Build}" : "";
        return $"{cpu} | {gpu} | {ram} | {os}";
    }
}
