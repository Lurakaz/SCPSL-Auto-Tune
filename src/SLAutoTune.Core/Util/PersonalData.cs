using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Keeps personal details out of every file the tool writes into the results folder, as it writes them: IP addresses
/// (the benchmark server prints your public IPv4 or IPv6 address; registry.txt names every server you joined), SteamIDs
/// and other account IDs, Steam and in-game names, the game server's sign-in serials, and the Windows user and PC name
/// (in paths too). What the reports need
/// (settings, FPS, hardware, the game's own messages) stays, with "[ip]", "[steamid]", "[name]", "[user]", "[pc]",
/// "[id]" or "[hidden]" in place of the detail.
/// <para>
/// One instance per session: it learns the names the logs print (Steam name, in-game nickname) from the lines that
/// name them, and hides them wherever they appear later (Player.log lists the players by name alone).
/// </para>
/// </summary>
public sealed partial class PersonalData
{
    public const string Ip = "[ip]", SteamId = "[steamid]", Name = "[name]", User = "[user]", Pc = "[pc]", Hidden = "[hidden]", Id = "[id]";

    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly string? _windowsUser;
    private readonly string? _pcName;

    /// <param name="windowsUser">The Windows user name, hidden in logs (it is always hidden in paths).</param>
    /// <param name="pcName">The PC's name, hidden in logs.</param>
    public PersonalData(string? windowsUser = null, string? pcName = null)
    {
        _windowsUser = windowsUser;
        _pcName = pcName;
    }

    /// <summary>The names learned so far (for tests).</summary>
    public IReadOnlyCollection<string> Names
    {
        get { lock (_lock) return _names.ToList(); }
    }

    // ---- patterns -------------------------------------------------------------------------------------

    [GeneratedRegex(@"\b7656119\d{10}\b")]
    private static partial Regex SteamId64();

    [GeneratedRegex(@"\b\d{15,20}(?=@(?:discord|northwood|patreon)\b)")]
    private static partial Regex OtherIds();

    [GeneratedRegex(@"(?<![\d.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\d.]*\d)")]
    private static partial Regex Ipv4();

    /// <summary>
    /// Text that may be an IPv6 address (validated in <see cref="IsPersonalIpv6"/>): hex groups and colons, not part of a
    /// word, and not followed by more of them or by ".digit" (an IPv4-mapped address keeps its IPv4 part for that rule).
    /// </summary>
    [GeneratedRegex(@"(?<![0-9A-Za-z_:.])(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?![0-9A-Za-z_:]|\.\d)")]
    private static partial Regex Ipv6();

    /// <summary>Lines that talk about an address: only their IPs are hidden in the game's log (it prints versions that look alike).</summary>
    [GeneratedRegex(@"(?i)\b(ip|ips|ipv4|ipv6|address|endpoint|connect\w*|server list|public|external|remote|host\w*|joined?|lobby)\b")]
    private static partial Regex AddressLine();

    [GeneratedRegex(@"(?i)(serial number:\s*)(?!\[hidden\])\S+")]
    private static partial Regex Serial();

    /// <summary>"C:\Users\Name\", "C:/Users/Name/", "C:\\Users\\Name\\" (JSON).</summary>
    [GeneratedRegex(@"(?i)(\b[a-z]:(?:\\\\|\\|/)users(?:\\\\|\\|/))(?!\[user\])([^\\/""\r\n<>|?*:]+)")]
    private static partial Regex UserPath();

    // Lines that name a player: the name is hidden right there (any length), and learned to be hidden elsewhere.
    [GeneratedRegex(@"(Started Steam Client \()(.+?)( - (?:7656119\d{10}|\[steamid\])\))")]
    private static partial Regex SteamClientLine();

    [GeneratedRegex(@"(Owner:)(.+?)( \((?:7656119\d{10}|\[steamid\])\))")]
    private static partial Regex OwnerLine();

    [GeneratedRegex(@"(Nickname of \S+@\w+ is now )(.+?)(\.?\r?)$", RegexOptions.Multiline)]
    private static partial Regex NicknameLine();

    [GeneratedRegex(@"(\bHi )(.+?)(! You have been authenticated)")]
    private static partial Regex GreetingLine();

