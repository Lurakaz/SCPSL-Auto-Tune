using System.Diagnostics;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Platform;

/// <summary>Opens a report's page in the user's browser, and the prompt that offers it.</summary>
public static class Browser
{
    /// <summary>
    /// Opens a file with its program, as the signed-in user: the tool runs as administrator, and a browser it started itself
    /// would too. Explorer hands the file to the desktop that is already running, which does not.
    /// </summary>
    public static bool Open(string path)
    {
        try
        {
            string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var p = Process.Start(new ProcessStartInfo(explorer, $"\"{path}\"") { UseShellExecute = false });
            return p != null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// The end of a screen with a report: 1 opens its page in the browser (as often as pressed), any other key goes
    /// <paramref name="back"/> ("Back to the menu"). Without a page: "Press any key to <paramref name="anyKeyTo"/>...".
    /// </summary>
    public static void Offer(ConsoleUi ui, string? page, string back, string anyKeyTo)
    {
        if (Console.IsInputRedirected) return;
        bool offer = page != null && File.Exists(page);
        if (offer)
        {
            ui.Line(S("     "), Chip(" 1 ", Theme.Cyan), S("  Open the report in your browser", Strong), S("   Charts, every number, and a picture to share", Dim));
            ui.Line(S("     "), Chip(" 0 ", Theme.Shade(Theme.Of(Dim), 0.9)), S("  " + back, Strong));
        }
        else
        {
            ui.Line(S($"   Press any key to {anyKeyTo}...", Dim));
        }
        while (true)
        {
            ConsoleKeyInfo key;
            try { key = Console.ReadKey(intercept: true); }
            catch (InvalidOperationException) { return; }
            if (!offer || key.KeyChar != '1') return;
            if (Open(page!)) ui.Ok("Opened in your browser.");
            else ui.Warn($"It could not be opened. The file is {page}");
        }
    }
}
