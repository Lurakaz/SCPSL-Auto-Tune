using System.Globalization;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>Animation quality and hotkey icons: the settings in registry.txt, the tune's game settings step, and what else a report says would give FPS.</summary>
public static class GameSettingsTests
{
    private static readonly string Sep = RegistryTxtDocument.Separator, Item = GameSettingsKeys.ListSeparator;

    private static RegistryTxtDocument Doc(params (string Key, string Value)[] entries)
        => RegistryTxtDocument.Parse(Encoding.UTF8.GetBytes(string.Concat(entries.Select(e => e.Key + Sep + e.Value + "\r\n"))));

    private static string Hotkey(int key, int look, string item = "Medkit") => $"{{\"Key\":{key},\"Apperance\":{look},\"Items\":[\"{item}\"]}}";

    /// <summary>
    /// The reference truth, in which every game setting still at the player's costs its share: <paramref name="animation"/> and
    /// <paramref name="icons"/> are the gains without it (1% lows by 70% of that).
    /// </summary>
    private static Func<TuneConfig, (double, double, double)> Truth(double animation, double icons) => c =>
    {
        var (a, l, l01) = SimulationTests.ReferenceTruth(c with { Tweaks = GameTweak.None });
        double g = 1, w = 1;
        if (c.Tweaks.HasFlag(GameTweak.Animation)) { g *= 1 + animation; w *= 1 + 0.7 * animation; }
        if (c.Tweaks.HasFlag(GameTweak.HotkeyIcons)) { g *= 1 + icons; w *= 1 + 0.7 * icons; }
        return (a * g, l * w, l01 * w);
    };

    private static SystemProfile Profile(int quality = 2, int icons = 6)
    {
        var p = ProfileTests.Ryzen7600X();
        p.Game = new GameInfo { Screen = ScreenMode.Borderless, Tweaks = new GameTweakState(quality, icons, icons) };
        return p;
    }

    private const GameTweak Both = GameTweak.Animation | GameTweak.HotkeyIcons;

    private static TuneOptions Opts(GameTweak tweaks, TuneMode mode = TuneMode.Quick, ApiChoice api = ApiChoice.DX11) => new()
    {
        Mode = mode, Api = api, ShaderCacheWarm = true, AssumeYes = true, RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off, PriorityCheck = false, TryTweaks = tweaks,
    };

