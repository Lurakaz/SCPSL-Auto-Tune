using System.ComponentModel;
using System.Runtime.InteropServices;
using SLAutoTune.Core.Config;

namespace SLAutoTune.Platform;

/// <summary>
/// Reads and sets a process's priorities: the CPU priority class, Windows' priority boost, the I/O priority and the GPU
/// scheduling priority (<see cref="GamePriority"/>). Used for the game in benchmark runs and by Game priority's
/// background task. Setting the I/O priority to High needs the "increase scheduling priority" privilege, which an
/// administrator (or SYSTEM) has but must turn on first (<see cref="EnableIncreasePriority"/>).
/// </summary>
public static unsafe class ProcessPriority
{
    public const uint PROCESS_SET_INFORMATION = 0x0200;
    public const uint PROCESS_QUERY_INFORMATION = 0x0400;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;

    private const int ProcessIoPriority = 33;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetPriorityClass(IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessPriorityBoost(IntPtr process, bool disablePriorityBoost);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessPriorityBoost(IntPtr process, out bool disablePriorityBoost);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(IntPtr process, UIntPtr mask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessAffinityMask(IntPtr process, out UIntPtr processMask, out UIntPtr systemMask);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr process, int infoClass, void* info, int length);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, void* info, int length, out int returnLength);

    [DllImport("gdi32.dll", EntryPoint = "D3DKMTSetProcessSchedulingPriorityClass")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priority);

