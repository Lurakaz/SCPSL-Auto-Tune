namespace SLAutoTune.Core.Util;

/// <summary>
/// The command that opens a page in the user's default browser, from the one Windows keeps for web links
/// ("C:\...\helium.exe" --single-argument %1). A report is an .html file, and Windows opens those with whatever program .html
/// files are set to, which need not be the browser.
/// </summary>
public static class BrowserCommand
{
    /// <param name="template">The command registered for https links, with %1 where the address goes.</param>
    /// <param name="page">The page's full path.</param>
    /// <returns>The program and the whole command line; null when the template names no program.</returns>
    public static (string Exe, string CommandLine)? For(string? template, string page)
    {
        if (Split(template) is not var (exe, args)) return null;
        // No spaces or quotes in it, so it stays one argument with or without quotes around the %1.
        string address = AddressOf(page);
        string filled = args.Replace("%1", address, StringComparison.Ordinal).Replace("%L", address, StringComparison.OrdinalIgnoreCase);
        if (filled == args) filled = (args + " " + address).TrimStart();
        return (exe, $"\"{exe}\" {filled}");
    }

    /// <summary>"file:///C:/results/a%20tune/report.html" for a Windows path.</summary>
    public static string AddressOf(string page)
    {
        string path = page.Replace('\\', '/');
        string escaped = string.Join("/", path.Split('/').Select((part, i) => i == 0 && part.Length == 2 && part[1] == ':' ? part : Uri.EscapeDataString(part)));
        return path.StartsWith("//", StringComparison.Ordinal) ? "file:" + escaped : "file:///" + escaped.TrimStart('/');
    }

    private static (string Exe, string Args)? Split(string? template)
    {
        string t = template?.Trim() ?? "";
        string exe, args;
        if (t.StartsWith('"'))
        {
            int end = t.IndexOf('"', 1);
            if (end < 0) return null;
            (exe, args) = (t[1..end], t[(end + 1)..]);
        }
        else
        {
            // Without quotes the path may have spaces: it ends at ".exe".
            int end = t.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (end < 0) return null;
            (exe, args) = (t[..(end + 4)], t[(end + 4)..]);
        }
        return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? (exe, args.Trim()) : null;
    }
}
