using System.Globalization;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.UI;

namespace SLAutoTune.Commands;

/// <summary>
/// The game's crashes that Windows recorded ('crashes', menu 13): when, the module the crash happened in and the
/// exception, from the Application event log, so nobody has to dig them out of Event Viewer or PowerShell. Covers
/// crashes in normal play too, not only during a tune.
/// </summary>
public static class CrashesCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        int days = Math.Clamp(app.Args.GetInt("days", 14), 1, 365);
        ui.Title("SCP:SL crashes Windows recorded", "SCPSL Auto-Tune " + App.Version);

        List<AppCrashEvent> crashes;
        try
        {
            crashes = WindowsEventLog.Query("Application", CrashParsing.ApplicationErrorQuery(DateTime.UtcNow.AddDays(-days)), 500)
                .Select(CrashParsing.ParseApplicationError)
                .OfType<AppCrashEvent>()
                .Where(e => string.Equals(e.AppName, GameInstall.ExeName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex)
        {
            ui.Error("Windows' event log could not be read: " + ex.Message);
            return 1;
        }

        // A dedicated server (the benchmark server, or one of the player's own) is SCPSL.exe too: its crashes are marked,
        // and only the game's count by cause. Without a known game folder every record counts.
        string? gameDir = null;
        try { gameDir = GameInstall.Locate(app.Args.Get("game-dir"))?.Dir; } catch (Exception) { }
        string? OtherCopy(AppCrashEvent c)
        {
            if (gameDir == null || c.AppPath == null) return null;
            string dir = Path.GetDirectoryName(c.AppPath) ?? "";
            return string.Equals(dir.TrimEnd('\\', '/'), gameDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ? null : dir;
        }

        // Turned off, Windows Error Reporting can keep crashes from being recorded at all.
        if (ErrorReporting.OffReason() is string off)
            ui.Warn(char.ToUpperInvariant(off[0]) + off[1..] + ": crashes since then may be missing here. To record them again, undo the " +
                    "tweak that turned it off (often part of \"debloat\" or \"optimization\" scripts).");

        if (crashes.Count == 0)
        {
            ui.Ok($"Windows recorded no crash of {GameInstall.ExeName} in the last {days} days.");
            ui.Wrapped("    ", "A game that closes without crashing leaves no record, and neither does a crash on a PC where Windows' " +
                               "error reporting is turned off. During a tune, failed runs also show the game's exit code. " +
                               "Older crashes: --days <n>.", ConsoleUi.Dim);
            return 0;
        }

        ui.Heading($"{crashes.Count} crash{(crashes.Count == 1 ? "" : "es")} in the last {days} days, newest first");
        foreach (var c in crashes.Take(40))
        {
            string when = c.TimeUtc is DateTime t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "time unknown       ";
            ui.Line(ConsoleUi.S("    " + when + "  ", ConsoleUi.Dim), ConsoleUi.S(Cap(CrashParsing.Text(c.Crash)), ConsoleUi.Text),
                ConsoleUi.S(OtherCopy(c) is string other ? $"  (not the game: SCPSL.exe in {other})" : "", ConsoleUi.Dim));
        }
        if (crashes.Count > 40) ui.Line(ConsoleUi.S($"    ... and {crashes.Count - 40} older", ConsoleUi.Dim));

        var game = crashes.Where(c => OtherCopy(c) == null).ToList();
        if (game.Count > 0)
        {
            ui.Heading(game.Count == crashes.Count ? "By cause" : $"By cause (the game's {game.Count})");
            foreach (var g in game.GroupBy(c => (c.Crash.Module?.ToLowerInvariant(), c.Crash.Code)).OrderByDescending(g => g.Count()))
                ui.Line(ConsoleUi.S($"    {g.Count(),3} x  ", ConsoleUi.Strong), ConsoleUi.S(Cap(CrashParsing.Text(g.First().Crash)), ConsoleUi.Text));
        }

        ui.Line();
        ui.Wrapped("    ", "A crash in a GPU driver usually goes away with a clean install of another driver version; overlays and capture " +
                           "tools that hook into the game (OBS game capture, RivaTuner, Discord) cause many of the rest. A crash in Windows " +
                           "or the C runtime is where the error was noticed, not always where it started.", ConsoleUi.Dim);
        return 0;
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
