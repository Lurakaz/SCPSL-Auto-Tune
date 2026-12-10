using System.Buffers.Binary;
using System.Numerics;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Parses the buffer returned by GetLogicalProcessorInformationEx(RelationAll): processor cores (with
/// efficiency classes for Intel hybrid) and L3 caches (one per AMD CCD; the X3D CCD has the larger L3).
/// </summary>
public static class CpuTopologyParser
{
    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;

    public sealed record Core(int Group, ulong Mask, byte EfficiencyClass, bool Smt)
    {
        public int Threads => BitOperations.PopCount(Mask);
    }

    public sealed record Cache(int Level, long SizeBytes, int Group, ulong Mask);

    public sealed record Topology(List<Core> Cores, List<Cache> Caches);

    public static Topology Parse(ReadOnlySpan<byte> buf)
    {
        var cores = new List<Core>();
        var caches = new List<Cache>();
        int pos = 0;
        while (pos + 8 <= buf.Length)
        {
            int rel = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(pos, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(pos + 4, 4));
            if (size < 8 || pos + size > buf.Length) break;
            var rec = buf.Slice(pos, size);
            if (rel == RelationProcessorCore && size >= 32 + 16)
            {
                byte flags = rec[8];
                byte eff = rec[9];
                int groupCount = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(30, 2)));
                for (int g = 0; g < groupCount && 32 + g * 16 + 16 <= size; g++)
                {
                    var ga = rec.Slice(32 + g * 16, 16);
                    ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(ga[..8]);
                    int group = BinaryPrimitives.ReadUInt16LittleEndian(ga.Slice(8, 2));
                    if (mask != 0) cores.Add(new Core(group, mask, eff, (flags & 1) != 0));
                }
            }
            else if (rel == RelationCache && size >= 40 + 16)
            {
                int level = rec[8];
                uint cacheSize = BinaryPrimitives.ReadUInt32LittleEndian(rec.Slice(12, 4));
                int type = BinaryPrimitives.ReadInt32LittleEndian(rec.Slice(16, 4));
                int groupCount = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(rec.Slice(38, 2)));
                // CacheUnified = 0, CacheInstruction = 1, CacheData = 2, CacheTrace = 3
                if (level == 3 && (type == 0 || type == 2))
                {
                    for (int g = 0; g < groupCount && 40 + g * 16 + 16 <= size; g++)
                    {
                        var ga = rec.Slice(40 + g * 16, 16);
                        ulong mask = BinaryPrimitives.ReadUInt64LittleEndian(ga[..8]);
                        int group = BinaryPrimitives.ReadUInt16LittleEndian(ga.Slice(8, 2));
                        if (mask != 0) caches.Add(new Cache(level, cacheSize, group, mask));
                    }
                }
            }
            pos += size;
        }
        return new Topology(cores, caches);
    }

    /// <summary>Fills core/thread/hybrid/L3 fields of <paramref name="cpu"/> from a parsed topology.</summary>
    public static void Apply(Topology t, CpuInfo cpu)
    {
        cpu.PhysicalCores = t.Cores.Count;
        cpu.Threads = t.Cores.Sum(c => c.Threads);
        // Affinity masks: one processor group (up to 64 logical processors) is all an affinity mask can cover.
        var group0 = t.Cores.Where(c => c.Group == 0).ToList();
        cpu.ProcessorGroups = t.Cores.Select(c => c.Group).Distinct().Count();
        cpu.AllMask = group0.Aggregate(0UL, (m, c) => m | c.Mask);
        cpu.CoreMasks = group0.Where(c => c.Mask != 0).OrderBy(c => BitOperations.TrailingZeroCount(c.Mask)).Select(c => c.Mask).ToList();
        cpu.FirstCoreMask = cpu.CoreMasks.Count > 0 ? cpu.CoreMasks[0] : 0;
        cpu.PerformanceMask = 0;
        var classes = t.Cores.Select(c => c.EfficiencyClass).Distinct().ToList();
        if (classes.Count > 1)
        {
            byte top = classes.Max();
            cpu.IsHybrid = true;
            cpu.PerformanceCores = t.Cores.Count(c => c.EfficiencyClass == top);
            cpu.HybridSource = "efficiency classes";
            cpu.PerformanceMask = group0.Where(c => c.EfficiencyClass == top).Aggregate(0UL, (m, c) => m | c.Mask);
        }
        else if (cpu.Vendor == CpuVendor.Intel && cpu.Threads > cpu.PhysicalCores && cpu.Threads < cpu.PhysicalCores * 2)
        {
            // Fallback: P-cores have 2 threads, E-cores 1, so threads - cores = P-cores.
            cpu.IsHybrid = true;
            cpu.PerformanceCores = cpu.Threads - cpu.PhysicalCores;
            cpu.HybridSource = "threads - cores";
            cpu.PerformanceMask = group0.Where(c => c.Threads > 1).Aggregate(0UL, (m, c) => m | c.Mask);
        }
        else
        {
            cpu.IsHybrid = false;
            cpu.PerformanceCores = cpu.PhysicalCores;
        }

        cpu.L3Domains.Clear();
        int idx = 0;
        foreach (var c in t.Caches.OrderBy(c => c.Group).ThenBy(c => BitOperations.TrailingZeroCount(c.Mask)))
        {
            var inDomain = t.Cores.Where(core => core.Group == c.Group && (core.Mask & c.Mask) != 0).ToList();
            cpu.L3Domains.Add(new L3Domain
            {
                Index = idx++,
                SizeBytes = c.SizeBytes,
                Cores = inDomain.Count,
                Threads = inDomain.Sum(x => x.Threads),
                Group = c.Group,
                Mask = c.Mask,
            });
        }
        // X3D (3D V-Cache) is an AMD feature: on multi-CCD parts the cache CCD has the larger L3 (96 MB vs 32 MB);
        // single-CCD parts are recognised by name only (a big L3 alone also fits Intel/server CPUs). Laptop chips
        // with two kinds of cores (Ryzen AI: 16 MB and 8 MB) have unequal L3s too, so the larger one must be V-Cache
        // sized (64 MB or more) or the name must say X3D.
        bool amd = cpu.Vendor == CpuVendor.Amd;
        bool nameX3D = amd && cpu.Name.Contains("X3D", StringComparison.OrdinalIgnoreCase);
        if (amd && cpu.L3Domains.Count > 1)
        {
            long max = cpu.L3Domains.Max(d => d.SizeBytes);
            long min = cpu.L3Domains.Min(d => d.SizeBytes);
            if (max > min && (nameX3D || max >= 64L * 1024 * 1024))
                foreach (var d in cpu.L3Domains.Where(d => d.SizeBytes == max)) d.IsX3D = true;
        }
        cpu.IsX3D = nameX3D || cpu.L3Domains.Any(d => d.IsX3D);
        if (cpu.L3Domains.Count == 1 && cpu.IsX3D) cpu.L3Domains[0].IsX3D = true;
    }
}
