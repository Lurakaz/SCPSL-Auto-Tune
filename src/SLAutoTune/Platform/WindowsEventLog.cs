using System.Runtime.InteropServices;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Platform;

/// <summary>
/// Reads Windows' event log (wevtapi.dll), for the crash records Windows writes when a program crashes: the
/// "Application Error" event names the module the crash happened in and the exception code, also when the game's own
/// crash handler never got to run (a fail-fast or stack overflow). Reading the Application log needs no rights.
/// </summary>
internal static class WindowsEventLog
{
    private const int EvtQueryChannelPath = 0x1;
    private const int EvtQueryReverseDirection = 0x200;
    private const int EvtRenderEventXml = 1;
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr EvtQuery(IntPtr session, string path, string query, int flags);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtNext(IntPtr resultSet, int eventsSize, [Out] IntPtr[] events, int timeout, int flags, out int returned);

    [DllImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtRender(IntPtr context, IntPtr fragment, int flags, int bufferSize, IntPtr buffer, out int bufferUsed, out int propertyCount);

    [DllImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EvtClose(IntPtr handle);

    /// <summary>Up to <paramref name="max"/> events of <paramref name="channel"/> matching an XPath query, newest first, as XML.</summary>
    public static List<string> Query(string channel, string xpath, int max)
    {
        var list = new List<string>();
        IntPtr query = EvtQuery(IntPtr.Zero, channel, xpath, EvtQueryChannelPath | EvtQueryReverseDirection);
        if (query == IntPtr.Zero) return list;
        try
        {
            var handles = new IntPtr[16];
            while (list.Count < max && EvtNext(query, handles.Length, handles, 2000, 0, out int n))
            {
                for (int i = 0; i < n; i++)
                {
                    try
                    {
                        if (list.Count < max && Render(handles[i]) is string xml) list.Add(xml);
                    }
                    finally
                    {
                        EvtClose(handles[i]);
                    }
                }
                if (n == 0) break;
            }
        }
        finally
        {
            EvtClose(query);
        }
        return list;
    }

    private static string? Render(IntPtr evt)
    {
        if (EvtRender(IntPtr.Zero, evt, EvtRenderEventXml, 0, IntPtr.Zero, out int used, out _)) return null;
        if (Marshal.GetLastWin32Error() != ErrorInsufficientBuffer || used <= 0 || used > 1 << 20) return null;
        IntPtr buf = Marshal.AllocHGlobal(used);
        try
        {
            if (!EvtRender(IntPtr.Zero, evt, EvtRenderEventXml, used, buf, out _, out _)) return null;
            return Marshal.PtrToStringUni(buf);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>
    /// Windows' crash record of process <paramref name="pid"/> of <paramref name="exeName"/> logged since
    /// <paramref name="sinceUtc"/>, waiting up to <paramref name="wait"/> for it to appear (Windows writes it while it
    /// handles the crash), and longer, up to <paramref name="maxWait"/>, while <paramref name="busy"/> says Windows is
    /// still handling a crash. Null when there is none or the log can't be read.
    /// </summary>
    public static async Task<CrashInfo?> FindCrashAsync(int pid, string exeName, DateTime sinceUtc, TimeSpan wait, CancellationToken ct,
        Func<bool>? busy = null, TimeSpan? maxWait = null)
    {
        var start = DateTime.UtcNow;
        var until = start + wait;
        var cap = start + (maxWait is { } m && m > wait ? m : wait);
        string xpath = CrashParsing.ApplicationErrorQuery(sinceUtc.AddSeconds(-5));
        while (true)
        {
            try
            {
                foreach (var xml in Query("Application", xpath, 50))
                    if (CrashParsing.FromApplicationErrorEvent(xml, pid, exeName) is { } crash) return crash;
            }
            catch (Exception)
            {
                return null;   // no event log API here (or it failed): the exit code has to do
            }
            var now = DateTime.UtcNow;
            if (now >= cap || (now >= until && (busy == null || !busy()))) return null;
            await Task.Delay(500, ct);
        }
    }
}
