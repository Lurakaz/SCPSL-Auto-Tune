using System.Text;
using SLAutoTune.Core.Config;

namespace SLAutoTune.Game;

/// <summary>
/// Checks which boot.config keys this Unity build knows, by scanning UnityPlayer.dll for the key strings.
/// (Example: gc-max-time-slice exists in the server build but not in the client, so the client ignores it.)
/// </summary>
public static class UnityKeyScanner
{
    /// <summary>Every key the tool may write or report on: core, extra parameters, the full reference.</summary>
    private static IReadOnlyList<string> KeyList()
        => ManagedKeys.All.Concat(BootKeys.ScanList()).Append("gc-max-time-slice").Append("gc-helper-count")
                          .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static string ListHash(IReadOnlyList<string> keys)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", keys))), 0, 8);

    /// <summary>Keys present in UnityPlayer.dll (case-insensitive set). Cached by file size, time and key list.</summary>
    public static HashSet<string> Scan(GameInstall game, ToolState state)
    {
        var keys = KeyList();
        string listHash = ListHash(keys);
        var fi = new FileInfo(game.UnityPlayerPath);
        if (!fi.Exists) return new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
        if (state.UnityKeys is { } cached && cached.Size == fi.Length && cached.MtimeUtc == fi.LastWriteTimeUtc && cached.ListHash == listHash)
            return new HashSet<string>(cached.Present, StringComparer.OrdinalIgnoreCase);

        var bytes = File.ReadAllBytes(fi.FullName);
        var present = new List<string>();
        foreach (var k in keys)
            if (ContainsCString(bytes, k)) present.Add(k);

        // Never conclude that everything is missing (packed or unusual build): fall back to "all supported".
        if (!present.Contains(ManagedKeys.JobWorkerCount) && !present.Contains(ManagedKeys.GfxThreadingMode))
            present = keys.ToList();

        state.UnityKeys = new ToolState.KeyScan { Size = fi.Length, MtimeUtc = fi.LastWriteTimeUtc, Present = present, ListHash = listHash };
        state.Save();
        return new HashSet<string>(present, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True if UnityPlayer.dll contains <paramref name="key"/> (as written, or in the reference's spelling).</summary>
    public static bool Contains(GameInstall game, string key)
    {
        var fi = new FileInfo(game.UnityPlayerPath);
        if (!fi.Exists) return true;
        var bytes = File.ReadAllBytes(fi.FullName);
        if (ContainsCString(bytes, key)) return true;
        var info = BootKeys.Find(key);
        return info != null && info.Key != key && ContainsCString(bytes, info.Key);
    }

    /// <summary>True if the ASCII string occurs NUL-terminated (a real C string, not a prefix of a longer one).</summary>
    public static bool ContainsCString(byte[] haystack, string s)
    {
        var needle = Encoding.ASCII.GetBytes(s + "\0");
        var span = haystack.AsSpan();
        int offset = 0;
        while (true)
        {
            int idx = span[offset..].IndexOf(needle);
            if (idx < 0) return false;
            int abs = offset + idx;
            if (abs == 0 || haystack[abs - 1] == 0 || !IsKeyChar(haystack[abs - 1])) return true;
            offset = abs + 1;
        }
    }

    private static bool IsKeyChar(byte b) => (b >= 'a' && b <= 'z') || (b >= '0' && b <= '9') || b == '-' || b == '_';
}
