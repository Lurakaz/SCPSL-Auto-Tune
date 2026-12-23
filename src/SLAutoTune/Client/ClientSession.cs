using System.ComponentModel;
using System.Diagnostics;
using SLAutoTune.Core.Config;
using SLAutoTune.Game;
using SLAutoTune.Platform;

namespace SLAutoTune.Client;

/// <summary>One launch of the SCP:SL client, connected to the local benchmark server.</summary>
public sealed class ClientSession : IAsyncDisposable
{
    private readonly GameInstall _game;
    private Process? _process;
    private int _pid;
    private DateTime _launchLocal;
    /// <summary>The CPUs the game is kept on (0: every CPU, Windows decides).</summary>
    private ulong _affinity;
    /// <summary>The run sets high priority (<see cref="GamePriority"/>); else Windows' defaults.</summary>
    private bool _high;
    /// <summary>A run at normal priority leaves the game's priority to another program (see <see cref="LeavePriority"/>).</summary>
    private bool _leave;

    /// <summary>
    /// This run at normal priority leaves the game's priority as another program sets it instead of setting Windows'
    /// defaults back: for a session in which a program keeps setting it every few seconds (the runs would otherwise
    /// measure a mix of both, as one tune did, its every run set back about 20 times). <see cref="ApplyPriority"/> then
    /// only reads it. Ignored for runs at high priority.
    /// </summary>
    public bool LeavePriority
    {
        get => _leave;
        set => _leave = value && !_high;
    }

    /// <summary>Clients started by (or after) this launch: never touches a game the user started earlier.</summary>
    private List<GameProcesses.Found> OurClients() =>
        GameProcesses.Clients(_game).Where(c => c.Pid == _pid || c.StartTime >= _launchLocal.AddSeconds(-1)).ToList();

    private ClientSession(GameInstall game) => _game = game;

    public int Pid => _pid;
    public IntPtr Window { get; private set; }
    public int MainThreadId { get; private set; }
    public bool HasExited
    {
        get
        {
            if (_process == null) return true;
            try { return _process.HasExited && !OurClients().Any(); }
            catch { return true; }
        }
    }

    /// <summary>
    /// The exit code of the client this session launched, once it has exited (null while it runs, or when the game
    /// re-launched itself and the code of the newer process cannot be read).
    /// </summary>
    public int? ExitCode
    {
        get
        {
            try { return _process is { HasExited: true } p ? p.ExitCode : null; }
            catch { return null; }
        }
    }

    /// <summary>
    /// Why the game could not be kept on the CPUs it was started with (see <see cref="Start"/>), or null. Set at the
    /// start, and again when the game re-launched itself.
    /// </summary>
    public string? AffinityError { get; private set; }

    /// <summary>
    /// The client this session follows is not the one it started: the game re-launched itself (its CPUs, if any, were
    /// then set only after the new process had started).
    /// </summary>
    public bool Relaunched { get; private set; }

    /// <summary>
    /// What could not be set of high priority the last time <see cref="ApplyPriority"/> ran ("I/O priority: ...");
    /// empty when everything was set, and for runs at normal priority.
    /// </summary>
    public IReadOnlyList<string> PriorityProblems { get; private set; } = Array.Empty<string>();

