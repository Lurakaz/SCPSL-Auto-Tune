using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

public static class FileFormatTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);

    private const string StockClient =
        "gfx-enable-gfx-jobs=1\ngfx-threading-mode=6\nwait-for-native-debugger=0\nhdr-display-enabled=0\ngc-max-time-slice=3\nbuild-guid=4e2b5a1d9c7f4b3e8a6d2c1b0f9e8d7c\n";

    public static void All()
    {
        T.Section("boot.config");
        T.Run("round-trips LF, CRLF, CR, no trailing newline, BOM", () =>
        {
            foreach (var s in new[] { StockClient, StockClient.Replace("\n", "\r\n"), "a=1\rb=2\r", "a=1\nb=2", "", "\n\n", "x" })
            {
                var bytes = B(s);
                T.BytesEq(bytes, BootConfigDocument.Parse(bytes).ToBytes(), $"round trip of {s.Length} chars");
            }
            var bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(B("a=1\n")).ToArray();
            T.BytesEq(bom, BootConfigDocument.Parse(bom).ToBytes(), "BOM preserved");
        });

        T.Run("rejects non-UTF-8 content instead of corrupting it", () =>
        {
            T.Throws<InvalidDataException>(() => BootConfigDocument.Parse(new byte[] { 0x61, 0x3D, 0xFF, 0x0A }), "invalid UTF-8");
        });

        T.Run("Set rewrites in place, keeps other lines and build-guid", () =>
        {
            var doc = BootConfigDocument.Parse(B(StockClient));
            T.True(doc.Set("gfx-threading-mode", "3"), "changed");
            var text = Encoding.UTF8.GetString(doc.ToBytes());
            T.Eq(StockClient.Replace("gfx-threading-mode=6", "gfx-threading-mode=3"), text, "only that line changed");
            T.Eq("4e2b5a1d9c7f4b3e8a6d2c1b0f9e8d7c", doc.BuildGuid, "build-guid");
            T.True(!doc.Set("gfx-threading-mode", "3"), "second set is a no-op");
        });

        T.Run("Set appends missing keys with the file's EOL and trailing-newline convention", () =>
        {
            var crlf = BootConfigDocument.Parse(B("a=1\r\nb=2\r\n"));
            crlf.Set("job-worker-count", "4");
            T.Eq("a=1\r\nb=2\r\njob-worker-count=4\r\n", Encoding.UTF8.GetString(crlf.ToBytes()), "CRLF append");
            var noTrail = BootConfigDocument.Parse(B("a=1\nb=2"));
            noTrail.Set("c", "3");
            T.Eq("a=1\nb=2\nc=3", Encoding.UTF8.GetString(noTrail.ToBytes()), "no trailing newline kept");
        });

        T.Run("duplicates are collapsed to the first occurrence; Remove removes all", () =>
        {
            var doc = BootConfigDocument.Parse(B("job-worker-count=10\nx=1\njob-worker-count=3\n"));
            doc.Set("job-worker-count", "4");
            T.Eq("job-worker-count=4\nx=1\n", Encoding.UTF8.GetString(doc.ToBytes()), "dup removed");
            var doc2 = BootConfigDocument.Parse(B("a=1\nk=1\nk=2"));
            T.True(doc2.Remove("k"), "removed");
            T.Eq("a=1", Encoding.UTF8.GetString(doc2.ToBytes()), "trailing convention after removing last line");
        });

        T.Run("keys are matched case-insensitively, as Unity does", () =>
        {
            var doc = BootConfigDocument.Parse(B("Job-Worker-Count=8\nbuild-guid=x\nJOB-WORKER-COUNT=9\n"));
            T.Eq("8", doc.Get("job-worker-count"), "first occurrence, any case");
            T.True(doc.Set("job-worker-count", "4"), "changed");
            T.Eq("job-worker-count=4\nbuild-guid=x\n", Encoding.UTF8.GetString(doc.ToBytes()), "rewritten in place, duplicate in another case removed");
            T.True(doc.Remove("JOB-worker-COUNT"), "removed in any case");
            T.True(ManagedKeys.IsHarmful("Max-Async-PSO-Job-Count", out _), "harmful keys in any case");
        });

        T.Run("TuneConfig.ApplyTo writes only managed keys; stock removes the extras", () =>
        {
            var doc = BootConfigDocument.Parse(B(StockClient));
            var cfg = new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 4 };
            cfg.ApplyTo(doc);
            var keys = doc.Entries.Select(e => e.Key).ToList();
            T.True(keys.Contains("build-guid") && keys.Contains("hdr-display-enabled") && keys.Contains("wait-for-native-debugger"), "unmanaged keys kept");
            T.True(!keys.Contains("gc-max-time-slice"), "the dead gc-max-time-slice line is removed");
            T.Eq("4", doc.Get("job-worker-count"), "workers");
            T.Eq("2", doc.Get("background-job-worker-count"), "bg workers");
            T.Eq("500000", doc.Get("job-system-wait-spin-time-ns"), "spin");
            T.Eq("1", doc.Get("job-batching"), "batching");
            T.Eq(null, doc.Get("gfx-jobs-sync"), "vulkan: no sync key");
            T.Eq(cfg, TuneConfig.FromDocument(doc, GraphicsApi.Vulkan), "read back");

            var dx = cfg with { Api = GraphicsApi.DX11, ThreadingMode = 3, Workers = 2, JobsSync = ManagedKeys.LateUpdateSync };
            dx.ApplyTo(doc);
            T.Eq("after-script-late-update", doc.Get("gfx-jobs-sync"), "dx11 sync");

            TuneConfig.Stock(GraphicsApi.Vulkan).ApplyTo(doc);
            T.Eq(StockClient.Replace("gc-max-time-slice=3\n", ""), Encoding.UTF8.GetString(doc.ToBytes()), "stock restores the stock managed keys exactly (without the dead gc-max-time-slice line)");
            T.True(TuneConfig.FromDocument(doc, GraphicsApi.Vulkan).IsStock, "detected as stock");
        });

        T.Run("ApplyTo never writes keys missing from UnityPlayer.dll", () =>
        {
            var doc = BootConfigDocument.Parse(B(StockClient));
            var supported = new HashSet<string>(ManagedKeys.All.Where(k => k != ManagedKeys.GfxJobsSync));
            new TuneConfig { Api = GraphicsApi.DX11, JobsSync = ManagedKeys.LateUpdateSync }.ApplyTo(doc, supported);
            T.Eq(null, doc.Get("gfx-jobs-sync"), "unsupported key not written");
        });

        T.Run("config hash and short names", () =>
        {
            var a = new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 5 };
            T.Eq("vulkan w5 m6", a.ShortName, "short");
            T.Eq("dx11 w2 m3 late", (a with { Api = GraphicsApi.DX11, Workers = 2, ThreadingMode = 3, JobsSync = ManagedKeys.LateUpdateSync }).ShortName, "late");
            T.Eq(a.Hash, (a with { }).Hash, "stable hash");
            T.True(a.Hash != (a with { Workers = 4 }).Hash, "hash differs");
            T.Eq(10, a.Hash.Length, "hash length");
        });

        T.Run("harmful keys are recognised", () =>
        {
            T.True(ManagedKeys.IsHarmful("max-async-pso-job-count", out _), "pso");
            T.True(ManagedKeys.IsHarmful("vulkan-suballocator-block-size", out _), "prefix");
            T.True(!ManagedKeys.IsHarmful("job-worker-count", out _), "managed not harmful");
        });

        T.Section("registry.txt and settings keys");
        T.Run("settings key hash matches the game's keys", () =>
        {
            T.Eq((ushort)0xEB8E, GameSettingsKeys.TypeHash("PerformanceVideoSetting"), "hash");
            T.Eq("07UserSettings_E8BE_A000", GameSettingsKeys.AnimationQuality, "AnimationQuality key");
            T.Eq("07UserSettings_0A50_5000", GameSettingsKeys.GraphicsApi, "graphics API key");
            T.Eq("A000", GameSettingsKeys.Nibbles(10), "nibbles");
        });

        T.Run("registry.txt edits keep other lines, write no BOM", () =>
        {
            string sep = RegistryTxtDocument.Separator;
            string src = $"07graphics_api{sep}1\r\n07UserSettings_0A50_5000{sep}1\r\n13nickname{sep}abc::def\r\n";
            var bomBytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(B(src)).ToArray();
            var doc = RegistryTxtDocument.Parse(bomBytes);
            T.Eq("abc::def", doc.Get("13nickname"), "value with colons");
            doc.Set(GameSettingsKeys.GraphicsApiLegacy, "3");
            doc.Set(GameSettingsKeys.GraphicsApi, "3");
            var outBytes = doc.ToBytes();
            T.True(outBytes[0] != 0xEF, "no BOM");
            T.Eq(src.Replace($"api{sep}1", $"api{sep}3").Replace($"5000{sep}1", $"5000{sep}3"), Encoding.UTF8.GetString(outBytes), "only API changed");
            doc.Set(GameSettingsKeys.AnimationQuality, "0");
            T.True(Encoding.UTF8.GetString(doc.ToBytes()).EndsWith($"07UserSettings_E8BE_A000{sep}0\r\n"), "appended with CRLF");
        });

        T.Run("hotkey HUD icons: Apperance set for all items", () =>
        {
            string s = GameSettingsKeys.ListSeparator;
            string list = "{\"Key\":1,\"Apperance\":0}" + s + "{\"Key\":2,\"Apperance\": 1,\"x\":\"y\"}" + s + "{\"Key\":3}";
            var (v, changed, total) = GameSettingsKeys.SetHotkeyAppearance(list, 2);
            T.Eq(2, total, "items with the field");
            T.Eq(2, changed, "changed");
            T.Eq("{\"Key\":1,\"Apperance\":2}" + s + "{\"Key\":2,\"Apperance\":2,\"x\":\"y\"}" + s + "{\"Key\":3}", v, "value");
        });

        T.Section("server config, VDF, status log, Player.log");
        T.Run("config_gameplay.txt: map seed and idle mode", () =>
        {
            var src = B("# comment\nmap_seed: -1\nserver_name: x\nidle_mode_enabled: true\nlist:\n - a\n");
            var (bytes, changed) = ServerConfigEditor.Apply(src, ServerConfigEditor.BenchSettings);
            T.True(changed, "changed");
            T.Eq("# comment\nmap_seed: 1922612460\nserver_name: x\nidle_mode_enabled: false\nlist:\n - a\n", Encoding.UTF8.GetString(bytes), "edited");
            T.True(ServerConfigEditor.IsBenchReady(bytes), "ready");
            var (again, changed2) = ServerConfigEditor.Apply(bytes, ServerConfigEditor.BenchSettings);
            T.True(!changed2, "idempotent");
            T.BytesEq(bytes, again, "same bytes");
        });

        T.Run("libraryfolders.vdf (new and old format) and appmanifest", () =>
        {
            string vdf = "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"700330\"\t\t\"123\"\n\t\t}\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\SteamLibrary\"\n\t}\n}\n";
            var paths = Vdf.LibraryPaths(Vdf.Parse(vdf));
            T.Eq(2, paths.Count, "two libraries");
            T.Eq(@"C:\Program Files (x86)\Steam", paths[0], "unescaped path");
            var old = Vdf.LibraryPaths(Vdf.Parse("\"LibraryFolders\"\n{\n\"TimeNextStatsReport\" \"1\"\n\"1\" \"E:\\\\Games\"\n}"));
            T.Eq(@"E:\Games", old.Single(), "old format");
            var acf = Vdf.Parse("\"AppState\"\n{\n\"appid\" \"700330\"\n\"installdir\" \"SCP Secret Laboratory\"\n\"buildid\" \"20123456\"\n}");
            T.Eq("SCP Secret Laboratory", acf.Get("AppState", "installdir"), "installdir");
            T.Eq("20123456", acf.Get("AppState", "buildid"), "buildid");
        });

        T.Run("status.log lines round-trip", () =>
        {
            var utc = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
            var line = StatusLine.Format("measure-start", "", utc, 123456789, 10000000, 20.0);
            var p = StatusLine.Parse(line);
            T.Eq("measure-start", p.Event, "event");
            T.Eq(utc, p.Utc, "utc");
            T.Near(12.3456789, p.QpcSeconds ?? -1, 1e-9, "qpc seconds");
            T.Near(20.0, p.ScenarioTime ?? -1, 1e-9, "t");
            var w = StatusLine.Parse("warn door sweep failed: x | y | utc=2026-11-30T12:00:00.0000000Z qpc=5 qpf=10 t=1");
            T.Eq("warn", w.Event, "warn event");
            T.Eq("door sweep failed: x | y", w.Args, "args may contain the separator");
            var bare = StatusLine.Parse("waiting");
            T.Eq("waiting", bare.Event, "bare");
            T.True(bare.QpcSeconds == null, "no qpc");
        });

        T.Run("benchmark scene: every dummy, the session's HCZ room and layout, nobody gone, nothing broken", () =>
        {
            StatusLine L(string s) => StatusLine.Parse(s + " | utc=2026-12-02T12:00:00.0000000Z qpc=5 qpf=10 t=0");
            var full = L("ready bots=20 failed=0 hcz=HczMicroHID scene=8ca14ec2c93367be");
            T.Eq("20", full.Arg("bots"), "arg");
            T.Eq(0, full.IntArg("failed"), "int arg");
            T.Eq("HczMicroHID", full.Arg("hcz"), "room");
            T.Eq("8ca14ec2c93367be", full.Arg("scene"), "scene fingerprint");
            T.True(full.Arg("bot") == null && full.Arg("hc") == null && full.IntArg("hcz") == null, "whole keys only, numbers only");
            T.True(BenchScene.ReadyProblem(full, 20, null, null) == null, "full scene, first run");
            T.True(BenchScene.ReadyProblem(full, 20, "HczMicroHID", "8ca14ec2c93367be") == null, "same room and layout as before");
            T.Eq("the benchmark scene was incomplete: 2 of 20 dummies could not be spawned",
                BenchScene.ReadyProblem(L("ready bots=18 failed=2 hcz=HczMicroHID scene=8ca14ec2c93367be"), 20, "HczMicroHID", "8ca14ec2c93367be"), "spawn failures");
            T.True(BenchScene.ReadyProblem(L("ready bots=20 failed=0 hcz=Hcz079 scene=8ca14ec2c93367be"), 20, "HczMicroHID", null)!.Contains("Hcz079 instead of HczMicroHID"), "another room");
            var moved = BenchScene.ReadyProblem(L("ready bots=20 failed=0 hcz=HczMicroHID scene=0123456789abcdef"), 20, "HczMicroHID", "8ca14ec2c93367be");
            T.True(moved != null && moved.Contains("scene 0123456789abcdef instead of 8ca14ec2c93367be") && moved.Contains("start a new tune or test"), "another layout: " + moved);
            T.True(BenchScene.ReadyProblem(L("ready bots=20 failed=0 hcz=HczMicroHID"), 20, "HczMicroHID", "8ca14ec2c93367be") == null, "no fingerprint reported: nothing to compare");
            T.True(BenchScene.ReadyProblem(L("ready steps=212"), 20, null, null) == null, "nothing to check (the warm-up scenario)");

            // A scene the plugin could not build: stops the tune with the plugin's reason (the same map fails again).
            var lines = new[] { L("joined bench"), L("scene v=2 hcz=HczMicroHID hcz-floor=0"), L("scene-error no floor at the hcz station"), L("ready bots=20 failed=0 hcz=HczMicroHID scene=error") };
            var err = L("ready bots=20 failed=0 hcz=HczMicroHID scene=error");
            T.Eq("the benchmark scene could not be built: no floor at the hcz station. A game update may have changed the station rooms; please report this with the run's status.log",
                BenchScene.BuildProblem(err, lines), "scene=error with its reason");
            T.True(BenchScene.BuildProblem(err, new[] { err })!.StartsWith("the benchmark scene could not be built. "), "scene=error without a reason line");
            T.True(BenchScene.BuildProblem(full, lines) == null, "a built scene");
            T.True(BenchScene.BuildProblem(L("ready steps=212"), lines) == null, "the warm-up scenario has no scene");
            T.True(BenchScene.ReadyProblem(err, 20, "HczMicroHID", "8ca14ec2c93367be") == null, "an error is not a layout mismatch (BuildProblem reports it)");

            T.True(BenchScene.EndProblem(L("measure-end run=7 bots=20 broken=0"), 20) == null, "all there, nothing broken");
            T.True(BenchScene.EndProblem(L("measure-end run=7 bots=20"), 20) == null, "all there (an older plugin reports no breakage)");
            T.Eq("3 of 20 dummies were gone before the end of the measurement", BenchScene.EndProblem(L("measure-end run=7 bots=17 broken=0"), 20), "gone");
            T.True(BenchScene.EndProblem(L("measure-end run=7"), 20) == null, "no count reported");
            T.Eq("the map changed during the run: 1 window or door was broken", BenchScene.EndProblem(L("measure-end run=7 bots=20 broken=1"), 20), "one broken");
            T.Eq("the map changed during the run: 3 windows or doors were broken", BenchScene.EndProblem(L("measure-end run=7 bots=20 broken=3"), 20), "three broken");
            T.Eq("3 of 20 dummies were gone before the end of the measurement", BenchScene.EndProblem(L("measure-end run=7 bots=17 broken=2"), 20), "dummies first");
            // The plugin's own guard, scene, stand and physics lines are informational only.
            var guard = L("guard windows=14/14 doors=161/161 loot-removed=2 doors-closed=3 waves-paused=4");
            T.Eq("guard", guard.Event, "guard event");
            T.Eq("14/14", guard.Arg("windows"), "guard windows");
            T.Eq(4, guard.IntArg("waves-paused"), "guard waves");
            T.Eq(4, BenchScene.Version, "current scene version");
        });

        T.Run("resume: a version with the same search, the same benchmark scene, the same game build and GPU driver only", () =>
        {
            var Ok = SLAutoTune.Core.Search.ResumeRules.Block.None;
            SLAutoTune.Core.Model.SystemProfile P(string build, string driver) => new()
            {
                Gpu = new SLAutoTune.Core.Model.GpuInfo { DriverDisplay = driver },
                Game = new SLAutoTune.Core.Model.GameInfo { BuildId = build },
            };
            SLAutoTune.Core.Search.TuneState S(string v, int scene) => new() { ToolVersion = v, SceneVersion = scene, Profile = P("20761234", "566.36") };
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", BenchScene.Version), "1.0.0"), "same");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", BenchScene.Version), "1.0.7"), "a later patch with the same scene");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Scene, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", 2), "1.1.0"), "scene 2 had CASSIE's random glitches (1.0.0)");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Scene, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", 1), "1.0.0"), "scene 1 measured SCP-106's room");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Scene, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", 0), "1.0.0"), "scene 0 measured SCP-079's room");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Version, SLAutoTune.Core.Search.ResumeRules.Check(S("2.0.0", BenchScene.Version), "1.0.0"), "another major version");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Version, SLAutoTune.Core.Search.ResumeRules.Check(S("1.4.0", BenchScene.Version), "1.7.0"), "a 1.4 tune is not continued by 1.7");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.5.0", BenchScene.Version), "1.5.2"), "a 1.5 patch continues a 1.5 tune");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Version, SLAutoTune.Core.Search.ResumeRules.Check(S("1.5.1", BenchScene.Version), "1.7.0"),
                "a 1.5 tune is not continued by 1.7");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.6.0", BenchScene.Version), "1.6.3"), "a 1.6 patch continues a 1.6 tune");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Version, SLAutoTune.Core.Search.ResumeRules.Check(S("1.6.0", BenchScene.Version), "1.7.0"),
                "1.7 searches differently (job batching and sync only with --extras all, quick rounds for the outer workers and mode 2)");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.7.0", BenchScene.Version), "1.7.2"), "a 1.7 patch continues a 1.7 tune");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.7.0", BenchScene.Version), "1.8.0"), "later versions keep 1.7's search");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", BenchScene.Version), "1.0.0", P("20761234", "566.36")), "same game build and driver");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Environment, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", BenchScene.Version), "1.0.0", P("20799999", "566.36")), "game updated");
            T.Eq(SLAutoTune.Core.Search.ResumeRules.Block.Environment, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", BenchScene.Version), "1.0.0", P("20761234", "572.16")), "driver updated");
            T.Eq(Ok, SLAutoTune.Core.Search.ResumeRules.Check(S("1.0.0", BenchScene.Version), "1.0.0", P("", "")), "nothing detected now: not a change");
            T.True(SLAutoTune.Core.Search.ResumeRules.EnvironmentChange(null, P("20761234", "566.36")) == null, "a session without a profile: not a change");
            T.Eq("the game was updated from build 20761234 to 20799999", SLAutoTune.Core.Search.ResumeRules.EnvironmentChange(P("20761234", "566.36"), P("20799999", "572.16")), "the game is named first");
            T.Eq("the GPU driver changed from 566.36 to 572.16", SLAutoTune.Core.Search.ResumeRules.EnvironmentChange(P("20761234", "566.36"), P("20761234", "572.16")), "driver");
            var old = SLAutoTune.Core.Util.Json.Deserialize<SLAutoTune.Core.Search.TuneState>("{\"ToolVersion\":\"0.9.0\",\"Finished\":false}");
            T.Eq(0, old!.SceneVersion, "sessions without a scene version read as scene 0");
            T.True(old.SceneFingerprint == null, "older sessions have no scene fingerprint");
            var st = S("1.0.0", BenchScene.Version);
            st.SceneFingerprint = "8ca14ec2c93367be";
            var back = SLAutoTune.Core.Util.Json.Deserialize<SLAutoTune.Core.Search.TuneState>(SLAutoTune.Core.Util.Json.Serialize(st));
            T.Eq("8ca14ec2c93367be", back!.SceneFingerprint, "the scene fingerprint is saved with the tune");
        });

        T.Run("Player.log: API, threading mode, versions, restarts", () =>
        {
            var lines = new[]
            {
                "Initialize engine version: 6000.0.43f1 (abcdef)",
                "Forcing GfxDevice: Vulkan",
                "GfxDevice: creating device client; kGfxThreadingModeSplitJobs",
                "Game version: 14.2.3",
                "Server is performing a full round restart...",
            };
            var info = PlayerLogParser.Parse(lines);
            T.Eq("Vulkan", info.Device, "device");
            T.Eq(GraphicsApi.Vulkan, info.Api, "api");
            T.Eq(6, info.ThreadingMode, "mode");
            T.Eq("6000.0.43f1", info.UnityVersion, "unity");
            T.Eq("14.2.3", info.GameVersion, "game version");
            T.Eq(1, info.RoundRestarts, "restarts");
            var dx = PlayerLogParser.Parse(new[] { "Direct3D:", "    Version:  Direct3D 11.0 [level 11.1]", "kGfxThreadingModeClientWorkerJobs" });
            T.Eq(GraphicsApi.DX11, dx.Api, "dx11 fallback");
            T.Eq(3, dx.ThreadingMode, "mode 3");
        });
    }
}
