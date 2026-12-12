using System.Text.RegularExpressions;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Hides personal details in the files of a results folder, so a folder can be shared as it is: IP addresses (the
/// benchmark server prints your public one), SteamIDs and other account IDs, Steam and in-game names, the game server's
/// sign-in serials, and the Windows user and PC name (in paths too). What the reports need (settings, FPS, hardware,
/// the game's own messages) stays.
/// </summary>
public static partial class Redactor
{
    public const string Ip = "[ip]", SteamId = "[steamid]", Name = "[name]", User = "[user]", Pc = "[pc]", Hidden = "[hidden]";

    [GeneratedRegex(@"\b7656119\d{10}\b")]
    private static partial Regex SteamId64();

    [GeneratedRegex(@"\b\d{15,20}(?=@(?:discord|northwood|patreon)\b)")]
    private static partial Regex OtherIds();

    [GeneratedRegex(@"(?<![\d.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\d.]*\d)")]
    private static partial Regex Ipv4();

    /// <summary>Lines that talk about an address: only their IPs are hidden in the game's log (it prints versions that look alike).</summary>
    [GeneratedRegex(@"(?i)\b(ip|ips|address|endpoint|connect\w*|server list|public|external|remote|host\w*|joined?|lobby)\b")]
    private static partial Regex AddressLine();

    [GeneratedRegex(@"(?i)(serial number:\s*)\S+")]
    private static partial Regex Serial();

    /// <summary>"C:\Users\Name\", "C:/Users/Name/", "C:\\Users\\Name\\" (JSON).</summary>
    [GeneratedRegex(@"(?i)(\b[a-z]:(?:\\\\|\\|/)users(?:\\\\|\\|/))(?!\[user\])([^\\/""\r\n<>|?*:]+)")]
    private static partial Regex UserPath();

    [GeneratedRegex(@"Started Steam Client \((.+?) - 7656119\d{10}\)")]
    private static partial Regex SteamClientName();

    [GeneratedRegex(@"Owner:(.+?) \(7656119\d{10}\)")]
    private static partial Regex OwnerName();

    [GeneratedRegex(@"Nickname of \S+@\w+ is now (.+?)\.?\r?$", RegexOptions.Multiline)]
    private static partial Regex NicknameChange();

    /// <summary>registry.txt: the in-game nickname line ("13nickname::-%(|::Name").</summary>
    [GeneratedRegex(@"^(\d\dnickname::-%\(\|::)(.*?)(\r?)$", RegexOptions.Multiline)]
    private static partial Regex RegistryNickname();

    /// <summary>The Steam and in-game names a log or registry.txt names (to hide wherever they appear in the logs).</summary>
    public static IEnumerable<string> Names(string text)
    {
        foreach (var re in new[] { SteamClientName(), OwnerName(), NicknameChange() })
            foreach (Match m in re.Matches(text))
                yield return m.Groups[1].Value.Trim();
        foreach (Match m in RegistryNickname().Matches(text))
            yield return m.Groups[2].Value.Trim();
    }

    /// <summary>
    /// <paramref name="text"/> with personal details hidden. <paramref name="names"/> (and the user and PC names) are
    /// replaced only where <paramref name="names"/> is given (the logs and registry.txt, where they appear: reports and
    /// session files never hold them, and a name can be a word they use). IP addresses: every one but 127.x.x.x and
    /// 0.0.0.0 with <paramref name="allIps"/> (the benchmark server's log), else only on lines about an address.
    /// </summary>
    public static string Redact(string text, IReadOnlyCollection<string>? names, bool allIps, string? windowsUser = null, string? pcName = null)
    {
        text = SteamId64().Replace(text, SteamId);
        text = OtherIds().Replace(text, "[id]");
        text = Serial().Replace(text, m => m.Groups[1].Value + Hidden);
        text = UserPath().Replace(text, m => m.Groups[1].Value + User);
        if (names != null)
        {
            text = RegistryNickname().Replace(text, m => m.Groups[1].Value + (m.Groups[2].Value.Length > 0 ? Name : "") + m.Groups[3].Value);
            foreach (var n in names.Where(n => n.Length >= 3).Distinct().OrderByDescending(n => n.Length))
                text = ReplaceWord(text, n, Name);
            if (windowsUser is { Length: >= 3 } && !CommonWords.Contains(windowsUser)) text = ReplaceWord(text, windowsUser, User);
            if (pcName is { Length: >= 3 } && !CommonWords.Contains(pcName)) text = ReplaceWord(text, pcName, Pc);
        }
        return HideIps(text, allIps);
    }

    /// <summary>Windows user and PC names too common to hide as words (they stay hidden in paths).</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
        { "user", "users", "admin", "administrator", "owner", "player", "home", "public", "default", "guest", "steam", "server", "game" };

    private static string HideIps(string text, bool allIps)
    {
        if (!text.Contains('.')) return text;
        string One(Match m)
        {
            var o = Enumerable.Range(1, 4).Select(i => int.Parse(m.Groups[i].Value)).ToArray();
            if (o.Any(x => x > 255) || o[0] == 127 || o.All(x => x == 0)) return m.Value;
            return Ip;
        }
        if (allIps) return Ipv4().Replace(text, One);
        var lines = text.Split('\n');
        bool changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!AddressLine().IsMatch(lines[i]) || !Ipv4().IsMatch(lines[i])) continue;
            var after = Ipv4().Replace(lines[i], One);
            if (after != lines[i]) { lines[i] = after; changed = true; }
        }
        return changed ? string.Join('\n', lines) : text;
    }

    /// <summary>Every <paramref name="word"/> not inside a longer word (a name "Lunar" leaves "Lunaria" alone).</summary>
    private static string ReplaceWord(string text, string word, string with)
        => Regex.Replace(text, @"(?<![\p{L}\p{N}_])" + Regex.Escape(word) + @"(?![\p{L}\p{N}_])", with, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
