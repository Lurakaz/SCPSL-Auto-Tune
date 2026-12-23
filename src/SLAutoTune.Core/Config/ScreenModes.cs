using System.Globalization;
using System.Text.Json.Serialization;

namespace SLAutoTune.Core.Config;

/// <summary>
/// How the game fills the screen: its "Display mode" setting, with the numbers the game writes (Unity's FullScreenMode).
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ScreenMode>))]
public enum ScreenMode
{
    /// <summary>Exclusive full screen (0): the game's default, also when the file has no number.</summary>
    Exclusive = 0,
    /// <summary>Borderless full screen (1): a window without a frame, as large as the screen. 2 ("maximized") is the same on Windows.</summary>
    Borderless = 1,
    /// <summary>A window (3).</summary>
    Windowed = 3,
}

/// <summary>
/// The game's display mode in registry.txt (DisplayVideoSetting member 2). When it starts, the game reads the number
/// (0 when there is none) and hands it to Unity's Screen.SetResolution (read from the 14.2 game's code,
/// UserSettings.VideoSettings.DisplayVideoSettings), and its log then names the mode it got ("Fullscreen: ...").
/// <para>
/// Exclusive full screen holds DirectX 11 back. In the tunes users sent in, the game's main thread waited 0.7 to 1.1 ms
/// in every frame on 3 PCs that ran DirectX 11 in exclusive full screen (9 to 12% of the frame), while DirectX 12 and
/// Vulkan waited less than 0.15 ms in the same sessions (but for one session in which every API waited). A fourth PC
/// waited 0.9 ms, but its graphics card was 90% busy, which explains it too. All four have NVIDIA GPUs. In borderless
/// full screen DirectX 11 waited 0.1 ms on most PCs and 0.5 ms at most.
/// </para>
/// <para>
/// One PC ran both modes, in tunes about a week apart: a Ryzen 7 7700 with an RTX 5060 Ti did the same 7.0 ms of work per
/// frame at 129 FPS in exclusive full screen and at 141 FPS borderless, with the same driver, while DirectX 12 stayed at
/// 138 FPS. Vulkan always runs borderless. So DirectX 12 and Vulkan only won tunes in which DirectX 11 ran in exclusive
/// full screen.
/// </para>
/// </summary>
public static class ScreenModes
{
    public static readonly string Key = GameSettingsKeys.Key(GameSettingsKeys.PrefixInt, "DisplayVideoSetting", 2);

    /// <summary>What the game's log calls borderless full screen ("Fullscreen: FullScreenWindow").</summary>
    public const string LogBorderless = "FullScreenWindow";
    /// <summary>What it calls exclusive full screen.</summary>
    public const string LogExclusive = "ExclusiveFullScreen";

    /// <summary>The mode a registry.txt sets (null bytes, a game never started: its default, exclusive full screen).</summary>
    public static ScreenMode Read(byte[]? registry) => Read(registry == null ? RegistryTxtDocument.Empty() : RegistryTxtDocument.Parse(registry));

    public static ScreenMode Read(RegistryTxtDocument doc) => Of(doc.Get(Key));

    /// <summary>The mode a value of the setting stands for (null or not a number: the game's default).</summary>
    public static ScreenMode Of(string? value)
        => int.TryParse(value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
            ? n switch { 0 => ScreenMode.Exclusive, 1 or 2 => ScreenMode.Borderless, _ => ScreenMode.Windowed }
            : ScreenMode.Exclusive;

    /// <summary>Sets borderless full screen the way the game's own menu does. True when that changed something.</summary>
    public static bool SetBorderless(RegistryTxtDocument doc) => Read(doc) != ScreenMode.Borderless && doc.Set(Key, "1");

    /// <summary>What a run's log says of its screen mode, against the one it was meant to have.</summary>
    public enum LogCheck
    {
        /// <summary>As meant, not said, or a difference that changes nothing.</summary>
        Fine,
        /// <summary>Meant to be borderless, but the game ran in exclusive full screen.</summary>
        NotBorderless,
        /// <summary>
        /// DirectX 11 meant for exclusive full screen, but the game could not switch to it: Unity then runs borderless
        /// ("Failed to change display to ExclusiveFullscreen...reverting to FullscreenWindow", seen when another window was in
        /// front as the game started).
        /// </summary>
        FellBack,
    }

    /// <param name="meant">The mode registry.txt had for the run.</param>
    /// <param name="logged">The log's word after "Fullscreen:" (""; a game version that does not say it: never a difference).</param>
    public static LogCheck Check(ScreenMode meant, GraphicsApi api, string logged)
        => logged.Length == 0 ? LogCheck.Fine
            : meant == ScreenMode.Borderless && logged == LogExclusive ? LogCheck.NotBorderless
            : meant == ScreenMode.Exclusive && api == GraphicsApi.DX11 && logged != LogExclusive ? LogCheck.FellBack
            : LogCheck.Fine;

    /// <summary>"exclusive full screen", "borderless full screen" or "a window"; short: "exclusive", "borderless", "window".</summary>
    public static string Words(ScreenMode mode, bool brief = false) => mode switch
    {
        ScreenMode.Exclusive => brief ? "exclusive" : "exclusive full screen",
        ScreenMode.Borderless => brief ? "borderless" : "borderless full screen",
        _ => brief ? "window" : "a window",
    };

    /// <summary>The log's name of a mode in words ("ExclusiveFullScreen": "exclusive full screen"); anything else as it is.</summary>
    public static string LogWords(string token) => token switch
    {
        LogExclusive => Words(ScreenMode.Exclusive),
        LogBorderless => Words(ScreenMode.Borderless),
        "MaximizedWindow" => "a maximized window",
        "Windowed" => Words(ScreenMode.Windowed),
        _ => token,
    };
}
