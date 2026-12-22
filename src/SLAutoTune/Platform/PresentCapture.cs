using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SLAutoTune.Platform;

/// <summary>
/// Real-time ETW capture of present calls (needs admin).
/// Primary source: Microsoft-Windows-DXGI Present_Start (42) / Present_Stop (43). Present_Stop carries no
/// swap-chain field, so starts and stops are matched per thread; only the outermost present on a thread counts
/// (Vulkan on NVIDIA presents through a layered DXGI swap chain inside the game process).
/// Fallback (enabled when no DXGI present arrives): the Microsoft-Windows-DxgKrnl events a present raises in the
/// presenting process (event ids as in Intel's PresentMon): PresentHistoryDetailed_Start (215), PresentHistory_Start
/// (171), Present_Info (184), and the flip, multiplane-overlay flip and blit a present turns into (168, 252, 166). Until
/// 1.7 only the first three: a Vulkan driver that presents without DXGI and through a multiplane-overlay flip raised
/// none of them (Intel Arc B580, 1.6: "no frames captured", where 1.4 had measured it through DXGI).
/// Timestamps are raw QPC ticks (same clock as Stopwatch.GetTimestamp()).
/// </summary>
public sealed unsafe class PresentCapture : IDisposable
{
    private static readonly Guid DxgiProvider = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid DxgKrnlProvider = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    private const ushort DxgiPresentStart = 42;
    private const ushort DxgiPresentStop = 43;
    private const ushort KrnlPresentHistoryStart = 171;
    private const ushort KrnlPresentInfo = 184;
    private const ushort KrnlPresentHistoryDetailedStart = 215;
    private const ushort KrnlBlitInfo = 166;
    private const ushort KrnlFlipInfo = 168;
    private const ushort KrnlFlipMultiPlaneOverlayInfo = 252;