    /// <summary>The game's priorities now (null when it is not running or they cannot be read).</summary>
    public GamePriority.Snapshot? CurrentPriority
    {
        get
        {
            try
            {
                Refresh();
                return _process is { HasExited: false } p ? ProcessPriority.Read(p.Handle) : null;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Sets the game's priorities for this run: high priority (<see cref="GamePriority"/>), or for a run at normal
    /// priority Windows' defaults where something had changed them (Windows' Image File Execution Options set a
    /// priority when the process starts, Game priority's task or Process Lasso soon after). Windows keeps the GPU
    /// priority only once the game has started its graphics, so this runs again after the game's window appeared and
    /// when the benchmark scene is ready, and whenever <see cref="PriorityDrift"/> finds a change.
    /// </summary>
    /// <returns>
    /// What another program had set, found before setting it ("CPU priority High"): at a run at normal priority what
    /// differed from Windows' defaults, at a run at high priority what had been lowered since the last time. Empty when
    /// nothing was.
    /// </returns>
    public List<string> ApplyPriority()
    {
        var found = new List<string>();
        var p = _process;
        if (p == null) return found;
        try
        {
            if (p.HasExited) return found;
            IntPtr h = p.Handle;
            if (_high)
            {
                if (_achieved != null) found = Drift(ProcessPriority.Read(h), _achieved, high: true);
                var problems = ProcessPriority.SetCpuIoBoost(h, high: true);
                if (ProcessPriority.SetGpu(h, high: true) is string gpu) problems.Add("GPU priority: " + gpu);
                PriorityProblems = problems;
                _achieved = ProcessPriority.Read(h);
                return found;
            }
            var now = ProcessPriority.Read(h);
            found = GamePriority.Differences(now, high: false);
            if (found.Count > 0 && !_leave)
            {
                ProcessPriority.SetCpuIoBoost(h, high: false);
                if (now.Gpu is int g && g != GamePriority.GpuNormal) ProcessPriority.SetGpu(h, high: false);
            }
            _achieved = ProcessPriority.Read(h);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            if (_high) PriorityProblems = new[] { "CPU priority: " + ex.Message };
        }
        return found;
    }

    /// <summary>
    /// What had been set of the game's priority when it started, before the run set its own (Windows' Image File
    /// Execution Options apply when the process is created); see <see cref="ApplyPriority"/>.
    /// </summary>
    public List<string> FoundAtStart { get; private set; } = new();

    /// <summary>The game's priorities right after <see cref="ApplyPriority"/> last set them.</summary>
    private GamePriority.Snapshot? _achieved;

    /// <summary>
    /// What changed of the game's priorities since <see cref="ApplyPriority"/> last set them ("CPU priority High"): another
    /// program set them. Empty when nothing did, or they cannot be read.
    /// </summary>
    public List<string> PriorityDrift()
    {
        if (_achieved == null) return new List<string>();
        var now = CurrentPriority;
        return now == null ? new List<string>() : Drift(now, _achieved, _high);
    }

    /// <summary>
    /// The parts of <paramref name="now"/> that changed since <paramref name="was"/> to something other than the run's
    /// target (high priority, or Windows' defaults), in <see cref="GamePriority.Differences"/>' words. A change towards
    /// the target (Windows giving the game's graphics the GPU priority it was asked for) is not another program's.
    /// </summary>
    private static List<string> Drift(GamePriority.Snapshot now, GamePriority.Snapshot was, bool high)
    {
        var list = new List<string>();
        if (now.CpuClass is uint c && was.CpuClass is uint c0 && c != c0 && c != (high ? GamePriority.HighClass : GamePriority.NormalClass))
            list.Add("CPU priority " + GamePriority.ClassName(c));
        if (now.Io is int io && was.Io is int io0 && io != io0 && io != (high ? GamePriority.IoHigh : GamePriority.IoNormal))
            list.Add("I/O priority " + GamePriority.IoName(io));
        if (now.Gpu is int g && was.Gpu is int g0 && g != g0 && g != (high ? GamePriority.GpuHigh : GamePriority.GpuNormal))
            list.Add("GPU priority " + GamePriority.GpuName(g));
        if (now.BoostDisabled == true && was.BoostDisabled == false) list.Add("priority boost off");
        return list;
    }

    /// <summary>The CPUs the client may run on now (an affinity mask), or null when it is not running or cannot be read.</summary>
    public ulong? CurrentAffinity
    {
        get
        {
            try
            {
                Refresh();
                return _process is { HasExited: false } p ? unchecked((ulong)(long)p.ProcessorAffinity) : null;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return null;
            }
        }
    }

    /// <param name="affinity">
    /// The CPUs to keep the game on (an affinity mask; 0: every CPU). Set right after Windows creates the process,
    /// before the game has loaded anything, as Windows' start /affinity does (the Steam launch option).
    /// </param>
    /// <param name="highPriority">Run the game at high priority (<see cref="GamePriority"/>), set at the same moment.</param>
    /// <param name="leavePriority">At normal priority, leave the priority as another program sets it (<see cref="LeavePriority"/>).</param>
    /// <param name="environment">Environment variables for this launch of the game alone (null: none).</param>
    public static ClientSession Start(GameInstall game, string playerLog, int port, GraphicsApi api, string? gcLog, ulong affinity = 0,
        bool highPriority = false, bool leavePriority = false, IReadOnlyDictionary<string, string>? environment = null)
    {
        var s = new ClientSession(game);
        var psi = new ProcessStartInfo(game.ExePath)
        {
            WorkingDirectory = game.Dir,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-logFile");
        psi.ArgumentList.Add(playerLog);
        psi.ArgumentList.Add(api.UnityForceArg());
        psi.ArgumentList.Add("+connect");
        psi.ArgumentList.Add($"127.0.0.1:{port}");
        psi.Environment["SteamAppId"] = GameInstall.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        psi.Environment["SteamGameId"] = GameInstall.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (gcLog != null)
        {
            psi.Environment["GC_PRINT_STATS"] = "1";
            psi.Environment["GC_LOG_FILE"] = gcLog;
        }
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) psi.Environment[name] = value;
        Native.AllowSetForegroundWindow(Native.ASFW_ANY);
        s._launchLocal = DateTime.Now;
        s._process = Process.Start(psi) ?? throw new InvalidOperationException("Could not start SCPSL.exe");
        s._pid = s._process.Id;
        s._affinity = affinity;
        s._high = highPriority;
        s.LeavePriority = leavePriority;
        if (affinity != 0) s.AffinityError = SetAffinity(s._process, affinity);
        s.FoundAtStart = s.ApplyPriority();
        RestoreGuard.TrackClient(s._pid);
        return s;
    }

    /// <summary>Keeps <paramref name="p"/> on the CPUs of <paramref name="mask"/>; returns why it could not, or null.</summary>
    private static string? SetAffinity(Process p, ulong mask)
    {
        try
        {
            p.ProcessorAffinity = unchecked((IntPtr)(long)mask);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return ex.Message;
        }
    }

    /// <summary>The game may re-launch itself; follow the newest client process.</summary>
    private void Refresh()
    {
        if (_process != null && !_process.HasExited) return;
        var newest = OurClients().OrderByDescending(p => p.StartTime).FirstOrDefault();
        if (newest != null && newest.Pid != _pid)
        {
            try
            {
                _process?.Dispose();
                _process = Process.GetProcessById(newest.Pid);
                _pid = newest.Pid;
                Relaunched = true;
                RestoreGuard.TrackClient(_pid);
                if (_affinity != 0) AffinityError = SetAffinity(_process, _affinity);
                ApplyPriority();
            }
            catch { }
        }
    }

    /// <summary>Waits for Unity's main window. Returns false on timeout or exit.</summary>
    public async Task<bool> WaitForWindowAsync(TimeSpan timeout, CancellationToken ct, Action<int>? pidChanged = null)
    {
        var sw = Stopwatch.StartNew();
        int lastPid = _pid;
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            Refresh();
            if (_pid != lastPid) { lastPid = _pid; pidChanged?.Invoke(_pid); }
            if (_process == null || HasExited) return false;
            var wins = Native.TopLevelWindows(_pid);
            var unity = wins.FirstOrDefault(w => Native.ClassName(w) == "UnityWndClass");
            if (unity == IntPtr.Zero && wins.Count > 0 && sw.Elapsed > TimeSpan.FromSeconds(20)) unity = wins[0];
            if (unity != IntPtr.Zero)
            {
                Window = unity;
                MainThreadId = (int)Native.GetWindowThreadProcessId(unity, out _);
                return true;
            }
            await Task.Delay(250, ct);
        }
        return false;
    }

    /// <summary>Brings the game to the foreground (Unity throttles unfocused windows).</summary>
    public void BringToForeground()
    {
        if (Window == IntPtr.Zero) return;
        try
        {
            if (Native.IsIconic(Window)) Native.ShowWindow(Window, Native.SW_RESTORE);
            if (Native.SetForegroundWindow(Window)) return;
            // Foreground lock: attach to the current foreground thread, or simulate an ALT press.
            var fg = Native.GetForegroundWindow();
            uint fgThread = Native.GetWindowThreadProcessId(fg, out _);
            uint me = Native.GetCurrentThreadId();
            if (fgThread != 0 && fgThread != me)
            {
                Native.AttachThreadInput(me, fgThread, true);
                Native.BringWindowToTop(Window);
                Native.SetForegroundWindow(Window);
                Native.AttachThreadInput(me, fgThread, false);
            }
            if (Native.GetForegroundWindow() != Window)
            {
                const byte VK_MENU = 0x12;
                const uint KEYEVENTF_KEYUP = 0x2;
                Native.keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
                Native.SetForegroundWindow(Window);
                Native.keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            }
        }
        catch { }
    }

    public bool IsForeground
    {
        get
        {
            var fg = Native.GetForegroundWindow();
            Native.GetWindowThreadProcessId(fg, out uint p);
            return p == (uint)_pid;
        }
    }

    /// <summary>Close: CloseMainWindow, then kill after 30 s.</summary>
    public async Task CloseAsync(TimeSpan? grace = null)
    {
        Refresh();
        var p = _process;
        if (p == null) return;
        try
        {
            if (!p.HasExited)
            {
                try { p.CloseMainWindow(); } catch { }
                using var cts = new CancellationTokenSource(grace ?? TimeSpan.FromSeconds(30));
                try { await p.WaitForExitAsync(cts.Token); } catch (OperationCanceledException) { }
                if (!p.HasExited)
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    p.WaitForExit(10000);
                }
            }
        }
        catch { }
        // A client the game may have re-launched from ours.
        foreach (var c in OurClients())
            GameProcesses.Kill(c.Pid, TimeSpan.FromSeconds(10));
    }

    public void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync(TimeSpan.FromSeconds(5));
        _process?.Dispose();
    }
}
