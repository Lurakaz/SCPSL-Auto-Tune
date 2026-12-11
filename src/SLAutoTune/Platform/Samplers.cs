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

/// <summary>Per-thread CPU time of the game between two snapshots.</summary>
public sealed class ThreadCpuSampler
{
    private readonly int _pid;
    private Dictionary<int, TimeSpan> _start = new();
    private long _startTicks;
    private TimeSpan _startTotal;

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

    public void Begin()
    {
        _start = Snapshot(out _startTotal);
        _startTicks = Stopwatch.GetTimestamp();
    }

    public sealed record Result(double? MainThreadPct, double ProcessCores, List<(int Tid, double Pct)> TopThreads);

    public Result End(int mainThreadId)
    {
        var end = Snapshot(out var endTotal);
        double wall = Stopwatch.GetElapsedTime(_startTicks).TotalSeconds;
        if (wall <= 0) return new Result(null, 0, new());
        var per = new List<(int, double)>();
        foreach (var (tid, t1) in end)
        {
            if (!_start.TryGetValue(tid, out var t0)) t0 = TimeSpan.Zero;
            per.Add((tid, (t1 - t0).TotalSeconds / wall * 100.0));
        }
        per.Sort((a, b) => b.Item2.CompareTo(a.Item2));
        double? main = mainThreadId != 0 && per.Any(x => x.Item1 == mainThreadId) ? per.First(x => x.Item1 == mainThreadId).Item2 : null;
        double cores = (endTotal - _startTotal).TotalSeconds / wall;
        return new Result(main, cores, per.Take(8).ToList());
    }
}

/// <summary>Samples every 100 ms whether the game window is in the foreground.</summary>
public sealed class FocusSampler : IDisposable
{
    private readonly Func<int> _pid;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;
    private int _samples, _focused;
    private volatile bool _recording;
    private readonly List<(double Sec, bool Focused)> _timeline = new();
    private readonly object _lock = new();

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
            try
            {
                var fg = Native.GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    Native.GetWindowThreadProcessId(fg, out uint p);
                    focused = p == (uint)_pid();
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
                    _timeline.Add((Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency, focused));
                }
            }
            try { await Task.Delay(100, _cts.Token); } catch (OperationCanceledException) { break; }
        }
    }

    public void Begin()
    {
        lock (_lock) { _samples = 0; _focused = 0; _timeline.Clear(); }
        _recording = true;
    }

    public double End()
    {
        _recording = false;
        lock (_lock) return _samples == 0 ? 0 : 100.0 * _focused / _samples;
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
