using System.Diagnostics;
using Microsoft.Win32;

namespace SLAutoTune.Platform;

/// <summary>
/// Windows Error Reporting: the part of Windows that handles a program's crash and writes the crash record (event
/// 1000, "Application Error") that the tool reads to say where the game crashed. Guides that "speed up Windows" often
/// turn it off, and then crashes leave no record.
/// </summary>
internal static class ErrorReporting
{
    /// <summary>
    /// Why Windows may keep no record of a crash on this PC ("Windows Error Reporting is turned off on this PC"), or
    /// null when it is on (or that cannot be read).
    /// </summary>
    public static string? OffReason()
    {
        try
        {
            const string policy = @"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting";
            const string own = @"SOFTWARE\Microsoft\Windows\Windows Error Reporting";
            if (Dword(Registry.LocalMachine, policy, "Disabled") == 1 || Dword(Registry.CurrentUser, policy, "Disabled") == 1)
                return "Windows Error Reporting is turned off by a policy on this PC, which can keep Windows from recording crashes";
            if (Dword(Registry.LocalMachine, own, "Disabled") == 1 || Dword(Registry.CurrentUser, own, "Disabled") == 1)
                return "Windows Error Reporting is turned off on this PC, which can keep Windows from recording crashes";
            if (Dword(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\WerSvc", "Start") == 4)
                return "the Windows Error Reporting service is disabled on this PC, which can keep Windows from recording crashes";
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or PlatformNotSupportedException) { }
        return null;
    }

    /// <summary>True while Windows' crash reporting (WerFault) is handling a crash.</summary>
    public static bool Busy()
    {
        bool busy = false;
        foreach (var name in new[] { "WerFault", "WerFaultSecure" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                busy = true;
                p.Dispose();
            }
        }
        return busy;
    }

    private static int? Dword(RegistryKey root, string path, string name)
    {
        using var k = root.OpenSubKey(path);
        return k?.GetValue(name) is int v ? v : null;
    }
}
