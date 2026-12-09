using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SLAutoTune.Core.Util;

/// <summary>
/// Where and how the game crashed, as far as Windows or Unity recorded it.
/// </summary>
/// <param name="Source">"Windows" (the Application event log) or "Unity" (the game's crash report or Player.log).</param>
/// <param name="Module">The program file the crash happened in ("nvwgf2umx.dll", "UnityPlayer"), when known.</param>
/// <param name="Code">The exception code (0xC0000005...), when known.</param>
public sealed record CrashInfo(string Source, string? Module, int? Code);

/// <summary>
/// One of Windows' crash records: which program, its process id, when (UTC) and where it crashed, and the program's
/// full path (null when the record has none): a dedicated server is SCPSL.exe too.
/// </summary>
public sealed record AppCrashEvent(string AppName, long? ProcessId, DateTime? TimeUtc, CrashInfo Crash, string? AppPath = null);

/// <summary>
/// Reads crash records: Windows' "Application Error" event (id 1000, written when a program crashes, also on a
/// fail-fast that skips the game's own crash handler) and Unity's crash report (error.log in the crash folder that
/// Player.log names, or the first frame of the stack trace in Player.log).
/// </summary>
public static partial class CrashParsing
{
    /// <summary>The event log query for Windows' crash records since <paramref name="sinceUtc"/>.</summary>
    public static string ApplicationErrorQuery(DateTime sinceUtc)
        => "*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[@SystemTime>='" +
           sinceUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + "']]]";

