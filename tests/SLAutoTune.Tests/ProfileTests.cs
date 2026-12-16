using System.Buffers.Binary;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

public static class ProfileTests
{
    // ---- synthetic GetLogicalProcessorInformationEx buffers ------------------------------------------

    private static byte[] CoreRecord(ulong mask, byte effClass, bool smt)
    {
        var b = new byte[48];
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0), 0);   // RelationProcessorCore
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 48);
        b[8] = (byte)(smt ? 1 : 0);
        b[9] = effClass;
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(30), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(32), mask);
        return b;
    }

    private static byte[] L3Record(ulong mask, long sizeBytes)
    {
        var b = new byte[56];
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(0), 2);   // RelationCache
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(4), 56);
        b[8] = 3;
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(12), (uint)sizeBytes);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 0);  // unified
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(38), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(40), mask);
        return b;
    }

    /// <summary>cores: (threads per core, efficiency class); l3s: (first core, core count, size MB).</summary>
    public static CpuInfo Cpu(string name, CpuVendor vendor, (int Threads, byte Eff)[] cores, (int First, int Count, int Mb)[] l3s)
    {
        var parts = new List<byte[]>();
        int bit = 0;
        var coreMasks = new List<ulong>();
        foreach (var (th, eff) in cores)
        {
            ulong m = 0;
            for (int i = 0; i < th; i++) m |= 1UL << bit++;
            coreMasks.Add(m);
            parts.Add(CoreRecord(m, eff, th > 1));
        }
        foreach (var (first, count, mb) in l3s)
        {
            ulong m = 0;
            for (int i = first; i < first + count; i++) m |= coreMasks[i];
            parts.Add(L3Record(m, mb * 1024L * 1024));
        }
        var buf = parts.SelectMany(p => p).ToArray();
        var cpu = new CpuInfo { Name = name, Vendor = vendor };
        CpuTopologyParser.Apply(CpuTopologyParser.Parse(buf), cpu);
        return cpu;
    }

    public static SystemProfile Ryzen7600X(int ramSpeed = 6000) => new()
    {
        Cpu = Cpu("AMD Ryzen 5 7600X 6-Core Processor", CpuVendor.Amd, Enumerable.Repeat((2, (byte)0), 6).ToArray(), new[] { (0, 6, 32) }),
        Ram = new RamInfo { Modules = { new MemoryModule { Type = "DDR5", SizeMB = 16384, ConfiguredSpeed = ramSpeed, PartNumber = "F5-6000J3038F16G" }, new MemoryModule { Type = "DDR5", SizeMB = 16384, ConfiguredSpeed = ramSpeed, PartNumber = "F5-6000J3038F16G" } } },
        Gpu = new GpuInfo { Name = "NVIDIA GeForce RTX 4070 SUPER", Vendor = GpuVendor.Nvidia, DriverDisplay = "621.01" },
        Os = new OsInfo { Name = "Windows 11", Build = 26200 },
    };

    public static void All()
    {
        T.Section("CPU topology / RAM");
        T.Run("6-core AMD (7600X): 6C/12T, one CCD", () =>
        {
            var p = Ryzen7600X();
            T.Eq(6, p.Cpu.PhysicalCores, "cores");
            T.Eq(12, p.Cpu.Threads, "threads");
            T.True(!p.Cpu.IsHybrid && !p.Cpu.IsMultiCcd, "not hybrid, single CCD");
            T.Eq(6, p.Cpu.SizingCores, "sizing");
        });

        T.Run("Intel hybrid (13600K): 6 P-cores from efficiency classes and from the fallback", () =>
        {
            var cores = Enumerable.Repeat((2, (byte)1), 6).Concat(Enumerable.Repeat((1, (byte)0), 8)).ToArray();
            var cpu = Cpu("13th Gen Intel(R) Core(TM) i5-13600K", CpuVendor.Intel, cores, new[] { (0, 14, 24) });
            T.Eq(14, cpu.PhysicalCores, "cores");
            T.Eq(20, cpu.Threads, "threads");
            T.True(cpu.IsHybrid, "hybrid");
            T.Eq(6, cpu.PerformanceCores, "P-cores");
            T.Eq(12, cpu.SizingThreads, "P-core threads");
            var flat = Enumerable.Repeat((2, (byte)0), 6).Concat(Enumerable.Repeat((1, (byte)0), 8)).ToArray();
            var cpu2 = Cpu("13th Gen Intel(R) Core(TM) i5-13600K", CpuVendor.Intel, flat, new[] { (0, 14, 24) });
            T.Eq(6, cpu2.PerformanceCores, "fallback threads - cores");
            T.Eq("threads - cores", cpu2.HybridSource, "fallback used");
        });

        T.Run("16-core dual-CCD AMD (7950X): sized to one CCD, X3D CCD preferred", () =>
        {
            var cores = Enumerable.Repeat((2, (byte)0), 16).ToArray();
            var cpu = Cpu("AMD Ryzen 9 7950X 16-Core Processor", CpuVendor.Amd, cores, new[] { (0, 8, 32), (8, 8, 32) });
            T.True(cpu.IsMultiCcd, "multi CCD");
            T.Eq(8, cpu.SizingCores, "one CCD");
            T.True(!cpu.IsX3D, "not X3D");
            var x3d = Cpu("AMD Ryzen 9 7950X3D 16-Core Processor", CpuVendor.Amd, cores, new[] { (0, 8, 96), (8, 8, 32) });
            T.True(x3d.L3Domains[0].IsX3D && !x3d.L3Domains[1].IsX3D, "larger L3 is the X3D CCD");
            var single = Cpu("AMD Ryzen 7 7800X3D 8-Core Processor", CpuVendor.Amd, Enumerable.Repeat((2, (byte)0), 8).ToArray(), new[] { (0, 8, 96) });
            T.True(single.IsX3D && !single.IsMultiCcd, "single-CCD X3D uses normal rules");
            T.Eq(8, single.SizingCores, "all cores");
            var xeon = Cpu("Intel(R) Xeon(R) Processor", CpuVendor.Intel, Enumerable.Repeat((2, (byte)0), 8).ToArray(), new[] { (0, 8, 260) });
            T.True(!xeon.IsX3D, "a big Intel L3 is not X3D");
        });

        T.Run("SMBIOS type 17: configured speed, part number, DDR5", () =>
        {
            var f = new byte[0x5C];
            f[0] = 17; f[1] = (byte)f.Length;
            BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(0x0C), 16384);
            f[0x10] = 1; // locator string 1
            f[0x12] = 0x22; // DDR5
            BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(0x15), 4800);
            f[0x17] = 2; f[0x1A] = 3;
            BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(0x20), 6000);
            var strings = Encoding.ASCII.GetBytes("DIMM_A2\0G Skill\0F5-6000J3038F16G\0\0");
            var empty = new byte[] { 16, 4, 0, 0, 0, 0 }; // another structure with empty string set
            var end = new byte[] { 127, 4, 0, 0, 0, 0 };
            var table = f.Concat(strings).Concat(empty).Concat(f).Concat(strings).Concat(end).ToArray();
            var rsmb = new byte[8 + table.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(rsmb.AsSpan(4), (uint)table.Length);
            table.CopyTo(rsmb, 8);
            var mods = Smbios.ParseMemoryFromRsmb(rsmb);
            T.Eq(2, mods.Count, "modules");
            T.Eq("DDR5", mods[0].Type, "type");
            T.Eq(6000, mods[0].ConfiguredSpeed, "configured");
            T.Eq(4800, mods[0].RatedSpeed, "jedec speed");
            T.Eq("F5-6000J3038F16G", mods[0].PartNumber, "part");
            T.Eq("DIMM_A2", mods[0].Locator, "locator");
            T.Eq(6000, MemoryParsing.SpeedFromPartNumber("F5-6000J3038F16G"), "part number speed");
            T.Eq(5200, MemoryParsing.SpeedFromPartNumber("CMK32GX5M2B5200C40"), "Corsair part number encodes 5200");
            T.Eq(0, MemoryParsing.SpeedFromPartNumber("AB123456CD"), "speeds inside longer digit runs are ignored");
        });

        T.Section("priors (spec section 3)");
        T.Run("reference PC: Vulkan w4 m6; DX11 w2 m3, job batching off; DX12 mode 3; no sync key on any API", () =>
        {
            var p = Ryzen7600X();
            var vk = PriorRules.For(GraphicsApi.Vulkan, p).Config;
            T.Eq("vulkan w4 m6", vk.ShortName, "vulkan prior");
            var dx = PriorRules.For(GraphicsApi.DX11, p).Config;
            T.Eq("dx11 w2 m3 nobatch", dx.ShortName, "dx11 prior: late-update sync was never faster on users' PCs (1.6)");
            T.True(new[] { GraphicsApi.Vulkan, GraphicsApi.DX11, GraphicsApi.DX12 }.All(a => PriorRules.For(a, p).Config.JobsSync == null), "Unity's default sync");
            T.Eq("dx12 w4 m3", PriorRules.For(GraphicsApi.DX12, p).Config.ShortName, "dx12 prior: mode 3 also with DDR5-6000");
            T.Eq(2, vk.BackgroundWorkers, "bg");
            T.Eq(500000L, vk.SpinTimeNs, "spin");
        });

        T.Run("DDR5-4800 -> mode 3 and a strong EXPO warning", () =>
        {
            var p = Ryzen7600X(4800);
            T.Eq(3, PriorRules.For(GraphicsApi.Vulkan, p).Config.ThreadingMode, "mode 3 at 4800");
            T.True(PriorRules.ProfileWarnings(p).Any(w => w.Contains("EXPO")), "EXPO warning");
        });

        T.Run("13600K: Vulkan w4 (P-cores - 2), DX11 w2", () =>
        {
            var cores = Enumerable.Repeat((2, (byte)1), 6).Concat(Enumerable.Repeat((1, (byte)0), 8)).ToArray();
            var p = Ryzen7600X();
            p.Cpu = Cpu("13th Gen Intel(R) Core(TM) i5-13600K", CpuVendor.Intel, cores, new[] { (0, 14, 24) });
            T.Eq(4, PriorRules.For(GraphicsApi.Vulkan, p).Config.Workers, "vulkan");
            T.Eq(2, PriorRules.For(GraphicsApi.DX11, p).Config.Workers, "dx11");
        });

        T.Run("7950X: per-CCD sizing (w6 Vulkan, w3 DX11) and affinity warning", () =>
        {
            var p = Ryzen7600X();
            p.Cpu = Cpu("AMD Ryzen 9 7950X 16-Core Processor", CpuVendor.Amd, Enumerable.Repeat((2, (byte)0), 16).ToArray(), new[] { (0, 8, 32), (8, 8, 32) });
            T.Eq(6, PriorRules.For(GraphicsApi.Vulkan, p).Config.Workers, "vulkan");
            T.Eq(3, PriorRules.For(GraphicsApi.DX11, p).Config.Workers, "dx11 round(8/3)");
            T.True(PriorRules.ProfileWarnings(p).Any(w => w.Contains("affinity", StringComparison.OrdinalIgnoreCase) || w.Contains("Pinning")), "warning");
            T.Eq(15, PriorRules.MaxWorkers(p), "max workers within one CCD (16 threads - 1)");
        });

        T.Run("small CPUs never go below 2 workers", () =>
        {
            var p = Ryzen7600X();
            p.Cpu = Cpu("Quad", CpuVendor.Intel, Enumerable.Repeat((1, (byte)0), 4).ToArray(), new[] { (0, 4, 8) });
            T.Eq(2, PriorRules.For(GraphicsApi.Vulkan, p).Config.Workers, "vulkan min");
            T.Eq(2, PriorRules.For(GraphicsApi.DX11, p).Config.Workers, "dx11 min");
        });
    }
}