    /// <summary>The bench plugin's status line of a join, as plugins before 1.6 wrote it ("joined Name | utc=...").</summary>
    [GeneratedRegex(@"^(joined )(.+?)( \| utc=)", RegexOptions.Multiline)]
    private static partial Regex JoinedStatusLine();

    /// <summary>Lines inside the member list that are the game's own (another thread's line), not a name.</summary>
    [GeneratedRegex(@"^\[T\d+\] |\[DEBUG_|<color=")]
    private static partial Regex NotAName();

    private static Regex[] NamedLines => new[] { SteamClientLine(), OwnerLine(), NicknameLine(), GreetingLine(), JoinedStatusLine() };

    /// <summary>The lobby's member list in Player.log: "Members(1/20):", then one name per line.</summary>
    [GeneratedRegex(@"^Members\((\d+)/\d+\):\s*$")]
    private static partial Regex MembersLine();

    /// <summary>
    /// Player.log's "Build: ..." and "Build GUID: ..." lines: the game prints boot.config's build-guid there, which holds a
    /// build name instead of the game's GUID when you set one (Build name, menu 12).
    /// </summary>
    [GeneratedRegex(@"^(Build(?: GUID)?: )(.+?)(\r?)$", RegexOptions.Multiline)]
    private static partial Regex BuildLine();

    /// <summary>boot.config's build-guid line, as Unity reads it (spaces around '=' and the value trimmed, any case).</summary>
    [GeneratedRegex(@"^([ \t]*build-guid[ \t]*=[ \t]*)(.*?)([ \t]*\r?)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex BootBuildGuid();

    /// <summary>The game's own build GUID: 32 hex digits.</summary>
    [GeneratedRegex(@"^[0-9A-Fa-f]{32}$")]
    private static partial Regex ShippedGuid();

    /// <summary>registry.txt: the in-game nickname line ("13nickname::-%(|::Name").</summary>
    [GeneratedRegex(@"^(\d\dnickname::-%\(\|::)(.*?)(\r?)$", RegexOptions.Multiline)]
    private static partial Regex RegistryNickname();

    /// <summary>
    /// registry.txt: a server-specific setting ("07SrvSp_146.59.52.161_1_0::-%(|::0"): the address of a server you joined
    /// in its key, and in its value what you chose or typed there.
    /// </summary>
    [GeneratedRegex(@"^(\d\dSrvSp_)([^_\r\n]*)(_[^\r\n]*?::-%\(\|::)(.*?)(\r?)$", RegexOptions.Multiline)]
    private static partial Regex RegistryServerSetting();

    /// <summary>A setting's value that is a number or true/false (or empty): nothing anyone typed.</summary>
    [GeneratedRegex(@"^(?:-?\d+(?:\.\d+)?(?:[eE][-+]?\d+)?|true|false|True|False)?$")]
    private static partial Regex PlainValue();

    /// <summary>Windows user, PC and player names too common to hide as words (they stay hidden where a line names them).</summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "users", "admin", "administrator", "owner", "player", "players", "home", "public", "default", "guest", "steam",
        "server", "game", "the", "and", "you", "name", "test", "unity", "local", "client", "host", "null", "none", "true", "false",
    };

    // ---- what a file gets ----------------------------------------------------------------------------

    /// <summary>
    /// Text the tool writes itself (reports, session and summary JSON): account IDs, sign-in serials, Windows user
    /// names in paths and IP addresses on lines about an address. Names are not looked for: these files never hold one,
    /// and a name can be a word they use.
    /// </summary>
    public static string Clean(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = Structural(text);
        return HideIps(text, allIps: false);
    }

    /// <summary>One line of the benchmark server's log: every IP address but loopback is hidden, and the names it learns too.</summary>
    public string ServerLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return line;
        string s = Structural(line);
        s = HideNamedLines(s, learn: true);
        s = HideLearned(s);
        return HideIps(s, allIps: true);
    }

    /// <summary>
    /// A game log (Player.log) or another log the tool keeps (status lines): the names it prints are learned first and
    /// then hidden everywhere in it, with the lobby's member list; IP addresses on lines about an address.
    /// </summary>
    public string Log(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        Learn(text);
        string s = Structural(text);
        s = BuildLine().Replace(s, m => IsBuildName(m.Groups[2].Value) ? m.Groups[1].Value + Name + m.Groups[3].Value : m.Value);
        s = HideNamedLines(s, learn: false);
        s = HideMembers(s);
        s = HideLearned(s);
        return HideIps(s, allIps: false);
    }

