using System.Globalization;

namespace SLAutoTune.Core.Util;

/// <summary>
/// The SCP:SL line a game or server belongs to: 14 (14.x: Unity 6000.0, LabAPI 1) or 15 (15.0 and later: Unity
/// 6000.4, LabAPI 2). The game only joins a server of its own line, and the benchmark plugin is built for one.
/// Both 14.x and 15.0 clients are IL2CPP builds, so the engine version is what tells them apart.
/// </summary>
public static class GameLine
{
    public const int L14 = 14, L15 = 15;

    /// <summary>
    /// The line of a game from its UnityPlayer.dll version ("6000.0.43f1 (97272b72f107)" is 14, "6000.4.11f1" is 15).
    /// Null when the version cannot be read.
    /// </summary>
    public static int? FromUnityVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        var parts = version.Trim().Split('.', ' ');
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int major)) return null;
        string minorDigits = new string(parts[1].TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(minorDigits, NumberStyles.None, CultureInfo.InvariantCulture, out int minor)) return null;
        if (major < 6000) return major >= 2000 ? L14 : null;   // 2021/2022 LTS: 13.x and older, same plugin generation as 14 (no LabAPI 2)
        if (major == 6000 && minor < 4) return L14;
        return L15;
    }

    /// <summary>The line of a server from its LabApi.dll major version (1: 14.x, 2 and later: 15.0 and later).</summary>
    public static int? FromLabApiMajor(int? major) => major switch
    {
        null => null,
        <= 1 => L14,
        _ => L15,
    };

    /// <summary>"15.0" or "14.x".</summary>
    public static string Name(int line) => line >= L15 ? "15.0" : "14.x";

    /// <summary>
    /// Why the game cannot play on the server, or null when it can (or either line is unknown: then the join itself
    /// tells).
    /// </summary>
    public static string? Mismatch(int? game, int? server) =>
        game is int g && server is int s && g != s
            ? $"the dedicated server is SCP:SL {Name(s)} and your game {Name(g)}: the game only joins a server of its own version"
            : null;
}

/// <summary>What SteamCMD's output says, in plain words.</summary>
public static class SteamCmdLog
{
    /// <summary>Its progress lines: "Update state (0x61) downloading, progress: 45.12 (123 / 456)" → 0.4512.</summary>
    public static double? Progress(string line)
    {
        int i = line.IndexOf("progress:", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        var rest = line[(i + 9)..].TrimStart();
        int end = 0;
        while (end < rest.Length && (char.IsDigit(rest[end]) || rest[end] == '.')) end++;
        return double.TryParse(rest[..end], NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? Math.Clamp(p / 100, 0, 1) : null;
    }

    /// <summary>SteamCMD updating itself: "[ 42%] Downloading update (6,213 of 58,421 KB)..." → 0.42.</summary>
    public static double? SelfUpdate(string line)
    {
        var t = line.TrimStart();
        if (!t.StartsWith('[')) return null;
        int pct = t.IndexOf("%]", StringComparison.Ordinal);
        if (pct < 2 || pct > 6) return null;
        return int.TryParse(t[1..pct].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int v) ? Math.Clamp(v / 100.0, 0, 1) : null;
    }

    /// <summary>What a progress line is doing: "downloading", "verifying install", "preallocating"...</summary>
    public static string? Stage(string line)
    {
        int i = line.IndexOf("Update state", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return null;
        int close = line.IndexOf(')', i);
        int comma = close < 0 ? -1 : line.IndexOf(',', close);
        if (close < 0 || comma < 0) return null;
        return line[(close + 1)..comma].Trim();
    }

    public static bool Succeeded(IEnumerable<string> lines, int appId) =>
        lines.Any(l => l.Contains("Success!", StringComparison.OrdinalIgnoreCase) && l.Contains(appId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));

    /// <summary>An error line of SteamCMD ("ERROR! Failed to install app ...", "Error! App '996560' state is 0x...").</summary>
    public static bool HasError(IEnumerable<string> lines) =>
        lines.Any(l => l.TrimStart().StartsWith("ERROR!", StringComparison.Ordinal) || l.TrimStart().StartsWith("Error!", StringComparison.Ordinal));

    /// <summary>True when trying again cannot help: a branch Steam does not give out, a full drive.</summary>
    public static bool Final(IEnumerable<string> lines) =>
        lines.Any(l => l.Contains("No subscription", StringComparison.OrdinalIgnoreCase) || l.Contains("Disk write failure", StringComparison.OrdinalIgnoreCase));

    /// <summary>The problem the output shows, explained (null if none it knows).</summary>
    public static string? Problem(IReadOnlyList<string> lines, string branch)
    {
        bool Has(string s) => lines.Any(l => l.Contains(s, StringComparison.OrdinalIgnoreCase));
        string? failed = lines.Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR! Failed to install app", StringComparison.OrdinalIgnoreCase)
                                                                      || l.StartsWith("Error! App", StringComparison.OrdinalIgnoreCase));
        if (Has("http error 0") || Has("Download failed: http error"))
            return "SteamCMD could not reach Steam's servers to update itself. On Windows this is usually fixed by turning on " +
                   "'Automatically detect settings' (Windows search: Internet Options, Connections, LAN settings); a firewall or antivirus " +
                   "blocking steamcmd.exe does the same.";
        if (Has("No subscription") || Has("Invalid Password") || Has("beta password"))
            return branch.Length > 0
                ? $"Steam does not give out the dedicated server's branch '{branch}' this way: the name is wrong, or it needs a password. " +
                  "Install 'SCP: Secret Laboratory Dedicated Server' in Steam (Library, Tools) and pick its beta there (Properties, Betas): " +
                  "the tool then uses Steam's copy."
                : "Steam refused to give out the dedicated server (No subscription).";
        if (Has("Disk write failure") || Has("Not enough disk space") || Has("disk space"))
            return "There is not enough free space on the drive (the server needs about 2 GB), or its folder cannot be written.";
        if (Has("Invalid platform"))
            return "Steam answered 'Invalid platform' for the dedicated server.";
        if (Has("Missing configuration"))
            return "Steam answered 'Missing configuration' (it usually goes away when tried again).";
        if (Has("No connection") || Has("Timeout") || Has("timed out") || Has("Connection failed"))
            return "SteamCMD lost the connection to Steam.";
        if (failed != null) return "SteamCMD: " + failed;
        return null;
    }
}
