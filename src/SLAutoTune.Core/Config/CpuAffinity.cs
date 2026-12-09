using System.Globalization;
using System.Numerics;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Config;

/// <summary>
/// A set of logical processors to keep the game on, which the tune measures against Windows' own scheduling (see
/// <see cref="CpuAffinity.Plan"/>). <see cref="Why"/> says why this set is worth measuring on this CPU.
/// </summary>
public sealed record AffinityOption(string Kind, string Title, ulong Mask, string Why)
{
    /// <summary>The mask as Windows' start /affinity takes it, e.g. "FFC".</summary>
    public string Hex => CpuAffinity.Hex(Mask);
    /// <summary>The CPU numbers, e.g. "2-11".</summary>
    public string Cpus => CpuAffinity.CpuList(Mask);
    public string LaunchOption => CpuAffinity.LaunchOption(Mask);
}

/// <summary>
/// CPU affinity: which logical processors the game may run on. boot.config cannot set it; the tool sets it when it
/// starts the game for a run, and the Steam launch option <see cref="LaunchOption"/> does the same for normal play.
/// Masks cover processor group 0 (bit n = CPU n, Task Manager's numbering).
/// </summary>
public static class CpuAffinity
{
    public const string KindCcd = "ccd";
    public const string KindPCores = "p-cores";
    public const string KindReserve = "reserve";

    /// <summary>Fewest cores the game is kept on: its main and render threads and a few job workers need them.</summary>
    public const int MinCores = 4;

    /// <summary>Fewest cores a CPU needs before the tune measures leaving its first core to Windows (the game keeps 5).</summary>
    public const int MinCoresForReserve = 6;

    /// <summary>The mask as Windows' start /affinity takes it: hexadecimal without a prefix ("FFC").</summary>
    public static string Hex(ulong mask) => mask.ToString("X", CultureInfo.InvariantCulture);

    public static int Count(ulong mask) => BitOperations.PopCount(mask);

    /// <summary>"0-7", "2-11" or "0-7, 16-23": the CPU numbers of a mask.</summary>
    public static string CpuList(ulong mask)
    {
        var parts = new List<string>();
        int bit = 0;
        while (bit < 64)
        {
            if ((mask & (1UL << bit)) == 0) { bit++; continue; }
            int start = bit;
            while (bit + 1 < 64 && (mask & (1UL << (bit + 1))) != 0) bit++;
            parts.Add(start == bit ? start.ToString(CultureInfo.InvariantCulture)
                : start.ToString(CultureInfo.InvariantCulture) + "-" + bit.ToString(CultureInfo.InvariantCulture));
            bit++;
        }
        return string.Join(", ", parts);
    }

    /// <summary>"CPUs 2-11" (or "CPU 3" for one), the way the reports name a mask; "every CPU" for 0.</summary>
    public static string Words(ulong mask)
        => mask == 0 ? "every CPU" : (Count(mask) == 1 ? "CPU " : "CPUs ") + CpuList(mask);

    /// <summary>
    /// The Steam launch option that starts the game on the CPUs of <paramref name="mask"/>: Windows' start command
    /// sets the affinity when it creates the game's process, as the tool does for its runs. cmd.exe is named with its
    /// full path, the form Steam guides use (C:\Windows\System32\cmd.exe where the Windows folder is unknown).
    /// </summary>
    public static string LaunchOption(ulong mask) => $"{CmdPath} /c start \"\" /affinity {Hex(mask)} %command%";

    /// <summary>cmd.exe in this PC's Windows folder (quoted if the path has a space).</summary>
    private static string CmdPath
    {
        get
        {
            string system = "";
            try { system = Environment.GetFolderPath(Environment.SpecialFolder.System); } catch (PlatformNotSupportedException) { }
            string path = OperatingSystem.IsWindows() && system.Length > 0 ? Path.Combine(system, "cmd.exe") : @"C:\Windows\System32\cmd.exe";
            return path.Contains(' ') ? $"\"{path}\"" : path;
        }
    }

    /// <summary>Where the launch option goes, and what to know about it.</summary>
    public static string SteamHowTo(string launchOption)
        => $"In Steam, right-click SCP: Secret Laboratory > Properties > General > Launch Options and enter: {launchOption} " +
           "(keep any options you already use after %command%). A console window may flash when the game starts. Clear the " +
           "launch option to undo it, if the game no longer starts, and before you change the CPU or turn SMT/Hyper-Threading on or off.";

