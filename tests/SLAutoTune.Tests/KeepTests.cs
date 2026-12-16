using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Tests;

/// <summary>
/// The final check against what the game had before the tune (1.6). An i7-8086K's tune (1.4) applied job-batching 0 -> 1
/// although its boot.config was an earlier tune's result and "on" was not measured faster than its "off": the report said
/// +7.4% vs stock, the gain over what the game had was about none. Now settings of your own stay unless the result is
/// clearly faster than them.
/// </summary>
public static class KeepTests
{
    private static TuneOptions Opts(TuneMode mode, ApiChoice api, GraphicsApi current, IReadOnlyDictionary<string, string?>? values) => new()
    {
        Mode = mode,
        Api = api,
        CurrentApi = current,
        ShaderCacheWarm = true,
        AssumeYes = true,
        RetryCooldownSeconds = 0,
        AffinityCheck = AffinityCheck.Off,
        PriorityCheck = false,
        CurrentValues = values,
        BaseExtraValues = values,
    };

    private static TuneState NewState() => new() { SessionId = "sim", Profile = ProfileTests.Ryzen7600X(), CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) };

    private static TuneResult Run(TuneOptions o, TuneState s, SimExecutor e)
        => new Tuner(o, s, e, new SilentUi(), new NullStore()).RunAsync(CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The managed and fine-tuning keys of a boot.config (absent ones null), as the tune passes them.</summary>
    public static Dictionary<string, string?> File(params (string Key, string Value)[] lines)
    {
        var map = ManagedKeys.All.Concat(ExtraParameters.OwnedKeys).Distinct().ToDictionary(k => k, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in lines) map[k] = v;
        return map;
    }

    /// <summary>Northwood's file.</summary>
    public static Dictionary<string, string?> StockFile() => File((ManagedKeys.GfxEnableGfxJobs, "1"), (ManagedKeys.GfxThreadingMode, "6"));

    /// <summary>An earlier tune's result on DirectX 11 (the i7-8086K's file before its 1.4 tune), with 1 background worker.</summary>
    public static Dictionary<string, string?> EarlierTune() => File(
        (ManagedKeys.GfxEnableGfxJobs, "1"), (ManagedKeys.GfxThreadingMode, "3"), (ManagedKeys.JobWorkerCount, "2"),
        (ManagedKeys.BackgroundJobWorkerCount, "1"), (ManagedKeys.GfxJobsSync, ManagedKeys.LateUpdateSync),
        (ManagedKeys.JobSystemWaitSpinTimeNs, "500000"), (ManagedKeys.JobBatching, "0"));

    /// <summary>The reference truth, with the game as it was (your boot.config) at <paramref name="current"/> of the best.</summary>
    private static Func<TuneConfig, (double, double, double)> WithCurrent(double current) => c =>
    {
        if (!c.IsCurrent) return SimulationTests.ReferenceTruth(c);
        var best = SimulationTests.ReferenceTruth(new TuneConfig { Api = c.Api, Workers = 2, ThreadingMode = 3, JobsSync = ManagedKeys.LateUpdateSync });
        return (best.Item1 * current, best.Item2 * current, best.Item3 * current);
    };

    public static void All()
    {
        T.Section("what the game had before the tune");

        T.Run("settings of your own stay when the tuned config is not clearly faster than them", () =>
        {
            int kept = 0, n = 12;
            for (int i = 0; i < n; i++)
            {
                var exec = new SimExecutor(WithCurrent(1.0), SimulationTests.Gauss1, 7000 + i);
                var state = NewState();
                var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX11, EarlierTune()), state, exec);
                var confirm = state.Comparisons.Single(c => c.Phase == "confirm");
                T.True(confirm.Candidates.Any(c => c.Config.IsCurrent) && !confirm.Candidates.Any(c => !c.Config.IsCurrent && !c.Config.IsStock),
                    "measured against your file, in the rule-based config's place");
                T.True(state.FinalVsCurrentPct != null, "the difference is recorded");
                if (res.KeptCurrent)
                {
                    kept++;
                    T.True(res.Final.IsCurrent && res.Final.Api == GraphicsApi.DX11 && state.KeptCurrent, "nothing changes");
                    T.True(res.Reason.Contains("your settings stay as they were", StringComparison.Ordinal), res.Reason);
                }
            }
            // Equal in truth: a clear win only by chance (about 1 in 20 at the decision rule's thresholds).
            T.True(kept >= n - 2, $"kept in {kept} of {n}");
        });

        T.Run("they are replaced when the tuned config is clearly faster, and the report has the gain over them", () =>
        {
            var exec = new SimExecutor(WithCurrent(0.95), SimulationTests.Gauss1, 7100);
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX11, EarlierTune()), state, exec);
            T.True(!res.KeptCurrent && !res.Final.IsCurrent, "the tuned config: " + res.Final.ShortName);
            T.True(state.FinalVsCurrentPct is > 3.0 and < 7.5, $"about +5% vs your settings: {state.FinalVsCurrentPct}");
        });

        T.Run("a stock file on the tuned API is the stock comparison: nothing extra is measured, decided as before", () =>
        {
            var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 7200);
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX11, StockFile()), state, exec);
            var confirm = state.Comparisons.Single(c => c.Phase == "confirm");
            T.True(!confirm.Candidates.Any(c => c.Config.IsCurrent), "no extra candidate");
            T.True(state.FinalVsCurrentPct == null && !res.KeptCurrent, "nothing about it in the result");
            T.True(exec.Launched.All(l => !l.Config.IsCurrent), "never launched");
        });

        T.Run("your file the same as the rule-based config: that measurement decides, and a tie keeps your file", () =>
        {
            // The 7600X's DirectX 11 rule-based config, written out as a file.
            var prior = PriorRules.For(GraphicsApi.DX11, ProfileTests.Ryzen7600X()).Config;
            var values = File(prior.CoreValues().Where(kv => kv.Value != null).Select(kv => (kv.Key, kv.Value!)).ToArray());
            int kept = 0, n = 10;
            for (int i = 0; i < n; i++)
            {
                // The truth's best is the rule-based config itself (graphics-jobs sync without an effect, as on users' PCs):
                // whatever the search keeps, it is no faster than your file.
                (double, double, double) Truth(TuneConfig c) => SimulationTests.ReferenceTruth((c.IsCurrent ? prior : c) with { JobsSync = ManagedKeys.LateUpdateSync });
                var exec = new SimExecutor(Truth, SimulationTests.Gauss1, 7300 + i);
                var state = NewState();
                var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX11, values), state, exec);
                T.True(exec.Launched.All(l => !l.Config.IsCurrent), "your file is not measured twice");
                if (res.Final.Hash != prior.Hash && !res.KeptCurrent) continue;   // the search found a clear gain over the rules
                if (res.KeptCurrent || res.Final.Hash == prior.Hash) kept++;
            }
            T.True(kept >= n - 2, $"kept in {kept} of {n}");
        });

        T.Run("Vulkan with Northwood's file, a DirectX 11 result: measured against the Vulkan you had", () =>
        {
            // DirectX 11 tuned is 8% faster than Vulkan here (the 8086K-like case where DirectX 11 wins).
            (double, double, double) Truth(TuneConfig c) => c.Api == GraphicsApi.DX11 && !c.IsCurrent
                ? SimulationTests.ReferenceTruth(c with { Api = GraphicsApi.DX11 })
                : (108.0, 58.0, 36.0);
            var exec = new SimExecutor(Truth, SimulationTests.Gauss1, 7400);
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.Vulkan, StockFile()), state, exec);
            var confirm = state.Comparisons.Single(c => c.Phase == "confirm");
            T.True(res.Final.Api == GraphicsApi.DX11 && !res.KeptCurrent, res.Final.ShortName);
            T.True(confirm.Candidates.Any(c => c.Config.IsCurrent && c.Config.Api == GraphicsApi.Vulkan), "your Vulkan was measured");
            T.True(state.FinalVsCurrentPct is > 4.0, $"vs what you had: {state.FinalVsCurrentPct}");
        });

        T.Run("stock clearly faster than the tuned config, itself clearly faster than your settings: stock replaces them", () =>
        {
            // Nothing the search tries beats the rule-based start; Northwood's stock config is 6% faster than it, your file
            // 6% slower.
            static (double, double, double) Truth(TuneConfig c) => c.IsStock ? (123.7, 67.8, 42.4) : c.IsCurrent ? (110.0, 60.2, 37.6) : (116.7, 64.0, 40.0);
            var exec = new SimExecutor(Truth, SimulationTests.Gauss1, 7600);
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX11, EarlierTune()), state, exec);
            T.True(res.Final.IsStock && !res.KeptCurrent && state.StockReplacesYours, res.Final.ShortName);
            T.True(state.FinalVsCurrentPct == null && state.FinalVsStockPct == null, "no gain figures for a config that is not the result");
            T.True(res.Reason.Contains("clearly faster than both", StringComparison.Ordinal), res.Reason);
            T.Eq("Northwood's stock config measured fastest: it replaces your settings before the tune", SLAutoTune.Core.Report.TuneSummary.Headline(state).Text, "headline");
            T.True(SLAutoTune.Core.Report.TuneSummary.Steps(state).Single(r => r.Step == "Final check").Result == "stock fastest", "final check row");
        });

        T.Run("your file is the tuned config and stock is clearly faster than it: stock replaces it", () =>
        {
            var prior = PriorRules.For(GraphicsApi.DX11, ProfileTests.Ryzen7600X()).Config;
            var values = File(prior.CoreValues().Where(kv => kv.Value != null).Select(kv => (kv.Key, kv.Value!)).ToArray());
            // The search stays on the rule-based config (every step from it is slower); stock is 6% faster than it.
            (double, double, double) Truth(TuneConfig c) => c.IsStock ? (123.7, 67.8, 42.4) : c.Hash == prior.Hash ? (116.7, 64.0, 40.0) : (108.5, 59.5, 37.2);
            var exec = new SimExecutor(Truth, SimulationTests.Gauss1, 7700);
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.Auto, GraphicsApi.DX11, values), state, exec);
            T.True(res.Final.IsStock && state.StockReplacesYours, res.Final.ShortName);
            T.True(exec.Launched.All(l => !l.Config.IsCurrent), "your file is the tuned config: not measured again");
        });

        T.Run("an explicit API choice: your boot.config on that API is what the game had", () =>
        {
            var exec = new SimExecutor(WithCurrent(1.0), SimulationTests.Gauss1, 7500);
            var state = NewState();
            var res = Run(Opts(TuneMode.Quick, ApiChoice.DX11, GraphicsApi.Vulkan, EarlierTune()), state, exec);
            var confirm = state.Comparisons.Single(c => c.Phase == "confirm");
            T.True(confirm.Candidates.Any(c => c.Config.IsCurrent && c.Config.Api == GraphicsApi.DX11), "your file, on DirectX 11 as chosen");
            if (res.KeptCurrent) T.Eq(GraphicsApi.DX11, res.Final.Api, "kept: your file, on the API you chose");
        });
    }
}
