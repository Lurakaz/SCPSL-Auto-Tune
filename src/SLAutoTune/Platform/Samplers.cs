using System.Diagnostics;
using System.Runtime.InteropServices;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Platform;

/// <summary>
/// GPU utilization of one process over a window, from the "GPU Engine" performance counters: the busiest of its
/// graphics engines (3D, and the "Graphics_1"-style engines DirectX 12 and Vulkan work lands on with hardware-accelerated
/// GPU scheduling on recent NVIDIA GPUs, where the 3D engine then reads 0%) and compute engines, as Task Manager does.
/// Two collections (start, end): PDH then reports the average over the interval, with almost no overhead.
/// </summary>
public sealed unsafe class GpuBusySampler : IDisposable
{
    private IntPtr _query;
    private IntPtr _counter;
    private readonly int _pid;

    public GpuBusySampler(int pid)
    {
        _pid = pid;
        try
        {
            if (Native.PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
            if (Native.PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _counter) != 0)
            {
                Native.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }
        }
        catch (DllNotFoundException)
        {
            _query = IntPtr.Zero;
        }
    }

    public void Begin()
    {
        if (_query != IntPtr.Zero) Native.PdhCollectQueryData(_query);
    }

    /// <summary>Second collection; returns the game's busiest graphics or compute engine's busy % since <see cref="Begin"/>, or null.</summary>
    public double? End()
    {
        if (_query == IntPtr.Zero) return null;
        if (Native.PdhCollectQueryData(_query) != 0) return null;
        uint size = 0, count = 0;
        uint rc = Native.PdhGetFormattedCounterArrayW(_counter, Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100, ref size, ref count, null);
        if (rc != Native.PDH_MORE_DATA || size == 0) return null;
        byte* buf = (byte*)NativeMemory.Alloc(size);
        try
        {
            rc = Native.PdhGetFormattedCounterArrayW(_counter, Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100, ref size, ref count, buf);
            if (rc != 0) return null;
            var items = new List<(string Name, double Value)>();
            // PDH_FMT_COUNTERVALUE_ITEM_W: { LPWSTR szName; { DWORD CStatus; (pad); double doubleValue } } = 24 bytes
            for (uint i = 0; i < count; i++)
            {
                byte* item = buf + i * 24;
                var name = Marshal.PtrToStringUni(*(IntPtr*)item) ?? "";
                uint status = *(uint*)(item + 8);
                double value = *(double*)(item + 16);
                if (status > 1) continue; // PDH_CSTATUS_VALID_DATA (0) / NEW_DATA (1)
                items.Add((name, value));
            }
            return GpuEngines.BusyPct(items, _pid);
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            Native.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }
}

/// <summary>
/// The CPU's average effective clock over a window while it worked: for each logical processor, Windows' "% Processor
/// Performance" (the share of the base clock it ran at while busy, from the CPU's own counters), weighted by its busy
/// time ("% Processor Time"), times "Processor Frequency" (the base clock). The weighting keeps idle cores, which report
/// low clocks, from making the figure follow the load (as Task Manager's Speed does): a clock that falls from run to run
/// of the same settings is then a CPU that boosts less, when it is hot or at its power limit.
/// </summary>
public sealed unsafe class CpuClockSampler : IDisposable
{
    private IntPtr _query;
    private IntPtr _performance;
    private IntPtr _busy;
    private IntPtr _frequency;

