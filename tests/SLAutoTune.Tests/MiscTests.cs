using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

public static class MiscTests
{
    public static void All()
    {
        T.Run("results folder: IP addresses, SteamIDs, names, the Windows user and PC name are hidden", () =>
        {
            const string server = "[2026-12-11 17:59:52.931 +03:00] Done, your server IP address is 95.12.225.77\n" +
                                  "[2026-12-11 17:59:55.876 +03:00] Your server won't be visible on the public server list - (95.12.225.77)\n" +
                                  "[x] 76561198967127797@steam authenticated from endpoint 127.0.0.1:57163. Player ID assigned: 3. Auth token serial number: Cc5IN2wM-SdsG1RJ9.\n" +
                                  "[x] Nickname of 76561198967127797@steam is now the little birdie who told.\n" +
                                  "[x] 123456789012345678@discord joined\n";
            const string player = "Started Steam Client (Aerondight - 76561198967127797)\nOwner:Aerondight (76561198967127797)\n" +
                                  "Connection IP set to 127.0.0.1, port: 7790\nConnecting to 81.226.60.76:7777!\n" +
                                  "Driver 32.0.16.210 loaded, version 1.2.3.4\n" +
                                  "Vulkan PSO: cache data not found [path=C:/Users/Lunar/AppData/Local/Temp/Northwood/SCPSL/vulkan_pso_cache.bin]\n" +
                                  "Launch arguments: \"c:\\program files (x86)\\steam\\SCPSL.exe\" -logFile C:\\Users\\John Smith\\x\\player.log\n" +
                                  "Hello DESKTOP-8NLHRG6, Aerondight's Lunaria\n";
            const string registry = "07hint_keycard::-%(|::1\r\n13nickname::-%(|::Player DESKTOP-8NLHRG6\r\n00HideIP::-%(|::true\r\n";
            const string json = "{\"sessionDir\": \"C:\\\\Users\\\\Lunar\\\\Downloads\\\\results\\\\x\", \"driver\": \"32.0.16.210\"}";

            var names = new HashSet<string>(Redactor.Names(server).Concat(Redactor.Names(player)).Concat(Redactor.Names(registry)));
            T.True(names.SetEquals(new[] { "Aerondight", "the little birdie who told", "Player DESKTOP-8NLHRG6" }), string.Join(" | ", names));

            string s = Redactor.Redact(server, names, allIps: true, "Lunar", "DESKTOP-8NLHRG6");
            T.True(!s.Contains("95.12.225.77") && s.Contains("server IP address is [ip]") && s.Contains("list - ([ip])"), s);
            T.True(s.Contains("[steamid]@steam authenticated from endpoint 127.0.0.1:57163") && s.Contains("serial number: [hidden]"), s);
            T.True(s.Contains("is now [name].") && s.Contains("[id]@discord"), s);

            string p = Redactor.Redact(player, names, allIps: false, "Lunar", "DESKTOP-8NLHRG6");
            T.True(!p.Contains("Aerondight") && !p.Contains("7656119") && !p.Contains("81.226.60.76") && p.Contains("Connecting to [ip]:7777!"), p);
            T.True(p.Contains("Connection IP set to 127.0.0.1") && p.Contains("Driver 32.0.16.210 loaded, version 1.2.3.4"), "loopback and versions stay");
            T.True(p.Contains("C:/Users/[user]/AppData") && p.Contains(@"C:\Users\[user]\x\player.log") && p.Contains("[pc]") && p.Contains("Lunaria"), p);

            string r = Redactor.Redact(registry, names, allIps: false);
            T.Eq("07hint_keycard::-%(|::1\r\n13nickname::-%(|::[name]\r\n00HideIP::-%(|::true\r\n", r, "registry.txt: the nickname only");

            string j = Redactor.Redact(json, null, allIps: false, "Lunar", "PC");
            T.Eq("{\"sessionDir\": \"C:\\\\Users\\\\[user]\\\\Downloads\\\\results\\\\x\", \"driver\": \"32.0.16.210\"}", j, "JSON paths");
            T.True(Json.Deserialize<Dictionary<string, string>>(j) != null, "still valid JSON");
            T.Eq(s, Redactor.Redact(s, names, allIps: true, "Lunar", "DESKTOP-8NLHRG6"), "a second pass changes nothing");
        });

        T.Section("bench config specs");
        T.Run("specs fill missing values from the prior", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            T.Eq("vulkan w5 m6", ConfigSpec.Parse("vulkan,w5", p, null, null).ShortName, "workers override");
            T.Eq("dx11 w2 m3 late", ConfigSpec.Parse("dx11", p, null, null).ShortName, "dx11 prior");
            T.Eq("dx11 w3 m3", ConfigSpec.Parse("dx11 w3 nosync", p, null, null).ShortName, "nosync");
            T.Eq("vulkan w4 m6 sync=wait-for-present", ConfigSpec.Parse("vulkan:w4:m6:sync=wait-for-present", p, null, null).ShortName, "custom sync");
            T.True(ConfigSpec.Parse("stock,vulkan", p, null, null).IsStock, "stock");
            T.Eq(GraphicsApi.DX11, ConfigSpec.Parse("stock", p, null, GraphicsApi.DX11).Api, "stock uses current API");
            var cur = System.Text.Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1\ngfx-threading-mode=3\njob-worker-count=10\nbuild-guid=x\n");
            T.Eq("dx11 current", ConfigSpec.Parse("current", p, cur, GraphicsApi.DX11).ShortName, "current file (written as it is)");
            T.Throws<FormatException>(() => ConfigSpec.Parse("vulkan,turbo", p, null, null), "unknown token");
        });

