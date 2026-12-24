using System.Diagnostics;
using System.Runtime.InteropServices;
using SLAutoTune.Core.Util;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Platform;

/// <summary>Opens a report's page in the user's browser, and the prompt that offers it.</summary>
public static class Browser
{
    /// <summary>
    /// Opens a page in the default browser, as the signed-in user: the tool runs as administrator, and a browser it started
    /// itself would too. Where Windows names no program for web links (some Store browsers), or it does not start, Explorer
    /// opens the file with the program .html files are set to.
    /// </summary>
    public static bool Open(string path)
    {
        try
        {
            Native.AllowSetForegroundWindow(Native.ASFW_ANY);
            if (BrowserCommand.For(DefaultTemplate(), Path.GetFullPath(path)) is var (exe, commandLine) && File.Exists(exe) && ShellUser.Start(exe, commandLine)) return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or DllNotFoundException or EntryPointNotFoundException) { }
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

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(uint flags, int kind, string association, string? verb, [Out] char[]? text, ref uint length);

    /// <summary>The command of the default browser (Windows Settings, Default apps) for https links; null when there is none.</summary>
    private static string? DefaultTemplate()
    {
        const uint isProtocol = 0x1000;
        const int command = 1;
        uint length = 0;
        AssocQueryStringW(isProtocol, command, "https", "open", null, ref length);
        if (length is 0 or > 32768) return null;
        var text = new char[length];
        if (AssocQueryStringW(isProtocol, command, "https", "open", text, ref length) != 0) return null;
        return Environment.ExpandEnvironmentVariables(new string(text).TrimEnd('\0'));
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
