using System.Runtime.InteropServices;
using System.Text;

namespace SLAutoTune.Platform;

/// <summary>Win32 declarations used across the tool.</summary>
internal static unsafe class Native
{
    // ---- kernel32 ---------------------------------------------------------------------------------

    public const int RelationAll = 0xFFFF;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint RSMB = 0x52534D42; // 'RSMB'

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetLogicalProcessorInformationEx(int relationshipType, byte* buffer, ref uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableId, byte* buffer, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char* exeName, ref uint size);

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;        // 0 offline (battery), 1 online, 255 unknown
        public byte BatteryFlag;         // 128 no system battery, 255 unknown
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;    // 1 battery saver on
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    [DllImport("kernel32.dll")]
    public static extern uint GetConsoleProcessList(uint* processList, uint processCount);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetConsoleWindow();

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    public static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll")]
    public static extern bool SetConsoleMode(IntPtr handle, uint mode);

    public static string? ProcessImagePath(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            char* buf = stackalloc char[2048];
            uint size = 2048;
            return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, (int)size) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags, Count, Timeout; }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FlashInfo info);

    /// <summary>The console window's taskbar button flashes until the window is in front (nothing in Windows Terminal, which has its own way).</summary>
    public static void FlashConsole()
    {
        const uint Tray = 2, UntilInFront = 12;
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var info = new FlashInfo { Size = (uint)sizeof(FlashInfo), Window = GetConsoleWindow(), Flags = Tray | UntilInFront };
            if (info.Window != IntPtr.Zero) FlashWindowEx(ref info);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>Turns on escape-sequence processing for the console behind stdout (or stderr); false if it can't.</summary>
    public static bool EnableVirtualTerminal(bool stderr = false)
    {
        const int STD_OUTPUT_HANDLE = -11, STD_ERROR_HANDLE = -12;
        const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
        try
        {
            IntPtr h = GetStdHandle(stderr ? STD_ERROR_HANDLE : STD_OUTPUT_HANDLE);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            if (!GetConsoleMode(h, out uint mode)) return false;
            return (mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0 || SetConsoleMode(h, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
        catch (Exception) { return false; }
    }

    /// <summary>Processes attached to this console (1: the tool has a console window of its own); 1 if Windows can't say.</summary>
    public static int ConsoleProcessCount()
    {
        try
        {
            uint* list = stackalloc uint[16];
            return (int)GetConsoleProcessList(list, 16);
        }
        catch (Exception) { return 1; }
    }

    // ---- ntdll ------------------------------------------------------------------------------------

    public const int SystemCodeIntegrityInformation = 103;
    public const uint CODEINTEGRITY_OPTION_HVCI_KMCI_ENABLED = 0x400;

    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformation(int systemInformationClass, void* systemInformation, int length, out int returnLength);

    // ---- user32 -----------------------------------------------------------------------------------

    public const int SW_RESTORE = 9;
    public const int SW_SHOW = 5;
    public const uint ASFW_ANY = unchecked((uint)-1);

    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    /// <summary>How long ago the last key press or mouse move was (any program), or null when Windows does not say.</summary>
    public static TimeSpan? UserIdle()
    {
        try
        {
            var info = new LASTINPUTINFO { cbSize = (uint)sizeof(LASTINPUTINFO) };
            if (!GetLastInputInfo(ref info)) return null;
            // Both are GetTickCount milliseconds: the difference is right across the 49-day wrap.
            uint ms = unchecked((uint)Environment.TickCount - info.dwTime);
            return TimeSpan.FromMilliseconds(ms);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hwnd, int cmd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool AllowSetForegroundWindow(uint processId);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassNameW(IntPtr hwnd, char* name, int max);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extraInfo);

    /// <summary>
    /// True when Windows considers the window hung: its thread has not handled messages for 5 seconds ("Not
    /// Responding"). A loading screen can do that for a moment; a game frozen in a deadlock does it for good.
    /// </summary>
    [DllImport("user32.dll")]
    public static extern bool IsHungAppWindow(IntPtr hwnd);

    // ---- the signed-in user -------------------------------------------------------------------------

    private const int WTSUserName = 5, WTSDomainName = 7;

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    /// <summary>
    /// The user signed in to the Windows session this process runs in ("DOMAIN\name"), or null when unknown: it differs
    /// from the process's own user when Windows asked for another account's password to run the tool as an administrator.
    /// </summary>
    public static string? SessionUser()
    {
        try
        {
            if (!ProcessIdToSessionId((uint)Environment.ProcessId, out uint session)) return null;
            string? Read(int info)
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, session, info, out IntPtr buf, out _) || buf == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUni(buf); }
                finally { WTSFreeMemory(buf); }
            }
            string? user = Read(WTSUserName);
            if (string.IsNullOrWhiteSpace(user)) return null;
            string? domain = Read(WTSDomainName);
            return string.IsNullOrWhiteSpace(domain) ? user : domain + "\\" + user;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    public static string ClassName(IntPtr hwnd)
    {
        char* buf = stackalloc char[256];
        int n = GetClassNameW(hwnd, buf, 256);
        return n > 0 ? new string(buf, 0, n) : "";
    }

    /// <summary>Visible top-level windows of a process (Unity's is class "UnityWndClass").</summary>
    public static List<IntPtr> TopLevelWindows(int pid)
    {
        var result = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint p);
            if (p == pid && IsWindowVisible(h)) result.Add(h);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    // ---- powrprof ---------------------------------------------------------------------------------

    [DllImport("powrprof.dll")]
    public static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid, byte* buffer, ref uint bufferSize);

    [DllImport("powrprof.dll")]
    public static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    public static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid powerSettingGuid, out uint acValueIndex);

    [DllImport("powrprof.dll")]
    public static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid powerSettingGuid, uint acValueIndex);

    [DllImport("kernel32.dll")]
    public static extern IntPtr LocalFree(IntPtr mem);

    public static Guid? ActivePowerScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr p) != 0 || p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStructure<Guid>(p); }
        finally { LocalFree(p); }
    }

    public static string PowerSchemeName(Guid scheme)
    {
        uint size = 0;
        PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
        if (size == 0 || size > 4096) return "";
        byte* buf = stackalloc byte[(int)size];
        if (PowerReadFriendlyName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buf, ref size) != 0) return "";
        return Encoding.Unicode.GetString(buf, (int)size).TrimEnd('\0');
    }

    // ---- pdh --------------------------------------------------------------------------------------

    public const uint PDH_FMT_DOUBLE = 0x00000200;
    public const uint PDH_FMT_NOCAP100 = 0x00008000;
    public const uint PDH_MORE_DATA = 0x800007D2;

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhAddEnglishCounterW(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    public static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    public static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint bufferSize, ref uint itemCount, byte* itemBuffer);

    [DllImport("pdh.dll")]
    public static extern uint PdhCloseQuery(IntPtr query);

    [StructLayout(LayoutKind.Explicit)]
    public struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double DoubleValue;
    }

    [DllImport("pdh.dll")]
    public static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);
}
