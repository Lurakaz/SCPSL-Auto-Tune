using System.Text;

namespace SLAutoTune.Core.Util;

/// <summary>Minimal Valve KeyValues (VDF/ACF) text parser: quoted keys, quoted values, nested braces.</summary>
public sealed class VdfNode
{
    public string Value { get; set; } = "";
    public Dictionary<string, VdfNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsObject => Children.Count > 0 || _isObject;
    internal bool _isObject;

    public VdfNode? this[string key] => Children.TryGetValue(key, out var n) ? n : null;

    public string? Get(params string[] path)
    {
        VdfNode? n = this;
        foreach (var p in path)
        {
            n = n?[p];
            if (n == null) return null;
        }
        return n.IsObject ? null : n.Value;
    }
}

public static class Vdf
{
    public static VdfNode Parse(string text)
    {
        var root = new VdfNode { _isObject = true };
        int i = 0;
        ParseObject(text, ref i, root, topLevel: true);
        return root;
    }

    private static void ParseObject(string s, ref int i, VdfNode obj, bool topLevel)
    {
        while (true)
        {
            SkipWs(s, ref i);
            if (i >= s.Length) return;
            if (s[i] == '}')
            {
                i++;
                if (!topLevel) return;
                continue;
            }
            string? key = ReadToken(s, ref i);
            if (key == null) { i++; continue; }
            SkipWs(s, ref i);
            if (i < s.Length && s[i] == '{')
            {
                i++;
                var child = new VdfNode { _isObject = true };
                ParseObject(s, ref i, child, topLevel: false);
                obj.Children[key] = child;
            }
            else
            {
                string? value = ReadToken(s, ref i) ?? "";
                obj.Children[key] = new VdfNode { Value = value };
            }
        }
    }

    private static void SkipWs(string s, ref int i)
    {
        while (i < s.Length)
        {
            if (char.IsWhiteSpace(s[i])) { i++; continue; }
            if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n') i++;
                continue;
            }
            break;
        }
    }

    private static string? ReadToken(string s, ref int i)
    {
        if (i >= s.Length) return null;
        if (s[i] == '"')
        {
            i++;
            var sb = new StringBuilder();
            while (i < s.Length && s[i] != '"')
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    sb.Append(n switch { 'n' => '\n', 't' => '\t', '\\' => '\\', '"' => '"', _ => n });
                    i += 2;
                    continue;
                }
                sb.Append(s[i++]);
            }
            i++; // closing quote
            return sb.ToString();
        }
        if (s[i] == '{' || s[i] == '}') return null;
        int start = i;
        while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '{' && s[i] != '}' && s[i] != '"') i++;
        return s[start..i];
    }

    /// <summary>Library folder paths from steamapps/libraryfolders.vdf (new and old formats).</summary>
    public static List<string> LibraryPaths(VdfNode root)
    {
        var result = new List<string>();
        var lf = root["libraryfolders"] ?? root["LibraryFolders"];
        if (lf == null) return result;
        foreach (var (key, node) in lf.Children)
        {
            if (!int.TryParse(key, out _)) continue;
            if (node.IsObject)
            {
                var p = node.Get("path");
                if (!string.IsNullOrWhiteSpace(p)) result.Add(p);
            }
            else if (!string.IsNullOrWhiteSpace(node.Value))
            {
                result.Add(node.Value);
            }
        }
        return result;
    }
}