    /// <summary>Parses a hexadecimal mask: "FFC" or "0xFFC".</summary>
    public static bool TryParseHex(string text, out ulong mask)
    {
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out mask) && s.Length is > 0 and <= 16;
    }

    /// <summary>Parses CPU numbers: "2-11", "0-7+16-23" or "0,2,4" (CPUs 0 to 63).</summary>
    public static bool TryParseList(string text, out ulong mask)
    {
        mask = 0;
        var items = text.Split(new[] { ',', '+' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0) return false;
        foreach (var item in items)
        {
            int dash = item.IndexOf('-');
            string a = dash < 0 ? item : item[..dash], b = dash < 0 ? item : item[(dash + 1)..];
            if (!int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out int lo) ||
                !int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out int hi) ||
                lo > hi || hi > 63)
                return false;
            for (int i = lo; i <= hi; i++) mask |= 1UL << i;
        }
        return mask != 0;
    }

    /// <summary>Why <paramref name="mask"/> cannot be used on <paramref name="cpu"/>, or null when it can.</summary>
    public static string? Problem(ulong mask, CpuInfo cpu)
    {
        if (mask == 0) return "it names no CPU";
        if (cpu.ProcessorGroups > 1) return "this PC has more than 64 logical processors (several processor groups), and an affinity mask covers only one";
        if (cpu.AllMask != 0 && (mask & ~cpu.AllMask) != 0)
            return $"this PC has {Words(cpu.AllMask)}, not {Words(mask & ~cpu.AllMask)}";
        return null;
    }

    /// <summary>
    /// The CPUs the tune measures the game on, against Windows' own scheduling: on AMD CPUs with two CCDs the CCD with
    /// the 3D V-Cache (else the first one); on Intel hybrid CPUs the P-cores; with <paramref name="reserveFirstCore"/>,
    /// on other CPUs with at least <see cref="MinCoresForReserve"/> cores every core but the first. Null when there is
    /// nothing to measure on this CPU (<paramref name="skip"/> says why).
    /// </summary>
    public static AffinityOption? Plan(CpuInfo cpu, bool reserveFirstCore, out string skip)
    {
        skip = "";
        if (cpu.AllMask == 0)
        {
            skip = "the CPU's layout is not known";
            return null;
        }
        if (cpu.ProcessorGroups > 1)
        {
            skip = "this PC has more than 64 logical processors (several processor groups), and an affinity mask covers only one";
            return null;
        }
        if (cpu.IsMultiCcd)
        {
            var ccd = cpu.L3Domains.FirstOrDefault(d => d.IsX3D) ?? cpu.L3Domains.OrderBy(d => d.Index).First();
            ulong m = ccd.Mask & cpu.AllMask;
            if (ccd.Group == 0 && m != 0 && m != cpu.AllMask && ccd.Cores >= MinCores)
            {
                return ccd.IsX3D
                    ? new AffinityOption(KindCcd, "the 3D V-Cache CCD", m,
                        "the CCD with the 3D V-Cache: AMD's chipset driver is meant to keep games there, but it does not recognise every game")
                    : new AffinityOption(KindCcd, "the first CCD", m,
                        "one CCD: the game's threads then share data within one CCD instead of over the slower link between the two");
            }
        }
        if (cpu.IsHybrid && cpu.PerformanceMask != 0)
        {
            ulong m = cpu.PerformanceMask & cpu.AllMask;
            if (m != 0 && m != cpu.AllMask && cpu.PerformanceCores >= MinCores)
                return new AffinityOption(KindPCores, "the P-cores", m,
                    "the performance cores: Windows should give a game the P-cores, but its job workers can still land on the slower E-cores");
        }
        if (!reserveFirstCore)
        {
            skip = "the quick tune measures it on CPUs with two CCDs and on Intel hybrid CPUs; the full tune, or --affinity-check, measures it on this one too";
            return null;
        }
        ulong rest = cpu.AllMask & ~cpu.FirstCoreMask;
        if (cpu.PhysicalCores < MinCoresForReserve || cpu.FirstCoreMask == 0 || rest == 0 || rest == cpu.AllMask)
        {
            skip = $"it needs a CPU with at least {MinCoresForReserve} cores, so the game keeps {MinCoresForReserve - 1} or more";
            return null;
        }
        return new AffinityOption(KindReserve, "every core but the first", rest,
            "Windows does much of its own work and handles many device interrupts on the first core; keeping the game off it leaves that core to them");
    }
}
