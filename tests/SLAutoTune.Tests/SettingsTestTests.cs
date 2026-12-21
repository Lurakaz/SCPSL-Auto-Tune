using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;

namespace SLAutoTune.Tests;

/// <summary>The game settings test: which registry.txt keys are video settings, their difference, and the test config.</summary>
public static class SettingsTestTests
{
    private static string K(string prefix, string type, int member) => GameSettingsKeys.Key(prefix, type, member);

    public static void All()
    {
        T.Run("video settings: keys named from the game's enums, untestable ones say why", () =>
        {
            var ao = GameVideoSettings.Identify(K("07", "PerformanceVideoSetting", 5));
            T.True(ao is { Name: "Ambient occlusion", Group: "Performance", Member: 5, Testable: true }, "AO");
            var shadows = GameVideoSettings.Identify(K("00", "LightingVideoSetting", 0));
            T.True(shadows is { Name: "Shadows", IsBool: true, Testable: true }, "shadows");
            T.True(GameVideoSettings.Identify(K("07", "DisplayVideoSetting", 3)) is { Testable: false } v && v.NotTested!.Contains("caps the frame rate"), "VSync");
            T.True(GameVideoSettings.Identify(K("06", "DisplayVideoSetting", 4)) is { Testable: false }, "FPS limiter");
            T.True(GameVideoSettings.Identify(GameSettingsKeys.GraphicsApi) is { Testable: false } g && g.NotTested!.Contains("menu 3"), "graphics API");
            T.Eq("07UserSettings_0A50_5000", GameSettingsKeys.GraphicsApi, "the API key the tool has always written");
            T.True(GameVideoSettings.Identify(K("07", "DisplayVideoSetting", 2)) is { Name: "Display mode", Testable: true }, "display mode (14.2 FullscreenMode)");
            T.True(GameVideoSettings.Identify(K("07", "PerformanceVideoSetting", 10)) is { Name: "Animation quality" }, "14.2 only");
            T.True(GameVideoSettings.Identify(K("07", "PerformanceVideoSetting", 12)) is { Name: "PerformanceVideoSetting #12", Testable: true }, "a member a later version adds");
            T.True(GameVideoSettings.Identify(GameSettingsKeys.GraphicsApiLegacy) == null && GameVideoSettings.Identify("07UserSettings_FFFF_0000") == null, "other keys");
            T.True(GameVideoSettings.Identify(K("07", "SensitivitySetting", 0)) == null, "not a video setting");
        });

        T.Run("video settings: the difference between two files, in menu order, other keys ignored", () =>
        {
            string sh = K("00", "LightingVideoSetting", 0), ao = K("07", "PerformanceVideoSetting", 5), bloom = K("07", "PerformanceVideoSetting", 4);
            string vs = K("07", "DisplayVideoSetting", 3), sens = K("06", "SensitivitySetting", 0);
            var before = RegistryTxtDocument.Parse(System.Text.Encoding.UTF8.GetBytes(
                $"{sh}::-%(|::true\r\n{ao}::-%(|::2\r\n{sens}::-%(|::1.5\r\n07hint_keycard::-%(|::1\r\n"));
            var after = RegistryTxtDocument.Parse(System.Text.Encoding.UTF8.GetBytes(
                $"{sh}::-%(|::false\r\n{ao}::-%(|::0\r\n{sens}::-%(|::2.5\r\n07hint_keycard::-%(|::0\r\n{bloom}::-%(|::0\r\n{vs}::-%(|::1\r\n"));
            var d = GameVideoSettings.Diff(before, after);
            T.Eq(4, d.Count, "shadows, VSync, bloom, AO (sensitivity and hints are no video settings)");
            T.Eq("VSync,Shadows,Bloom,Ambient occlusion", string.Join(",", d.Select(c => c.Setting.Name)), "menu order: display, lighting, misc, performance");
            T.Eq("Shadows on -> off", GameVideoSettings.ChangeWords(d[1]), "a switch");
            T.Eq("Bloom default -> 0", GameVideoSettings.ChangeWords(d[2]), "a key the file did not have");
            T.True(d[0] is { Before: null, After: "1" } && !d[0].Setting.Testable, "VSync: not tested");
        });

        T.Run("video settings: the test config's form round-trips, absent keys are removed", () =>
        {
            string sh = K("00", "LightingVideoSetting", 0), res = K("13", "DisplayVideoSetting", 0), bloom = K("07", "PerformanceVideoSetting", 4);
            string enc = GameVideoSettings.Encode(new[] { (sh, (string?)"false"), (res, (string?)"1920x1080;60=!%"), (bloom, (string?)null) });
            var back = GameVideoSettings.Decode(enc);
            T.Eq(3, back.Count, "three settings");
            T.True(back.Contains((res, "1920x1080;60=!%")) && back.Contains((sh, "false")) && back.Contains((bloom, null)), enc);
            T.Eq(enc, GameVideoSettings.Encode(back.AsEnumerable().Reverse()), "sorted: the same text in any order");
            var doc = RegistryTxtDocument.Parse(System.Text.Encoding.UTF8.GetBytes($"{bloom}::-%(|::2\n{sh}::-%(|::true\n07x::-%(|::1\n"));
            GameVideoSettings.ApplyTo(doc, enc);
            T.Eq($"{sh}::-%(|::false\n07x::-%(|::1\n{res}::-%(|::1920x1080;60=!%\n", System.Text.Encoding.UTF8.GetString(doc.ToBytes()), "applied");
            T.Eq(0, GameVideoSettings.Decode("").Count + GameVideoSettings.Decode(null).Count, "none");
        });

        T.Run("video settings: values in words", () =>
        {
            var sh = GameVideoSettings.Identify(K("00", "LightingVideoSetting", 0))!;
            var lim = GameVideoSettings.Identify(K("06", "PerformanceVideoSetting", 8))!;
            T.Eq("off", GameVideoSettings.ValueWords(sh, "False"), "bool");
            T.Eq("on", GameVideoSettings.ValueWords(sh, "true"), "bool");
            T.Eq("1000", GameVideoSettings.ValueWords(lim, "1000"), "float");
            T.Eq("0.5", GameVideoSettings.ValueWords(lim, "0.500"), "float");
            T.Eq("default", GameVideoSettings.ValueWords(lim, null), "absent");
        });

        T.Run("screen text: descriptions begin with a capital, names written in lower case stay so", () =>
        {
            T.Eq("Keeps 4 job workers", SLAutoTune.Core.Util.UiText.Cap("keeps 4 job workers"), "a sentence");
            T.Eq("Not counted: the game window lost focus", SLAutoTune.Core.Util.UiText.Cap("not counted: the game window lost focus"), "a status");
            T.Eq("Warm-up launch on Vulkan", SLAutoTune.Core.Util.UiText.Cap("warm-up launch on Vulkan"), "a hyphenated word");
            T.Eq("Vs Vulkan", SLAutoTune.Core.Util.UiText.Cap("vs Vulkan"), "a table header");
            T.Eq("boot.config is restored", SLAutoTune.Core.Util.UiText.Cap("boot.config is restored"), "a file");
            T.Eq("job-worker-count: 4 (start)", SLAutoTune.Core.Util.UiText.Cap("job-worker-count: 4 (start)"), "a boot.config key");
            T.Eq("gfx-enable-gfx-jobs=1", SLAutoTune.Core.Util.UiText.Cap("gfx-enable-gfx-jobs=1"), "key=value");
            T.Eq("scpsl-auto-tune restore", SLAutoTune.Core.Util.UiText.Cap("scpsl-auto-tune restore"), "a command");
            T.Eq("--extras all tests them", SLAutoTune.Core.Util.UiText.Cap("--extras all tests them"), "an option");
            T.Eq("vulkan w4 m6", SLAutoTune.Core.Util.UiText.Cap("vulkan w4 m6"), "a config's short name");
            T.Eq("vulkan current", SLAutoTune.Core.Util.UiText.Cap("vulkan current"), "short name");
            T.Eq("dx11 w2 m3 nobatch", SLAutoTune.Core.Util.UiText.Cap("dx11 w2 m3 nobatch"), "short name with a digit");
            T.Eq("Vulkan compiles shaders", SLAutoTune.Core.Util.UiText.Cap("vulkan compiles shaders"), "the word, not a name");
            T.Eq("iGPU in use", SLAutoTune.Core.Util.UiText.Cap("iGPU in use"), "a capital inside");
            T.Eq("  indented", SLAutoTune.Core.Util.UiText.Cap("  indented"), "leading space: left as it is");
            T.Eq("+3.3% average FPS", SLAutoTune.Core.Util.UiText.Cap("+3.3% average FPS"), "a number");
            T.Eq("", SLAutoTune.Core.Util.UiText.Cap(null), "null");
            T.Eq("Off", SLAutoTune.Core.Util.UiText.Cap("off"), "one word");
        });

        T.Run("test config: game settings change its hash and name, configs without them keep theirs", () =>
        {
            var a = TuneConfig.Current(GraphicsApi.DX11);
            T.Eq("api=dx11;current=1", a.Canonical, "unchanged canonical form (older sessions' hashes)");
            T.Eq(a.Hash, (a with { GameSettings = null }).Hash, "null");
            T.Eq(a.Hash, (a with { GameSettings = "" }).Hash, "empty");
            string sh = K("00", "LightingVideoSetting", 0), ao = K("07", "PerformanceVideoSetting", 5);
            var b = a with { GameSettings = GameVideoSettings.Encode(new[] { (sh, (string?)"false") }) };
            T.True(b.Hash != a.Hash, "B differs");
            T.Eq("dx11 current +Shadows=off", b.ShortName, "short name");
            T.True(ConfigText.Change(a, b).Contains("game settings: Shadows off"), ConfigText.Change(a, b));
            T.True(ConfigText.Describe(b).EndsWith("game settings: Shadows off", StringComparison.Ordinal), ConfigText.Describe(b));
            var two = a with { GameSettings = GameVideoSettings.Encode(new[] { (sh, (string?)"false"), (ao, (string?)"0") }) };
            T.Eq("dx11 current +2 game settings", two.ShortName, "two settings");
            var json = SLAutoTune.Core.Util.Json.Serialize(a);
            T.True(!json.Contains("GameSettings", StringComparison.OrdinalIgnoreCase), "not written when none");
            var b2 = SLAutoTune.Core.Util.Json.Deserialize<TuneConfig>(SLAutoTune.Core.Util.Json.Serialize(b))!;
            T.Eq(b.Hash, b2.Hash, "survives session.json");
        });
    }
}
