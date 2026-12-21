using System.Globalization;
using System.Text;
using SLAutoTune.Core.Config;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Settings other programs keep for SCPSL.exe that change its priorities or CPUs: Process Lasso's rules, a Steam launch
/// option with Windows' start command, Windows' Image File Execution Options. Parsing only: Game priority shows them
/// as conflicts and asks before it overrides one.
/// </summary>
public static class ForeignPriorityRules
{
    /// <summary>One rule for the game: what it sets (<see cref="Setting"/>), to what (<see cref="Value"/>).</summary>
    public sealed record Rule(string Setting, string Key, string Value, bool Priority, bool Cpus);

    /// <summary>
    /// The rules in Process Lasso's prolasso.ini that match <paramref name="exeName"/> (by name or wildcard): CPU, I/O,
    /// GPU and memory priority, priority boost, efficiency mode, and CPU affinity or CPU sets. Process Lasso lists them
    /// as "name,value,name,value" (older versions with ';').
    /// </summary>
    public static List<Rule> ProcessLasso(string iniText, string exeName = "scpsl.exe")
    {
        var rules = new List<Rule>();
        foreach (var raw in iniText.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';' or '[') continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..];
            var kind = Kind(key);
            if (kind == null) continue;
            var tokens = value.Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                if (!Matches(tokens[i], exeName)) continue;
                var values = new List<string>();
                int j = i + 1;
                for (; j < tokens.Length && !LooksLikeProcess(tokens[j]); j++)
                    if (tokens[j].Length > 0) values.Add(tokens[j]);
                rules.Add(new Rule(kind.Value.Setting, key, string.Join(",", values), kind.Value.Priority, kind.Value.Cpus));
                i = j - 1;
            }
        }
        return rules;
    }

    /// <summary>A rule in words: "CPU priority Normal", "I/O priority Low", "CPUs 0-15".</summary>
    public static string Words(Rule rule)
    {
        string v = rule.Value.Trim();
        switch (rule.Setting)
        {
            case "CPU affinity":
            {
                // "group,CPUs" (DefaultAffinitiesEx) or just the CPUs.
                var parts = v.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && int.TryParse(parts[0], out int group) && parts[1].Length > 0)
                    return group == 0 ? $"CPUs {parts[1]}" : $"CPUs {parts[1]} (group {group})";
                return parts.Length == 1 && v.Length > 0 ? $"CPUs {v}" : $"CPU affinity {v}".Trim();
            }
            case "I/O priority":
                // Windows' numbers: 0 very low, 1 low, 2 normal, 3 high.
                return "I/O priority " + (v switch { "0" => "Very low", "1" => "Low", "2" => "Normal", "3" => "High", _ => UiText.Cap(v) });
            case "CPU priority":
            case "GPU priority":
            case "memory priority":
                return $"{rule.Setting} {UiText.Cap(v)}".Trim();
            default:
                return $"{rule.Setting} {v}".Trim();
        }
    }

    private static (string Setting, bool Priority, bool Cpus)? Kind(string key)
    {
        string k = key.ToLowerInvariant();
        if (k == "defaultpriorities") return ("CPU priority", true, false);
        if (k.Contains("iopriorit")) return ("I/O priority", true, false);
        if (k.Contains("gpupriorit")) return ("GPU priority", true, false);
        if (k.Contains("memorypriorit")) return ("memory priority", true, false);
        if (k.Contains("threadpriorityboost")) return ("priority boost", true, false);
        if (k.Contains("efficiencymode")) return ("efficiency mode", true, false);
        if (k.StartsWith("defaultaffinities", StringComparison.Ordinal)) return ("CPU affinity", false, true);
        if (k.Contains("cpuset")) return ("CPU sets", false, true);
        return null;
    }

    /// <summary>
    /// The rule sets something other than Game priority would (<paramref name="high"/>: high priority;
    /// <paramref name="mask"/>: these CPUs, 0 for none): a CPU, I/O or GPU priority rule of High, or an affinity rule of
    /// the same CPUs, sets the same and does not conflict. Rules that cannot be read as the same count as different.
    /// </summary>
    public static bool Differs(Rule rule, bool high, ulong mask)
    {
        string v = rule.Value.Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        switch (rule.Setting)
        {
            case "CPU priority":
            case "GPU priority":
                return !(high && v == "high");
            case "I/O priority":
                // Process Lasso keeps I/O priorities as Windows' numbers (0 very low ... 2 normal, 3 high).
                return !(high && v is "3" or "high");
            case "CPU affinity":
            {
                // "group,CPUs" (DefaultAffinitiesEx) or just the CPUs; Game priority uses group 0.
                var parts = v.Split(',');
                string cpus = parts.Length == 2 && parts[0] == "0" ? parts[1] : parts.Length == 1 ? parts[0] : "";
                return !(mask != 0 && cpus.Length > 0 && CpuAffinity.TryParseSet(cpus, out var m) && m == mask);
            }
            default:
                return true;
        }
    }

    /// <summary>A rule's process: "scpsl.exe", a path ending in it, or a wildcard ("scpsl*", "*.exe" matches too).</summary>
    public static bool Matches(string token, string exeName)
    {
        string t = token.Trim().Trim('"').ToLowerInvariant();
        int slash = t.LastIndexOfAny(new[] { '\\', '/' });
        if (slash >= 0) t = t[(slash + 1)..];
        string exe = exeName.ToLowerInvariant();
        if (t == exe) return true;
        if (!t.Contains('*') && !t.Contains('?')) return false;
        return Wildcard(t, exe);
    }

    private static bool Wildcard(string pattern, string text)
    {
        // Classic * and ? matching (iterative, with backtracking to the last star).
        int p = 0, s = 0, star = -1, mark = 0;
        while (s < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[s])) { p++; s++; }
            else if (p < pattern.Length && pattern[p] == '*') { star = p++; mark = s; }
            else if (star >= 0) { p = star + 1; s = ++mark; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    /// <summary>A token that starts the next rule: a program name ("discord.exe", "svchost.exe (group)", "game*").</summary>
    private static bool LooksLikeProcess(string token)
        => token.Contains(".exe", StringComparison.OrdinalIgnoreCase) || token.Contains('*') || token.Contains('?');

    /// <summary>What a Steam launch option with Windows' start command sets: CPUs (/affinity) and a priority (/high...).</summary>
    public sealed record StartOptions(ulong? AffinityMask, string? Priority)
    {
        public bool Any => AffinityMask != null || Priority != null;
    }

    private static readonly string[] StartPriorities = { "low", "belownormal", "normal", "abovenormal", "high", "realtime" };

    /// <summary>
    /// The CPUs and priority a launch option such as <c>cmd /c start "" /affinity FFFC /high %command%</c> sets (the
    /// options of the start command before the program it starts); nothing for a launch option without start.
    /// </summary>
    public static StartOptions LaunchOption(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new StartOptions(null, null);
        var tokens = Tokens(text);
        int start = tokens.FindIndex(t => t.Equals("start", StringComparison.OrdinalIgnoreCase));
        if (start < 0) return new StartOptions(null, null);
        ulong? mask = null;
        string? priority = null;
        for (int i = start + 1; i < tokens.Count; i++)
        {
            string t = tokens[i];
            if (t.Contains("%command%", StringComparison.OrdinalIgnoreCase)) break;
            if (!t.StartsWith('/')) continue;
            string flag = t[1..].ToLowerInvariant();
            if (flag == "affinity" && i + 1 < tokens.Count)
            {
                if (CpuAffinity.TryParseHex(tokens[i + 1], out var m) && m != 0) mask = m;
                i++;
            }
            else if (flag is "d" or "node") i++;   // these take a value
            else if (StartPriorities.Contains(flag)) priority = flag;
        }
        return new StartOptions(mask, priority);
    }

    /// <summary>Splits on spaces, keeping quoted parts together (the quotes stay on the token).</summary>
    private static List<string> Tokens(string text)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;
        foreach (char c in text)
        {
            if (c == '"') quoted = !quoted;
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (sb.Length > 0) { list.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) list.Add(sb.ToString());
        return list;
    }

    /// <summary>"Low", "Below normal", "Normal", "Above normal", "High", "Realtime" for start's priority options.</summary>
    public static string StartPriorityName(string flag) => flag switch
    {
        "low" => "Low",
        "belownormal" => "Below normal",
        "normal" => "Normal",
        "abovenormal" => "Above normal",
        "high" => "High",
        "realtime" => "Realtime",
        _ => flag,
    };

    /// <summary>The CPU priority of Image File Execution Options' CpuPriorityClass value (1 Low ... 6 Above normal).</summary>
    public static string IfeoCpuName(int v) => v switch
    {
        1 => "Low",
        2 => "Normal",
        3 => "High",
        4 => "Realtime",
        5 => "Below normal",
        6 => "Above normal",
        _ => "value " + v.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// What Image File Execution Options' PerfOptions values change against high priority: a CPU priority other than
    /// High, an I/O priority below Normal, a memory priority below Normal (5). Windows applies them when the process
    /// starts, to every SCPSL.exe (the dedicated server too).
    /// </summary>
    public static List<string> IfeoAgainstHigh(int? cpuPriorityClass, int? ioPriority, int? pagePriority)
    {
        var list = new List<string>();
        if (cpuPriorityClass is int c && c != 3) list.Add("CPU priority " + IfeoCpuName(c));
        if (ioPriority is int io && io < GamePriority.IoNormal) list.Add("I/O priority " + GamePriority.IoName(io));
        if (pagePriority is int pg && pg < 5) list.Add("memory priority " + pg.ToString(CultureInfo.InvariantCulture) + " (normal is 5)");
        return list;
    }
}
