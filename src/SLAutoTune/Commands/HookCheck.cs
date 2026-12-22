using System.ComponentModel;
using System.Diagnostics;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// Right before a session: programs that hook into games (overlays, capture and clip recorders, frame counters) are a
/// common cause of crashed runs and add work to every frame. Those running are listed and, when the user agrees,
/// closed for the session (Discord is asked separately and kept by default: it is often in use); proxy DLLs in the
/// game's folder (ReShade, mod loaders) are named. With --yes, or without a console to answer, it only warns.
/// </summary>
public static class HookCheck
{
    /// <summary>A program that hooks into games: its processes, and what it does to the game.</summary>
    public sealed record HookProgram(string Name, string[] Processes, string What, bool CloseByDefault = true);

    public static readonly HookProgram[] Known =
    {
        new("RivaTuner Statistics Server", new[] { "RTSS", "RTSSHooksLoader64", "RTSSHooksLoader" },
            "its on-screen display hooks into the game, and its frame limiter would cap the FPS the runs measure"),
        new("OBS Studio", new[] { "obs64", "obs32" }, "its game capture hooks into the game"),
        new("CapFrameX", new[] { "CapFrameX" }, "its frame capture competes with SCPSL Auto-Tune's own"),
        new("HudSight", new[] { "HudSight" }, "its crosshair overlay hooks into the game"),
        new("Overwolf", new[] { "Overwolf", "OverwolfBrowser", "OverwolfHelper", "OverwolfHelper64" }, "its overlay hooks into games"),
        new("Medal", new[] { "Medal", "MedalEncoder" }, "its clip recording hooks into the game"),
        new("Fraps", new[] { "fraps" }, "it hooks into the game to count and record frames"),
        new("Bandicam", new[] { "bdcam" }, "its game recording hooks into the game"),
        new("Special K", new[] { "SKIF" }, "it injects into games"),
        new("FPS Monitor", new[] { "FPSMonitor" }, "its overlay hooks into the game"),
        new("Lossless Scaling", new[] { "LosslessScaling" }, "it captures and scales the game's frames"),
        new("Discord", new[] { "Discord" }, "its in-game overlay hooks into the game when it is on", CloseByDefault: false),
    };

    /// <summary>Overlays that cannot simply be closed: named, with what to do.</summary>
    private static readonly (string Name, string[] Processes, string Advice)[] WarnOnly =
    {
        ("NVIDIA's in-game overlay", new[] { "NVIDIA Share" }, "if runs crash, turn the in-game overlay off in the NVIDIA app (or GeForce Experience)"),
    };

    /// <summary>DLLs that games load from their own folder instead of Windows': there, a proxy (ReShade, a mod loader).</summary>
    private static readonly string[] ProxyDlls =
        { "dxgi.dll", "d3d11.dll", "d3d12.dll", "d3d9.dll", "dinput8.dll", "opengl32.dll", "version.dll", "winmm.dll", "winhttp.dll", "ReShade64.dll" };

    /// <summary>The known programs running now.</summary>
    public static List<HookProgram> Running()
        => Known.Where(p => p.Processes.Any(IsRunning)).ToList();

