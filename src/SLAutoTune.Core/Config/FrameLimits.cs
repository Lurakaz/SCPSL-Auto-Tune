using System.Globalization;
using System.Text.Json.Serialization;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Model;

namespace SLAutoTune.Core.Config;

/// <summary>
/// The game's own frame-rate limits: VSync and the FPS limiter, both in registry.txt (DisplayVideoSetting members 3 and
/// 4). In a match the game sets Unity's vSyncCount to the VSync number (1 when the file has none) and its target frame
/// rate to the limiter's number when the limiter is on (off when the file says nothing); read from the 14.2 game's code
/// (UserSettings.VideoSettings.DisplayVideoSettings).
/// <para>
/// A limit hides what a setting gains: only the moments below it differ. One full tune users sent in was measured with
/// VSync on (80 FPS, half of a 160 Hz monitor): outside the scene's heaviest moments every setting measured the same
/// within 0.5%, and its result came from the rest alone. So every benchmark run switches both off
/// (<see cref="SwitchOff"/>, with the values the game itself writes), and the user's own come back with registry.txt.
/// </para>
/// </summary>
/// <param name="VSync">VSync is on.</param>
/// <param name="Fps">The FPS limiter's number while it is on, or null.</param>
public sealed record FrameLimits(bool VSync, double? Fps)
{
    /// <summary>VSyncCount, a whole number: 0 is off.</summary>
    public static readonly string VSyncKey = GameSettingsKeys.Key(GameSettingsKeys.PrefixInt, "DisplayVideoSetting", 3);
    /// <summary>The FPS limiter's switch.</summary>
    public static readonly string LimiterKey = GameSettingsKeys.Key(GameSettingsKeys.PrefixBool, "DisplayVideoSetting", 4);
    /// <summary>The FPS limiter's number (kept while it is off).</summary>
    public static readonly string LimiterFpsKey = GameSettingsKeys.Key(GameSettingsKeys.PrefixFloat, "DisplayVideoSetting", 4);

    /// <summary>The game's limiter number when the limiter is on and the file has none.</summary>
    private const double DefaultLimiterFps = 60;

    public static readonly FrameLimits None = new(false, null);

    [JsonIgnore]
    public bool Any => VSync || Fps != null;

    /// <summary>"VSync", "a 240 FPS limit" or "VSync and a 240 FPS limit"; "" without a limit.</summary>
    [JsonIgnore]
    public string Words
    {
        get
        {
            string fps = Fps is double f ? string.Create(CultureInfo.InvariantCulture, $"a {f:0.##} FPS limit") : "";
            return VSync && fps.Length > 0 ? "VSync and " + fps : VSync ? "VSync" : fps;
        }
    }

    /// <summary>
    /// Every limit the game is played with, its own and NVIDIA's driver's: "VSync (144 Hz)", "a 240 FPS limit; NVIDIA's driver:
    /// a 141 FPS limit (Max Frame Rate)"; "" without one.
    /// </summary>
    public static string InPlay(FrameLimits own, MonitorInfo? monitor, string? driver)
    {
        var parts = new List<string>();
        if (own.Any) parts.Add(own.VSync && monitor is { } m ? own.Words.Replace("VSync", $"VSync ({m.Hz} Hz)", StringComparison.Ordinal) : own.Words);
        if (driver != null) parts.Add("NVIDIA's driver: " + driver);
        return string.Join("; ", parts);
    }

    /// <summary>The limits a registry.txt sets (null bytes, a game never started: its defaults, so VSync).</summary>
    public static FrameLimits Read(byte[]? registry) => Read(registry == null ? RegistryTxtDocument.Empty() : RegistryTxtDocument.Parse(registry));

    public static FrameLimits Read(RegistryTxtDocument doc)
    {
        // Unity takes 0 to 4; anything the game cannot read as a number counts as its default (on).
        string? v = doc.Get(VSyncKey)?.Trim();
        bool vsync = !int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count != 0;
        double? fps = null;
        if (IsTrue(doc.Get(LimiterKey)))
            fps = double.TryParse(doc.Get(LimiterFpsKey), NumberStyles.Float, CultureInfo.InvariantCulture, out double f) && f > 0 ? f : DefaultLimiterFps;
        return new FrameLimits(vsync, fps);
    }

    /// <summary>
    /// Switches both off in <paramref name="doc"/> the way the game's own menu does ("0" and "false"; the limiter's number
    /// stays). True when something changed.
    /// </summary>
    public static bool SwitchOff(RegistryTxtDocument doc)
    {
        var now = Read(doc);
        bool changed = false;
        if (now.VSync) changed |= doc.Set(VSyncKey, "0");
        if (now.Fps != null) changed |= doc.Set(LimiterKey, "false");
        return changed;
    }

