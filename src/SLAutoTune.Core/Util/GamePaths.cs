namespace SLAutoTune.Core.Util;

/// <summary>Turns what a user types, pastes or drags into the window into the game folder it means.</summary>
public static class GamePaths
{
    /// <summary>
    /// The folder <paramref name="input"/> names, or null when it is empty: quotes and spaces trimmed (a file dragged
    /// into a console arrives in quotes; PowerShell puts "&amp; " in front of it), and SCPSL.exe, the SCPSL_Data folder or
    /// boot.config in it taken to mean the game folder they belong to. No file is checked here.
    /// </summary>
    public static string? Clean(string? input)
    {
        if (input == null) return null;
        string p = input.Trim();
        if (p.StartsWith("& ", StringComparison.Ordinal)) p = p[2..].TrimStart();
        p = p.Trim('"', '\'').Trim();
        p = TrimEnd(p);
        if (p.Length == 0) return null;
        if (Last(p).Equals("boot.config", StringComparison.OrdinalIgnoreCase)) p = Parent(p);
        if (Last(p).Equals("SCPSL.exe", StringComparison.OrdinalIgnoreCase)) p = Parent(p);
        if (Last(p).Equals("SCPSL_Data", StringComparison.OrdinalIgnoreCase)) p = Parent(p);
        return p.Length == 0 ? null : p;
    }

    /// <summary>"auto", "steam" or "default": back to the folder Steam has the game in.</summary>
    public static bool MeansAuto(string? input)
        => input?.Trim().ToLowerInvariant() is "a" or "auto" or "steam" or "default" or "reset";

    private static string TrimEnd(string p)
    {
        // Keep a drive root's separator ("C:\") and a lone "/".
        while (p.Length > 1 && (p[^1] == '\\' || p[^1] == '/') && !(p.Length == 3 && p[1] == ':')) p = p[..^1];
        return p;
    }

    private static string Last(string p)
    {
        int i = p.LastIndexOfAny(new[] { '\\', '/' });
        return i < 0 ? p : p[(i + 1)..];
    }

    private static string Parent(string p)
    {
        int i = p.LastIndexOfAny(new[] { '\\', '/' });
        if (i <= 0) return "";
        string parent = p[..i];
        // "E:\SCPSL.exe" is in "E:\", not in "E:" (the current folder on drive E).
        return parent.Length == 2 && parent[1] == ':' ? parent + p[i] : TrimEnd(parent);
    }
}