    private static bool IsRunning(string process)
    {
        try
        {
            var procs = Process.GetProcessesByName(process);
            foreach (var p in procs) p.Dispose();
            return procs.Length > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>What a program does to the game; RivaTuner's frame limit with its number when one is set.</summary>
    private static string What(HookProgram p)
        => p.Processes.Contains("RTSS") && RivaTunerLimit() is double fps
            ? $"its on-screen display hooks into the game, and its frame limiter is set to {fps.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} FPS, which would cap the runs"
            : p.What;

    /// <summary>RivaTuner's frame limit for the game: its profile for SCPSL.exe, else its global one (null: off, or not readable).</summary>
    private static double? RivaTunerLimit()
    {
        try
        {
            foreach (var process in Process.GetProcessesByName("RTSS"))
            {
                using (process)
                {
                    if (Path.GetDirectoryName(Platform.Native.ProcessImagePath(process.Id)) is not { Length: > 0 } dir) continue;
                    foreach (var name in new[] { GameInstall.ExeName + ".cfg", "Global" })
                    {
                        string profile = Path.Combine(dir, "Profiles", name);
                        if (File.Exists(profile)) return Core.Config.OutsideLimits.RivaTunerLimit(File.ReadLines(profile));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return null;
    }

    /// <summary>Proxy DLLs in the game's folder (file names).</summary>
    public static List<string> ProxyDllsIn(string gameDir)
        => ProxyDlls.Where(d => File.Exists(Path.Combine(gameDir, d))).ToList();

    /// <summary>Lists, asks, closes. The programs closed (to name again at the end of the session).</summary>
    public static List<string> BeforeSession(App app, GameInstall game) => BeforeSession(app, game.Dir);

    public static List<string> BeforeSession(App app, string gameDir)
    {
        var ui = app.Ui;
        var closed = new List<string>();
        var running = Running();
        app.HooksAskedAfterFailure = false;
        // Running and not closed (the user said no, or it would not close): asked again after a failed run only with "no" as the default.
        app.KeptForSession = running.Select(p => p.Name).ToList();
        var warnOnly = WarnOnly.Where(w => w.Processes.Any(IsRunning)).ToList();
        var dlls = ProxyDllsIn(gameDir);
        if (running.Count == 0 && warnOnly.Count == 0 && dlls.Count == 0) return closed;

        ui.Heading("Programs that hook into the game");
        foreach (var p in running) ui.Bullet($"{p.Name}: {What(p)}.");
        foreach (var w in warnOnly) ui.Bullet($"{w.Name} is on: {w.Advice}.");
        foreach (var d in dlls)
            ui.Bullet($"{d} in the game's folder: the game loads it instead of Windows' own (ReShade or a mod loader). If runs crash, move it out of " +
                      "the folder for the session.");
        if (running.Count == 0) return closed;
        ui.Line();
        ui.Term("Why close them", "They are a common cause of crashed runs, and they add work to every frame.", Dim);
        ui.Term("For this session", "Closed, the runs are safer and closer to the game alone. Start them again afterwards.", Dim);

        bool canAsk = !ui.AssumeYes && !Console.IsInputRedirected && !app.Args.Has("json");
        if (!canAsk)
        {
            ui.Warn("Not closed (no one to ask): close them yourself for the session if you can (a crashed run is retried).");
            return closed;
        }
        var usual = running.Where(p => p.CloseByDefault).ToList();
        var asked = new List<HookProgram>();
        if (usual.Count > 0 && ui.AskYesNo($"Close {Join(usual.Select(p => p.Name))} for this session?", defaultYes: true)) asked.AddRange(usual);
        foreach (var p in running.Where(p => !p.CloseByDefault))
            if (ui.AskYesNo($"Close {p.Name} too ({p.What}; you may be in a call)?", defaultYes: false)) asked.Add(p);
        if (asked.Count == 0) return closed;

        foreach (var p in asked)
        {
            if (Close(p)) closed.Add(p.Name);
            else ui.Warn($"{p.Name} could not be closed: close it yourself if you can.");
        }
        // Some come back on their own (MSI Afterburner starts RivaTuner again, for one).
        Thread.Sleep(1500);
        foreach (var p in asked.Where(p => closed.Contains(p.Name) && p.Processes.Any(IsRunning)).ToList())
        {
            closed.Remove(p.Name);
            ui.Warn($"{p.Name} started again by itself" + (p.Name.StartsWith("RivaTuner", StringComparison.Ordinal)
                ? " (MSI Afterburner starts it: close Afterburner too, or turn its on-screen display off)." : "."));
        }
        if (closed.Count > 0) ui.Ok($"Closed for this session: {Join(closed)}.");
        app.KeptForSession.RemoveAll(closed.Contains);
        return closed;
    }

    /// <summary>How long the question after a failed run waits for an answer (the PC may have been left alone for the tune).</summary>
    public static readonly TimeSpan AfterFailureWait = TimeSpan.FromMinutes(2);

    /// <summary>
    /// After a run crashed, froze or did not start with overlay or capture hooks in the game (<paramref name="hookTexts"/>,
    /// "OBS Studio (game capture)"): the programs behind them that are running and can be closed. A program closed for the
    /// session that came back is closed again; the others are named and closed when the user agrees, asked once a session
    /// (with "no" as the default for a program they chose to keep, and no answer after two minutes taking the default).
    /// True when one was closed, so the next try runs without it.
    /// </summary>
    public static bool AfterFailure(App app, IReadOnlyList<string> hookTexts)
    {
        var ui = app.Ui;
        var names = hookTexts.Select(h => h.IndexOf(" (", StringComparison.Ordinal) is int i and > 0 ? h[..i] : h).ToHashSet(StringComparer.Ordinal);
        var programs = Known.Where(p => names.Contains(p.Name) && p.Processes.Any(IsRunning)).ToList();
        if (programs.Count == 0) return false;
        var again = programs.Where(p => app.ClosedForSession.Contains(p.Name)).ToList();
        var ask = programs.Except(again).ToList();
        var toClose = new List<HookProgram>(again);
        if (again.Count > 0)
            ui.Warn($"{Join(again.Select(p => p.Name))} started again during the session, and {(again.Count == 1 ? "its" : "their")} hook was in the game: " +
                    "closing it again, as agreed for this session.");
        if (ask.Count > 0 && !app.HooksAskedAfterFailure && !app.Args.Has("json"))
        {
            app.HooksAskedAfterFailure = true;
            bool kept = ask.Any(p => app.KeptForSession.Contains(p.Name));
            if (app.Ui.AskYesNoTimed($"{Join(ask.Select(p => p.Name))} {(ask.Count == 1 ? "has" : "have")} {(ask.Count == 1 ? "its" : "their")} hook in the game, " +
                                     "and the game just failed with it. Close them for this session and try again?", defaultYes: !kept, AfterFailureWait))
                toClose.AddRange(ask);
        }
        bool any = false;
        foreach (var p in toClose)
        {
            if (Close(p))
            {
                any = true;
                if (!app.ClosedForSession.Contains(p.Name)) app.ClosedForSession.Add(p.Name);
                app.KeptForSession.Remove(p.Name);
            }
            else
            {
                ui.Warn($"{p.Name} could not be closed: close it yourself if you can.");
            }
        }
        if (any) ui.Ok($"Closed: {Join(toClose.Where(p => app.ClosedForSession.Contains(p.Name)).Select(p => p.Name))}. The next try runs without them.");
        return any;
    }

    /// <summary>Asks each process of <paramref name="p"/> to close (its window), then ends what is left.</summary>
    private static bool Close(HookProgram p)
    {
        var procs = p.Processes.SelectMany(n =>
        {
            try { return Process.GetProcessesByName(n); }
            catch (InvalidOperationException) { return Array.Empty<Process>(); }
        }).ToList();
        try
        {
            foreach (var proc in procs)
            {
                try { if (proc.MainWindowHandle != IntPtr.Zero) proc.CloseMainWindow(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            }
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            foreach (var proc in procs)
            {
                try
                {
                    var left = until - DateTime.UtcNow;
                    if (left > TimeSpan.Zero && proc.WaitForExit(left)) continue;
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(5000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
            }
            return !p.Processes.Any(IsRunning);
        }
        finally
        {
            foreach (var proc in procs) proc.Dispose();
        }
    }

    private static string Join(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count <= 1 ? string.Join("", list) : string.Join(", ", list.Take(list.Count - 1)) + " and " + list[^1];
    }
}
