using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SLAutoTune.Platform;

/// <summary>
/// How much CPU other programs use: the whole PC's busy time (GetSystemTimes, all logical processors, drivers included)
/// minus the processes that belong to the benchmark. Per-process times come from one NtQuerySystemInformation call,
/// which also covers protected processes such as the antivirus.
/// </summary>
public static unsafe class BackgroundCpu
{
    /// <summary>One moment: the PC's busy CPU time and every process's CPU time (seconds of CPU).</summary>
    public sealed class Snapshot
    {
        public long Stamp { get; init; }
        public double BusySec { get; init; }
        public Dictionary<int, (string Name, double CpuSec)> Processes { get; init; } = new();
    }

    /// <summary>Other programs' CPU use between two snapshots, in cores, and the programs that used the most.</summary>
    public sealed record Usage(double Cores, double Seconds, IReadOnlyList<(string Name, double Cores)> Top)
    {
        /// <summary>"MsMpEng 1.1, chrome 0.3" (programs above 0.05 cores, at most three).</summary>
        public string TopText => string.Join(", ", Top.Where(t => t.Cores >= 0.05).Take(3)
            .Select(t => t.Name + " " + t.Cores.ToString("0.0", CultureInfo.InvariantCulture)));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    // SYSTEM_PROCESS_INFORMATION on x64.
    private const int OffUserTime = 40, OffKernelTime = 48, OffNameLength = 56, OffNameBuffer = 64, OffPid = 80;

    /// <summary>The PC's state now, or null if Windows does not tell (then nothing is checked).</summary>
    public static Snapshot? Take()
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8) return null;
        try
        {
            if (!GetSystemTimes(out long idle, out long kernel, out long user)) return null;
            var procs = Processes();
            if (procs == null) return null;
            // Kernel time includes idle time; both count every logical processor (100 ns units).
            return new Snapshot { Stamp = Stopwatch.GetTimestamp(), BusySec = (kernel - idle + user) / 1e7, Processes = procs };
        }
        catch (Exception)
        {
            // Best effort: without these numbers nothing is checked, and the run goes on.
            return null;
        }
    }

    private static Dictionary<int, (string, double)>? Processes()
    {
        int size = 1 << 20;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            byte* buf = (byte*)NativeMemory.Alloc((nuint)size);
            try
            {
                int status = Native.NtQuerySystemInformation(SystemProcessInformation, buf, size, out int needed);
                if (status == StatusInfoLengthMismatch)
                {
                    size = Math.Max(size * 2, needed + (1 << 16));
                    continue;
                }
                if (status != 0) return null;
                // Every read stays inside the buffer: a layout surprise gives "unknown", never a crash.
                long filled = size;
                var d = new Dictionary<int, (string, double)>();
                long offset = 0;
                while (offset >= 0 && offset + OffPid + 8 <= filled)
                {
                    byte* p = buf + offset;
                    uint next = *(uint*)p;
                    long cpu = *(long*)(p + OffUserTime) + *(long*)(p + OffKernelTime);
                    ushort nameBytes = *(ushort*)(p + OffNameLength);
                    byte* name = *(byte**)(p + OffNameBuffer);
                    int pid = (int)(long)*(IntPtr*)(p + OffPid);
                    string n;
                    if (name == null || nameBytes == 0) n = pid == 0 ? "Idle" : "System";
                    else if (nameBytes > 1024 || name < buf || name + nameBytes > buf + filled) return null;
                    else n = new string((char*)name, 0, nameBytes / 2);
                    if (cpu < 0) return null;
                    d[pid] = (n, cpu / 1e7);
                    if (next == 0) return d;
                    if (next < OffPid + 8) return null;
                    offset += next;
                }
                return null;
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        }
        return null;
    }

    /// <summary>
    /// Other programs' CPU between <paramref name="a"/> and <paramref name="b"/>: the PC's busy time minus the processes
    /// <paramref name="ours"/> claims (pid, image name such as "SCPSL.exe"). Null if the interval is too short.
    /// </summary>
    public static Usage? Between(Snapshot a, Snapshot b, Func<int, string, bool> ours)
    {
        double wall = (b.Stamp - a.Stamp) / (double)Stopwatch.Frequency;
        if (wall < 0.2) return null;
        double busy = Math.Max(0, b.BusySec - a.BusySec);
        double own = 0;
        var others = new List<(string Name, double Cores)>();
        foreach (var (pid, (name, cpu1)) in b.Processes)
        {
            if (pid == 0 || !a.Processes.TryGetValue(pid, out var before) || before.Name != name) continue;
            double used = Math.Max(0, cpu1 - before.CpuSec);
            if (ours(pid, name)) own += used;
            else if (used > 0) others.Add((Display(name), used / wall));
        }
        var top = others.GroupBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(g => (g.Key, g.Sum(x => x.Cores)))
                        .OrderByDescending(x => x.Item2)
                        .Take(5)
                        .ToList();
        return new Usage(Math.Max(0, busy - own) / wall, wall, top);
    }

    /// <summary>CPU the processes <paramref name="which"/> picks used between the two snapshots, in cores (null if too short).</summary>
    public static double? CoresOf(Snapshot a, Snapshot b, Func<int, string, bool> which)
    {
        double wall = (b.Stamp - a.Stamp) / (double)Stopwatch.Frequency;
        if (wall < 0.2) return null;
        double used = 0;
        foreach (var (pid, (name, cpu1)) in b.Processes)
            if (pid != 0 && which(pid, name) && a.Processes.TryGetValue(pid, out var before) && before.Name == name)
                used += Math.Max(0, cpu1 - before.CpuSec);
        return used / wall;
    }

    /// <summary>The local benchmark server: LocalAdmin and every SCPSL.exe except the game client.</summary>
    public static Func<int, string, bool> Server(int clientPid) => (pid, name) =>
        string.Equals(name, "LocalAdmin.exe", StringComparison.OrdinalIgnoreCase) ||
        (pid != clientPid && string.Equals(name, "SCPSL.exe", StringComparison.OrdinalIgnoreCase));

    private static string Display(string image)
        => image.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? image[..^4] : image;

    /// <summary>The benchmark's own processes: this tool, the game and the benchmark server (any SCPSL.exe, LocalAdmin.exe).</summary>
    public static Func<int, string, bool> Benchmark(int toolPid) => (pid, name) =>
        pid == toolPid ||
        string.Equals(name, "SCPSL.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "LocalAdmin.exe", StringComparison.OrdinalIgnoreCase);
}
