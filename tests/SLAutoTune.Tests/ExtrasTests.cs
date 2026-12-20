using System.Globalization;
using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Tests;

/// <summary>Extra boot.config parameters: config model, tokens, ledger and the tuner phase.</summary>
public static class ExtrasTests
{
    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    private static string S(byte[] b) => Encoding.UTF8.GetString(b);

    private const string StockBoot = "gfx-enable-gfx-jobs=1\ngfx-threading-mode=6\nwait-for-native-debugger=0\nhdr-display-enabled=0\ngc-max-time-slice=3\nbuild-guid=c00fdf08aa\n";
    private const string Vtx = ExtraKeys.VulkanVertexInputDynamicState;

    /// <summary>
    /// Simulated effects of boot.config values ("key=value" -> avg, 1% low, 0.1% low multipliers), applied on top of
    /// the reference truth for every key the config writes (core fields included).
    /// </summary>
    public static Func<TuneConfig, (double, double, double)> Truth(Dictionary<string, (double A, double L, double L01)> effects)
        => c =>
        {
            var (a, l, l01) = SimulationTests.ReferenceTruth(c);
            foreach (var (key, value) in c.ManagedValues())
            {
                if (value != null && effects.TryGetValue($"{key}={value}", out var e))
                {
                    a *= e.A;
                    l *= e.L;
                    l01 *= e.L01;
                }
            }
            return (a, l, l01);
        };

    /// <summary>A real +3% from the DX11 flip model and a real -3% from job batching off.</summary>
    public static readonly Dictionary<string, (double, double, double)> RealEffects = new()
    {
        [$"{ExtraKeys.D3D11FlipMode}=1"] = (1.03, 1.04, 1.04),
        [$"{ManagedKeys.JobBatching}=0"] = (0.97, 0.97, 0.97),
    };

    private static SystemProfile Amd()
    {
        var p = ProfileTests.Ryzen7600X();
        p.Gpu.Vendor = GpuVendor.Amd;
        p.Gpu.Name = "AMD Radeon RX 7800 XT";
        return p;
    }

    private static TuneState NewState(SystemProfile? p = null) => new() { SessionId = "sim", Profile = p ?? ProfileTests.Ryzen7600X() };

    private static TuneOptions Opts(TuneMode mode, ExtrasSelection extras) => new()
    {
        Mode = mode,
        CurrentApi = GraphicsApi.Vulkan,     // the simulated player uses Vulkan: a quick tune with Auto stays on it
        ShaderCacheWarm = true,
        AssumeYes = true,
        Extras = extras,
        RetryCooldownSeconds = 0,
    };

    private static TuneResult Run(TuneOptions o, TuneState s, SimExecutor e)
        => new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static readonly KeySetting[] Flip = ExtraParameters.FlipOption().Settings.ToArray();

