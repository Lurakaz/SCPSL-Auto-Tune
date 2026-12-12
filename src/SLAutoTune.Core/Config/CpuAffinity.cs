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
    /// <summary>
    /// The job worker count measured with these CPUs (a set of only a few cores: the workers sized to fit them), or null
    /// for the config's own.
    /// </summary>
    public int? Workers { get; init; }
    /// <summary>The mask as Windows' start /affinity takes it, e.g. "FFC".</summary>
    public string Hex => CpuAffinity.Hex(Mask);
    /// <summary>The CPU numbers, e.g. "2-11".</summary>
    public string Cpus => CpuAffinity.CpuList(Mask);
    public string LaunchOption => CpuAffinity.LaunchOption(Mask);
    /// <summary>"every core but the first (CPUs 2-15)", or "CPUs 2-15" for a set someone named.</summary>
    public string Label => (Kind == CpuAffinity.KindCustom ? Title : $"{Title} (CPUs {Cpus})") + (Workers is int w ? $" with {w} job workers" : "");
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
    /// <summary>Every core but the first two: measured by versions before 1.4 (their reports still name it).</summary>
    public const string KindReserveTwo = "reserve-2";
    public const string KindOnePerCore = "one-per-core";
    public const string KindCompact = "compact";
    /// <summary>Not a set of CPUs: every CPU with the job workers of a <see cref="KindCompact"/> set, which tells their share apart.</summary>
    public const string KindWorkers = "workers";
    public const string KindCustom = "custom";

    /// <summary>
    /// Fewest cores one CCD or the P-cores must keep, first core left out, to be measured: the game's main and render
    /// threads and a few job workers need them.
    /// </summary>
    public const int MinCores = 4;

    /// <summary>Fewest cores the CPU affinity test (and a tune with --affinity-check) keeps the game on.</summary>
    public const int MinCoresForTest = 3;

    /// <summary>Fewest cores a CPU needs before a tune measures leaving its first core to Windows (the game keeps 5).</summary>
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

    /// <summary>Where the launch option goes, and what to know about it, in one paragraph.</summary>
    public static string SteamHowTo(string launchOption)
        => $"In Steam, right-click SCP: Secret Laboratory > Properties > General > Launch Options and enter: {launchOption} " +
           "(keep any options you already use after %command%). A console window may flash when the game starts. Clear the " +
           "launch option to undo it, if the game no longer starts, and before you change the CPU or turn SMT/Hyper-Threading on or off.";

    /// <summary>
    /// Where the launch option goes, for text that shows the option itself on a line of its own after it (wrapped text
    /// would break the option across lines, and a copied line break would break the option).
    /// </summary>
    public const string SteamWhere = "In Steam, right-click SCP: Secret Laboratory > Properties > General > Launch Options and enter this line:";

    /// <summary>What to know about the launch option, for after its line.</summary>
    public const string SteamNotes = "Keep any options you already use after %command%. A console window may flash when the game starts. " +
                                     "Clear the launch option to undo it, if the game no longer starts, and before you change the CPU or turn " +
                                     "SMT/Hyper-Threading on or off.";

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

    /// <summary>
    /// A set of CPUs as someone types it: CPU numbers ("2-15", "2,4,6", "2-7+10-15", "cpus=2-15") or a mask in
    /// hexadecimal ("0xFFFC", "aff=FFFC").
    /// </summary>
    public static bool TryParseSet(string text, out ulong mask)
    {
        mask = 0;
        string t = text.Trim().ToLowerInvariant();
        if (t.StartsWith("0x", StringComparison.Ordinal))
            return TryParseHex(t, out mask) && mask != 0;
        if (t.StartsWith("aff=", StringComparison.Ordinal) || t.StartsWith("affinity=", StringComparison.Ordinal))
            return TryParseHex(t[(t.IndexOf('=') + 1)..], out mask) && mask != 0;
        if (t.StartsWith("cpus=", StringComparison.Ordinal)) t = t["cpus=".Length..];
        return TryParseList(t, out mask);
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

    /// <summary>How many cores of <paramref name="cpu"/> the CPUs of <paramref name="mask"/> belong to.</summary>
    public static int CoresIn(CpuInfo cpu, ulong mask) => cpu.CoreMasks.Count(c => (c & mask) != 0);

    /// <summary>Whether <paramref name="mask"/> includes the first core (CPU 0, or its SMT sibling).</summary>
    public static bool UsesFirstCore(CpuInfo cpu, ulong mask) => ((cpu.FirstCoreMask != 0 ? cpu.FirstCoreMask : 1UL) & mask) != 0;

    /// <summary>Null when the game's CPUs can be set on <paramref name="cpu"/>, else why not.</summary>
    private static string? Unusable(CpuInfo cpu)
    {
        if (cpu.AllMask == 0 || cpu.CoreMasks.Count == 0 || cpu.FirstCoreMask == 0) return "the CPU's layout is not known";
        if (cpu.ProcessorGroups > 1)
            return "this PC has more than 64 logical processors (several processor groups), and an affinity mask covers only one";
        return null;
    }

    private const string FirstCoreFree = "; the first core stays free for Windows";

    /// <summary>
    /// The CCD a game belongs on (the one with the 3D V-Cache, else the first) on AMD CPUs with two, without the first
    /// core; null on other CPUs or when fewer than <paramref name="minCores"/> cores would be left.
    /// </summary>
    private static AffinityOption? Ccd(CpuInfo cpu, int minCores)
    {
        if (!cpu.IsMultiCcd) return null;
        // Core complexes with L3 caches of different sizes and no 3D V-Cache: Ryzen AI chips, whose full-size Zen 5 cores
        // share the larger L3 and whose compact Zen 5c cores the smaller one.
        bool unequal = cpu.L3Domains.Select(d => d.SizeBytes).Distinct().Count() > 1;
        var ccd = cpu.L3Domains.FirstOrDefault(d => d.IsX3D)
                  ?? (unequal ? cpu.L3Domains.OrderByDescending(d => d.SizeBytes).ThenBy(d => d.Index).First()
                              : cpu.L3Domains.OrderBy(d => d.Index).First());
        if (ccd.Group != 0) return null;
        ulong whole = ccd.Mask & cpu.AllMask;
        ulong m = whole & ~cpu.FirstCoreMask;
        if (m == 0 || m == cpu.AllMask || CoresIn(cpu, m) < minCores) return null;
        bool freed = m != whole;
        if (ccd.IsX3D)
            return new AffinityOption(KindCcd, "the 3D V-Cache CCD" + (freed ? " but its first core" : ""), m,
                "the CCD with the 3D V-Cache, where AMD's chipset driver is meant to keep games (it does not recognise every game)" +
                (freed ? FirstCoreFree : ""));
        if (unequal)
            return new AffinityOption(KindCcd, "the cores with the larger L3 cache" + (freed ? " but the first" : ""), m,
                "the core complex with the larger L3 cache: on Ryzen AI chips these are the full-size Zen 5 cores, which clock higher than " +
                "the compact Zen 5c cores (AMD's closest thing to Intel's E-cores)" + (freed ? FirstCoreFree : ""));
        return new AffinityOption(KindCcd, "the first CCD" + (freed ? " but its first core" : ""), m,
            "one CCD, so the game's threads share data within it instead of over the slower link between the two" + (freed ? FirstCoreFree : ""));
    }

    /// <summary>
    /// The performance cores of a hybrid CPU without the first core, or null: Intel's P-cores (not the E-cores), or on
    /// AMD chips with two kinds of cores the full-size Zen cores (not the compact Zen 4c/5c ones).
    /// </summary>
    private static AffinityOption? PCores(CpuInfo cpu, int minCores)
    {
        if (!cpu.IsHybrid || cpu.PerformanceMask == 0) return null;
        ulong whole = cpu.PerformanceMask & cpu.AllMask;
        ulong m = whole & ~cpu.FirstCoreMask;
        if (m == 0 || m == cpu.AllMask || CoresIn(cpu, m) < minCores) return null;
        bool freed = m != whole;
        if (cpu.Vendor == CpuVendor.Amd)
            return new AffinityOption(KindPCores, "the full-size cores" + (freed ? " but the first" : ""), m,
                "the full-size Zen cores: the compact Zen c cores clock lower and have less cache, much like Intel's E-cores, and the game's " +
                "job workers can land on them" + (freed ? FirstCoreFree : ""));
        return new AffinityOption(KindPCores, "the P-cores" + (freed ? " but the first" : ""), m,
            "the performance cores: Windows should give a game the P-cores, but its job workers can still land on the slower E-cores" +
            (freed ? FirstCoreFree : ""));
    }

    /// <summary>
    /// The CPU's kinds of cores in words, and which ones the CPU affinity test keeps the game on: Intel's P- and
    /// E-cores, AMD's full-size and compact cores, AMD's two CCDs (one with 3D V-Cache), or one kind of core (most
    /// desktop Ryzen, older Intel), where the closest thing to avoiding E-cores is keeping the game off the first core.
    /// </summary>
    public static string CoreTypesWords(CpuInfo cpu)
    {
        if (cpu.AllMask == 0 || cpu.CoreMasks.Count == 0) return "unknown";
        if (cpu.IsHybrid && cpu.PerformanceMask != 0)
        {
            ulong other = cpu.AllMask & ~cpu.PerformanceMask;
            int p = CoresIn(cpu, cpu.PerformanceMask), e = CoresIn(cpu, other);
            return cpu.Vendor == CpuVendor.Amd
                ? $"{p} full-size cores ({Words(cpu.PerformanceMask)}) and {e} compact Zen c cores ({Words(other)}), which clock lower, " +
                  "like Intel's E-cores"
                : $"{p} P-cores ({Words(cpu.PerformanceMask)}) and {e} E-cores ({Words(other)}), which are slower";
        }
        if (cpu.IsMultiCcd)
        {
            var parts = cpu.L3Domains.Where(d => d.Group == 0).OrderBy(d => d.Index)
                           .Select(d => $"{d.Cores} cores with {d.SizeBytes / (1024 * 1024)} MB L3{(d.IsX3D ? " (3D V-Cache)" : "")} ({Words(d.Mask & cpu.AllMask)})");
            return (cpu.L3Domains.Select(d => d.SizeBytes).Distinct().Count() > 1 && !cpu.L3Domains.Any(d => d.IsX3D)
                ? "two core complexes: " : "two CCDs: ") + string.Join(" and ", parts);
        }
        return $"{cpu.CoreMasks.Count} cores of one kind: no E-cores to avoid (keeping the game off the first core, which Windows uses most, " +
               "is the closest thing)";
    }

    /// <summary>Every core but the first, or null when fewer than <paramref name="minCores"/> would be left.</summary>
    private static AffinityOption? Reserve(CpuInfo cpu, int minCores)
    {
        ulong m = cpu.AllMask & ~cpu.FirstCoreMask;
        if (m == 0 || CoresIn(cpu, m) < minCores) return null;
        return new AffinityOption(KindReserve, "every core but the first", m,
            "Windows does much of its own work and handles many device interrupts on the first core; keeping the game off it leaves that core to them");
    }

    /// <summary>
    /// One logical processor of each core but the first, on CPUs with SMT/Hyper-Threading (the cores' second threads
    /// left to everything else), or null.
    /// </summary>
    private static AffinityOption? OnePerCore(CpuInfo cpu, int minCores)
    {
        if (!cpu.CoreMasks.Any(c => BitOperations.PopCount(c) > 1)) return null;
        ulong m = 0;
        foreach (var core in cpu.CoreMasks.Skip(1)) m |= core & (~core + 1);   // the core's lowest CPU
        if (m == 0 || CoresIn(cpu, m) < minCores) return null;
        return new AffinityOption(KindOnePerCore, "one thread of each core but the first", m,
            "one thread of each core: the game's threads never share a core with each other and the cores' second threads are left to " +
            "everything else, much like SMT/Hyper-Threading off for the game alone" + FirstCoreFree);
    }

    /// <summary>
    /// The game on only <paramref name="cores"/> cores, the last ones of its best group (the P-cores, the CCD with the
    /// V-Cache or the larger L3, else every core but the first), with the job workers sized to them (the cores minus 2
    /// for the main and render threads, at least 2); null when the group has no more cores than that. A few busy cores
    /// stay at full clock between frames instead of the game's threads waking sleeping cores, and the rest of the CPU is
    /// left to everything else.
    /// </summary>
    private static AffinityOption? Compact(CpuInfo cpu, int cores)
    {
        ulong group = (PCores(cpu, MinCoresForTest) ?? Ccd(cpu, MinCoresForTest))?.Mask ?? (cpu.AllMask & ~cpu.FirstCoreMask);
        var inGroup = cpu.CoreMasks.Where(c => c != 0 && (c & group) == c && (c & cpu.FirstCoreMask) == 0).ToList();
        if (inGroup.Count <= cores) return null;
        ulong m = 0;
        foreach (var c in inGroup.TakeLast(cores)) m |= c;
        int workers = Math.Max(PriorRules.MinWorkers, cores - 2);
        return new AffinityOption(KindCompact, $"only {cores} cores", m,
            $"the game on {cores} cores with {workers} job workers (the main and render threads take a core each): fewer cores stay busy and at " +
            "full clock between frames instead of waking from sleep, and the rest of the CPU is left to everything else")
            { Workers = workers };
    }

    /// <summary>CPUs someone named for the CPU affinity test (slauto-tune affinity 2-15).</summary>
    public static AffinityOption Custom(ulong mask) => new(KindCustom, Words(mask), mask, "the CPUs you chose");

    /// <summary>
    /// The CPUs a tune measures the game on, against Windows' own scheduling, after its final check. Every set leaves
    /// the first core (CPU 0 and its SMT sibling) free, and none is empty: on AMD CPUs with two CCDs the CCD with the
    /// 3D V-Cache (else the first one); on Intel hybrid CPUs the P-cores; on other CPUs with at least
    /// <see cref="MinCoresForReserve"/> cores (with <paramref name="closer"/>, --affinity-check: 4) every core but the
    /// first. Null when there is nothing to measure on this CPU (<paramref name="skip"/> says why).
    /// </summary>
    public static AffinityOption? Plan(CpuInfo cpu, bool closer, out string skip)
    {
        skip = Unusable(cpu) ?? "";
        if (skip.Length > 0) return null;
        var plan = PCores(cpu, MinCores) ?? Ccd(cpu, MinCores);
        if (plan != null) return plan;
        // Cores all of one kind: keeping the game off the first core never measured faster (Ryzen 7 7800X3D four times,
        // 9800X3D once, all within 1%), so tunes leave it to the CPU affinity test unless --affinity-check asks.
        bool kinds = cpu.IsHybrid || cpu.IsMultiCcd || PCores(cpu, MinCoresForTest) != null || Ccd(cpu, MinCoresForTest) != null;
        if (!closer && !kinds)
        {
            skip = "this CPU's cores are all of one kind, where keeping the game off the first core has never measured faster; the CPU affinity & " +
                   "priority test (menu 4) measures it and smaller sets of cores (--affinity-check runs it in the tune)";
            return null;
        }
        int need = closer ? MinCoresForTest + 1 : MinCoresForReserve;
        if (cpu.CoreMasks.Count < need || Reserve(cpu, need - 1) is not { } reserve)
        {
            skip = $"it needs a CPU with at least {need} cores{(closer ? "" : $" ({MinCoresForTest + 1} with --affinity-check)")}, so that the game " +
                   $"keeps {need - 1} or more with the first one left free";
            return null;
        }
        return reserve;
    }

    /// <summary>
    /// The CPU sets the CPU affinity test measures (slauto-tune affinity), each leaving the first core free: the CCD,
    /// the P-cores or AMD's full-size cores where the CPU has them, every core but the first, one thread per core (with
    /// SMT/Hyper-Threading), and only 4 and only 3 cores (with job workers sized to them). Empty when the CPU has too few
    /// cores (<paramref name="skip"/> says why).
    /// </summary>
    public static List<AffinityOption> TestOptions(CpuInfo cpu, out string skip)
    {
        var list = new List<AffinityOption>();
        skip = Unusable(cpu) ?? "";
        if (skip.Length > 0) return list;
        void Add(AffinityOption? o)
        {
            if (o != null && list.All(x => x.Mask != o.Mask)) list.Add(o);
        }
        // The test may keep the game on as few as MinCoresForTest cores (a tune on MinCores): laptops with 4 full-size
        // cores, or 4 P-cores, have 3 left once the first core is free.
        // The P-cores first: on AMD chips with two kinds of cores the same CPUs are also the complex with the larger L3,
        // and "the full-size cores" says better what they are.
        Add(PCores(cpu, MinCoresForTest));
        Add(Ccd(cpu, MinCoresForTest));
        Add(Reserve(cpu, MinCoresForTest));
        // Every core but the first two is not measured any more: in every test so far it did no better than every core
        // but the first (and never better than every CPU).
        Add(OnePerCore(cpu, MinCoresForTest));
        // A few cores only, with the workers sized to them (measured with a quick round first, like every set).
        Add(Compact(cpu, 4));
        Add(Compact(cpu, 3));
        if (list.Count == 0)
            skip = $"this CPU has {cpu.CoreMasks.Count} cores: with the first one left free the game would keep fewer than {MinCoresForTest}";
        return list;
    }

    /// <summary>
    /// Why the CPU affinity test cannot measure <paramref name="mask"/> (CPUs someone chose), or null when it can: it
    /// must name CPUs this PC has, leave the first core free, and keep at least <see cref="MinCoresForTest"/> cores.
    /// </summary>
    public static string? TestProblem(ulong mask, CpuInfo cpu)
    {
        if (Problem(mask, cpu) is string p) return p;
        if (Unusable(cpu) is string u) return u;
        if (UsesFirstCore(cpu, mask))
            return $"it includes the first core ({Words(cpu.FirstCoreMask)}), which the test always leaves free for Windows";
        int cores = CoresIn(cpu, mask);
        if (cores < MinCoresForTest)
            return $"it keeps the game on {cores} core{(cores == 1 ? "" : "s")}; the game needs at least {MinCoresForTest}";
        return null;
    }
}
