using SLAutoTune.Core.Config;

namespace SLAutoTune.Core.Util;

/// <summary>Text on screen: labels and descriptions begin with a capital letter, names written in lower case stay so.</summary>
public static class UiText
{
    /// <summary>Characters that make a first word a name, not a word: "boot.config", "key=value", a path, "w4,m6", "+0.5%".</summary>
    private static readonly char[] NameChars = { '.', '=', '/', '\\', '_', ',', '+', '<', '>', '[', ']', '{', '}', '\'', '"', '`', '%', '#', '@' };

    /// <summary>Hyphenated names that are written in lower case: every boot.config key, the tools' commands.</summary>
    private static readonly HashSet<string> LowerNames = new(
        BootKeys.All.Select(k => k.Key).Concat(BootKeys.NoConsumer.Select(k => k.Key))
            .Concat(new[] { "scpsl-auto-tune", "slperf-bench", "build-guid" }),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The text with its first letter in upper case: "keeps 4 job workers" becomes "Keeps 4 job workers". Left as it is
    /// when it begins with something else than a lower-case letter (a space included), or with a name written in lower
    /// case: a file ("boot.config"), a boot.config key ("job-worker-count"), a command ("scpsl-auto-tune"), an option
    /// ("--full"), a config's short name ("vulkan w4 m6", "dx11 current") or a word with a capital inside ("iGPU").
    /// </summary>
    public static string Cap(string? s)
    {
        if (string.IsNullOrEmpty(s) || !char.IsLower(s[0])) return s ?? "";
        int end = s.IndexOf(' ');
        string word = (end < 0 ? s : s[..end]).TrimEnd(':', ';', '.', ',', ')', '!', '?');
        if (word.Length == 0 || word.IndexOfAny(NameChars) >= 0 || word.Any(char.IsDigit) || word.Skip(1).Any(char.IsUpper))
            return s;
        if (word.Contains('-') && (word.StartsWith("--", StringComparison.Ordinal) || LowerNames.Contains(word)))
            return s;
        if (word == "vulkan" && end > 0)
        {
            // A config's short name: "vulkan w4 m6", "vulkan stock", "vulkan current".
            string next = s[(end + 1)..].Split(' ')[0];
            if (next is "stock" or "current" || (next.Length > 1 && next[0] is 'w' or 'm' && char.IsDigit(next[1])))
                return s;
        }
        return char.ToUpperInvariant(s[0]) + s[1..];
    }
}