    public static void All()
    {
        T.Section("fine-tuning checks: config model");

        T.Run("configs without extras keep their canonical form and hash", () =>
        {
            var c = new TuneConfig { Api = GraphicsApi.Vulkan, ThreadingMode = 6, Workers = 4, BackgroundWorkers = 2, GfxJobs = 1, SpinTimeNs = 500000, JobBatching = 1 };
            T.Eq("api=vulkan;mode=6;w=4;bg=2;sync=-;gfxjobs=1;spin=500000;batch=1", c.Canonical, "canonical");
            T.Eq("api=dx11;stock=1", TuneConfig.Stock(GraphicsApi.DX11).Canonical, "stock canonical");
            T.Eq("vulkan w4 m6", c.ShortName, "name");
            var x = c.WithSettings(new KeySetting(Vtx, "0"));
            T.True(x.Hash != c.Hash, "extras change the hash");
            T.Eq(c.Canonical + ";x=vulkan-vertex-input-dynamic-state=0", x.Canonical, "extras appended");
        });

        T.Run("extra settings: names, tokens and bench specs round-trip", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var prior = PriorRules.For(GraphicsApi.Vulkan, p).Config;
            // Job batching on: a spec without "nobatch" means on (the DX11 start has it off, see the next test).
            var dx = PriorRules.For(GraphicsApi.DX11, p).Config with { JobBatching = 1 };
            var cfgs = new[]
            {
                dx.WithSettings(Flip),
                dx.WithSettings(Flip).WithSettings(new KeySetting(ManagedKeys.JobBatching, "0")),
                dx.WithSettings(ExtraKeys.D3D11Present.Select(k => new KeySetting(k, null)).ToArray()),
                dx.WithSettings(ExtraKeys.D3D11Present.Select(k => new KeySetting(k, k == ExtraKeys.D3D11BitbltMode ? "1" : null)).ToArray()),
                prior.WithSettings(new KeySetting("strict-shader-variant-matching", "1"), new KeySetting(Vtx, null)),
                prior with { JobsSync = "wait-for-present", JobBatching = 0 },
                prior.WithSettings(new KeySetting(Vtx, "0")),
            };
            T.Eq("dx11 w2 m3 flip", cfgs[0].ShortName, "name 0");
            T.Eq("dx11 w2 m3 nobatch flip", cfgs[1].ShortName, "name 1");
            T.Eq("dx11 w2 m3 present-default", cfgs[2].ShortName, "name 2");
            T.Eq("dx11 w2 m3 bitblt", cfgs[3].ShortName, "name 3");
            T.Eq("vulkan w4 m6 strict-shader-variant-matching=1 -vulkan-vertex-input-dynamic-state", cfgs[4].ShortName, "name 4");
            T.Eq("vulkan w4 m6 sync=wait-for-present nobatch", cfgs[5].ShortName, "name 5");
            T.Eq("vulkan w4 m6 novtxdyn", cfgs[6].ShortName, "name 6");
            T.Eq(0, cfgs[1].JobBatching, "job-batching goes to the core field");
            foreach (var c in cfgs)
            {
                var back = ConfigSpec.Parse(c.ShortName, p, null, null);
                T.Eq(c.Hash, back.Hash, $"'{c.ShortName}' parses back to the same config");
            }
            var spec = ConfigSpec.Parse("dx11,w2,m3,flip,job-batching=0", p, null, null);
            T.Eq(cfgs[1].Hash, spec.Hash, "key=value spelling is the same config");
            var lone = ConfigSpec.Parse("dx11,w2,m3,late,force-d3d11-flip-mode=1", p, null, null);
            T.Eq("dx11 w2 m3 late force-d3d11-flip-mode=1", lone.ShortName, "a lone key keeps its key=value name");
            // The DX11 start (job batching off) is named so, and its name parses back to it.
            var start = PriorRules.For(GraphicsApi.DX11, p).Config;
            T.Eq("dx11 w2 m3 nobatch", start.ShortName, "the DX11 start");
            T.Eq(start.Hash, ConfigSpec.Parse(start.ShortName, p, null, null).Hash, "its name parses back to it");
            T.Eq(1, ConfigSpec.Parse("dx11 w2 m3", p, null, null).JobBatching, "without nobatch: on");
            T.Eq(1, ConfigSpec.Parse("dx11 w2 m3 nobatch batch", p, null, null).JobBatching, "'batch' turns it on");
        });