    private static (TuneResult Result, TuneState State, SimExecutor Exec) Run(TuneOptions o, SimExecutor e, SystemProfile? p = null)
    {
        var s = new TuneState { SessionId = "sim", Profile = p ?? Profile(), CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        return (new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult(), s, e);
    }

    /// <summary>
    /// A finished full tune of a game on DirectX 11 whose animation quality costs 8% and whose hotkey icons cost 6%, with courses,
    /// on a PC whose RAM runs below its rated speed ('--write-session &lt;dir&gt; game').
    /// </summary>
    public static TuneState Session()
    {
        var p = Profile();
        p.Ram = new RamInfo { Modules = new() { new MemoryModule { PartNumber = "KF560C36-16", ConfiguredSpeed = 4800, SizeMB = 16384, Type = "DDR5" } } };
        p.Os.HvciRunning = true;
        var e = new SimExecutor(Truth(0.08, 0.06), Experiments.Gauss(0.7), 79) { Traces = true, ServerCores = 0.6, GameCores = 2.6 };
        var s = new TuneState { SessionId = "game", Profile = p, ToolVersion = "1.9.0", SceneVersion = BenchScene.Version, CreatedUtc = DateTime.UtcNow };
        new Tuner(Opts(Both, TuneMode.Full, ApiChoice.Auto) with { PriorityCheck = true }, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        s.Applied = true;
        s.AppliedChanges = new() { "boot.config job-worker-count: (absent) -> 2", "registry.txt hotkey icons: 6 of 6 hidden (the hotkeys keep working)", "registry.txt animation quality: Medium -> Very low" };
        return s;
    }

    public static void All()
    {
        T.Section("game settings: animation quality and hotkey icons");

        T.Run("registry.txt: read, set and undone, and what the player chose since then stays", () =>
        {
            var none = GameTweaks.Read(Doc(("a", "b")));
            T.Eq(new GameTweakState(2, 0, 0), none, "nothing in the file: the game's default quality, no hotkeys");
            T.Eq(GameTweak.Animation, none.Open, "only the quality is left to change");
            var file = Doc((GameSettingsKeys.AnimationQuality, "4"), ("x", "y"), (GameSettingsKeys.CustomHotkeyDefinitions, Hotkey(49, 0) + Item + Hotkey(50, 1) + Item + Hotkey(51, 2)));
            var original = RegistryTxtDocument.Parse(file.ToBytes());
            var now = GameTweaks.Read(file);
            T.Eq(new GameTweakState(4, 3, 2), now, "ultra, three hotkeys, two with an icon");
            T.Eq(Both, now.Open, "both left to change");
            var changes = GameTweaks.Apply(file, Both);
            T.Eq("registry.txt hotkey icons: 2 of 3 hidden (the hotkeys keep working)|registry.txt animation quality: Ultra -> Very low", string.Join("|", changes), "changes in words");
            T.Eq(new GameTweakState(0, 3, 0), GameTweaks.Read(file), "set");
            T.Eq(GameTweak.None, GameTweaks.Read(file).Open, "nothing left");
            T.Eq(0, GameTweaks.Apply(file, Both).Count, "nothing to do the second time");
            T.Eq("y", file.Get("x"), "other lines stay");

            var undone = RegistryTxtDocument.Parse(file.ToBytes());
            T.Eq("registry.txt: 2 hotkey icons shown again|registry.txt: animation quality back to Ultra", string.Join("|", GameTweaks.Restore(undone, original)), "undo in words");
            T.BytesEq(original.ToBytes(), undone.ToBytes(), "undone byte for byte");
            T.Eq(0, GameTweaks.Restore(undone, original).Count, "nothing left to undo");

            // Since then the player set the quality to High and one hotkey to another item, and added one.
            var later = Doc((GameSettingsKeys.AnimationQuality, "3"),
                (GameSettingsKeys.CustomHotkeyDefinitions, Hotkey(49, 2) + Item + Hotkey(50, 2, "Painkillers") + Item + Hotkey(51, 2) + Item + Hotkey(52, 0)));
            T.Eq("registry.txt: 1 hotkey icon shown again", string.Join("|", GameTweaks.Restore(later, original)), "only the hotkey that is still the same");
            T.Eq("3", later.Get(GameSettingsKeys.AnimationQuality), "High stays");
            T.Eq(Hotkey(49, 0) + Item + Hotkey(50, 2, "Painkillers") + Item + Hotkey(51, 2) + Item + Hotkey(52, 0), later.Get(GameSettingsKeys.CustomHotkeyDefinitions), "the rest as the player has it");

            // The file never had the setting: undo takes the line away again.
            var bare = Doc(("a", "b"));
            GameTweaks.Apply(bare, Both);
            T.Eq("0", bare.Get(GameSettingsKeys.AnimationQuality), "set");
            GameTweaks.Restore(bare, Doc(("a", "b")));
            T.True(bare.Get(GameSettingsKeys.AnimationQuality) == null, "gone again");
        });

        T.Run("the video settings of a session by name", () =>
        {
            var named = GameVideoSettings.Named(Doc((GameSettingsKeys.AnimationQuality, "1"), (ScreenModes.Key, "1"), ("nickname", "x"), (GameSettingsKeys.CustomHotkeyDefinitions, "y")));
            T.Eq("Display mode=1,Animation quality=1", string.Join(",", named.Select(e => e.Key + "=" + e.Value)), "only video settings, in the game's order");
        });

        T.Run("a config with game settings: its own name, hash and A/B spec; every other config as before", () =>
        {
            var p = Profile();
            var a = PriorRules.For(GraphicsApi.DX11, p).Config;
            var b = a with { Tweaks = Both };
            T.True(!a.Canonical.Contains("game=", StringComparison.Ordinal), "a config without them keeps its canonical form (old sessions' hashes)");
            T.True(a.Hash != b.Hash && (a with { Tweaks = GameTweak.Animation }).Hash != b.Hash, "other configs");
            T.Eq(a.ShortName + " noicons anim0", b.ShortName, "name");
            T.Eq(b.Hash, ConfigSpec.Parse(b.ShortName, p, null, null).Hash, "the name parses back to the config");
            T.Eq(GameTweak.HotkeyIcons, ConfigSpec.Parse("stock,noicons", p, null, null).Tweaks, "on stock");
            T.True(ConfigText.Describe(b).EndsWith(", hotkey icons hidden, animation quality Very low", StringComparison.Ordinal), ConfigText.Describe(b));
            T.Eq("hotkey icons hidden", ConfigText.Change(a with { Tweaks = GameTweak.Animation }, b, brief: true), "what it changes");
            T.Eq("your own hotkey icons and animation quality", ConfigText.Kept(a, b), "what a tie keeps");
            T.Eq("Northwood's stock config, your own hotkey icons and animation quality", ConfigText.Change(b, TuneConfig.Stock(GraphicsApi.DX11)), "stock against it");
            T.Eq("in exclusive full screen and with your own hotkey icons", ConfigText.AsYouHadIt(a with { Borderless = true, Tweaks = GameTweak.HotkeyIcons }), "how stock and yours ran");
            var json = Json.Deserialize<TuneConfig>(Json.Serialize(b))!;
            T.Eq(b.Hash, json.Hash, "saved and loaded");
            T.True(!Json.Serialize(a).Contains("tweaks", StringComparison.OrdinalIgnoreCase), "not written when there are none");
        });

        T.Run("both settings faster: one round each, both kept, tuned on and in the result; stock and yours ran as you had them", () =>
        {
            int one = 0, both = 0, runs = 0;
            const int n = 100;
            for (int i = 0; i < n; i++)
            {
                var (r, s, e) = Run(Opts(Both), new SimExecutor(Truth(0.09, 0.07), Experiments.Gauss(0.7), 9100 + i));
                var rec = s.Comparisons.Single(c => c.Phase == Tuner.GameSettingsPhase);
                if (r.Final.Tweaks == Both) both++;
                if (rec.Candidates.All(c => c.Rounds.Count == 1)) one++;
                runs += rec.RunIndexes.Count;
                if (i > 0) continue;
                T.Eq(Both, rec.Winner!.Tweaks, "the winner has both");
                T.True(s.Comparisons.SkipWhile(c => c != rec).Skip(1).All(c => c.Baseline.Tweaks == Both), "everything after is measured with them");
                var confirm = s.Comparisons.Single(c => c.Phase == "confirm");
                T.True(confirm.Candidates.Single(c => c.Config.IsStock).Config.Tweaks == GameTweak.None, "stock with the player's");
                T.True(s.FinalVsStockPct > 12, $"the gain counts in the result: {s.FinalVsStockPct}");
                var row = TuneSummary.Steps(s).Single(x => x.Step == "Game settings");
                T.True(row.Result == "hotkey icons hidden, animation quality Very low" && row.Tone == Tone.Good, row.Result);
                T.True(TuneSummary.Headline(s).Text.Contains("vs Northwood's stock settings", StringComparison.Ordinal), TuneSummary.Headline(s).Text);
                string flat = string.Join(" ", ReportBuilder.Text(s).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), html = ReportBuilder.Html(s);
                T.True(flat.Contains("registry.txt: hotkey icons hidden, animation quality Very low", StringComparison.Ordinal), "the settings in the text report");
                T.True(html.Contains("<td>registry.txt hotkey icons</td><td>hidden</td>", StringComparison.Ordinal) &&
                       html.Contains("<td>registry.txt animation quality</td><td>0 (Very low)</td>", StringComparison.Ordinal), "and on the page");
                T.True(MoreFps.Of(s).All(m => m.Title != "Game settings"), "measured: nothing more to say about them");
                T.Eq(s.Final!.Hash, Json.Deserialize<TuneState>(Json.Serialize(s))!.Final!.Hash, "session saved and loaded");
            }
            Console.WriteLine("        " + $"both kept in {both}/{n}, decided after one round in {one}/{n}, {runs / (double)n:0.0} runs");
            T.True(both == n, $"both found: {both}/{n}");
            T.True(one >= n * 0.90 && runs <= n * 5.4, $"cheap when it is clear: {one}/{n}, {runs / (double)n:0.0} runs");
        });

        T.Run("only one of them faster: only that one is kept; neither: yours stay, and the tune goes on from its last run", () =>
        {
            int right = 0, wrong = 0, runs = 0;
            const int n = 200;
            for (int i = 0; i < n; i++)
            {
                var (r, s, _) = Run(Opts(Both), new SimExecutor(Truth(0, 0.05), Experiments.Gauss(0.7), 9300 + i));
                var won = s.Comparisons.Single(c => c.Phase == Tuner.GameSettingsPhase).Winner?.Tweaks ?? GameTweak.None;
                if (won.HasFlag(GameTweak.HotkeyIcons)) right++;
                if (won.HasFlag(GameTweak.Animation)) wrong++;
                if (i == 0) T.True(TuneSummary.Steps(s).Single(x => x.Step == "Game settings").Details.Contains("animation quality Very low: ", StringComparison.Ordinal), "both measured");
            }
            int kept = 0;
            for (int i = 0; i < n; i++)
            {
                var (r, s, e) = Run(Opts(Both), new SimExecutor(Truth(0, 0), Experiments.Gauss(0.7), 9600 + i));
                var rec = s.Comparisons.Single(c => c.Phase == Tuner.GameSettingsPhase);
                runs += rec.RunIndexes.Count;
                if (rec.Winner == null) kept++;
                if (i > 0 || rec.Winner != null) continue;
                T.Eq("yours stay (no clear gain)", TuneSummary.Steps(s).Single(x => x.Step == "Game settings").Result, "the row");
                T.True(s.Comparisons.Single(c => c.Phase == "workers").RunIndexes[0] == rec.RunIndexes[^1], "the next step starts from the last run");
            }
            Console.WriteLine("        " + $"+5% icons found in {right}/{n}, the quality without an effect kept in {wrong}/{n}; no effect: yours stay in {kept}/{n}, {runs / (double)n:0.0} runs");
            T.True(right >= n * 0.97, $"a real gain is found: {right}/{n}");
            T.True(wrong <= n * 0.05 && kept >= n * 0.95, $"no effect seldom counts: {wrong}/{n}, {kept}/{n}");
            T.True(runs <= n * 6.5, $"and costs little: {runs / (double)n:0.0} runs");
        });

        T.Run("a full tune compares the graphics APIs with the settings that won; no question, no step", () =>
        {
            var (_, s, _) = Run(Opts(Both, TuneMode.Full, ApiChoice.Auto), new SimExecutor(Truth(0.08, 0.06), Experiments.Gauss(0.7), 9901));
            var api = s.Comparisons.Single(c => c.Phase == "api");
            T.True(api.Candidates.Select(c => c.Config).Append(api.Baseline).All(c => c.Tweaks == Both), "every API as it will be played");
            T.Eq("game,api,workers", string.Join(",", s.Comparisons.Select(c => c.Phase).Distinct().Take(3)), "the order");
            var (_, plain, _) = Run(Opts(GameTweak.None), new SimExecutor(Truth(0.08, 0.06), Experiments.Gauss(0.7), 9902));
            T.True(plain.Comparisons.All(c => c.Phase != Tuner.GameSettingsPhase) && plain.Final!.Tweaks == GameTweak.None, "declined: not measured, not changed");
            var hint = MoreFps.Of(plain).Single(m => m.Title == "Game settings");
            T.Eq("6 hotkey icons are shown and animation quality is Medium. Between two tunes of the same PC, hidden hotkey icons gave a Ryzen 7 7800X3D 13-15% more FPS, and animation quality Very low gave " +
                 "a Core i7-14700K 5-10% more FPS. This tune did not measure them: say yes when the next one asks.",
                hint.Text, "the report says what was left out");
        });

        T.Run("a setting the game fails with is dropped, and the tune goes on with the other", () =>
        {
            var (r, s, _) = Run(Opts(Both), new SimExecutor(Truth(0.08, 0.06), Experiments.Gauss(0.7), 9950) { FailWhen = c => c.Tweaks.HasFlag(GameTweak.Animation) });
            T.Eq(GameTweak.HotkeyIcons, r.Final.Tweaks, "the other one is kept");
            T.True(TuneSummary.Steps(s).Single(x => x.Step == "Game settings").Details.Contains("dropped (the game could not run it)", StringComparison.Ordinal), "and the report says so");
        });

        T.Run("your own boot.config was as fast, but the game settings are faster: the result replaces yours for them", () =>
        {
            // What the game has already is as good as the best config there is, with other background workers.
            var best = new TuneConfig { Api = GraphicsApi.DX11, Workers = 2, ThreadingMode = 3, JobBatching = 0, BackgroundWorkers = 3 };
            var o = Opts(Both) with { CurrentValues = best.ManagedValues().ToDictionary(x => x.Key, x => x.Value) };
            var truth = Truth(0.06, 0.05);
            var (r, s, _) = Run(o, new SimExecutor(c => truth(c.IsCurrent ? best with { BackgroundWorkers = 2 } : c), Experiments.Gauss(0.7), 9960));
            T.True(!r.KeptCurrent && r.Final.Tweaks == Both, $"{r.Final.ShortName}, kept {r.KeptCurrent}");
            T.True(s.FinalVsCurrentPct is > 8 and < 15, $"against yours: {s.FinalVsCurrentPct}");
            T.True(TuneSummary.Headline(s).Text.Contains("vs your settings before the tune", StringComparison.Ordinal), TuneSummary.Headline(s).Text);
        });

        T.Section("more FPS on this PC");
        T.Run("RAM part numbers with the speed in two digits, and RAM below what its sticks are made for", () =>
        {
            foreach (var (part, speed) in new[]
                     {
                         ("KF560C36-16", 6000), ("KF552C36-8", 5200), ("KF432C16BB/8", 3200), ("KF426C16BB1/16", 2666), ("KF3200C16D4/16GX", 3200), ("KF580C38RSK2-32", 8000),
                         ("CT8G56C46S5.M4G1", 5600), ("CT16G48C40U5.M8A1", 4800), ("CP16G60C36U5B.M8D1", 6000), ("BL16G36C16U4B.M8FE1", 3600), ("CT16G4DFRA32A.C8FE", 0),
                         ("F5-6000J3038F16G", 6000), ("CMK32GX5M2B6000Z30", 6000), ("8000 Series", 8000), ("", 0), ("M425R1GB4BB0-CWM", 0),
                     })
                T.Eq(speed, MemoryParsing.SpeedFromPartNumber(part), part);
            RamInfo Ram(string part, int runs, string type = "DDR5") => new() { Modules = new() { new MemoryModule { PartNumber = part, ConfiguredSpeed = runs, SizeMB = 16384, Type = type } } };
            T.Eq(6000, Ram("KF560C36-16", 4800).BelowRated, "XMP off (the i7-14700K)");
            T.Eq(3200, Ram("KF3200C16D4/16GX", 2400, "DDR4").BelowRated, "DDR4 at its default speed");
            T.True(Ram("KF552C36-8", 6000).BelowRated == null, "overclocked");
            T.True(Ram("CT16G48C40U5.M8A1", 4800).BelowRated == null, "made for 4800");
            T.Eq(0, Ram("", 4800).BelowRated, "DDR5-4800 with an unknown part number: what a board falls back to");
            T.True(Ram("", 5600).BelowRated == null && Ram("KF560C36-16", 0).BelowRated == null && new RamInfo().BelowRated == null, "nothing to say");
            // Only a speed boards fall back to: another one was set by a profile or the player.
            T.True(Ram("CMK32GX5M2B6400Z36", 6000).BelowRated == null, "6400 sticks set to 6000, as many do on a Ryzen 7000");
            T.True(Ram("KF436C18BB/16", 3200, "DDR4").BelowRated == null, "DDR4-3600 set to 3200 for an older CPU");
            T.Eq(3600, Ram("KF436C18BB/16", 2666, "DDR4").BelowRated, "the same at a default speed");
            T.Eq(6400, Ram("CMK32GX5M2B6400Z36", 5600).BelowRated, "DDR5 at a default speed");
            // Sticks without a profile have none to turn on; soldered memory runs as it was built.
            foreach (var part in new[] { "CT8G56C46S5.M4G1", "KVR56U46BS8-16", "M425R1GB4BB0-CQKOD", "HMCG66MEBSA092N", "MTC8C1084S1SC48BA1" })
                T.True(Ram(part, 4800).BelowRated == null && MemoryParsing.HasNoProfile(part), "no profile: " + part);
            foreach (var part in new[] { "KF560C36-16", "CP16G60C36U5B.M8D1", "BL16G36C16U4B.M8FE1", "CMK32GX5M2B6400Z36", "F5-6000J3038F16G", "3600 Series", "", "TEAMGROUP-UD4-3200", "IRP3600D4V64L18/16G" })
                T.True(!MemoryParsing.HasNoProfile(part), "may have one: " + part);
            T.True(Ram("", 4800, "LPDDR5").BelowRated == null, "soldered memory");
        });

        T.Run("what else gives FPS: only what applies, each with what to do", () =>
        {
            var p = Profile(quality: 0, icons: 0);
            p.Ram = new RamInfo { Modules = new() { new MemoryModule { PartNumber = "KF560C36-16", ConfiguredSpeed = 4800, SizeMB = 16384, Type = "DDR5" } } };
            p.Cpu.Vendor = CpuVendor.Intel;
            p.Os.HvciRunning = true;
            var (_, s, _) = Run(Opts(GameTweak.None), new SimExecutor(Truth(0, 0), Experiments.Gauss(0.7), 9970), p);
            var items = MoreFps.Of(s);
            T.Eq("RAM,Memory Integrity", string.Join(",", items.Select(i => i.Title)), "both, and nothing about settings the game has already");
            T.Eq("It runs at DDR5-4800, but its sticks are made for 6000. Turn on XMP in the BIOS: this game's FPS follows the RAM's speed (a Ryzen 5 7600X gained 12.7% from 4800 to 6000).", items[0].Text, "RAM");
            T.True(items[1].Text.Contains("leave it on unless", StringComparison.Ordinal), "a trade-off is not urged");
            p.Cpu.L3Domains = new() { new L3Domain { Cores = 8, Threads = 16, SizeBytes = 96L << 20, IsX3D = true } };
            T.True(MoreFps.Of(s)[0].Text.EndsWith("though less on a CPU with 3D V-Cache like yours.", StringComparison.Ordinal), MoreFps.Of(s)[0].Text);
            T.True(ReportBuilder.Text(s).Contains("MORE FPS ON THIS PC", StringComparison.Ordinal) && ReportBuilder.Html(s).Contains("More FPS on this PC", StringComparison.Ordinal), "in both reports");
            p.Os.HvciRunning = false;
            p.Ram = new RamInfo();
            T.True(MoreFps.Of(s).Count == 0 && !ReportBuilder.Text(s).Contains("MORE FPS", StringComparison.Ordinal), "nothing to say: no section");
        });

        T.Run("a DirectX 12 result while DirectX 11 was held back in exclusive full screen: what it may lose is said", () =>
        {
            // An i7-14700K's figures: DirectX 11 107 FPS at 88% busy, DirectX 12 120.
            TuneState State(double dx12)
            {
                var d11 = new TuneConfig { Api = GraphicsApi.DX11, Workers = 3 };
                var d12 = new TuneConfig { Api = GraphicsApi.DX12, Workers = 6 };
                RunRecord R(int i, TuneConfig c, double fps, double main) => new()
                {
                    Index = i, Counted = true, Valid = true, Config = c, ConfigHash = c.Hash, Stats = new Core.Metrics.FrameStats { AvgFps = fps, Low1Fps = fps * 0.65 },
                    MainThreadCpuPct = main, GpuBusyPct = 42, Screen = ScreenModes.LogExclusive,
                };
                return new TuneState { Kind = "tune", Profile = Profile(0, 0), Finished = true, Final = d12, Runs = new() { R(1, d12, dx12, 99), R(2, d11, 107.3, 88.4), R(3, d12, dx12, 99) } };
            }
            T.Eq("DirectX 11 waited 1.1 ms in every frame in exclusive full screen. Without that wait, in borderless full screen, it would run at about 121 FPS instead of 107 " +
                 "(your result: 120 on DirectX 12). The next tune measures that if you say yes to borderless full screen.", MoreFps.Of(State(120)).Single().Text, "about as fast as the result");
            T.True(MoreFps.Of(State(132)).Count == 0, "clearly behind the result even without the wait: nothing to say");
        });
    }
}