    /// <summary>
    /// SCP:SL's registry.txt as a copy for the results folder: the in-game nickname hidden, and in the server-specific
    /// settings the address of each server you joined and any text you typed there (none of them a graphics or game
    /// setting); every other byte as it was (the restore uses its own copy, kept outside the results folder).
    /// </summary>
    public static byte[] Registry(byte[] bytes)
        => Rewrite(bytes, text =>
        {
            text = RegistryNickname().Replace(text, m => m.Groups[1].Value + (m.Groups[2].Value.Length > 0 ? Name : "") + m.Groups[3].Value);
            text = RegistryServerSetting().Replace(text, m => m.Groups[1].Value + (m.Groups[2].Value.Length > 0 ? Ip : "") + m.Groups[3].Value +
                                                              (PlainValue().IsMatch(m.Groups[4].Value) ? m.Groups[4].Value : Hidden) + m.Groups[5].Value);
            return HideIpsIn(text);   // an address anywhere else
        });

    /// <summary>
    /// boot.config as a copy for the results folder: a build name in its build-guid line (yours, from Build name, or
    /// one another program or guide wrote) hidden, the game's own GUID and every other byte as they were (the restore
    /// uses its own copy, kept outside the results folder).
    /// </summary>
    public static byte[] BootConfig(byte[] bytes)
        => Rewrite(bytes, text => BootBuildGuid().Replace(text, m => IsBuildName(m.Groups[2].Value) ? m.Groups[1].Value + Name + m.Groups[3].Value : m.Value));

    /// <summary>A build-guid value that is not the game's GUID (and not empty or already hidden): a build name.</summary>
    private static bool IsBuildName(string value)
    {
        string v = value.Trim();
        return v.Length > 0 && v != Name && !ShippedGuid().IsMatch(v);
    }

    /// <summary>
    /// <paramref name="change"/> applied to a UTF-8 file's text: the same array back when nothing changed, a byte order
    /// mark kept.
    /// </summary>
    private static byte[] Rewrite(byte[] bytes, Func<string, string> change)
    {
        bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        int skip = bom ? 3 : 0;
        string text = Encoding.UTF8.GetString(bytes, skip, bytes.Length - skip);
        string after = change(text);
        if (after == text) return bytes;
        var body = new UTF8Encoding(false).GetBytes(after);
        return bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray() : body;
    }

    /// <summary>The nickname a registry.txt holds (to hide it in the logs too), or null.</summary>
    public static string? RegistryNicknameOf(byte[]? bytes)
    {
        if (bytes == null) return null;
        var m = RegistryNickname().Match(Encoding.UTF8.GetString(bytes));
        return m.Success && m.Groups[2].Value.Trim().Length > 0 ? m.Groups[2].Value.Trim() : null;
    }