    public CpuClockSampler()
    {
        try
        {
            if (Native.PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) { _query = IntPtr.Zero; return; }
            if (Native.PdhAddEnglishCounterW(_query, @"\Processor Information(*)\% Processor Performance", IntPtr.Zero, out _performance) != 0 ||
                Native.PdhAddEnglishCounterW(_query, @"\Processor Information(*)\% Processor Time", IntPtr.Zero, out _busy) != 0 ||
                Native.PdhAddEnglishCounterW(_query, @"\Processor Information(_Total)\Processor Frequency", IntPtr.Zero, out _frequency) != 0)
            {
                Native.PdhCloseQuery(_query);
                _query = IntPtr.Zero;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _query = IntPtr.Zero;
        }
    }

    public void Begin()
    {
        if (_query != IntPtr.Zero) Native.PdhCollectQueryData(_query);
    }

    /// <summary>The average effective clock in MHz since <see cref="Begin"/>, or null when Windows does not report it.</summary>
    public double? End()
    {
        if (_query == IntPtr.Zero || Native.PdhCollectQueryData(_query) != 0) return null;
        try
        {
            if (Native.PdhGetFormattedCounterValue(_frequency, Native.PDH_FMT_DOUBLE, out _, out var freq) != 0 || freq.CStatus > 1) return null;
            var perf = Values(_performance);
            var busy = Values(_busy);
            if (perf == null || busy == null) return null;
            if (CpuClock.BusyWeighted(perf, busy) is not double pct) return null;
            double mhz = freq.DoubleValue * pct / 100.0;
            return mhz is > 100 and < 20000 ? mhz : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>A wildcard counter's values by instance ("0,3", "0,_Total", "_Total"), or null.</summary>
    private static Dictionary<string, double>? Values(IntPtr counter)
    {
        uint size = 0, count = 0;
        const uint format = Native.PDH_FMT_DOUBLE | Native.PDH_FMT_NOCAP100;
        if (Native.PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, null) != Native.PDH_MORE_DATA || size == 0) return null;
        byte* buf = (byte*)NativeMemory.Alloc(size);
        try
        {
            if (Native.PdhGetFormattedCounterArrayW(counter, format, ref size, ref count, buf) != 0) return null;
            var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            // PDH_FMT_COUNTERVALUE_ITEM_W: { LPWSTR szName; { DWORD CStatus; (pad); double doubleValue } } = 24 bytes
            for (uint i = 0; i < count; i++)
            {
                byte* item = buf + i * 24;
                string name = Marshal.PtrToStringUni(*(IntPtr*)item) ?? "";
                if (*(uint*)(item + 8) > 1) continue;
                d[name] = *(double*)(item + 16);
            }
            return d;
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero)
        {
            Native.PdhCloseQuery(_query);
            _query = IntPtr.Zero;
        }
    }
}

/// <summary>
/// CPU time from CPU cycles. Windows' usual CPU times (GetProcessTimes, GetThreadTimes, GetSystemTimes) are sampled at
/// its clock tick, and on some PCs that undercounts badly: on one laptop (Ryzen 7 7840HS) they put the game at 0.1 CPU
/// cores and its main thread at 3% busy while it rendered 85 FPS, about 25 times too little, and every run of its tune
/// said so. The cycle counts Windows keeps per thread (QueryThreadCycleTime, QueryProcessCycleTime and the process list)
/// are exact: they count the CPU's time-stamp counter, which runs at one fixed rate, while the thread runs. That rate is
/// measured once (<see cref="Hz"/>), by spinning this thread and comparing its cycles with the clock.
/// </summary>
public static class CycleClock
{
    [DllImport("kernel32.dll")]
    private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    [DllImport("kernel32.dll")]
    private static extern bool QueryProcessCycleTime(IntPtr process, out ulong cycles);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

    private const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;

    private static readonly Lazy<double?> _hz = new(Measure);

    /// <summary>Cycles per second of the counter the cycle times use, or null when Windows does not keep them (Wine).</summary>
    public static double? Hz => _hz.Value;

    /// <summary>
    /// Spins this thread three times for 40 ms and takes the highest cycles per second (a spin that Windows interrupted
    /// counts fewer cycles, never more). Sane only between 0.5 and 10 GHz.
    /// </summary>
    private static double? Measure()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return null;
            double best = 0;
            var me = GetCurrentThread();
            for (int i = 0; i < 3; i++)
            {
                if (!QueryThreadCycleTime(me, out ulong c0)) return null;
                long t0 = Stopwatch.GetTimestamp();
                while (Stopwatch.GetElapsedTime(t0).TotalMilliseconds < 40) { }
                if (!QueryThreadCycleTime(me, out ulong c1)) return null;
                double sec = Stopwatch.GetElapsedTime(t0).TotalSeconds;
                if (sec > 0 && c1 > c0) best = Math.Max(best, (c1 - c0) / sec);
            }
            return best is > 5e8 and < 1e10 ? best : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>A process's cycles so far, or null.</summary>
    public static ulong? Process(int pid)
    {
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try { return QueryProcessCycleTime(h, out ulong c) ? c : null; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>A thread's cycles so far, or null.</summary>
    public static ulong? Thread(int tid)
    {
        if (tid == 0) return null;
        IntPtr h = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, false, (uint)tid);
        if (h == IntPtr.Zero) return null;
        try { return QueryThreadCycleTime(h, out ulong c) ? c : null; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>
    /// The CPU time (seconds) between two cycle counts, or null without a measured rate or with counts that went backwards.
    /// </summary>
    public static double? Seconds(ulong? before, ulong? after)
        => Hz is double hz && before is ulong a && after is ulong b && b >= a ? (b - a) / hz : null;
}

/// <summary>
/// CPU time of the game and of its main thread between two snapshots: from CPU cycles (<see cref="CycleClock"/>) where
/// Windows keeps them, else from Windows' CPU times.
/// </summary>
public sealed class ThreadCpuSampler
{
    private readonly int _pid;
    private Dictionary<int, TimeSpan> _start = new();
    private long _startTicks;
    private TimeSpan _startTotal;
    private ulong? _startCycles, _startMainCycles;
    private int _mainThreadId;

    public ThreadCpuSampler(int pid) => _pid = pid;

    private Dictionary<int, TimeSpan> Snapshot(out TimeSpan total)
    {
        var d = new Dictionary<int, TimeSpan>();
        total = TimeSpan.Zero;
        try
        {
            using var p = Process.GetProcessById(_pid);
            total = p.TotalProcessorTime;
            foreach (ProcessThread t in p.Threads)
            {
                try { d[t.Id] = t.TotalProcessorTime; }
                catch { /* thread exited */ }
                finally { t.Dispose(); }
            }
        }
        catch
        {
            // process gone
        }
        return d;
    }

    public void Begin(int mainThreadId)
    {
        _mainThreadId = mainThreadId;
        _start = Snapshot(out _startTotal);
        _startCycles = CycleClock.Process(_pid);
        _startMainCycles = CycleClock.Thread(mainThreadId);
        _startTicks = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// <see cref="FromCycles"/>: the figures come from CPU cycles; false when they come from Windows' CPU times (no cycle
    /// rate, or cycle figures that make no sense).
    /// </summary>
    public sealed record Result(double? MainThreadPct, double ProcessCores, List<(int Tid, double Pct)> TopThreads, bool FromCycles = false);

    public Result End()
    {
        double wall = Stopwatch.GetElapsedTime(_startTicks).TotalSeconds;
        var endCycles = CycleClock.Process(_pid);
        var endMainCycles = CycleClock.Thread(_mainThreadId);
        var end = Snapshot(out var endTotal);
        if (wall <= 0) return new Result(null, 0, new());
        var per = new List<(int, double)>();
        foreach (var (tid, t1) in end)
        {
            if (!_start.TryGetValue(tid, out var t0)) t0 = TimeSpan.Zero;
            per.Add((tid, (t1 - t0).TotalSeconds / wall * 100.0));
        }
        per.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        double? main = _mainThreadId != 0 && per.Any(x => x.Item1 == _mainThreadId) ? per.First(x => x.Item1 == _mainThreadId).Item2 : null;
        double cores = (endTotal - _startTotal).TotalSeconds / wall;
        var top = per.Take(8).ToList();
        // Cycles where they make sense: no more than every logical processor for the process, one for a thread.
        if (CycleClock.Seconds(_startCycles, endCycles) is double procSec && procSec / wall <= Environment.ProcessorCount + 0.5)
        {
            double? mainCycles = CycleClock.Seconds(_startMainCycles, endMainCycles) is double ms && ms / wall <= 1.05
                ? Math.Min(100.0, ms / wall * 100.0) : null;
            return new Result(mainCycles ?? main, procSec / wall, top, FromCycles: true);
        }
        return new Result(main, cores, top);
    }
}

/// <summary>
/// Samples every 100 ms whether the game window is in the foreground, and which program had the front when it was not.
/// </summary>
public sealed class FocusSampler : IDisposable
{
    private readonly Func<int> _pid;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;
    private int _samples, _focused;
    private volatile bool _recording;
    private readonly List<(double Sec, bool Focused)> _timeline = new();
    private readonly object _lock = new();
    /// <summary>The process that had the front the first time the game did not (0: none yet, or no window in front).</summary>
    private int _otherPid;

    public FocusSampler(Func<int> pid)
    {
        _pid = pid;
        _task = Task.Run(LoopAsync);
    }

    public bool LastFocused { get; private set; }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            bool focused = false;
            uint other = 0;
            try
            {
                var fg = Native.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    Native.GetWindowThreadProcessId(fg, out uint p);
                    focused = p == (uint)_pid();
                    if (!focused) other = p;
                }
            }
            catch { }
            LastFocused = focused;
            if (_recording)
            {
                lock (_lock)
                {
                    _samples++;
                    if (focused) _focused++;
                    else if (_otherPid == 0 && other != 0) _otherPid = (int)other;
                    _timeline.Add((Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, focused));
                }
            }
            try { await Task.Delay(100, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    public void Begin()
    {
        lock (_lock) { _samples = 0; _focused = 0; _otherPid = 0; _timeline.Clear(); }
        _recording = true;
    }

    public double End()
    {
        _recording = false;
        lock (_lock) return _samples == 0 ? 0 : 100.0 * _focused / _samples;
    }

    /// <summary>Seconds the game window was not in front since <see cref="Begin"/> (from the 100 ms samples).</summary>
    public double UnfocusedSec
    {
        get
        {
            lock (_lock)
            {
                if (_timeline.Count < 2) return 0.1 * (_samples - _focused);
                // Each sample stands for the time to the next one (about 100 ms; longer when the PC is busy).
                double sec = 0;
                for (int i = 0; i + 1 < _timeline.Count; i++)
                    if (!_timeline[i].Focused) sec += Math.Min(1.0, _timeline[i + 1].Sec - _timeline[i].Sec);
                if (!_timeline[^1].Focused) sec += 0.1;
                return sec;
            }
        }
    }

    /// <summary>The name of the program that had the front when the game first lost it ("Discord"), or null.</summary>
    public string? LostTo()
    {
        int pid;
        lock (_lock) pid = _otherPid;
        if (pid == 0) return null;
        try
        {
            using var p = Process.GetProcessById(pid);
            string name = p.ProcessName;
            return name.Length == 0 ? null : name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>(QPC seconds, focused) samples recorded since Begin.</summary>
    public List<(double Sec, bool Focused)> Timeline()
    {
        lock (_lock) return new List<(double, bool)>(_timeline);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _task.Wait(500); } catch { }
    }
}
