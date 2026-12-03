using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;

namespace SLAutoTune.Platform;

public static class Elevation
{
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Re-runs this exe elevated with the same arguments and returns its exit code (or null if refused).</summary>
    public static int? RelaunchElevated(string[] args)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return null;
        var psi = new ProcessStartInfo(exe, Quote(args))
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.CurrentDirectory,
        };
        try
        {
            using var p = Process.Start(psi);
            if (p == null) return null;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception)
        {
            return null; // UAC declined
        }
    }

    public static string Quote(string[] args)
    {
        var sb = new StringBuilder();
        foreach (var a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) { sb.Append(a); continue; }
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in a)
            {
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); backslashes = 0; continue; }
                sb.Append('\\', backslashes);
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
        }
        return sb.ToString();
    }
}
