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
    /// <summary>The GPU the game rendered on, as Unity names it ("Renderer: NVIDIA GeForce RTX 4070 (ID=0x2786)"), or "".</summary>
    public string Renderer { get; init; } = "";
    /// <summary>The screen mode the game got, as its own log names it ("Fullscreen: ExclusiveFullScreen"), or "".</summary>
    public string Screen { get; init; } = "";
    /// <summary>The resolution it drew in ("Resolution: 2560x1440"), or null.</summary>
    public (int Width, int Height)? Resolution { get; init; }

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
            0xC0000409 => "a fail-fast (the game or a driver stopped itself after an error)",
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

    /// <summary>
    /// A DLL that an overlay, capture or clip-recording program puts into the game: the program (as the tool's list of
    /// programs to close names it) and what its DLL does there.
    /// </summary>
    /// <param name="LayerDll">
    /// The DLL Vulkan loads for it as an implicit layer (see <see cref="VulkanLayer"/>) when that is another one, which then
    /// loads this: Overwolf's game capture registers ow-graphics-vulkan.dll.
    /// </param>
    public sealed record Hook(string Dll, string Program, string What, string? LayerDll = null)
    {
        /// <summary>"OBS Studio (game capture)".</summary>
        public string Text => $"{Program} ({What})";
    }

    /// <summary>The hook DLLs the tool knows, by file name (seen in users' crash reports and the programs' own installs).</summary>
    public static readonly IReadOnlyList<Hook> KnownHooks = new Hook[]
    {
        new("graphics-hook64.dll", "OBS Studio", "game capture"),
        new("ow-graphics-hook64.dll", "Overwolf", "game capture", "ow-graphics-vulkan.dll"),
        new("ow-graphics-vulkan.dll", "Overwolf", "overlay"),
        new("owclient.dll", "Overwolf", "overlay"),
        new("medal-hook64-v2.dll", "Medal", "clip recording"),
        new("rtsshooks64.dll", "RivaTuner Statistics Server", "on-screen display"),
        new("discordhook64.dll", "Discord", "overlay"),
        new("cfx_osd_vklayer.dll", "CapFrameX", "overlay"),
        new("hudsightvk64.dll", "HudSight", "crosshair overlay"),
        new("hudsight64.dll", "HudSight", "crosshair overlay"),
        new("specialk64.dll", "Special K", "injected"),
        new("fraps64.dll", "Fraps", "frame counter"),
        new("reshade64.dll", "ReShade", "post-processing"),
        new("nvspcap64.dll", "NVIDIA's in-game overlay", "capture"),
    };

    /// <summary>The known hook a module file name ("C:\...\graphics-hook64.dll" or "graphics-hook64") is, or null.</summary>
    public static Hook? HookOf(string module)
    {
        string name = module.Trim().Trim('\'', '"').Split('\\', '/')[^1];
        if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name += ".dll";
        return KnownHooks.FirstOrDefault(h => h.Dll.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The known hooks among <paramref name="modules"/> (module file names), one text per program in the list's order
    /// ("OBS Studio (game capture)", "Overwolf (game capture)").
    /// </summary>
    public static List<string> HookProgramsOfModules(IEnumerable<string> modules)
    {
        var hooks = modules.Select(HookOf).Where(h => h != null).Select(h => h!).ToHashSet();
        var list = new List<string>();
        var programs = new HashSet<string>();
        foreach (var h in KnownHooks)
            if (hooks.Contains(h) && programs.Add(h.Program)) list.Add(h.Text);
        return list;
    }

    /// <summary>
    /// Overlay and capture programs whose hook DLLs Player.log lists (only crash reports list the game's modules), e.g.
    /// "OBS Studio (game capture)", each program once.
    /// </summary>
    public static List<string> HookPrograms(IEnumerable<string> lines)
    {
        var found = new List<Hook>();
        foreach (var line in lines)
        {
            if (!line.Contains(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var h in KnownHooks)
            {
                if (!found.Contains(h) && line.Contains(h.Dll, StringComparison.OrdinalIgnoreCase))
                    found.Add(h);
            }
        }
        return HookProgramsOfModules(found.Select(h => h.Dll));
    }

    /// <summary>
    /// The hook programs the crash ran through: their DLLs are frames of the stack trace Unity wrote after "Crash!!!"
    /// ("0x00007FF88740E96C (graphics-hook64) dummy_debug_proc"). A crash inside a capture hook is the hook's doing (or
    /// of two hooks that do not get along), whatever the frame on top (often the graphics driver it called).
    /// </summary>
    public static List<string> HooksInCrashStack(IReadOnlyList<string> lines)
    {
        var modules = new List<string>();
        bool inStack = false;
        foreach (var line in lines)
        {
            if (line.Contains("OUTPUTTING STACK TRACE", StringComparison.Ordinal)) { inStack = true; continue; }
            if (!inStack) continue;
            if (line.Contains("END OF STACKTRACE", StringComparison.Ordinal)) break;
            var m = StackFrameRx().Match(line.Trim());
            if (m.Success) modules.Add(m.Groups[1].Value);
        }
        return HookProgramsOfModules(modules);
    }

    [GeneratedRegex(@"^0x[0-9A-Fa-f]+ \(([^)]+)\)")]
    private static partial Regex StackFrameRx();

    /// <summary>
    /// Hooks that are in the game on most PCs of their kind (NVIDIA's overlay, on by default): a failed run names them
    /// only when its crash went through them.
    /// </summary>
    public static bool IsCommonHook(string hookText) => hookText.StartsWith("NVIDIA's in-game overlay", StringComparison.Ordinal);

    /// <summary>"OBS Studio's game capture" for "OBS Studio (game capture)"; "NVIDIA's in-game overlay" for its own.</summary>
    public static string Possessive(string hookText)
    {
        int i = hookText.IndexOf(" (", StringComparison.Ordinal);
        if (i <= 0 || !hookText.EndsWith(')')) return hookText;
        string program = hookText[..i], what = hookText[(i + 2)..^1];
        return program.Contains("'s ", StringComparison.Ordinal) ? program : $"{program}'s {what}";
    }

    /// <summary>"OBS Studio and Overwolf": the program part of hook texts ("OBS Studio (game capture)").</summary>
    public static string ProgramNames(IEnumerable<string> hookTexts)
    {
        var names = hookTexts.Select(t => t.IndexOf(" (", StringComparison.Ordinal) is int i and > 0 ? t[..i] : t).Distinct().ToList();
        return names.Count <= 1 ? string.Join("", names) : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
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

    [GeneratedRegex(@"^\s*Fullscreen:\s*(ExclusiveFullScreen|FullScreenWindow|MaximizedWindow|Windowed)\s*$")]
    private static partial Regex ScreenRx();

    [GeneratedRegex(@"^\s*Resolution:\s*(\d{3,5})\s*x\s*(\d{3,5})\s*$")]
    private static partial Regex ResolutionRx();

    public static PlayerLogInfo Parse(IEnumerable<string> lines)
    {
        string device = "", mode = "", unity = "", game = "", renderer = "", screen = "";
        (int, int)? resolution = null;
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
            if (renderer.Length == 0 && RendererOf(line) is string r)
                renderer = r;
            // The last one counts: the game names them again when they change.
            if (line.Contains("Fullscreen:", StringComparison.Ordinal) && ScreenRx().Match(line) is { Success: true } sm)
                screen = sm.Groups[1].Value;
            if (line.Contains("Resolution:", StringComparison.Ordinal) && ResolutionRx().Match(line) is { Success: true } rm)
                resolution = (int.Parse(rm.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), int.Parse(rm.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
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
            Renderer = renderer,
            Screen = screen,
            Resolution = resolution,
        };
    }

    /// <summary>
    /// The GPU name of Unity's device block ("    Renderer: NVIDIA GeForce RTX 4070 (ID=0x2786)", printed for Direct3D and
    /// Vulkan alike), or null for any other line.
    /// </summary>
    public static string? RendererOf(string line)
    {
        var t = line.Trim();
        if (!t.StartsWith("Renderer:", StringComparison.Ordinal)) return null;
        t = t["Renderer:".Length..].Trim();
        int id = t.IndexOf(" (ID=", StringComparison.Ordinal);
        if (id > 0) t = t[..id].TrimEnd();
        return t.Length is > 0 and <= 120 ? t : null;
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