    /// <summary>
    /// One "Application Error" event (the XML Windows renders): the program, its process id, when, and where it
    /// crashed. Handles the named data of Windows 11 and the unnamed, positional data of older builds. Null when the
    /// XML can't be read or names no program.
    /// </summary>
    public static AppCrashEvent? ParseApplicationError(string xml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (Exception) { return null; }
        var data = doc.Descendants().Where(e => e.Name.LocalName == "Data").ToList();
        if (data.Count == 0) return null;
        bool named = data.Any(d => d.Attribute("Name") != null);
        string? Get(string name, int index)
            => named ? data.FirstOrDefault(d => (string?)d.Attribute("Name") == name)?.Value
                     : index < data.Count ? data[index].Value : null;
        string? app = Get("AppName", 0)?.Trim();
        if (string.IsNullOrEmpty(app)) return null;
        string? module = Get("ModuleName", 3)?.Trim();
        int? code = ParseNumber(Get("ExceptionCode", 6), hexDefault: true) is long c ? unchecked((int)(uint)c) : null;
        DateTime? time = null;
        var created = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
        if (created != null && DateTime.TryParse(created, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
            time = t;
        string? path = Get("AppPath", 10)?.Trim();
        return new AppCrashEvent(app, ParseNumber(Get("ProcessId", 8), hexDefault: false), time,
            new CrashInfo("Windows", string.IsNullOrEmpty(module) ? null : module, code), string.IsNullOrEmpty(path) ? null : path);
    }

    /// <summary>
    /// The crash of process <paramref name="pid"/> of <paramref name="exeName"/> in one "Application Error" event, or
    /// null when the event is about another process or can't be read.
    /// </summary>
    public static CrashInfo? FromApplicationErrorEvent(string xml, int pid, string exeName)
        => ParseApplicationError(xml) is { } e && string.Equals(e.AppName, exeName, StringComparison.OrdinalIgnoreCase) && e.ProcessId == pid
            ? e.Crash
            : null;

    /// <summary>"0x1a2b" or "6699" (or bare hex when <paramref name="hexDefault"/>, like the exception code "c0000005").</summary>
    private static long? ParseNumber(string? s, bool hexDefault)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : null;
        if (!hexDefault && long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var d)) return d;
        return long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var x) ? x : null;
    }

    [GeneratedRegex(@"caused an? (?<what>[^(\r\n]+?) \(0x(?<code>[0-9a-fA-F]{1,8})\)")]
    private static partial Regex CausedRx();

    [GeneratedRegex(@"in module (?<module>[^\s]+?)(?: at |\.?\s*$)", RegexOptions.Multiline)]
    private static partial Regex ModuleRx();

    /// <summary>
    /// The crash in Unity's error.log ("SCPSL.exe caused an Access Violation (0xc0000005)\n in module
    /// UnityPlayer.dll at 0033:1a586857."), or null when it says neither.
    /// </summary>
    public static CrashInfo? FromUnityErrorLog(string text)
    {
        var caused = CausedRx().Match(text);
        var module = ModuleRx().Match(text);
        if (!caused.Success && !module.Success) return null;
        int? code = caused.Success && uint.TryParse(caused.Groups["code"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c)
            ? unchecked((int)c) : null;
        return new CrashInfo("Unity", module.Success ? module.Groups["module"].Value : null, code);
    }

    /// <summary>The crash folder Unity's crash handler names in Player.log ("... crash report generated in:\n * C:/...").</summary>
    public static string? UnityCrashFolder(IReadOnlyList<string> lines)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Contains("crash report generated in", StringComparison.OrdinalIgnoreCase)) continue;
            for (int j = i + 1; j < Math.Min(lines.Count, i + 3); j++)
            {
                var t = lines[j].Trim();
                if (t.StartsWith("* ", StringComparison.Ordinal)) return t[2..].Trim();
            }
        }
        return null;
    }

    [GeneratedRegex(@"^0x[0-9A-Fa-f]+ \((?<module>[^)]+)\)")]
    private static partial Regex FrameRx();

    /// <summary>The module of the first frame of the stack trace Unity writes to Player.log after "Crash!!!".</summary>
    public static CrashInfo? FromPlayerLogStack(IReadOnlyList<string> lines)
    {
        int start = -1;
        for (int i = 0; i < lines.Count; i++)
            if (lines[i].Contains("OUTPUTTING STACK TRACE", StringComparison.Ordinal)) { start = i; break; }
        if (start < 0) return null;
        for (int i = start + 1; i < lines.Count && !lines[i].Contains("END OF STACKTRACE", StringComparison.Ordinal); i++)
        {
            var m = FrameRx().Match(lines[i].Trim());
            if (m.Success) return new CrashInfo("Unity", m.Groups["module"].Value, null);
        }
        return null;
    }

    /// <summary>What a module is, for the modules a crash of this game usually names (null when unknown).</summary>
    public static string? ModuleKind(string module)
    {
        var m = Path.GetFileNameWithoutExtension(module.Trim()).ToLowerInvariant();
        return m switch
        {
            "nvwgf2umx" or "nvwgf2um" or "nvwgf2umx_cfg" => "NVIDIA's DirectX 11 driver",
            "nvd3dumx" or "nvd3dum" => "NVIDIA's DirectX driver",
            "nvoglv64" or "nvoglv32" => "NVIDIA's Vulkan and OpenGL driver",
            "nvgpucomp64" => "NVIDIA's shader compiler",
            "nvldumdx" or "nvumdshimx" => "NVIDIA's driver loader",
            "amdxx64" or "amdxc64" or "atidxx64" => "AMD's DirectX driver",
            "amdvlk64" or "amdvlk32" => "AMD's Vulkan driver",
            "igd10iumd64" or "igd12umd64" or "igxelpicd64" or "igdumdim64" or "igvk64" => "Intel's graphics driver",
            "unityplayer" => "the Unity engine",
            "gameassembly" => "the game's own code",
            "steam_api64" or "steamclient64" or "gameoverlayrenderer64" => "Steam",
            "ntdll" or "kernelbase" or "kernel32" => "Windows, which raised the error for the game or a driver",
            "ucrtbase" or "vcruntime140" or "msvcp140" => "the C runtime, where the game or a driver stops itself after an error",
            "d3d11" or "d3d12" or "d3d12core" or "dxgi" => "Windows' DirectX",
            "vulkan-1" => "the Vulkan loader",
            _ => null,
        };
    }

    /// <summary>"in nvwgf2umx.dll, NVIDIA's DirectX 11 driver, exception 0xC0000005, an access violation".</summary>
    public static string Text(CrashInfo c)
    {
        var parts = new List<string>();
        if (c.Module != null)
            parts.Add($"in {c.Module}" + (ModuleKind(c.Module) is string kind ? $", {kind}" : ""));
        if (c.Code is int code) parts.Add(PlayerLogParser.ExitCodeText(code).Replace("exit code ", "exception ", StringComparison.Ordinal));
        return string.Join(", ", parts);
    }

    /// <summary>
    /// The details of a game that is gone, for a failure reason: its exit code, then the crash Windows or Unity
    /// recorded (its exception code only when it differs from the exit code). Empty when nothing is known.
    /// </summary>
    public static string Details(int? exitCode, CrashInfo? crash)
    {
        var details = new List<string>();
        if (exitCode is int ec) details.Add(PlayerLogParser.ExitCodeText(ec));
        if (crash != null)
        {
            string what = Text(crash.Code == exitCode ? crash with { Code = null } : crash);
            if (what.Length > 0) details.Add((crash.Source == "Windows" ? "Windows logged the crash " : "Unity's crash report: ") + what);
        }
        return string.Join("; ", details);
    }
}