    private static bool IsTrue(string? value) => value?.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>Frame-rate limits set outside the game: in the GPU driver, or by RivaTuner. The tool can't switch them off for a run.</summary>
public static class OutsideLimits
{
    // NVIDIA's driver settings (NvApiDriverSettings.h): FRL_FPS_ID, 0 = off, else the limit in FPS (at most 1023), and
    // VSYNCMODE_ID with the values that hold a game at the monitor's refresh rate or a fraction of it. "Fast" (0x18888888)
    // does not limit, and "Use the 3D application setting" (0x60925292) leaves it to the game.
    public const uint NvMaxFrameRate = 0x10835002;
    public const uint NvVerticalSync = 0x00A879CF;
    private const uint NvSyncForceOn = 0x47814940, NvSyncHalf = 0x32610244, NvSyncThird = 0x71271021, NvSyncQuarter = 0x13245256;

    /// <summary>
    /// What NVIDIA's driver limits the game to ("a 141 FPS limit (Max Frame Rate)", "vertical sync, forced on"), from the
    /// two settings that apply to it (null: not set or unknown); null when neither limits it.
    /// </summary>
    public static string? NvidiaWords(uint? maxFrameRate, uint? verticalSync)
    {
        string? fps = maxFrameRate is uint f and > 0 and <= 1023 ? $"a {f.ToString(CultureInfo.InvariantCulture)} FPS limit (Max Frame Rate)" : null;
        string? sync = verticalSync switch
        {
            NvSyncForceOn => "vertical sync, forced on",
            NvSyncHalf => "vertical sync at half the refresh rate",
            NvSyncThird => "vertical sync at a third of the refresh rate",
            NvSyncQuarter => "vertical sync at a quarter of the refresh rate",
            _ => null,
        };
        return fps != null && sync != null ? fps + " and " + sync : fps ?? sync;
    }

    /// <summary>The frame limit in RivaTuner Statistics Server's profile file (its [Framerate] section's Limit), or null when off or unreadable.</summary>
    public static double? RivaTunerLimit(IEnumerable<string> profileLines)
    {
        bool inside = false;
        double limit = 0, denominator = 1;
        foreach (var raw in profileLines)
        {
            string line = raw.Trim();
            if (line.StartsWith('['))
            {
                inside = line.Equals("[Framerate]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            int eq = line.IndexOf('=');
            if (!inside || eq <= 0 || !double.TryParse(line[(eq + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) continue;
            if (line[..eq].Trim().Equals("Limit", StringComparison.OrdinalIgnoreCase)) limit = v;
            else if (line[..eq].Trim().Equals("LimitDenominator", StringComparison.OrdinalIgnoreCase) && v > 0) denominator = v;
        }
        double fps = limit / denominator;
        return fps is > 0 and < 10000 ? fps : null;
    }

    /// <summary>Where such a limit is set on this GPU: "the NVIDIA app or NVIDIA Control Panel (Vertical sync, Max Frame Rate)".</summary>
    public static string Where(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => "the NVIDIA app or NVIDIA Control Panel (Vertical sync, Max Frame Rate; on a laptop also Battery Boost)",
        GpuVendor.Amd => "AMD Software (Wait for Vertical Refresh, Radeon Chill, Frame Rate Target Control)",
        GpuVendor.Intel => "Intel's graphics software (frame synchronization, frame limiter)",
        _ => "the GPU driver's software (vertical sync, a frame limiter)",
    };

    /// <summary>Why a run held at a limit stops the session, and what to do. The game's own limits are off in every run.</summary>
    public static string Stopped(FrameCap cap, GpuVendor vendor)
        => $"something outside the game holds it at about {Fps(cap.Fps)} FPS, which hides what the settings gain (the game's own VSync and FPS " +
           $"limiter are switched off for the runs). Turn that limit off, then start again: look in {Where(vendor)}, and in RivaTuner or MSI " +
           "Afterburner (Framerate limit). To measure with the limit in place anyway: --ignore-cap";

    /// <summary>The note on a run that counts although a limit held it (--ignore-cap).</summary>
    public static string Counted(FrameCap cap)
        => string.Create(CultureInfo.InvariantCulture,
            $"a frame-rate limit held the game at about {Fps(cap.Fps)} FPS for {cap.Share * 100:0}% of this run (counted because of --ignore-cap)");

    private static string Fps(double fps) => fps.ToString("0", CultureInfo.InvariantCulture);
}
