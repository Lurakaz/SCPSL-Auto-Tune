using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SLAutoTune.Platform;

/// <summary>Starts programs as the signed-in user, without this tool's administrator rights: with the token of the desktop (Explorer).</summary>
internal static class ShellUser
{
    private const uint TOKEN_ASSIGN_PRIMARY = 0x1, TOKEN_DUPLICATE = 0x2, TOKEN_QUERY = 0x8, TOKEN_ADJUST_DEFAULT = 0x80, TOKEN_ADJUST_SESSIONID = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short ShowWindow, Reserved2Size;
        public IntPtr Reserved2, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int impersonationLevel, int tokenType, out IntPtr copy);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessWithTokenW(IntPtr token, uint logonFlags, string? application, StringBuilder commandLine, uint creationFlags,
        IntPtr environment, string? directory, ref StartupInfo startup, out ProcessInformation info);

    /// <summary>Starts <paramref name="exe"/> with the whole <paramref name="commandLine"/>. False when that was not possible.</summary>
    public static bool Start(string exe, string commandLine)
    {
        string? directory = Path.GetDirectoryName(exe);
        if (!Elevation.IsElevated())
        {
            // No rights to give up.
            int args = commandLine.IndexOf(exe, StringComparison.Ordinal) + exe.Length;
            using var p = Process.Start(new ProcessStartInfo(exe, commandLine[args..].TrimStart('"').TrimStart()) { UseShellExecute = false, WorkingDirectory = directory ?? "" });
            return p != null;
        }
        IntPtr process = IntPtr.Zero, token = IntPtr.Zero, copy = IntPtr.Zero;
        try
        {
            IntPtr shell = GetShellWindow();
            if (shell == IntPtr.Zero || GetWindowThreadProcessId(shell, out uint pid) == 0) return false;
            process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, (int)pid);
            if (process == IntPtr.Zero || !OpenProcessToken(process, TOKEN_DUPLICATE, out token)) return false;
            const int securityImpersonation = 2, tokenPrimary = 1;
            if (!DuplicateTokenEx(token, TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID, IntPtr.Zero,
                    securityImpersonation, tokenPrimary, out copy)) return false;
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            if (!CreateProcessWithTokenW(copy, 0, exe, new StringBuilder(commandLine), 0, IntPtr.Zero, directory, ref startup, out var info)) return false;
            Native.CloseHandle(info.Thread);
            Native.CloseHandle(info.Process);
            return true;
        }
        finally
        {
            foreach (var h in new[] { copy, token, process })
                if (h != IntPtr.Zero) Native.CloseHandle(h);
        }
    }
}