        T.Run("bench specs refuse keys the tool never writes", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            foreach (var bad in new[] { "vulkan,wait-for-native-debugger=1", "dx11 headless=1", "current,nolog=1", "vulkan,force-gfx-direct=1", "dx11,build-guid=x", "dx11,xrsdk-pre-init-library=evil.dll" })
                T.Throws<FormatException>(() => ConfigSpec.Parse(bad, p, B(StockBoot), GraphicsApi.DX11), bad);
            T.Throws<FormatException>(() => ConfigSpec.Parse("vulkan,flipx", p, null, null), "unknown token");
            T.Throws<FormatException>(() => ConfigSpec.Parse("vulkan,job-batching=1=2", p, null, null), "value with '='");
            T.Throws<FormatException>(() => ConfigSpec.Parse("vulkan,stock,current", p, B(StockBoot), null), "stock+current");
            T.Throws<FormatException>(() => ConfigSpec.Parse("vulkan,UPPER_case=1", p, null, null), "bad key");
        });

        T.Run("only the 88 keys boot.config reads are accepted (command-line switches are not)", () =>
        {
            const string v = BootKeys.ReferenceUnityVersion;
            T.Eq(null, BootKeys.NotABootConfigKey(Vtx, v), "a boot.config key");
            T.Eq(null, BootKeys.NotABootConfigKey("FORCE-D3D11-FLIP-MODE", v), "matched case-insensitively");
            T.Eq(null, BootKeys.NotABootConfigKey("disableaudio", v), "inline keys count");
            foreach (var k in new[] { "force-vulkan-layers", "force-d3d11-singlethreaded", "screen-quality", "disable-vulkan-command-buffer-recycling", "max-async-pso-job-count", "gc-max-time-slice" })
                T.True(BootKeys.NotABootConfigKey(k, v) != null, $"{k} is refused");
            T.True(BootKeys.NotABootConfigKey("force-vulkan-layers", "") != null, "unknown version counts as this build");
            T.Eq(null, BootKeys.NotABootConfigKey("force-vulkan-layers", "6000.1.5f1"), "another Unity build: left to the UnityPlayer.dll check");
            T.True(BootKeys.NotABootConfigKey("max-async-pso-job-count", "6000.1.5f1") != null, "known no-consumer keys are refused on any build");
        });

        T.Run("'current' and file specs reproduce a file's keys exactly", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            // A third-party tweak: a lone worker count, no other managed keys, a flip-model key and a dead line.
            string user = "gfx-enable-gfx-jobs=1\r\ngfx-threading-mode=6\r\njob-worker-count=8\r\nforce-d3d11-flip-model=1\r\ngc-max-time-slice=3\r\nbuild-guid=abc\r\n";
            var cur = ConfigSpec.Parse("current", p, B(user), GraphicsApi.DX11);
            T.True(cur.IsCurrent, "current flag");
            var doc = BootConfigDocument.Parse(B(user));
            cur.ApplyTo(doc, revert: new Dictionary<string, string?> { [ExtraKeys.D3D11FlipModel] = null });
            T.BytesEq(B(user), doc.ToBytes(), "'current' writes nothing (not even reverting leftovers or removing dead lines)");

            var plus = ConfigSpec.Parse("current,flip,w5,nobatch", p, B(user), GraphicsApi.DX11);
            var doc2 = BootConfigDocument.Parse(B(user));
            plus.ApplyTo(doc2);
            T.Eq("gfx-enable-gfx-jobs=1\r\ngfx-threading-mode=6\r\njob-worker-count=5\r\ngc-max-time-slice=3\r\nbuild-guid=abc\r\nforce-d3d11-flip-mode=1\r\njob-batching=0\r\n",
                S(doc2.ToBytes()), "current + tokens changes only those keys, in place");

            var other = TuneConfig.FromFile(BootConfigDocument.Parse(B(user)), GraphicsApi.DX11);
            var target = BootConfigDocument.Parse(B("job-worker-count=4\njob-batching=1\nforce-d3d11-bitblt-mode=1\nbuild-guid=zzz\n"));
            other.ApplyTo(target);
            foreach (var k in ManagedKeys.All.Concat(ExtraParameters.OwnedKeys))
                T.Eq(doc.Get(k), target.Get(k), $"file spec reproduces {k}");
            T.Eq("zzz", target.BuildGuid, "build-guid of the target kept");
        });

        T.Run("ApplyTo writes extras in place, removes '!' keys and skips unsupported keys", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var cfg = PriorRules.For(GraphicsApi.Vulkan, p).Config.WithSettings(
                new KeySetting(Vtx, "0"),
                new KeySetting("strict-shader-variant-matching", null),
                new KeySetting("enlighten-job-worker-count", "1"));
            var doc = BootConfigDocument.Parse(B("vulkan-vertex-input-dynamic-state=1\nstrict-shader-variant-matching=1\n" + StockBoot));
            var supported = new HashSet<string>(ManagedKeys.All.Append(Vtx));
            var changes = cfg.ApplyTo(doc, supported);
            T.Eq("0", doc.Get(Vtx), "rewritten in place");
            T.Eq(null, doc.Get("strict-shader-variant-matching"), "removed");
            T.Eq(null, doc.Get("enlighten-job-worker-count"), "unsupported key not written");
            T.Eq("c00fdf08aa", doc.BuildGuid, "build-guid kept");
            T.True(S(doc.ToBytes()).StartsWith("vulkan-vertex-input-dynamic-state=0\n", StringComparison.Ordinal), "first line rewritten in place");
            T.True(changes.Any(c => c.StartsWith("vulkan-vertex-input-dynamic-state: 1 -> 0", StringComparison.Ordinal)), "change listed");
        });

        T.Run("gc-max-time-slice is removed whenever the tool writes a config (unless the game reads it)", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            var notInDll = new HashSet<string>(ManagedKeys.All);
            foreach (var cfg in new[] { PriorRules.For(GraphicsApi.Vulkan, p).Config, TuneConfig.Stock(GraphicsApi.DX11) })
            {
                var doc = BootConfigDocument.Parse(B(StockBoot));
                var changes = cfg.ApplyTo(doc, notInDll);
                T.Eq(null, doc.Get("gc-max-time-slice"), $"{cfg.ShortName}: removed");
                T.True(changes.Any(c => c.StartsWith("gc-max-time-slice: 3 -> (removed) (not read by this game build", StringComparison.Ordinal)), $"{cfg.ShortName}: change explained");
                T.Eq("0", doc.Get("wait-for-native-debugger"), "other unmanaged lines kept");
                T.Eq("0", doc.Get("hdr-display-enabled"), "hdr-display-enabled kept (not asked for)");
                T.Eq("c00fdf08aa", doc.BuildGuid, "build-guid kept");
            }
            var keep = BootConfigDocument.Parse(B(StockBoot));
            PriorRules.For(GraphicsApi.Vulkan, p).Config.ApplyTo(keep, new HashSet<string>(ManagedKeys.All.Append("gc-max-time-slice")));
            T.Eq("3", keep.Get("gc-max-time-slice"), "kept when UnityPlayer.dll contains it");
            var cur = BootConfigDocument.Parse(B(StockBoot));
            TuneConfig.Current(GraphicsApi.Vulkan).ApplyTo(cur, notInDll);
            T.Eq("3", cur.Get("gc-max-time-slice"), "'current' leaves the file as it is");
            T.True(BootKeys.Find("gc-max-time-slice")!.Note.Contains("removes it"), "the key reference says so");
        });

        T.Run("tool leftovers are reverted for searched configs (also 1.x keys), not for 'current'", () =>
        {
            var p = ProfileTests.Ryzen7600X();
            string file = StockBoot + "vulkan-vertex-input-dynamic-state=0\nno-main-thread-job-stealing=1\nmax-chunks-per-shader=2\n";
            var ledger = new Dictionary<string, LedgerEntry>
            {
                [Vtx] = new() { Before = null, After = "0" },                               // written by 1.2
                ["no-main-thread-job-stealing"] = new() { Before = null, After = "1" },   // written by 1.1
                ["max-chunks-per-shader"] = new() { Before = null, After = "4" },         // the user changed it to 2 since
            };
            var revert = ExtraLedger.RevertMap(BootConfigDocument.Parse(B(file)), ledger);
            T.Eq(2, revert.Count, "only keys still holding the tool's value");
            var doc = BootConfigDocument.Parse(B(file));
            PriorRules.For(GraphicsApi.Vulkan, p).Config.ApplyTo(doc, null, revert);
            T.Eq(null, doc.Get(Vtx), "1.2 leftover removed");
            T.Eq(null, doc.Get("no-main-thread-job-stealing"), "1.1 leftover removed");
            T.Eq("2", doc.Get("max-chunks-per-shader"), "user's own value kept");
            var cur = TuneConfig.Current(GraphicsApi.Vulkan, BootConfigDocument.Parse(B(file)));
            var doc2 = BootConfigDocument.Parse(B(file));
            cur.ApplyTo(doc2, null, revert);
            T.BytesEq(B(file), doc2.ToBytes(), "'current' keeps the file as it is");
            var baseValues = ExtraLedger.BaseValues(BootConfigDocument.Parse(B(file)), ledger);
            T.Eq(null, baseValues[Vtx], "base value without the leftover");
        });

        T.Run("ledger: remembers the user's own value across applies, forgets keys changed by others", () =>
        {
            var ledger = new Dictionary<string, LedgerEntry> { ["no-main-thread-job-stealing"] = new() { Before = null, After = "1" } };
            var d0 = BootConfigDocument.Parse(B(StockBoot + "force-d3d11-bitblt-model=1\nno-main-thread-job-stealing=1\n"));
            var d1 = BootConfigDocument.Parse(B(StockBoot + "force-d3d11-flip-mode=1\n"));
            ExtraLedger.Update(ledger, d0, d1, DateTime.UtcNow);
            T.Eq(null, ledger[ExtraKeys.D3D11FlipMode].Before, "flip-mode was absent");
            T.Eq("1", ledger[ExtraKeys.D3D11FlipMode].After, "after");
            T.Eq("1", ledger[ExtraKeys.D3D11BitbltModel].Before, "the user's own bitblt-model value is remembered");
            T.True(!ledger.ContainsKey("no-main-thread-job-stealing"), "a 1.1 key reverted to its original state is dropped");
            var revert = ExtraLedger.RevertMap(d1, ledger);
            T.Eq(null, revert[ExtraKeys.D3D11FlipMode], "a later config without flip removes it again");
            T.Eq("1", revert[ExtraKeys.D3D11BitbltModel], "...and puts the user's own key back");
            var steam = BootConfigDocument.Parse(B(StockBoot));   // Steam replaced the file
            ExtraLedger.Update(ledger, steam, steam, DateTime.UtcNow);
            T.True(!ledger.ContainsKey(ExtraKeys.D3D11FlipMode), "a key changed by someone else is forgotten");
            T.True(ledger.ContainsKey(ExtraKeys.D3D11BitbltModel), "a removal that is still in place is remembered (the user's value can still be put back)");
        });

        T.Run("boolean spellings, defaults and flip aliases count as the same setting", () =>
        {
            var batching = ExtraParameters.ById["batching"];
            var flip = ExtraParameters.ById["flip"];
            ExtraContext Ctx(string file) => new() { BaseValues = ExtraLedger.BaseValues(BootConfigDocument.Parse(B(file)), null) };
            List<string> Tokens(ExtraParam param, string file) =>
                param.Build(TuneConfig.Current(GraphicsApi.DX11, BootConfigDocument.Parse(B(file))), Ctx(file)).Candidates.Select(c => c.Option.Token).ToList();
            T.True(Tokens(batching, StockBoot + "job-batching=true\n").SequenceEqual(new[] { "nobatch" }), "job-batching=true is the default: test 0");
            T.True(Tokens(batching, StockBoot + "job-batching=OFF\n").SequenceEqual(new[] { "batch" }), "job-batching=off is already 0: test 1");
            T.True(Tokens(flip, StockBoot).SequenceEqual(new[] { "flip" }), "no presentation key: test flip");
            T.True(Tokens(flip, StockBoot + "force-d3d11-flip-model=1\n").SequenceEqual(new[] { "present-default" }), "flip-model=1 is flip already: test leaving it to the game");
            T.True(Tokens(flip, StockBoot + "FORCE-D3D11-FLIP-MODE=Yes\n").SequenceEqual(new[] { "present-default" }), "case and boolean spelling");
            T.True(Tokens(flip, StockBoot + "force-d3d11-bitblt-mode=1\n").SequenceEqual(new[] { "flip", "present-default" }), "BitBlt forced: test flip and the default");
            T.True(Tokens(flip, StockBoot + "force-d3d11-flip-mode=0\n").SequenceEqual(new[] { "flip" }), "flip-mode=0 forces nothing");
            T.Eq("mixed", ExtraKeys.PresentState(k => k is ExtraKeys.D3D11FlipMode or ExtraKeys.D3D11BltbltMode ? "1" : null), "both forced");
            T.Eq(true, ExtraParameters.ParseBool("Yes"), "yes");
            T.Eq(false, ExtraParameters.ParseBool("off"), "off");
            T.Eq(null, ExtraParameters.ParseBool("2"), "not a boolean");
        });

        T.Run("pipeline fingerprint for the Vulkan shader-cache warm-up", () =>
        {
            T.Eq("", ExtraKeys.PipelineKey(BootConfigDocument.Parse(B(StockBoot))), "absent = default");
            T.Eq("", ExtraKeys.PipelineKey(BootConfigDocument.Parse(B(StockBoot + "vulkan-vertex-input-dynamic-state=1\n"))), "1 = default");
            T.Eq("vertex-input-dynamic-state=0", ExtraKeys.PipelineKey(BootConfigDocument.Parse(B(StockBoot + "vulkan-vertex-input-dynamic-state=0\n"))), "0 differs");
        });

        T.Run("threading-mode expectations (D3D11 reverts split jobs to 3)", () =>
        {
            T.Eq(6, GfxThreadingModes.Parse("split"), "symbolic");
            T.Eq(null, GfxThreadingModes.Parse("7"), "out of range");
            var stock = TuneConfig.Stock(GraphicsApi.DX11);
            var doc = BootConfigDocument.Parse(B(StockBoot));
            stock.ApplyTo(doc);
            var exp = stock.ExpectedThreadingModes(doc)!;
            T.True(exp.Contains(6) && exp.Contains(3), "stock on DX11 accepts 3 and 6");
            T.Eq(1, TuneConfig.Stock(GraphicsApi.Vulkan).ExpectedThreadingModes(doc)!.Count, "Vulkan only 6");
            T.Eq(null, TuneConfig.Current(GraphicsApi.DX11).ExpectedThreadingModes(BootConfigDocument.Parse(B("build-guid=1\n"))), "no mode in the file: no check");
        });

        T.Run("catalog and key reference are consistent", () =>
        {
            T.Eq(88, BootKeys.All.Count, "88 keys read by this build");
            T.True(BootKeys.All.Select(k => k.Key.ToLowerInvariant()).Distinct().Count() == 88, "no duplicate keys");
            T.True(BootKeys.All.Where(k => k.Role == KeyRole.Core).Select(k => k.Key).OrderBy(k => k).SequenceEqual(ManagedKeys.All.OrderBy(k => k)), "core keys");
            T.True(BootKeys.All.Where(k => k.Role == KeyRole.Extra).Select(k => k.Key).OrderBy(k => k).SequenceEqual(ExtraParameters.OwnedKeys.OrderBy(k => k)),
                "the keys marked 'fine-tune' are exactly the catalog's own keys");
            T.True(ExtraParameters.All.Select(p => p.Id).SequenceEqual(new[] { "batching", "flip", "sync", "bg", "spin" }),
                "the checks: job batching, the DX11 flip model, graphics-jobs sync, background workers and the spin wait, all with --extras all");
            foreach (var p in ExtraParameters.All)
            {
                foreach (var k in p.Keys)
                {
                    var info = BootKeys.Find(k);
                    T.True(info != null, $"{k} is a key the game reads from boot.config");
                    T.True(info!.Role is KeyRole.Core or KeyRole.Extra, $"{k} role {info.Role}");
                    T.True(!ManagedKeys.IsHarmful(k, out _), $"{k} is not on the do-not-add list");
                    T.True(!BootKeys.IsBlocked(k, out _), $"{k} is not blocked");
                }
                var plan = p.Plan(new ExtraContext { Selection = ExtrasSelection.AllParams }, p);
                foreach (var o in plan.Options)
                {
                    T.True(o.Settings.All(s => p.Keys.Contains(s.Key)), $"{p.Id}/{o.Token} writes only its own keys");
                    var back = ConfigSpec.Parse("dx11 w2 m3 " + o.Token, ProfileTests.Ryzen7600X(), null, null);
                    var direct = (PriorRules.For(GraphicsApi.DX11, ProfileTests.Ryzen7600X()).Config with { JobBatching = 1 }).WithSettings(o.Settings);
                    T.Eq(direct.Hash, back.Hash, $"token {o.Token} means its settings");
                }
                T.Eq(ExtraTier.All, p.Tier, $"{p.Id}: only with --extras all (1.7: none of them was ever faster in the tunes users sent in)");
                T.True(p.LeftOut is { Length: > 0 }, $"{p.Id}: says why a tune leaves it out");
            }
            T.True(ExtraParameters.ById["flip"].AppliesTo(GraphicsApi.DX11) && !ExtraParameters.ById["flip"].AppliesTo(GraphicsApi.Vulkan), "flip is DX11 only");
            T.True(ManagedKeys.IsHarmful("force-vulkan-onscreen-swapchain", out var why) && why.Contains("mode 6"), "onscreen swapchain stays on the do-not-add list");
            T.Eq(ExtrasSelection.Parse("batching, flip").Text, "batching,flip", "id list");
            T.Throws<FormatException>(() => ExtrasSelection.Parse("vtxinput"), "1.2 ids are gone");
        });

        T.Section("fine-tuning checks: simulated tunes");

        T.Run("a DX11 tune adopts a real flip gain, and turns job batching back on where off loses", () =>
        {
            int n = 100, adopted = 0, offKept = 0;
            var truth = Truth(RealEffects);
            for (int i = 0; i < n; i++)
            {
                var exec = new SimExecutor(truth, SimulationTests.Gauss1, 500 + i);
                var state = NewState(Amd());
                // The flip check runs with --extras all (or by name) since 1.6: here by name, with the default ones.
                var res = Run(Opts(TuneMode.Quick, ExtrasSelection.Parse("batching,flip,sync")) with { Api = ApiChoice.DX11 }, state, exec);
                if (ExtraKeys.PresentState(k => res.Final.ExtraSettings.FirstOrDefault(x => x.Key == k).Value) == "flip") adopted++;
                if (res.Final.JobBatching == 0) offKept++;
                T.Eq(5, state.ExtraResults.Count, "every check has a result (background workers and the spin wait: not measured)");
                T.True(state.ExtraResults.Where(r => r.Id is "batching" or "flip" or "sync").All(r => r.Outcome is not (ExtraOutcome.Pending or ExtraOutcome.Skipped)),
                    "the named checks ran");
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        +3% flip adopted in {adopted}/{n}; job batching off (-3% here) kept in {offKept}/{n}"));
            T.True(adopted >= n * 0.85, "real +3% gain adopted in >= 85%");
            T.True(offKept <= n * 0.1, "a starting value that loses 3% is replaced in >= 90%");
        });

        T.Run("settings with no real effect are rarely adopted", () =>
        {
            int n = 400;
            foreach (var noise in new[] { SimulationTests.Gauss1, SimulationTests.NoiseModels().First(m => m.Name.StartsWith("uniform", StringComparison.Ordinal)) })
            {
                int kept = 0;
                for (int i = 0; i < n; i++)
                {
                    // Job batching, the flip model and graphics-jobs sync have no effect in this truth (as on users' PCs).
                    var exec = new SimExecutor(c => SimulationTests.ReferenceTruth(c with { JobsSync = ManagedKeys.LateUpdateSync }), noise, 9000 + i);
                    var opts = Opts(TuneMode.Quick, ExtrasSelection.Parse("batching,flip,sync")) with { Api = ApiChoice.DX11 };
                    var res = Run(opts, NewState(), exec);
                    // The DX11 start: job batching off, Unity's default sync, no flip key.
                    if (res.Final.ExtraSettings.Any(x => x.Value != null) || res.Final.JobBatching != 0 || res.Final.JobsSync != null) kept++;
                }
                double pct = 100.0 * kept / n;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        {noise.Name}: a no-effect setting kept in {pct:0.0}% of DX11 tunes (three checks)"));
                T.True(pct <= 10.0, $"no-effect settings kept in {pct:0.0}% of tunes (must be <= 10% for three checks)");
            }
        });

        T.Run("a setting the game cannot start with is dropped and the tune finishes", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 77)
            {
                FailWhen = c => c.ExtraSettings.Any(x => x.Key == ExtraKeys.D3D11FlipMode && x.Value == "1"),
            };
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ExtrasSelection.AllParams) with { Api = ApiChoice.DX11 }, state, exec);
            T.True(state.Finished, "finished");
            var r = state.ExtraResults.First(x => x.Id == "flip");
            T.Eq(ExtraOutcome.Failed, r.Outcome, "marked failed");
            T.True(!res.Final.ExtraSettings.Any(x => x.Key == ExtraKeys.D3D11FlipMode), "never applied");
            T.Eq(3, state.Runs.Count(x => x.FailReason != null && x.Role != "throwaway"), "two tries, a check launch without it (fine), one last try, then dropped");
            T.Eq(1, state.Runs.Count(x => x.Role == "control" && x.FailReason == null), "the check launch started fine");
        });

        T.Run("the flip check only runs on DX11; job batching runs on every API (with --extras all); by default none runs", () =>
        {
            var state = NewState();
            Run(Opts(TuneMode.Quick, ExtrasSelection.AllParams) with { Api = ApiChoice.Vulkan }, state, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 31));
            T.Eq(ExtraOutcome.Skipped, state.ExtraResults.First(r => r.Id == "flip").Outcome, "flip skipped on Vulkan");
            T.True(state.ExtraResults.First(r => r.Id == "batching").Outcome != ExtraOutcome.Skipped, "batching tested on Vulkan");
            T.True(state.Comparisons.Any(c => c.Phase == "extras-screen" && c.Candidates.Any(k => k.Config.JobBatching == 0)), "quick check of job batching off");
            var dx = NewState();
            Run(Opts(TuneMode.Quick, ExtrasSelection.Default) with { Api = ApiChoice.DX11 }, dx, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 32));
            T.True(dx.ExtraResults.Count == ExtraParameters.All.Count && dx.ExtraResults.All(r => r.Outcome == ExtraOutcome.Skipped),
                "by default every check is left out, each listed as not tested");
            T.True(!dx.Comparisons.Any(c => c.Phase is "extras-screen" or "extras"), "and nothing is measured for them");
            var all = NewState();
            Run(Opts(TuneMode.Quick, ExtrasSelection.AllParams) with { Api = ApiChoice.DX11 }, all, new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 33));
            T.True(all.ExtraResults.Single(r => r.Id == "flip").Outcome != ExtraOutcome.Skipped, "with --extras all it runs on DX11");
            T.True(all.ExtraResults.Where(r => r.Id is "batching" or "sync").All(r => r.Outcome != ExtraOutcome.Skipped), "and so do job batching and sync");
        });

        T.Run("resume replays a finished fine-tuning step without new runs", () =>
        {
            var truth = Truth(RealEffects);
            var opts = Opts(TuneMode.Quick, ExtrasSelection.AllParams) with { Api = ApiChoice.DX11 };
            var state = NewState();
            var crashing = new SimExecutor(truth, SimulationTests.Gauss1, 41) { ThrowAfterRuns = 24 };
            T.Throws<OperationCanceledException>(() => Run(opts, state, crashing), "crash");
            var restored = SLAutoTune.Core.Util.Json.Deserialize<TuneState>(SLAutoTune.Core.Util.Json.Serialize(state))!;
            int before = restored.Comparisons.Count;
            var resumed = new SimExecutor(truth, SimulationTests.Gauss1, 42);
            var res = Run(opts, restored, resumed);
            T.True(restored.Finished && res.Final != null, "finished");
            T.True(before >= 3, $"comparisons survived the crash ({before})");
            var fresh = new SimExecutor(truth, SimulationTests.Gauss1, 43);
            Run(opts, NewState(), fresh);
            T.True(resumed.MeasuredRuns < fresh.MeasuredRuns, $"resumed session ran fewer runs ({resumed.MeasuredRuns} < {fresh.MeasuredRuns})");
            T.True(restored.ExtraResults.All(r => r.Outcome != ExtraOutcome.Pending), "every check has an outcome");
            var text = SLAutoTune.Core.Report.ReportBuilder.Text(restored);
            T.True(text.Contains("WHAT WAS TESTED") && text.Contains("DX11 flip model"), "report lists the flip check");
            T.True(SLAutoTune.Core.Report.ReportBuilder.Html(restored).Contains("DX11 flip model"), "html too");
        });

        T.Run("time: quick (Vulkan, DX11) and full tunes on the reference PC", () =>
        {
            int n = 100;
            foreach (var (label, truth) in new[] { ("nothing wins", (Func<TuneConfig, (double, double, double)>)SimulationTests.ReferenceTruth), ("a +3% flip wins", Truth(RealEffects)) })
            {
                var qv = new List<double>();
                var qd = new List<double>();
                var full = new List<double>();
                for (int i = 0; i < n; i++)
                {
                    var e1 = new SimExecutor(truth, SimulationTests.Gauss1, 700 + i);
                    Run(Opts(TuneMode.Quick, ExtrasSelection.Default) with { Api = ApiChoice.Vulkan }, NewState(), e1);
                    qv.Add(e1.ElapsedMinutes);
                    var e2 = new SimExecutor(truth, SimulationTests.Gauss1, 800 + i);
                    Run(Opts(TuneMode.Quick, ExtrasSelection.Default) with { Api = ApiChoice.DX11 }, NewState(), e2);
                    qd.Add(e2.ElapsedMinutes);
                    var e3 = new SimExecutor(truth, SimulationTests.Gauss1, 900 + i);
                    Run(Opts(TuneMode.Full, ExtrasSelection.Default), NewState(), e3);
                    full.Add(e3.ElapsedMinutes);
                }
                foreach (var l in new[] { qv, qd, full }) l.Sort();
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"        2 min/run, {label}: quick Vulkan median {qv[n / 2]:0} min (95th {qv[(int)(n * 0.95)]:0}), quick DX11 {qd[n / 2]:0} ({qd[(int)(n * 0.95)]:0}), full {full[n / 2]:0} ({full[(int)(n * 0.95)]:0})"));
                // Quick tunes end with the CPU affinity check on CPUs with 6 or more cores (this one) and the high priority check:
                // about 5-10 minutes each.
                T.True(qv[n / 2] <= 95, "quick Vulkan median within 95 min");
                T.True(qd[n / 2] <= 115, "quick DX11 median within 115 min");
                T.True(full[n / 2] <= 175, "full median within 2 h 55 min");
            }
        });
    }
}
