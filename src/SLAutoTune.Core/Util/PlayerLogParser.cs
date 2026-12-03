using System.Text.RegularExpressions;
using SLAutoTune.Core.Config;

namespace SLAutoTune.Core.Util;

/// <summary>Facts read from a Unity Player.log.</summary>
public sealed record PlayerLogInfo
{
    /// <summary>"Vulkan", "Direct3D 11", "Direct3D 12" or "".</summary>
    public string Device { get; init; } = "";
    /// <summary>Unity's threading-mode token, e.g. "kGfxThreadingModeSplitJobs".</summary>
    public string ThreadingModeToken { get; init; } = "";
    public int? ThreadingMode { get; init; }
    public string UnityVersion { get; init; } = "";
    public string GameVersion { get; init; } = "";
    public bool JoinedServer { get; init; }
    public int RoundRestarts { get; init; }

    public GraphicsApi? Api => Device switch
    {
        "Vulkan" => GraphicsApi.Vulkan,
        "Direct3D 11" => GraphicsApi.DX11,
        "Direct3D 12" => GraphicsApi.DX12,
        _ => null,
    };
}

public static partial class PlayerLogParser
{
    /// <summary>Unity's internal names for gfx-threading-mode values 0..6.</summary>
    public static readonly IReadOnlyDictionary<string, int> ThreadingModes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["kGfxThreadingModeDirect"] = 0,
        ["kGfxThreadingModeNonThreaded"] = 1,
        ["kGfxThreadingModeThreaded"] = 2,
        ["kGfxThreadingModeClientWorkerJobs"] = 3,
        ["kGfxThreadingModeClientWorkerNativeJobs"] = 4,
        ["kGfxThreadingModeDirectNativeJobs"] = 5,
        ["kGfxThreadingModeSplitJobs"] = 6,
    };

    public const string RoundRestartMarker = "Server is performing a full round restart";

    /// <summary>DLLs of overlay and capture programs that hook into the game, as Player.log's crash module list names them.</summary>
    private static readonly (string Dll, string Program)[] KnownHooks =
    {
        ("graphics-hook64.dll", "OBS Studio (game capture)"),
        ("cfx_osd_vklayer.dll", "CapFrameX overlay"),
        ("hudsightvk64.dll", "HudSight"),
        ("hudsight64.dll", "HudSight"),
        ("rtsshooks64.dll", "RivaTuner Statistics Server"),
        ("discordhook64.dll", "Discord overlay"),
        ("reshade64.dll", "ReShade"),
    };

    /// <summary>Overlay and capture programs whose hook DLLs Player.log lists (only crash reports list modules).</summary>
    public static List<string> HookPrograms(IEnumerable<string> lines)
    {
        var found = new List<string>();
        foreach (var line in lines)
        {
            foreach (var (dll, program) in KnownHooks)
            {
                if (!found.Contains(program) && line.Contains(dll, StringComparison.OrdinalIgnoreCase))
                    found.Add(program);
            }
        }
        return found;
    }

    [GeneratedRegex(@"Forcing GfxDevice:\s*(Vulkan|Direct3D 11|Direct3D 12|Direct3D11|Direct3D12)", RegexOptions.IgnoreCase)]
    private static partial Regex ForcingRx();

    [GeneratedRegex(@"\b(kGfxThreadingMode[A-Za-z]+)\b")]
    private static partial Regex ThreadingRx();

    [GeneratedRegex(@"Initialize engine version:\s*(\S+)")]
    private static partial Regex UnityRx();

    [GeneratedRegex(@"Version:\s+Direct3D (11|12)")]
    private static partial Regex D3DVersionRx();

    [GeneratedRegex(@"\b(?:game|client|build)\s*version\b[^0-9]{0,20}(\d+\.\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex GameVersionRx();

    public static PlayerLogInfo Parse(IEnumerable<string> lines)
    {
        string device = "", mode = "", unity = "", game = "";
        string d3dFallback = "";
        bool vulkanSeen = false, joined = false;
        int restarts = 0;
        foreach (var line in lines)
        {
            if (device.Length == 0)
            {
                var m = ForcingRx().Match(line);
                if (m.Success)
                {
                    var v = m.Groups[1].Value.Replace("Direct3D11", "Direct3D 11").Replace("Direct3D12", "Direct3D 12");
                    device = v.StartsWith("vulkan", StringComparison.OrdinalIgnoreCase) ? "Vulkan" : v;
                }
            }
            if (mode.Length == 0)
            {
                var m = ThreadingRx().Match(line);
                if (m.Success) mode = m.Groups[1].Value;
            }
            if (unity.Length == 0)
            {
                var m = UnityRx().Match(line);
                if (m.Success) unity = m.Groups[1].Value;
            }
            if (game.Length == 0)
            {
                var m = GameVersionRx().Match(line);
                if (m.Success && m.Groups[1].Value != unity) game = m.Groups[1].Value;
            }
            if (d3dFallback.Length == 0)
            {
                var m = D3DVersionRx().Match(line);
                if (m.Success) d3dFallback = "Direct3D " + m.Groups[1].Value;
            }
            if (!vulkanSeen && (line.Contains("[Vulkan init]", StringComparison.OrdinalIgnoreCase) || line.Contains("Vulkan API version", StringComparison.OrdinalIgnoreCase)))
                vulkanSeen = true;
            if (line.Contains(RoundRestartMarker, StringComparison.Ordinal))
                restarts++;
            if (!joined && (line.Contains("Connected to server", StringComparison.OrdinalIgnoreCase) || line.Contains("Client connected", StringComparison.OrdinalIgnoreCase)))
                joined = true;
        }
        if (device.Length == 0)
            device = vulkanSeen ? "Vulkan" : d3dFallback;
        int? modeValue = mode.Length > 0 && ThreadingModes.TryGetValue(mode, out var mv) ? mv : null;
        return new PlayerLogInfo
        {
            Device = device,
            ThreadingModeToken = mode,
            ThreadingMode = modeValue,
            UnityVersion = unity,
            GameVersion = game,
            JoinedServer = joined,
            RoundRestarts = restarts,
        };
    }

    /// <summary>
    /// Parses a Player.log, also one the game is still writing (shared read). With <paramref name="completeLinesOnly"/>
    /// a last line without its line break is ignored: it may be cut off mid-word ("kGfxThreadingModeDirect" of
    /// "kGfxThreadingModeDirectNativeJobs").
    /// </summary>
    public static PlayerLogInfo ParseFile(string path, bool completeLinesOnly = false)
    {
        if (!File.Exists(path)) return new PlayerLogInfo();
        string text;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs))
            text = sr.ReadToEnd();
        var lines = text.Split('\n').ToList();
        // The last piece is "" after a final line break, else a line that may still be being written.
        if (completeLinesOnly || lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        return Parse(lines.Select(x => x.TrimEnd('\r')));
    }
}