    [DllImport("gdi32.dll", EntryPoint = "D3DKMTGetProcessSchedulingPriorityClass")]
    private static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr process, out int priority);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges newState, uint length, IntPtr previous, IntPtr returnLength);

    /// <summary>
    /// Turns on SeIncreaseBasePriorityPrivilege for this process (once): needed to set the I/O priority to High. False
    /// when this process does not have it (not running as administrator).
    /// </summary>
    public static bool EnableIncreasePriority()
    {
        if (_privilege is bool done) return done;
        bool ok = false;
        try
        {
            const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 2;
            if (OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            {
                try
                {
                    if (LookupPrivilegeValueW(null, "SeIncreaseBasePriorityPrivilege", out long luid))
                    {
                        var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                        // AdjustTokenPrivileges succeeds without the privilege too: ERROR_NOT_ALL_ASSIGNED (1300) says so.
                        ok = AdjustTokenPrivileges(token, false, ref tp, (uint)sizeof(TokenPrivileges), IntPtr.Zero, IntPtr.Zero) &&
                             Marshal.GetLastWin32Error() != 1300;
                    }
                }
                finally
                {
                    CloseHandle(token);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        _privilege = ok;
        return ok;
    }

    private static bool? _privilege;

    /// <summary>
    /// Opens a process to read and set its priorities (<paramref name="write"/> false: only to read them); IntPtr.Zero
    /// when it cannot be opened.
    /// </summary>
    public static IntPtr Open(int pid, bool write = true)
        => OpenProcess((write ? PROCESS_SET_INFORMATION | PROCESS_VM_READ : 0) | PROCESS_QUERY_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE,
            false, pid);

    public static void Close(IntPtr handle)
    {
        if (handle != IntPtr.Zero) CloseHandle(handle);
    }

    /// <summary>The process's priorities; a part that cannot be read is null.</summary>
    public static GamePriority.Snapshot Read(IntPtr process)
    {
        uint? cls = null;
        bool? boostOff = null;
        int? io = null, gpu = null;
        try
        {
            uint c = GetPriorityClass(process);
            if (c != 0) cls = c;
            if (GetProcessPriorityBoost(process, out bool off)) boostOff = off;
            int value = 0;
            if (NtQueryInformationProcess(process, ProcessIoPriority, &value, sizeof(int), out _) >= 0) io = value;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        gpu = GpuPriority(process);
        return new GamePriority.Snapshot(cls, boostOff, io, gpu);
    }

    /// <summary>The process's GPU scheduling priority class, or null when Windows does not say.</summary>
    public static int? GpuPriority(IntPtr process)
    {
        try
        {
            return D3DKMTGetProcessSchedulingPriorityClass(process, out int p) >= 0 && p is >= 0 and <= 5 ? p : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Sets the CPU priority class, priority boost (on) and I/O priority for <paramref name="high"/> (High) or Windows'
    /// defaults (Normal), each only where it differs; returns what could not be set ("I/O priority: ...").
    /// The GPU priority is set separately (<see cref="SetGpu"/>): the game must have started its graphics first.
    /// </summary>
    public static List<string> SetCpuIoBoost(IntPtr process, bool high)
    {
        var problems = new List<string>();
        var now = Read(process);
        uint cls = high ? GamePriority.HighClass : GamePriority.NormalClass;
        if (now.CpuClass != cls && !SetPriorityClass(process, cls))
            problems.Add("CPU priority: " + Win32Message());
        if (now.BoostDisabled != false && !SetProcessPriorityBoost(process, false))
            problems.Add("priority boost: " + Win32Message());
        int io = high ? GamePriority.IoHigh : GamePriority.IoNormal;
        if (now.Io != io)
        {
            if (high) EnableIncreasePriority();
            int status;
            try { status = NtSetInformationProcess(process, ProcessIoPriority, &io, sizeof(int)); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { status = unchecked((int)0xC0000002); }
            if (status < 0) problems.Add("I/O priority: " + NtMessage(status));
        }
        return problems;
    }

    /// <summary>
    /// Sets the GPU scheduling priority class (High, or Normal for <paramref name="high"/> false). Null when it is set
    /// (or already was), else why not. Windows keeps it per process once the process has started its graphics.
    /// </summary>
    public static string? SetGpu(IntPtr process, bool high)
    {
        int want = high ? GamePriority.GpuHigh : GamePriority.GpuNormal;
        if (GpuPriority(process) == want) return null;
        try
        {
            int status = D3DKMTSetProcessSchedulingPriorityClass(process, want);
            if (status < 0) return NtMessage(status);
            // Some Windows versions accept the call before the process has graphics and forget it: check.
            return GpuPriority(process) is int now && now != want ? $"Windows kept it at {GamePriority.GpuName(now)}" : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return "this Windows version has no GPU priority";
        }
    }

    /// <summary>Keeps the process on the CPUs of <paramref name="mask"/>; null when done, else why not.</summary>
    public static string? SetAffinity(IntPtr process, ulong mask)
        => SetProcessAffinityMask(process, (UIntPtr)mask) ? null : Win32Message();

    /// <summary>The CPUs the process may run on, or null.</summary>
    public static ulong? Affinity(IntPtr process)
        => GetProcessAffinityMask(process, out var p, out _) ? (ulong)p : null;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char* exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    /// <summary>The full path of the process's exe, or null.</summary>
    public static string? ImagePath(IntPtr process)
    {
        char* buf = stackalloc char[2048];
        uint size = 2048;
        return QueryFullProcessImageNameW(process, 0, buf, ref size) ? new string(buf, 0, (int)size) : null;
    }

    /// <summary>When the process started (UTC), or null.</summary>
    public static DateTime? CreationTimeUtc(IntPtr process)
        => GetProcessTimes(process, out long created, out _, out _, out _) && created > 0 ? DateTime.FromFileTimeUtc(created) : null;

    /// <summary>The process has ended (its handle is signaled).</summary>
    public static bool HasExited(IntPtr process) => WaitForSingleObject(process, 0) == 0;

    /// <summary>The id of the process that started this one (it may have ended since), or null.</summary>
    public static int? ParentPid(IntPtr process)
    {
        // PROCESS_BASIC_INFORMATION (x64): ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId,
        // InheritedFromUniqueProcessId at byte 40.
        byte* pbi = stackalloc byte[48];
        try
        {
            if (NtQueryInformationProcess(process, 0, pbi, 48, out _) < 0) return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
        long parent = *(long*)(pbi + 40);
        return parent is > 0 and <= int.MaxValue ? (int)parent : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, void* buffer, nuint size, out nuint read);

    public const uint PROCESS_VM_READ = 0x0010;

    /// <summary>
    /// The process's command line, or null: Windows' ProcessCommandLineInformation (8.1 and later), else read from its
    /// PEB (the handle then needs <see cref="PROCESS_VM_READ"/>).
    /// </summary>
    public static string? CommandLine(IntPtr process) => CommandLineQuery(process) ?? CommandLineFromPeb(process);

    /// <summary>The command line from the process's PEB (x64: PEB.ProcessParameters at 0x20, its CommandLine at 0x70).</summary>
    private static string? CommandLineFromPeb(IntPtr process)
    {
        byte* pbi = stackalloc byte[48];
        try
        {
            if (NtQueryInformationProcess(process, 0, pbi, 48, out _) < 0) return null;
            IntPtr peb = *(IntPtr*)(pbi + 8);
            IntPtr parameters;
            if (peb == IntPtr.Zero || !ReadProcessMemory(process, peb + 0x20, &parameters, (nuint)sizeof(IntPtr), out _) || parameters == IntPtr.Zero) return null;
            byte* us = stackalloc byte[16];
            if (!ReadProcessMemory(process, parameters + 0x70, us, 16, out _)) return null;
            int length = *(ushort*)us;
            IntPtr text = *(IntPtr*)(us + 8);
            if (length == 0 || text == IntPtr.Zero) return "";
            if (length > 65534) return null;
            char* chars = stackalloc char[length / 2];
            return ReadProcessMemory(process, text, chars, (nuint)length, out _) ? new string(chars, 0, length / 2) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static string? CommandLineQuery(IntPtr process)
    {
        const int ProcessCommandLineInformation = 60;
        int size = 4096;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            byte* buf = (byte*)NativeMemory.Alloc((nuint)size);
            try
            {
                int status;
                try { status = NtQueryInformationProcess(process, ProcessCommandLineInformation, buf, size, out int needed); if (status < 0 && needed > size) { size = needed; continue; } }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
                if (status < 0) return null;
                // UNICODE_STRING: Length (bytes), MaximumLength, padding, Buffer (pointing into this buffer).
                int length = *(ushort*)buf;
                char* text = *(char**)(buf + 8);
                return length == 0 || text == null ? "" : new string(text, 0, length / 2);
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        }
        return null;
    }

    private static string Win32Message()
    {
        int err = Marshal.GetLastWin32Error();
        return new Win32Exception(err).Message + $" (error {err})";
    }

    private static string NtMessage(int status) => unchecked((uint)status) switch
    {
        0xC0000061 => "the privilege to raise priorities is missing (STATUS_PRIVILEGE_NOT_HELD)",
        0xC0000022 => "access denied (STATUS_ACCESS_DENIED)",
        0xC000000D => "Windows refused it (STATUS_INVALID_PARAMETER)",
        0xC0000002 => "not supported on this Windows (STATUS_NOT_IMPLEMENTED)",
        var s => $"NTSTATUS 0x{s:X8}",
    };
}