        T.Section("plain-language results");
        T.Run("change, kept and reason texts", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var vk = PriorRules.For(GraphicsApi.Vulkan, p).Config;
            var dx = PriorRules.For(GraphicsApi.DX11, p).Config;
            T.Eq("5 job workers", SLAutoTune.Core.Report.ConfigText.Change(vk, vk with { Workers = 5 }), "workers");
            T.Eq("threading mode 3 (legacy graphics jobs)", SLAutoTune.Core.Report.ConfigText.Change(vk, vk with { ThreadingMode = 3 }), "mode, full");
            T.Eq("threading mode 3", SLAutoTune.Core.Report.ConfigText.Change(vk, vk with { ThreadingMode = 3 }, brief: true), "mode, brief");
            T.Eq("DirectX 11", SLAutoTune.Core.Report.ConfigText.Change(vk, dx, brief: true), "API, brief");
            T.Eq("DirectX 11 (2 workers, mode 3, late-update sync)", SLAutoTune.Core.Report.ConfigText.Change(vk, dx), "API, full");
            var flip = dx.WithSettings(ExtraParameters.FlipOption().Settings);
            T.Eq("DX11 flip model forced", SLAutoTune.Core.Report.ConfigText.Change(dx, flip), "flip added");
            T.Eq("without DX11 flip model forced", SLAutoTune.Core.Report.ConfigText.Change(flip, dx), "flip dropped (combined check)");
            T.Eq("Northwood's stock config", SLAutoTune.Core.Report.ConfigText.Change(vk, TuneConfig.Stock(GraphicsApi.Vulkan)), "stock");
            T.Eq("4 job workers", SLAutoTune.Core.Report.ConfigText.Kept(vk, vk with { Workers = 3 }), "kept workers");
            T.Eq("Vulkan", SLAutoTune.Core.Report.ConfigText.Kept(vk, dx), "kept API");
            T.Eq("job batching on", SLAutoTune.Core.Report.ConfigText.Kept(vk, vk with { JobBatching = 0 }), "kept batching");
            T.Eq<string?>(null, SLAutoTune.Core.Report.ConfigText.Kept(dx, flip), "an extra-key difference has no core value");

            SLAutoTune.Core.Search.CandidateResult Cand(TuneConfig c, bool inverted, params (double Avg, double Low)[] rounds)
            {
                var deltas = rounds.Select((r, i) => new SLAutoTune.Core.Stats.RoundDelta { RunIndex = i + 2, DAvgPct = r.Avg, DLow1Pct = r.Low }).ToList();
                var decided = inverted ? deltas.Select(SLAutoTune.Core.Search.Tuner.Invert).ToList() : deltas;
                return new SLAutoTune.Core.Search.CandidateResult
                {
                    Config = c, Rounds = deltas, DecisionIsInverted = inverted,
                    Decision = SLAutoTune.Core.Stats.DecisionRule.Decide(decided),
                };
            }
            var rec = new SLAutoTune.Core.Search.ComparisonRecord { Phase = "workers", Baseline = vk };
            string R(SLAutoTune.Core.Search.CandidateResult c) => SLAutoTune.Core.Report.ConfigText.Reason(rec, c);
            T.Eq("slower in every round", R(Cand(vk with { Workers = 5 }, false, (-2.0, -1.0), (-3.0, -2.0))), "loss");
            T.Eq("faster in both rounds", R(Cand(vk with { Workers = 5 }, false, (3.0, 1.0), (3.5, 0.0))), "win");
            T.Eq("about the same average, worse 1% lows: keeps the current setting", R(Cand(vk with { Workers = 5 }, false, (-1.0, -5.0), (0.5, -6.0))), "worse lows");
            T.Eq("within run-to-run noise: keeps the current setting", R(Cand(vk with { Workers = 5 }, false, (0.4, 0.5), (-0.3, -1.0))), "noise");
            T.Eq("faster on average, but the 1% lows got worse: keeps the current setting", R(Cand(vk with { Workers = 5 }, false, (3.0, -4.0), (3.5, -3.0))), "faster, worse lows");
            // A noisy session: the decision and its words use the scaled thresholds.
            var noisyRec = new SLAutoTune.Core.Search.ComparisonRecord { Phase = "workers", Baseline = vk, NoiseAvgPct = 2.0, NoiseLow1Pct = 3.0 };
            var noisyOpts = new SLAutoTune.Core.Stats.DecisionOptions { NoiseAvgPct = 2.0, NoiseLow1Pct = 3.0, EscalateNearMisses = false };
            var nd = new[] { (3.0, 0.0), (2.4, 0.0) }.Select((r, i) => new SLAutoTune.Core.Stats.RoundDelta { RunIndex = i + 2, DAvgPct = r.Item1, DLow1Pct = r.Item2 }).ToList();
            var noisyCand = new SLAutoTune.Core.Search.CandidateResult { Config = vk with { Workers = 5 }, Rounds = nd, Decision = SLAutoTune.Core.Stats.DecisionRule.Decide(nd, noisyOpts) };
            T.Eq("faster, but within this PC's run-to-run noise (about 2.0% per run): keeps the current setting",
                SLAutoTune.Core.Report.ConfigText.Reason(noisyRec, noisyCand), "noisy PC: +2.7% is noise");
            T.Eq("faster in both rounds", R(Cand(vk with { Workers = 5 }, false, (3.0, 0.0), (2.4, 0.0))), "the same rounds at 1% noise win");
            rec.Phase = "confirm";
            T.Eq("the tuned config is faster in both rounds", R(Cand(TuneConfig.Stock(GraphicsApi.Vulkan), true, (-5.0, -6.0), (-4.0, -5.0))), "inverted win");
            T.Eq("no clear difference", R(Cand(TuneConfig.Stock(GraphicsApi.Vulkan), true, (-0.5, 1.0), (0.3, -1.0))), "inverted tie");
            rec.Phase = "extras-screen";
            var screen = Cand(vk with { JobBatching = 0 }, false, (-2.0, -3.0));
            screen.Decision = screen.Decision with { Reason = "no gain in the quick check" };
            T.Eq("one quick round: not worth a full comparison", R(screen), "screen");
            rec.Phase = "workers";
            T.True(SLAutoTune.Core.Report.ConfigText.Explain(rec, Cand(vk with { Workers = 5 }, false, (-2.0, -1.0), (-3.0, -2.0))).EndsWith("(-2.5% avg, -1.5% 1% lows)"), "explain adds the means");
        });

        T.Section("threading-mode checks");
        T.Run("Unity's substitutions are accepted, others are not", () =>
        {
            T.True(GfxThreadingModes.Accepted(GraphicsApi.Vulkan, 2, true).SequenceEqual(new[] { 2, 3 }), "2 with graphics jobs on runs as 3 (seen in a 1.2 full tune)");
            T.True(GfxThreadingModes.Accepted(GraphicsApi.Vulkan, 6, true).SequenceEqual(new[] { 6 }), "Vulkan honours 6 with graphics jobs");
            T.True(GfxThreadingModes.Accepted(GraphicsApi.DX11, 6, true).SequenceEqual(new[] { 6, 3 }), "D3D11 reverts 6 to 3");
            T.True(GfxThreadingModes.Accepted(GraphicsApi.Vulkan, 2, false).SequenceEqual(new[] { 2 }), "2 without graphics jobs is the render thread");
            T.True(GfxThreadingModes.Accepted(GraphicsApi.Vulkan, 6, false).Contains(2), "a job mode without graphics jobs may fall back to 2");
            T.True(GfxThreadingModes.Accepted(GraphicsApi.Vulkan, 3, null).Contains(2) && GfxThreadingModes.Accepted(GraphicsApi.Vulkan, 2, null).Contains(3), "jobs key not set: both");
            T.True(GfxThreadingModes.SubstitutionNote(GraphicsApi.Vulkan, 2, 3)!.Contains("graphics jobs are on"), "note for 2 -> 3");
            T.Eq<string?>(null, GfxThreadingModes.SubstitutionNote(GraphicsApi.DX11, 6, 3), "no note for the documented D3D11 revert");
            var doc = BootConfigDocument.Parse(System.Text.Encoding.UTF8.GetBytes("gfx-enable-gfx-jobs=1\ngfx-threading-mode=2\n"));
            var cfg = new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 2, GfxJobs = 1, Workers = 6 };
            T.True(cfg.ExpectedThreadingModes(doc)!.Contains(3), "the friend's run 33 is accepted now");
        });

        T.Run("crash logs name the overlay hooks that were loaded", () =>
        {
            var lines = new[]
            {
                "Crash!!!",
                @"C:\ProgramData\obs-studio-hook\graphics-hook64.dll:graphics-hook64.dll (00007FFA69EF0000), size: 319488",
                @"C:\Program Files (x86)\CapFrameX\vulkan\cfx_osd_vklayer.dll:cfx_osd_vklayer.dll (00007FFA47C20000)",
                @"D:\Steam\steamapps\common\HudSight\hooks\hudsightvk64.dll:hudsightvk64.dll (00007FFA70430000)",
                @"D:\Steam\gameoverlayrenderer64.dll:gameoverlayrenderer64.dll (00007FFA4D6F0000)",
            };
            var hooks = SLAutoTune.Core.Util.PlayerLogParser.HookPrograms(lines);
            T.True(hooks.SequenceEqual(new[] { "OBS Studio (game capture)", "CapFrameX overlay", "HudSight" }), string.Join(", ", hooks));
        });

        T.Run("a Player.log line the game is still writing is not read during the run", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "slat-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "player.log");
                // Mode 5 cut off after "Direct" would read as mode 0.
                File.WriteAllText(path, "Forcing GfxDevice: Direct3D 12\r\nGfxDevice: creating device client; kGfxThreadingModeDirect");
                var partial = SLAutoTune.Core.Util.PlayerLogParser.ParseFile(path, completeLinesOnly: true);
                T.Eq("Direct3D 12", partial.Device, "complete lines are read");
                T.True(partial.ThreadingMode == null, "the unfinished last line is ignored");
                var done = SLAutoTune.Core.Util.PlayerLogParser.ParseFile(path);
                T.Eq(0, done.ThreadingMode ?? -1, "after the game exited the last line counts");
                File.AppendAllText(path, "NativeJobs\n");
                T.Eq(5, SLAutoTune.Core.Util.PlayerLogParser.ParseFile(path, completeLinesOnly: true).ThreadingMode ?? -1, "the finished line is read");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        });

        T.Section("match recording (spec section 10)");
        T.Run("Player.log lines: scene loads, full and fast round restarts", () =>
        {
            T.Eq(MatchEvent.GameScene, MatchLog.Classify("SceneLoaded 2. Facility"), "map loaded");
            T.Eq(MatchEvent.MenuScene, MatchLog.Classify("SceneLoaded 1. NewMainMenu"), "menu loaded");
            T.Eq(MatchEvent.None, MatchLog.Classify("SceneLoaded 2. Loader"), "another scene");
            T.Eq(MatchEvent.None, MatchLog.Classify("SceneLoaded"), "cut off");
            T.Eq(MatchEvent.RoundRestart, MatchLog.Classify("Server is performing a full round restart. Reconnection time: 5."), "full restart");
            T.Eq(MatchEvent.RoundRestart, MatchLog.Classify(
                "<color=#808080><size=18>[12:00:01<size=16>.250</size>]</size></color> <color=#FFFFFF>Server is performing a full round restart with connection redirection to port 7778. Reconnection time: 5.</color>"),
                "full restart in the console's colours");
            T.Eq(MatchEvent.RoundRestart, MatchLog.Classify("Server has requested to kill all coroutines by triggering a fast round restart."), "fast restart");
            T.Eq(MatchEvent.None, MatchLog.Classify("FastRestartInProgress set to: True"), "fast restart flag on");
            T.Eq(MatchEvent.FastRestartDone, MatchLog.Classify("FastRestartInProgress set to: False"), "fast restart done");
            T.Eq(MatchEvent.None, MatchLog.Classify("Forcing GfxDevice: Vulkan"), "anything else");
            T.Eq(MatchState.InGame, MatchLog.StateAfter(new[] { "Initialize engine version", "SceneLoaded 1. NewMainMenu", "SceneLoaded 2. Facility" }), "on a server");
            T.Eq(MatchState.Loading, MatchLog.StateAfter(new[] { "SceneLoaded 2. Facility", "Server is performing a full round restart. Reconnection time: 5." }), "restarting");
            T.Eq(MatchState.Menu, MatchLog.StateAfter(new[] { "SceneLoaded 2. Facility", "SceneLoaded 1. NewMainMenu" }), "left");
            T.Eq(MatchState.Menu, MatchLog.StateAfter(Array.Empty<string>()), "just started");
        });

        T.Run("in a match: from 10 s after the map loads until a restart or leaving; a missing end of loading is capped", () =>
        {
            var o = new RecordAnalysis.Options();
            string P(List<(double From, double To)> l) => string.Join(" ", l.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.From:0}-{p.To:0}")));
            var marks = new List<MatchMark>
            {
                new(100, MatchEvent.GameScene),        // joined
                new(400, MatchEvent.RoundRestart),     // round over
                new(430, MatchEvent.GameScene),        // next round's map
                new(800, MatchEvent.MenuScene),        // left
                new(900, MatchEvent.GameScene),        // joined another server
            };
            T.Eq("110-398 440-795 910-1000", P(RecordAnalysis.InMatch(MatchState.Menu, marks, 50, 1000, o)), "join, restart, leave, join");
            T.Eq("10-398 440-500", P(RecordAnalysis.InMatch(MatchState.InGame, marks.Where(m => m.Sec > 100).ToList(), 0, 500, o)), "on a server already");
            T.Eq("440-500", P(RecordAnalysis.InMatch(MatchState.Loading, new List<MatchMark> { new(400, MatchEvent.RoundRestart), new(430, MatchEvent.GameScene) }, 400, 500, o)),
                "started at the restart");
            T.Eq("200-300", P(RecordAnalysis.InMatch(MatchState.Loading, new List<MatchMark> { new(110, MatchEvent.RoundRestart) }, 100, 300, o)), "no end in the log: 90 s");
            T.Eq("80-1000", P(RecordAnalysis.InMatch(MatchState.Loading, new List<MatchMark> { new(70, MatchEvent.FastRestartDone) }, 60, 1000, o)), "fast restart done");
            T.Eq("10-50 65-200", P(RecordAnalysis.InMatch(MatchState.InGame, new List<MatchMark> { new(55, MatchEvent.GameScene) }, 0, 200, o)),
                "a map that loads during a match (reconnect): the 5 s before its line are left out too");
            T.Eq("", P(RecordAnalysis.InMatch(MatchState.Menu, new List<MatchMark>(), 0, 100, o)), "menu only");
        });

        T.Run("a recording counts only match time with the game focused, and splits rounds", () =>
        {
            // 0-30 s menu (60 FPS), map loads at 30 s, play at 150 FPS until the restart at 200 s, loading screen
            // until the next map at 220 s, play at 100 FPS until 400 s; unfocused 100-110 s.
            var presents = new List<double>();
            for (double t = 0; t < 30; t += 1.0 / 60) presents.Add(t);
            for (double t = 30; t < 200; t += 1.0 / 150) presents.Add(t);
            for (double t = 200; t < 220; t += 0.5) presents.Add(t);
            for (double t = 220; t < 400; t += 1.0 / 100) presents.Add(t);
            var focus = new List<(double, bool)>();
            for (double t = 0; t < 400; t += 0.1) focus.Add((t, !(t >= 100 && t < 110)));
            var marks = new List<MatchMark> { new(30, MatchEvent.GameScene), new(200, MatchEvent.RoundRestart), new(220, MatchEvent.GameScene) };
            var s = RecordAnalysis.Analyze(presents, focus, MatchState.Menu, marks, 0, 400, "test");
            T.Eq(2, s.Version, "version");
            T.Eq(1, s.RoundRestarts, "restarts");
            // in a match: 40-198 and 230-400 = 328 s; unfocused 99.9-112 inside it
            T.Near(328 - 12.1, s.IncludedMinutes * 60, 0.3, "counted seconds");
            T.Eq(400 - 328, s.ExcludedLoadingSec, "menu, loading screen and the 10 s after each map");
            T.Eq(12, s.ExcludedUnfocusedSec, "unfocused plus 2 s");
            T.True(s.Stats.MaxMs < 11, $"no frame spans a gap (max {s.Stats.MaxMs:0.0} ms)");
            T.Eq(2, s.Rounds.Count, "two rounds");
            T.Near(150, s.Rounds[0].AvgFps, 1, "round 1 at 150 FPS");
            T.Near(100, s.Rounds[1].AvgFps, 1, "round 2 at 100 FPS");
            T.True(!s.Rounds[0].Complete && !s.Rounds[1].Complete, "neither round was recorded from restart to restart");
            var one = RecordAnalysis.Analyze(presents, focus, MatchState.Loading, marks.Skip(1).ToList(), 200, 400, "test", startedAtRestart: true, endedAtRestart: true);
            T.True(one.Rounds.Count == 1 && one.Rounds[0].Complete, "a recording from restart to restart is one complete round");
            T.Near(100, one.Stats.AvgFps, 1, "only the second round");
            var csv = RecordAnalysis.FramesCsv(presents, focus, MatchState.Menu, marks, 0, 400);
            T.True(csv.StartsWith("seconds,frame_ms,counted\n", StringComparison.Ordinal), "csv header");
            T.Eq(presents.Count + 1, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, "a line per present");
            var text = RecordAnalysis.Describe(s, "Vulkan");
            T.True(text.StartsWith("API: Vulkan\n", StringComparison.Ordinal) && text.Contains("per round") && text.Contains("round 2 (part)"), "report text");
        });

        T.Run("recording session: start on join or at a restart, stop at the round's end, on leaving, on closing", () =>
        {
            const string Map = "SceneLoaded 2. Facility", Menu = "SceneLoaded 1. NewMainMenu";
            const string Restart = "Server is performing a full round restart. Reconnection time: 5.";
            // In the menu, start on join, stop at the end of the round.
            var s = new MatchSession(MatchStart.Join, MatchStop.Round);
            s.Replay("Initialize engine version: 6000.0.43f1");
            s.Replay(Menu);
            T.True(s.ReplayDone(10) == null && s.T0 == null, "menu: waits");
            T.Eq("Joined a server: recording.", s.Line(Map, 20), "join starts it");
            T.True(s.T0 == 20 && s.StateAtStart == MatchState.Menu && s.SettledAt == 30, "t0, state before, settling");
            T.True(s.Line("some other line", 25) == null && s.Recording, "other lines change nothing");
            s.Line(Restart, 300);
            T.True(s.Done && s.T1 == 300 && s.EndedAtRestart && s.StoppedBy == "the round ended", "the round ended");
            T.True(s.Line(Map, 320) == null && s.Marks.Count == 2, "nothing after the end");

            // On a server already, start on join: starts at once; leaving ends it.
            s = new MatchSession(MatchStart.Join, MatchStop.Round);
            s.Replay(Menu);
            s.Replay(Map);
            T.Eq("You are on a server: recording.", s.ReplayDone(50), "starts at once");
            T.True(s.T0 == 50 && s.StateAtStart == MatchState.InGame && s.SettledAt == 60 && s.Started == "on a server already", "t0");
            s.Line(Menu, 400);
            T.True(s.Done && s.StoppedBy == "you left the server" && !s.EndedAtRestart, "left the server");

            // Start at the next restart, stop by hand: rounds go on until the player stops.
            s = new MatchSession(MatchStart.Restart, MatchStop.Manual);
            s.Replay(Map);
            T.True(s.ReplayDone(5) == null && s.T0 == null && s.SettledAt == 5, "on a server: waits for the restart, map settled");
            T.True(s.Line(Map, 50) == null && s.T0 == null, "a map load is not a restart");
            T.Eq("Round restart: recording the next round.", s.Line(Restart, 100), "restart starts it");
            T.True(s.StartedAtRestart && s.State == MatchState.Loading, "loading after the restart");
            s.Line(Map, 120);
            T.True(s.State == MatchState.InGame && s.SettledAt == 130, "next map");
            s.Line(Restart, 400);
            s.Line(Map, 420);
            T.True(s.Recording && s.Marks.Count == 4, "manual: restarts don't stop it");
            s.UserStop(600);
            T.True(s.Done && s.T1 == 600 && s.StoppedBy == "you stopped it", "stopped by the player");
            var sum = s.Analyze(new List<double>(), new List<(double, bool)>(), "test");
            T.True(sum.RoundRestarts == 1 && sum.Start == "at a round restart" && sum.StoppedBy == "you stopped it", "summary");

            // The game closes: before the start it waits for the game again, during the recording it ends it.
            s = new MatchSession(MatchStart.Join, MatchStop.Manual);
            s.Line(Map, 10);
            s.GameGone(100);
            T.True(s.Done && s.StoppedBy == "the game closed", "closed while recording");
            s = new MatchSession(MatchStart.Restart, MatchStop.Manual);
            s.Replay(Map);
            s.ReplayDone(1);
            s.GameGone(50);
            T.True(!s.Done && s.T0 == null && s.State == MatchState.Menu, "closed before the start: waits");
            s.UserStop(60);
            T.True(!s.Done, "stopping before the start records nothing");

            // Time limit, and a fast restart that ends with its flag.
            s = new MatchSession(MatchStart.Join, MatchStop.Manual);
            s.Line(Map, 0);
            s.CheckLimit(59, 60);
            T.True(s.Recording, "under the limit");
            s.CheckLimit(61, 60);
            T.True(s.Done && s.T1 == 60 && s.StoppedBy == "the time limit was reached", "limit");
            s = new MatchSession(MatchStart.Join, MatchStop.Manual);
            s.Line(Map, 0);
            s.Line("Server has requested to kill all coroutines by triggering a fast round restart.", 100);
            s.Line("FastRestartInProgress set to: True", 101);
            T.True(s.State == MatchState.Loading, "fast restart loading");
            s.Line("FastRestartInProgress set to: False", 108);
            T.True(s.State == MatchState.InGame && s.SettledAt == 118, "fast restart done");
        });

        T.Run("log follower: the previous run's log is skipped, lines come back once as replay, then live", () =>
        {
            string dir = Path.Combine(Path.GetTempPath(), "slat-log-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string path = Path.Combine(dir, "Player.log");
                File.WriteAllText(path, "old run\nSceneLoaded 2. Facility\n");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-10));
                var f = new LogFollower(path);
                f.Attach(DateTime.Now.AddMinutes(-1));
                T.True(f.ReadNew().Count == 0 && f.Found && !f.Replayed, "a log older than the game run is the previous run's");
                File.WriteAllText(path, "Initialize engine\nSceneLoaded 1. NewMainMenu\npart");
                var first = f.ReadNew();
                T.True(f.Replayed && first.Count == 2 && first.All(x => x.Replay), "the lines it had come back as replay; the cut-off one waits");
                File.AppendAllText(path, "ial line\nSceneLoaded 2. Facility\n");
                var next = f.ReadNew();
                T.True(next.Count == 2 && next[0].Line == "partial line" && next.All(x => !x.Replay), "then live, the cut-off line completed");
                T.True(f.ReadNew().Count == 0, "nothing new");
                File.AppendAllBytes(path, new byte[] { 0x63, 0x61, 0x66, 0xC3 });          // "caf" + half of "é"
                T.True(f.ReadNew().Count == 0, "a character cut in half waits");
                File.AppendAllBytes(path, new byte[] { 0xA9, 0x0A });
                T.Eq("café", f.ReadNew().Single().Line, "UTF-8 across reads");
                File.WriteAllText(path, "new run\n");
                var again = f.ReadNew();
                T.True(again.Count == 1 && again[0].Replay, "a shorter file is a new log: replay again");
                f.Detach();
                File.AppendAllText(path, "more\n");
                T.True(f.ReadNew().Count == 0 && !f.Replayed, "detached");
                var missing = new LogFollower(Path.Combine(dir, "none.log"));
                missing.Attach(DateTime.MinValue);
                T.True(missing.ReadNew().Count == 0 && !missing.Found, "no log");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        });

        T.Run("older recordings still read", () =>
        {
            const string old = "{\"minutes\":20.1,\"includedMinutes\":17.5,\"stats\":{\"frames\":150000,\"avgFps\":142.5,\"low1Fps\":80.1},\"hitchesOver50Per10Min\":1.2," +
                               "\"hitchesOver100Per10Min\":0.3,\"roundRestarts\":2,\"excludedLowFpsSec\":60,\"excludedRestartSec\":46,\"excludedUnfocusedSec\":12,\"source\":\"DXGI\"}";
            var s = SLAutoTune.Core.Util.Json.Deserialize<RecordAnalysis.Summary>(old)!;
            T.Near(142.5, s.Stats.AvgFps, 1e-9, "stats");
            T.Eq(60, s.ExcludedLowFpsSec, "old field");
            T.Eq(0, s.Version, "old version");
            T.True(s.Rounds.Count == 0 && s.Start == "", "new fields empty");
        });

        T.Section("1.3.0 refinements");
        T.Run("GPU load: the busiest graphics or compute engine (DX12 and Vulkan on recent NVIDIA GPUs use Graphics_1)", () =>
        {
            const string luid = "luid_0x00000000_0x0000D1F8_phys_0";
            (string, double) I(int pid, int eng, string type, double v) => ($"pid_{pid}_{luid}_eng_{eng}_engtype_{type}", v);
            T.Eq<double?>(83.5, GpuEngines.BusyPct(new[] { I(42, 0, "3D", 0), I(42, 1, "Graphics_1", 83.5), I(42, 2, "Copy", 4) }, 42), "3D at 0%, Graphics_1 busy");
            T.Eq<double?>(37.0, GpuEngines.BusyPct(new[] { I(42, 0, "3D", 37), I(42, 5, "Compute_0", 2), I(42, 3, "VideoDecode", 60) }, 42), "DirectX 11: the 3D engine; video left out");
            T.Eq<double?>(null, GpuEngines.BusyPct(new[] { I(42, 2, "Copy", 4), I(7, 0, "3D", 90) }, 42), "no graphics engine of this process");
            T.Eq<double?>(null, GpuEngines.BusyPct(new[] { I(420, 0, "3D", 90) }, 42), "pid 420 is not pid 42");
            T.Eq<double?>(100.0, GpuEngines.BusyPct(new[] { I(42, 0, "3D", 70), I(42, 4, "3D", 60) }, 42), "two 3D engines of one adapter add up, at most 100");
            T.Eq<double?>(55.0, GpuEngines.BusyPct(new[] { ($"pid_42_luid_0x1_0x2_phys_0_eng_0_engtype_3D", 55.0), ($"pid_42_luid_0x3_0x4_phys_0_eng_0_engtype_3D", 20.0) }, 42),
                "two adapters: the busier one");
            T.True(GpuEngines.IsGraphicsOrCompute("High Priority 3D") && GpuEngines.IsGraphicsOrCompute("High Priority Compute") && !GpuEngines.IsGraphicsOrCompute("Cuda") &&
                   !GpuEngines.IsGraphicsOrCompute("Video Encode"), "engine types");
        });

        T.Run("better 1% lows inside this PC's 1% low noise: said so, not called noise", () =>
        {
            var vk = PriorRules.For(GraphicsApi.Vulkan, ProfileTests.Ryzen7600X()).Config;
            // The 7700 with SMT on: the full CPU affinity comparison of a real tune (1% lows vary 5.1% per run there).
            var rec = new SLAutoTune.Core.Search.ComparisonRecord { Phase = "affinity", Baseline = vk, NoiseAvgPct = 0.558, NoiseLow1Pct = 5.07, QuietAvgPct = 0.565 };
            var o = new SLAutoTune.Core.Stats.DecisionOptions { NoiseAvgPct = 0.558, NoiseLow1Pct = 5.07, QuietAvgPct = 0.565 };
            var rounds = new[] { (-0.52, 5.06, 36.06), (-0.62, 5.33, 42.44) }
                .Select((r, i) => new SLAutoTune.Core.Stats.RoundDelta { RunIndex = i + 2, DAvgPct = r.Item1, DLow1Pct = r.Item2, DLow01Pct = r.Item3 }).ToList();
            var c = new SLAutoTune.Core.Search.CandidateResult { Config = vk with { AffinityMask = 0xFFFC }, Rounds = rounds, Decision = SLAutoTune.Core.Stats.DecisionRule.Decide(rounds, o) };
            T.Eq(SLAutoTune.Core.Stats.Verdict.Tie, c.Decision.Verdict, "not a win at this noise");
            T.Eq("smoother, but within this PC's run-to-run noise of the 1% lows (about 5.1% per run)", SLAutoTune.Core.Report.ConfigText.Reason(rec, c), "reason");
            T.True(SLAutoTune.Core.Report.TuneSummary.SmootherHint(c), "the hint: 1% and 0.1% lows better in every round");
            var flat = rounds.Select(r => r with { DLow01Pct = -r.DLow01Pct }).ToList();
            T.True(!SLAutoTune.Core.Report.TuneSummary.SmootherHint(new SLAutoTune.Core.Search.CandidateResult { Config = c.Config, Rounds = flat, Decision = c.Decision }),
                "no hint when the 0.1% lows got worse");
            var quiet = new SLAutoTune.Core.Search.ComparisonRecord { Phase = "workers", Baseline = vk };
            var q = new SLAutoTune.Core.Search.CandidateResult { Config = vk with { Workers = 5 }, Rounds = rounds, Decision = SLAutoTune.Core.Stats.DecisionRule.Decide(rounds) };
            T.Eq("not decided yet", SLAutoTune.Core.Report.ConfigText.Reason(quiet, q), "at the reference noise +5% lows in both rounds is a marginal win: one more round");
        });

        T.Run("what was tested: changes the final check did not keep are marked, not shown as found", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var prior = PriorRules.For(GraphicsApi.DX11, p).Config;   // w2 m3 late
            var tuned = prior with { JobsSync = null };
            SLAutoTune.Core.Search.CandidateResult Win(TuneConfig c) => new()
            {
                Config = c,
                Rounds = new() { new SLAutoTune.Core.Stats.RoundDelta { DAvgPct = 3 }, new SLAutoTune.Core.Stats.RoundDelta { DAvgPct = 4 } },
                Decision = new SLAutoTune.Core.Stats.DecisionResult(SLAutoTune.Core.Stats.Verdict.Win, "faster", 3.5, 0, 0),
            };
            var state = new SLAutoTune.Core.Search.TuneState { SessionId = "s", Profile = p, Prior = prior };
            state.Comparisons.Add(new SLAutoTune.Core.Search.ComparisonRecord { Id = "w", Phase = "workers", Baseline = prior, Candidates = { Win(prior with { Workers = 3 }) } });
            state.Comparisons[0].Candidates[0].Decision = new SLAutoTune.Core.Stats.DecisionResult(SLAutoTune.Core.Stats.Verdict.Tie, "noise", 0.2, 0, 0);
            state.Comparisons.Add(new SLAutoTune.Core.Search.ComparisonRecord { Id = "s", Phase = "sync", Baseline = prior, Candidates = { Win(tuned) }, Winner = tuned });
            var confirm = new SLAutoTune.Core.Search.ComparisonRecord { Id = "c", Phase = "confirm", Baseline = tuned, Winner = tuned };
            confirm.Candidates.Add(new SLAutoTune.Core.Search.CandidateResult { Config = TuneConfig.Stock(GraphicsApi.DX11), DecisionIsInverted = true,
                Decision = new SLAutoTune.Core.Stats.DecisionResult(SLAutoTune.Core.Stats.Verdict.Win, "", 4, 0, 0) });
            state.Comparisons.Add(confirm);
            var sync = SLAutoTune.Core.Report.TuneSummary.Steps(state).First(r => r.Step == "Graphics-jobs sync");
            T.True(sync.Result == "default (was late-update)" && sync.Tone == SLAutoTune.Core.Report.Tone.Good, $"kept by the final check: found ({sync.Result})");

            confirm.Winner = prior;   // the final check kept the rule-based config
            sync = SLAutoTune.Core.Report.TuneSummary.Steps(state).First(r => r.Step == "Graphics-jobs sync");
            T.True(sync.Result == "default (was late-update), not kept" && sync.Tone == SLAutoTune.Core.Report.Tone.Neutral && sync.Details.StartsWith("not in the result: the final check kept the rule-based config", StringComparison.Ordinal),
                $"rule-based kept: not kept ({sync.Result} / {sync.Details})");
            var workers = SLAutoTune.Core.Report.TuneSummary.Steps(state).First(r => r.Step == "Job workers");
            T.True(workers.Result == "2 (kept)", "an unchanged step stays as it was");
            confirm.Winner = TuneConfig.Stock(GraphicsApi.DX11);
            sync = SLAutoTune.Core.Report.TuneSummary.Steps(state).First(r => r.Step == "Graphics-jobs sync");
            T.True(sync.Result.EndsWith(", not kept", StringComparison.Ordinal) && sync.Details.Contains("Northwood's stock config", StringComparison.Ordinal), "stock kept: not kept");
        });

        T.Run("the noise line says when noisy 1% lows raise the bar for smoother settings", () =>
        {
            var state = new SLAutoTune.Core.Search.TuneState { SessionId = "s", Profile = ProfileTests.Ryzen7600X(), NoiseAvgPct = 0.56, NoiseLow1Pct = 5.07, NoiseSamples = 60, NoiseScaled = true };
            var n = SLAutoTune.Core.Report.TuneSummary.Noise(state)!;
            T.True(n.Meaning.EndsWith("; the 1% lows vary more, so smoother settings count only from about 8% better 1% lows", StringComparison.Ordinal), n.Meaning);
            state.NoiseLow1Pct = 2.4;
            T.True(!SLAutoTune.Core.Report.TuneSummary.Noise(state)!.Meaning.Contains("1% lows vary", StringComparison.Ordinal), "usual 1% lows: not mentioned");
        });

        T.Run("what limited the frame rate: from the result's graphics API only", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var state = new SLAutoTune.Core.Search.TuneState { SessionId = "s", Profile = p };
            void Add(GraphicsApi api, double gpu, int n)
            {
                var cfg = new TuneConfig { Api = api, Workers = 4 };
                for (int i = 0; i < n; i++)
                    state.Runs.Add(new SLAutoTune.Core.Search.RunRecord { Index = state.Runs.Count + 1, Config = cfg, ConfigHash = cfg.Hash, Valid = true, Counted = true, MainThreadCpuPct = 99, GpuBusyPct = gpu });
            }
            Add(GraphicsApi.Vulkan, 95, 6);
            Add(GraphicsApi.DX11, 37, 5);
            state.Final = new TuneConfig { Api = GraphicsApi.DX11, Workers = 4 };
            var b = SLAutoTune.Core.Report.TuneSummary.Bottleneck(state)!.Value.Text;
            T.True(b.StartsWith("the game's main CPU thread (DirectX 11: main thread 99% busy, GPU 37%)", StringComparison.Ordinal), b);
            state.Final = null;
            b = SLAutoTune.Core.Report.TuneSummary.Bottleneck(state)!.Value.Text;
            T.True(b.StartsWith("the GPU (Vulkan: main thread 99% busy, GPU 95%)", StringComparison.Ordinal), "no result yet: the API with the most runs (" + b + ")");
        });
    }
}
