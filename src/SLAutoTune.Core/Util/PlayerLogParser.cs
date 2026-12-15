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
    /// <summary>How far the client got towards joining the benchmark server.</summary>
    public JoinStage Stage { get; init; }

    public GraphicsApi? Api => Device switch
    {
        "Vulkan" => GraphicsApi.Vulkan,
        "Direct3D 11" => GraphicsApi.DX11,
        "Direct3D 12" => GraphicsApi.DX12,
        _ => null,
    };
}

/// <summary>
/// How far an SCP:SL client got towards joining a server, from its Player.log: it connects, loads the map, then logs in
/// (the server checks the login with SCP:SL's central servers) and is let in.
/// </summary>
public enum JoinStage
{
    /// <summary>Not connecting yet (starting up, main menu).</summary>
    Starting,
    /// <summary>Connected to the server, loading the map.</summary>
    LoadingMap,
    /// <summary>Map loaded, logging in.</summary>
    LoggingIn,
    /// <summary>The server let it in.</summary>
    Joined,
}

public static partial class PlayerLogParser
{
    /// <summary>Player.log lines that mark each <see cref="JoinStage"/> (SCP:SL 14.2).</summary>
    private const string ConnectingMarker = "Connection IP set to ";
    private static readonly string[] MapLoadedMarkers = { "Loaded scene 'Facility'", "SceneLoaded 2. Facility" };
    private const string JoinedMarker = "You have been authenticated";

    /// <summary>Where the client was, in words ("while loading the map").</summary>
    public static string StageText(JoinStage stage) => stage switch
    {
        JoinStage.Starting => "while starting",
        JoinStage.LoadingMap => "while loading the map",
        JoinStage.LoggingIn => "while logging in to the benchmark server",
        _ => "after joining the benchmark server",
    };

    /// <summary>
    /// What a process exit code says (Windows status codes of a crash, or a plain exit), e.g. "exit code 0xC0000005,
    /// an access violation".
    /// </summary>
    public static string ExitCodeText(int code)
    {
        string? what = unchecked((uint)code) switch
        {
            0 => "the game ended itself",
            1 => "the game ended itself or another program ended it",
            0xC0000005 => "an access violation",
            0xC0000409 => "a fail-fast: a fatal error check in the game or a driver stopped it",
            0xC0000374 => "heap corruption",
            0xC00000FD => "a stack overflow",
            0xC000001D => "an illegal instruction",
            0xC0000096 => "a privileged instruction",
            0xC0000420 => "an assertion failure",
            0xE06D7363 => "an unhandled C++ exception",
            0x40010004 => "another program ended it",
            0xC000013A => "it was closed with Ctrl+C",
            0xFFFFFFFF => "the game ended itself after an error",
            0xC0000017 => "out of memory",
            0xC0000006 => "a read from disk failed",
            0x80000003 => "a breakpoint (a fatal error check)",
            0xC0000135 => "a DLL was not found",
            0xC0000142 => "a DLL failed to start",
            _ => null,
        };
        string hex = code is >= 0 and < 256 ? code.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"0x{unchecked((uint)code):X8}";
        return what == null ? $"exit code {hex}" : $"exit code {hex}, {what}";
    }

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
        bool vulkanSeen = false, joined = false, modeFromDevice = false;
        int restarts = 0;
        var stage = JoinStage.Starting;
        foreach (var line in lines)
        {
            if (stage < JoinStage.LoadingMap && line.Contains(ConnectingMarker, StringComparison.Ordinal))
                stage = JoinStage.LoadingMap;
            if (stage < JoinStage.LoggingIn && MapLoadedMarkers.Any(m => line.Contains(m, StringComparison.Ordinal)))
                stage = JoinStage.LoggingIn;
            if (stage < JoinStage.Joined && line.Contains(JoinedMarker, StringComparison.Ordinal))
                stage = JoinStage.Joined;
            if (device.Length == 0)
            {
                var m = ForcingRx().Match(line);
                if (m.Success)
                {
                    var v = m.Groups[1].Value.Replace("Direct3D11", "Direct3D 11").Replace("Direct3D12", "Direct3D 12");
                    device = v.StartsWith("vulkan", StringComparison.OrdinalIgnoreCase) ? "Vulkan" : v;
                }
            }
            // The mode the device was created with: "GfxDevice: creating device client; kGfxThreadingModeX". Before it, DirectX
            // 11 may say "kGfxThreadingModeSplitJobs is not supported on Direct3D 11. Reverting to ...ClientWorkerJobs": the
            // first mode named there is the one it did NOT run (1.4 recorded that one).
            if (!modeFromDevice)
            {
                var m = ThreadingRx().Match(line);
                if (m.Success)
                {
                    if (line.Contains("creating device client", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = m.Groups[1].Value;
                        modeFromDevice = true;
                    }
                    else if (line.Contains("Reverting to", StringComparison.OrdinalIgnoreCase) && ThreadingRx().Matches(line) is { Count: > 1 } all)
                    {
                        mode = all[^1].Groups[1].Value;
                    }
                    else if (mode.Length == 0)
                    {
                        mode = m.Groups[1].Value;
                    }
                }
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
            Stage = stage,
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
