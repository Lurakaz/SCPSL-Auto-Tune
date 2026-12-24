using System.ComponentModel;
using System.Diagnostics;

namespace SLAutoTune.Platform;

/// <summary>
/// Closes programs, also ones made of many processes that start each other again (Discord and other Chromium apps: end a
/// helper process first, and the main one starts a new one).
/// </summary>
public static class ProgramCloser
{
    /// <summary>One of <paramref name="names"/> is running. One that has ended does not count, though Windows can list it until everyone let go of it.</summary>
    public static bool IsRunning(params string[] names)
    {
        var found = Find(names);
        foreach (var p in found) p.Dispose();
        return found.Count > 0;
    }

    /// <summary>
    /// Asks the windows of <paramref name="names"/> to close and waits up to <paramref name="polite"/> (zero: not asked, for
    /// programs that only hide in the tray then), then ends what is left, main processes first, until none is there any more.
    /// </summary>
    public static bool Close(IReadOnlyList<string> names, TimeSpan polite)
    {
        string[] all = names.ToArray();
        if (polite > TimeSpan.Zero)
        {
            foreach (var p in Find(all))
                using (p)
                    try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            if (WaitGone(all, polite)) return true;
        }
        var clock = Stopwatch.StartNew();
        do
        {
            foreach (var p in Find(all))   // the oldest first: it is the main one, and the rest end with it
                using (p)
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException) { }
            if (WaitGone(all, TimeSpan.FromSeconds(2))) return true;
        }
        while (clock.Elapsed < TimeSpan.FromSeconds(10));
        return !IsRunning(all);
    }

    /// <summary>None left, and still none a moment later.</summary>
    private static bool WaitGone(string[] names, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (!IsRunning(names))
            {
                Thread.Sleep(300);
                if (!IsRunning(names)) return true;
            }
            if (clock.Elapsed >= limit) return false;
            Thread.Sleep(100);
        }
    }

    private static List<Process> Find(string[] names)
    {
        var alive = new List<(Process P, DateTime Started)>();
        foreach (var name in names)
        {
            Process[] found;
            try { found = Process.GetProcessesByName(name); }
            catch (InvalidOperationException) { continue; }
            foreach (var p in found)
            {
                bool ended = false;
                var started = DateTime.MaxValue;
                try { ended = p.HasExited; started = p.StartTime; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
                if (ended) p.Dispose();
                else alive.Add((p, started));
            }
        }
        return alive.OrderBy(x => x.Started).Select(x => x.P).ToList();
    }
}