    /// <summary>Learns <paramref name="name"/> (a player's name known from elsewhere) to hide it in the logs.</summary>
    public void LearnName(string? name)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name == Name) return;
        lock (_lock) _names.Add(name);
    }

    /// <summary>Learns the names <paramref name="text"/> prints on the lines that name a player.</summary>
    public void Learn(string text)
    {
        foreach (var re in NamedLines)
            foreach (Match m in re.Matches(text))
                LearnName(m.Groups[2].Value);
        foreach (Match m in RegistryNickname().Matches(text))
            LearnName(m.Groups[2].Value);
        if (!text.Contains("Members(", StringComparison.Ordinal)) return;
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var mm = MembersLine().Match(lines[i].TrimEnd('\r'));
            if (!mm.Success || !int.TryParse(mm.Groups[1].Value, out int n)) continue;
            for (int k = 1; k <= n && i + k < lines.Length; k++)
                if (MemberName(lines[i + k]) is string name) LearnName(name);
        }
    }

    /// <summary>A line of the lobby's member list as a name, or null when it is the game's own line (Steam names are at most 32 characters).</summary>
    private static string? MemberName(string line)
    {
        string l = line.TrimEnd('\r');
        return l.Trim().Length == 0 || l.Length > 64 || NotAName().IsMatch(l) ? null : l;
    }

    // ---- the parts ------------------------------------------------------------------------------------

    /// <summary>IDs, serials and user paths: details with a shape of their own, hidden wherever they are.</summary>
    private static string Structural(string text)
    {
        text = SteamId64().Replace(text, SteamId);
        text = OtherIds().Replace(text, Id);
        text = Serial().Replace(text, m => m.Groups[1].Value + Hidden);
        return UserPath().Replace(text, m => m.Groups[1].Value + User);
    }

    private string HideNamedLines(string text, bool learn)
    {
        string One(Match m)
        {
            if (learn) LearnName(m.Groups[2].Value);
            return m.Groups[1].Value + Name + m.Groups[3].Value;
        }
        foreach (var re in NamedLines)
            text = re.Replace(text, One);
        return text;
    }

    /// <summary>The lines after "Members(n/m):" are n player names: each is hidden whole.</summary>
    private static string HideMembers(string text)
    {
        if (!text.Contains("Members(", StringComparison.Ordinal)) return text;
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var mm = MembersLine().Match(lines[i].TrimEnd('\r'));
            if (!mm.Success || !int.TryParse(mm.Groups[1].Value, out int n)) continue;
            for (int k = 1; k <= n && i + k < lines.Length; k++)
            {
                string l = lines[i + k];
                if (MemberName(l) != null) lines[i + k] = Name + (l.EndsWith('\r') ? "\r" : "");
            }
        }
        return string.Join('\n', lines);
    }

    private string HideLearned(string text)
    {
        List<string> names;
        lock (_lock) names = _names.ToList();
        foreach (var n in names.Where(Hideable).Distinct().OrderByDescending(n => n.Length))
            text = ReplaceWord(text, n, Name);
        if (_windowsUser != null && Hideable(_windowsUser)) text = ReplaceWord(text, _windowsUser, User);
        if (_pcName != null && Hideable(_pcName)) text = ReplaceWord(text, _pcName, Pc);
        return text;
    }

    /// <summary>A name long and rare enough to hide wherever it appears as a word.</summary>
    private static bool Hideable(string name) => name.Length >= 3 && !CommonWords.Contains(name) && name != Name;

    /// <summary>
    /// IP addresses: with <paramref name="allIps"/> every one but loopback and "any" (the benchmark server's log), else
    /// only on lines about an address (the game's log prints driver and file versions that look like IPv4 addresses).
    /// </summary>
    private static string HideIps(string text, bool allIps)
    {
        if (allIps) return HideIpsIn(text);
        if (!text.Contains('.') && !text.Contains(':')) return text;
        var lines = text.Split('\n');
        bool changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            if (!AddressLine().IsMatch(lines[i])) continue;
            var after = HideIpsIn(lines[i]);
            if (after != lines[i]) { lines[i] = after; changed = true; }
        }
        return changed ? string.Join('\n', lines) : text;
    }

    private static string HideIpsIn(string text)
    {
        if (text.Contains('.'))
        {
            text = Ipv4().Replace(text, m =>
            {
                var o = Enumerable.Range(1, 4).Select(i => int.Parse(m.Groups[i].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                if (o.Any(x => x > 255) || o[0] == 127 || o.All(x => x == 0)) return m.Value;
                return Ip;
            });
        }
        if (text.Contains(':'))
            text = Ipv6().Replace(text, m => IsPersonalIpv6(m.Value) ? Ip : m.Value);
        return text;
    }

    /// <summary>
    /// A real IPv6 address other than loopback or "any", with at least three groups written out and one of three or more
    /// digits: clock times ("09:01:32") and short hex pairs are not addresses.
    /// </summary>
    public static bool IsPersonalIpv6(string s)
    {
        var groups = s.Split(':');
        if (groups.Count(g => g.Length > 0) < 3 || !groups.Any(g => g.Length >= 3)) return false;
        if (!IPAddress.TryParse(s, out var a) || a.AddressFamily != AddressFamily.InterNetworkV6) return false;
        return !IPAddress.IsLoopback(a) && !a.Equals(IPAddress.IPv6Any);
    }

    /// <summary>Every <paramref name="word"/> not inside a longer word (a name "Lunar" leaves "Lunaria" alone).</summary>
    private static string ReplaceWord(string text, string word, string with)
        => Regex.Replace(text, @"(?<![\p{L}\p{N}_])" + Regex.Escape(word) + @"(?![\p{L}\p{N}_])", with,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