    /// <summary>The DxgKrnl events the fallback records, in the order <see cref="GetPresents"/> prefers them (one per present each).</summary>
    private static readonly ushort[] KrnlEvents =
        { KrnlPresentHistoryDetailedStart, KrnlPresentHistoryStart, KrnlPresentInfo, KrnlFlipMultiPlaneOverlayInfo, KrnlFlipInfo, KrnlBlitInfo };

    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const byte TRACE_LEVEL_VERBOSE = 5;
    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_RAW_TIMESTAMP = 0x00001000;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint EVENT_FILTER_TYPE_EVENT_ID = 0x80000200;
    private const int ERROR_ALREADY_EXISTS = 183;
    private const ulong INVALID_PROCESSTRACE_HANDLE = ulong.MaxValue;
    private const int PropertiesSize = 120;
    private const int NameChars = 1024;

    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EventTraceLogfileW
    {
        [FieldOffset(0)] public IntPtr LogFileName;
        [FieldOffset(8)] public IntPtr LoggerName;
        [FieldOffset(28)] public uint ProcessTraceMode;
        [FieldOffset(424)] public IntPtr EventRecordCallback;
        [FieldOffset(440)] public IntPtr Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int StartTraceW(out ulong traceHandle, string instanceName, byte* properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int ControlTraceW(ulong traceHandle, string? instanceName, byte* properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern int EnableTraceEx2(ulong traceHandle, Guid* providerId, uint controlCode, byte level,
        ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, byte* enableParameters);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern ulong OpenTraceW(EventTraceLogfileW* logfile);

    [DllImport("advapi32.dll")]
    private static extern int ProcessTrace(ulong* handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern int CloseTrace(ulong traceHandle);

    private static PresentCapture? s_active;

    private readonly string _sessionName;
    private ulong _session;
    private ulong _consumer = INVALID_PROCESSTRACE_HANDLE;
    private Thread? _thread;
    private IntPtr _loggerNamePtr;
    private volatile int _targetPid;
    private readonly HashSet<int> _pids = new();
    private readonly object _pidLock = new();
    private bool _fallbackEnabled;

    // Written only by the ETW thread.
    private readonly Dictionary<int, (int Depth, long Start)> _openPresents = new();
    private readonly List<(int Pid, long Qpc)> _dxgi = new(65536);
    private readonly List<(int Pid, long Qpc, ushort Id)> _krnl = new(65536);
    private long _dxgiTargetCount;
    private long _dxgiLastQpc;
    private long _eventsSeen;
    /// <summary>Present events of other programs (DXGI or DxgKrnl): proof that Windows delivers events at all.</summary>
    private long _otherPresents;

    public PresentCapture(string sessionName = "SLAutoTune-Present")
    {
        _sessionName = sessionName;
    }

    public long DxgiPresentsForTarget => Interlocked.Read(ref _dxgiTargetCount);

    /// <summary>DxgKrnl events of the target processes so far, per event id (index into <see cref="KrnlEvents"/>).</summary>
    private readonly long[] _krnlCounts = new long[6];
    private readonly long[] _krnlLastQpc = new long[6];

    /// <summary>
    /// Presents of the target processes so far, counted as <see cref="GetPresents"/> would take them (DXGI, else the
    /// first DxgKrnl event kind that arrived): for a live frame rate while recording.
    /// </summary>
    public long PresentsSoFar
    {
        get
        {
            long d = Interlocked.Read(ref _dxgiTargetCount);
            if (d > 0) return d;
            for (int i = 0; i < _krnlCounts.Length; i++)
            {
                long k = Interlocked.Read(ref _krnlCounts[i]);
                if (k > 0) return k;
            }
            return 0;
        }
    }

    /// <summary>
    /// <see cref="PresentsSoFar"/> and when the last of them was, in seconds of the clock the frames are timed with: what a
    /// live frame rate needs (<see cref="Core.Metrics.LiveRate"/>).
    /// </summary>
    public (long Count, double LastSec) LiveFrames
    {
        get
        {
            long d = Interlocked.Read(ref _dxgiTargetCount);
            if (d > 0) return (d, Interlocked.Read(ref _dxgiLastQpc) / (double)System.Diagnostics.Stopwatch.Frequency);
            for (int i = 0; i < _krnlCounts.Length; i++)
            {
                long k = Interlocked.Read(ref _krnlCounts[i]);
                if (k > 0) return (k, Interlocked.Read(ref _krnlLastQpc[i]) / (double)System.Diagnostics.Stopwatch.Frequency);
            }
            return (0, 0);
        }
    }

    public long EventsSeen => Interlocked.Read(ref _eventsSeen);
    /// <summary>Present events Windows delivered for programs other than the game.</summary>
    public long OtherPresents => Interlocked.Read(ref _otherPresents);

    /// <summary>
    /// Why no frames were read, for the failure message: whether Windows delivered present events of other programs (the
    /// capture works, the game presents some other way) or none at all.
    /// </summary>
    public string NoFramesWhy()
    {
        if (LastError != null) return $"the frame capture failed: {LastError}";
        long other = OtherPresents;
        return other > 0
            ? $"Windows reported {other} frames of other programs but none of the game"
            : "Windows reported no frames of any program (its event tracing delivered " + EventsSeen + " events)";
    }
    public bool FallbackEnabled => _fallbackEnabled;
    public string? LastError { get; private set; }

    /// <summary>Sets (or adds) the game process id to record.</summary>
    public void AddTargetPid(int pid)
    {
        lock (_pidLock) _pids.Add(pid);
        _targetPid = pid;
    }

    private bool IsTarget(int pid)
    {
        if (pid == _targetPid) return true;
        lock (_pidLock) return _pids.Contains(pid);
    }

    public void Start()
    {
        if (s_active != null) throw new InvalidOperationException("Another present capture is running.");
        StopByName(_sessionName);

        int bufLen = PropertiesSize + NameChars * 2 * 2;
        byte* props = (byte*)NativeMemory.AllocZeroed((nuint)bufLen);
        try
        {
            FillProperties(props, bufLen);
            int rc = StartTraceW(out _session, _sessionName, props);
            if (rc == ERROR_ALREADY_EXISTS)
            {
                StopByName(_sessionName);
                FillProperties(props, bufLen);
                rc = StartTraceW(out _session, _sessionName, props);
            }
            if (rc != 0) throw new InvalidOperationException($"StartTrace failed ({rc}). Run as administrator.");
        }
        finally
        {
            NativeMemory.Free(props);
        }

        int er = Enable(DxgiProvider, new[] { DxgiPresentStart, DxgiPresentStop });
        if (er != 0)
        {
            Stop();
            throw new InvalidOperationException($"Enabling Microsoft-Windows-DXGI failed ({er}).");
        }

        s_active = this;
        _loggerNamePtr = Marshal.StringToHGlobalUni(_sessionName);
        var logfile = new EventTraceLogfileW
        {
            LoggerName = _loggerNamePtr,
            ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD | PROCESS_TRACE_MODE_RAW_TIMESTAMP,
            EventRecordCallback = (IntPtr)(delegate* unmanaged<byte*, void>)&OnEvent,
        };
        _consumer = OpenTraceW(&logfile);
        if (_consumer == INVALID_PROCESSTRACE_HANDLE)
        {
            int err = Marshal.GetLastPInvokeError();
            Stop();
            throw new InvalidOperationException($"OpenTrace failed ({err}).");
        }
        _thread = new Thread(() =>
        {
            ulong h = _consumer;
            int rc = ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero);
            if (rc != 0 && rc != 1223) LastError = $"ProcessTrace returned {rc}";
        })
        { IsBackground = true, Name = "ETW present consumer", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Adds the DxgKrnl present events (used when DXGI delivered nothing for the game).</summary>
    public bool EnableKernelFallback()
    {
        if (_fallbackEnabled || _session == 0) return _fallbackEnabled;
        int rc = Enable(DxgKrnlProvider, KrnlEvents);
        _fallbackEnabled = rc == 0;
        if (rc != 0) LastError = $"Enabling Microsoft-Windows-DxgKrnl failed ({rc})";
        return _fallbackEnabled;
    }

    private void FillProperties(byte* p, int bufLen)
    {
        new Span<byte>(p, bufLen).Clear();
        *(uint*)(p + 0) = (uint)bufLen;              // Wnode.BufferSize
        *(uint*)(p + 40) = 1;                        // Wnode.ClientContext = QPC
        *(uint*)(p + 44) = WNODE_FLAG_TRACED_GUID;   // Wnode.Flags
        *(uint*)(p + 48) = 64;                       // BufferSize (KB)
        *(uint*)(p + 52) = 16;                       // MinimumBuffers
        *(uint*)(p + 56) = 64;                       // MaximumBuffers
        *(uint*)(p + 64) = EVENT_TRACE_REAL_TIME_MODE;
        *(uint*)(p + 68) = 1;                        // FlushTimer (s)
        *(uint*)(p + 116) = PropertiesSize;          // LoggerNameOffset
    }

    private int Enable(Guid provider, ushort[] ids)
    {
        // ENABLE_TRACE_PARAMETERS v2 with an EVENT_ID filter, so only the events we need are delivered.
        int filterLen = 4 + ids.Length * 2;
        byte* filter = stackalloc byte[filterLen];
        filter[0] = 1; // FilterIn
        filter[1] = 0;
        *(ushort*)(filter + 2) = (ushort)ids.Length;
        for (int i = 0; i < ids.Length; i++) *(ushort*)(filter + 4 + i * 2) = ids[i];

        byte* desc = stackalloc byte[16];
        *(ulong*)desc = (ulong)filter;
        *(uint*)(desc + 8) = (uint)filterLen;
        *(uint*)(desc + 12) = EVENT_FILTER_TYPE_EVENT_ID;

        byte* parms = stackalloc byte[48];
        new Span<byte>(parms, 48).Clear();
        *(uint*)(parms + 0) = 2; // ENABLE_TRACE_PARAMETERS_VERSION_2
        *(ulong*)(parms + 32) = (ulong)desc;
        *(uint*)(parms + 40) = 1;

        Guid g = provider;
        int rc = EnableTraceEx2(_session, &g, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_VERBOSE, ulong.MaxValue, 0, 0, parms);
        if (rc != 0)
        {
            // Older systems: no event-ID filter support. Enable unfiltered (we filter in the callback).
            rc = EnableTraceEx2(_session, &g, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_VERBOSE, ulong.MaxValue, 0, 0, null);
        }
        return rc;
    }

    [UnmanagedCallersOnly]
    private static void OnEvent(byte* rec)
    {
        var self = s_active;
        if (self == null) return;
        try
        {
            self.Handle(rec);
        }
        catch
        {
            // Never let an exception cross into ETW.
        }
    }

    private void Handle(byte* rec)
    {
        Interlocked.Increment(ref _eventsSeen);
        int tid = *(int*)(rec + 8);
        int pid = *(int*)(rec + 12);
        long ts = *(long*)(rec + 16);
        Guid provider = *(Guid*)(rec + 24);
        ushort id = *(ushort*)(rec + 40);
        if (!IsTarget(pid))
        {
            if ((provider == DxgiProvider && id == DxgiPresentStart) || (provider == DxgKrnlProvider && Array.IndexOf(KrnlEvents, id) >= 0))
                Interlocked.Increment(ref _otherPresents);
            return;
        }

        if (provider == DxgiProvider)
        {
            if (id == DxgiPresentStart)
            {
                if (_openPresents.TryGetValue(tid, out var open))
                    _openPresents[tid] = (open.Depth + 1, open.Start);
                else
                    _openPresents[tid] = (1, ts);
            }
            else if (id == DxgiPresentStop)
            {
                if (_openPresents.TryGetValue(tid, out var open))
                {
                    if (open.Depth <= 1)
                    {
                        _openPresents.Remove(tid);
                        _dxgi.Add((pid, open.Start));
                        Interlocked.Exchange(ref _dxgiLastQpc, open.Start);
                        Interlocked.Increment(ref _dxgiTargetCount);
                    }
                    else
                    {
                        _openPresents[tid] = (open.Depth - 1, open.Start);
                    }
                }
            }
        }
        else if (provider == DxgKrnlProvider)
        {
            int k = Array.IndexOf(KrnlEvents, id);
            if (k >= 0)
            {
                _krnl.Add((pid, ts, id));
                Interlocked.Exchange(ref _krnlLastQpc[k], ts);
                Interlocked.Increment(ref _krnlCounts[k]);
            }
        }
    }

    public void Stop()
    {
        if (_session != 0)
        {
            int bufLen = PropertiesSize + NameChars * 2 * 2;
            byte* props = (byte*)NativeMemory.AllocZeroed((nuint)bufLen);
            try
            {
                *(uint*)props = (uint)bufLen;
                *(uint*)(props + 116) = PropertiesSize;
                ControlTraceW(_session, null, props, EVENT_TRACE_CONTROL_STOP);
            }
            finally
            {
                NativeMemory.Free(props);
            }
            _session = 0;
        }
        if (_thread != null)
        {
            _thread.Join(TimeSpan.FromSeconds(10));
            _thread = null;
        }
        if (_consumer != INVALID_PROCESSTRACE_HANDLE)
        {
            CloseTrace(_consumer);
            _consumer = INVALID_PROCESSTRACE_HANDLE;
        }
        if (_loggerNamePtr != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_loggerNamePtr);
            _loggerNamePtr = IntPtr.Zero;
        }
        if (ReferenceEquals(s_active, this)) s_active = null;
    }

    /// <summary>Stops a leftover session with this name (e.g. after a crash).</summary>
    public static void StopByName(string name)
    {
        int bufLen = PropertiesSize + NameChars * 2 * 2;
        byte* props = (byte*)NativeMemory.AllocZeroed((nuint)bufLen);
        try
        {
            *(uint*)props = (uint)bufLen;
            *(uint*)(props + 116) = PropertiesSize;
            ControlTraceW(0, name, props, EVENT_TRACE_CONTROL_STOP);
        }
        finally
        {
            NativeMemory.Free(props);
        }
    }

    /// <summary>
    /// Present timestamps (seconds on the QPC clock) for the target processes, after <see cref="Stop"/>.
    /// Uses DXGI if it delivered presents, otherwise the best DxgKrnl event kind.
    /// </summary>
    public (List<double> Seconds, string Source) GetPresents()
    {
        double f = System.Diagnostics.Stopwatch.Frequency;
        HashSet<int> pids;
        lock (_pidLock) pids = new HashSet<int>(_pids);
        var dx = _dxgi.Where(e => pids.Contains(e.Pid)).Select(e => e.Qpc).OrderBy(q => q).ToList();
        if (dx.Count > 0)
            return (dx.Select(q => q / f).ToList(), "DXGI Present_Start/Stop");
        foreach (var id in KrnlEvents)
        {
            var k = _krnl.Where(e => e.Id == id && pids.Contains(e.Pid)).Select(e => e.Qpc).OrderBy(q => q).ToList();
            if (k.Count > 0)
                return (k.Select(q => q / f).ToList(), $"DxgKrnl event {id} (fallback)");
        }
        return (new List<double>(), "none");
    }

    public void Dispose() => Stop();
}
