using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Tests;

/// <summary>Disturbed runs: the per-second course of a run against the same settings' earlier runs.</summary>
public static class DisturbanceTests
{
    /// <summary>
    /// Frames in each second of the measurement for every measured run of a real full tune (2026-12-01, Ryzen 5 7600X,
    /// RTX 4070 SUPER, Vulkan; "index|config|60 counts"). Run 19 crashed at map load; run 21, two minutes later, lost
    /// about 20% for several seconds (35-41 s) while nothing in the scene changed.
    /// </summary>
    public static readonly string[] RealTune =
    {
        "2|vulkan-w4-m6|118,130,129,133,139,137,131,127,126,124,132,127,123,116,119,117,124,128,135,131,118,112,98,84,89,92,93,101,101,104,116,122,105,106,112,107,107,93,97,95,92,90,89,86,90,93,93,100,107,107,111,108,109,108,105,102,101,100,97,96",
        "3|dx11-w2-m3-late|127,126,127,130,135,130,126,122,118,120,127,122,117,113,115,117,117,120,121,119,109,104,96,90,95,101,103,110,109,112,116,119,99,95,113,109,105,94,99,97,101,97,95,92,93,93,94,100,109,110,110,107,104,105,103,103,100,97,97,97",
        "4|vulkan-w4-m6|127,132,131,134,140,134,128,124,123,125,133,126,125,122,125,122,127,128,127,125,119,115,103,96,103,105,106,113,111,116,120,122,105,107,120,114,113,96,104,98,101,96,96,94,96,98,98,104,113,116,114,112,112,110,110,108,107,105,103,104",
        "5|dx11-w2-m3-late|124,124,125,127,133,133,128,123,121,121,127,121,118,114,115,115,117,119,125,125,111,105,93,83,90,94,94,103,103,105,115,119,102,100,112,109,105,93,98,95,98,94,93,90,94,95,96,102,111,110,110,109,107,106,106,106,101,101,97,97",
        "6|vulkan-w4-m6|129,137,138,142,147,142,136,133,132,131,135,132,129,125,126,130,131,134,143,139,129,123,106,91,95,100,100,111,113,113,123,128,103,112,125,121,117,105,110,108,110,105,102,97,100,103,104,110,118,118,118,116,119,117,115,113,110,109,102,104",
        "7|vulkan-w2-m6|128,134,135,138,142,138,136,129,127,130,136,133,127,124,126,127,130,134,137,134,121,115,98,88,93,95,96,106,109,109,118,124,105,108,117,115,114,101,103,98,98,95,92,89,96,99,101,107,117,115,116,114,114,113,112,112,112,108,107,99",
        "8|vulkan-w4-m6|128,136,136,138,143,139,135,134,138,137,146,140,128,124,128,127,138,138,140,136,130,123,104,88,95,99,100,111,113,112,122,126,114,116,124,119,118,106,109,102,99,95,95,92,100,102,103,109,117,117,119,115,117,115,114,110,111,109,102,107",
        "9|vulkan-w3-m6|129,139,139,141,147,140,136,132,131,132,138,138,128,126,129,127,133,134,143,136,126,120,106,91,98,102,102,111,112,112,121,127,111,113,123,118,117,102,108,105,108,105,100,95,98,100,102,109,117,116,116,114,115,114,113,110,109,109,100,104",
        "10|vulkan-w4-m6|128,139,139,141,147,143,137,134,133,136,145,139,129,125,128,129,139,137,140,135,127,124,106,89,95,100,100,113,113,113,124,129,116,115,122,119,117,104,111,103,99,97,95,93,99,103,104,111,119,118,118,117,117,115,114,113,111,110,101,106",
        "11|vulkan-w5-m6|128,137,135,138,144,140,136,139,137,138,142,137,127,126,127,129,135,139,142,139,132,124,104,89,93,100,100,112,112,113,122,128,113,117,123,121,117,106,111,102,98,95,94,93,97,101,101,109,116,117,116,115,116,113,113,112,111,109,106,107",
        "12|vulkan-w4-m6|126,137,136,137,142,138,136,139,138,133,143,138,128,123,126,125,129,135,136,133,127,123,100,92,98,103,105,112,114,112,122,126,108,117,123,119,117,103,110,103,98,96,95,93,97,101,103,108,116,115,117,114,116,115,115,112,110,109,108,107",
        "13|vulkan-w6-m6|134,141,140,143,147,143,136,132,132,133,138,137,133,128,131,129,135,139,142,137,130,126,108,91,97,100,101,114,114,114,123,130,114,118,124,121,118,107,112,104,100,97,96,94,99,103,103,111,118,118,120,116,117,117,115,113,113,113,104,108",
        "14|vulkan-w4-m6|131,139,138,141,146,138,132,132,131,131,134,134,130,127,130,130,133,133,134,133,128,123,108,98,103,108,107,111,111,114,123,130,111,114,125,121,121,105,109,104,104,100,96,92,100,101,103,110,118,117,118,115,117,116,114,113,110,109,101,104",
        "15|vulkan-w2-m6|126,135,136,139,142,137,134,130,128,129,135,128,123,122,124,124,130,132,134,130,116,114,103,96,100,102,102,111,113,115,120,125,104,104,119,113,113,98,104,98,97,95,92,91,95,99,101,107,114,114,116,112,114,111,112,108,106,103,102,103",
        "16|vulkan-w4-m6|126,135,136,140,144,139,137,131,130,132,137,132,130,126,129,125,130,131,136,135,127,122,107,95,102,107,109,111,112,112,122,126,111,112,123,119,118,105,108,103,104,102,97,92,99,101,103,109,116,117,117,115,117,115,114,111,112,108,107,101",
        "17|vulkan-w3-m6|129,138,137,141,145,139,135,131,129,129,137,132,129,126,128,130,132,137,141,134,123,119,104,91,97,101,104,111,112,112,123,127,102,111,121,117,117,103,108,105,108,105,100,95,98,102,102,108,117,118,118,116,116,113,114,112,109,107,106,101",
        "18|vulkan-w4-m6|127,136,138,144,154,143,140,142,139,140,146,139,129,126,127,126,133,138,140,135,129,125,101,92,97,103,104,114,110,112,122,127,109,116,125,120,120,105,110,104,103,100,97,93,97,101,102,108,116,117,119,115,115,115,114,112,110,109,105,104",
        "20|vulkan-w5-m6|128,137,139,141,145,141,136,132,131,138,144,140,130,125,129,132,133,134,142,137,128,123,108,91,96,100,100,112,112,113,121,129,112,111,124,117,118,106,110,105,99,96,95,92,101,103,104,111,118,119,120,116,117,116,116,113,112,111,102,107",
        "21|vulkan-w4-m6|123,134,134,136,147,139,135,137,136,135,143,136,126,121,124,126,137,136,138,134,126,122,100,91,96,101,102,110,110,112,121,126,109,115,123,105,95,86,90,90,96,95,94,89,91,94,99,100,107,112,115,112,113,113,111,109,107,105,102,102",
        "22|vulkan-w6-m6|126,136,136,142,155,141,140,138,138,138,144,139,128,125,126,127,133,139,140,137,132,125,104,87,93,97,98,109,114,113,123,128,115,116,124,119,120,108,111,105,98,96,96,91,99,102,102,110,117,117,120,116,116,115,113,111,110,109,105,101",
        "23|vulkan-w4-m6|127,136,136,139,144,138,135,129,130,128,135,132,127,123,124,124,129,131,132,128,124,120,104,90,93,98,97,108,110,110,120,126,107,107,120,117,117,102,106,103,102,99,96,91,97,100,102,108,115,115,116,113,114,113,112,109,109,106,100,103",
        "24|vulkan-w6-m6|129,135,137,139,143,140,137,132,129,129,135,133,129,127,131,130,134,139,140,135,125,122,111,99,103,107,108,115,111,111,120,125,104,112,121,117,118,105,111,105,99,98,95,94,101,102,103,110,118,119,121,118,118,117,116,113,112,110,105,109",
        "25|vulkan-w4-m6|125,133,131,135,139,132,130,123,127,126,131,123,121,117,120,118,124,125,132,130,120,115,102,87,91,94,97,109,111,112,121,121,108,106,113,109,107,94,102,102,101,100,99,97,99,101,104,109,113,114,115,111,111,111,108,108,107,104,101,101",
        "26|vulkan-w6-m6|127,138,137,141,146,138,134,132,130,131,136,133,130,126,129,127,132,133,141,137,126,117,110,105,112,118,122,126,125,127,127,128,112,111,123,119,119,105,109,108,109,107,100,99,101,102,104,109,119,119,119,116,118,116,115,113,112,108,106,107",
        "27|vulkan-w7-m6|126,133,134,141,151,138,137,137,135,137,143,139,128,124,126,125,130,135,138,134,130,124,105,92,97,103,103,113,112,112,122,126,112,115,124,118,117,107,110,104,98,97,94,92,98,100,102,107,114,116,117,115,116,114,113,112,110,109,101,104",
        "28|vulkan-w6-m6|130,140,137,141,140,137,134,133,137,135,137,140,133,127,133,130,135,136,136,136,132,124,110,98,103,108,110,114,112,112,119,122,114,113,121,119,120,104,111,106,101,101,96,91,99,102,102,108,117,116,119,115,116,115,114,113,112,108,102,105",
        "29|vulkan-w7-m6|126,135,135,139,143,140,135,131,130,129,136,130,128,123,125,124,127,131,136,136,128,122,108,91,96,98,101,109,111,112,120,123,111,117,120,117,119,104,110,104,98,95,95,90,96,100,101,107,115,116,116,114,115,115,114,111,109,107,104,104",
        "30|vulkan-w6-m6|127,138,139,141,144,138,129,132,129,128,139,134,130,125,128,127,132,132,134,134,130,125,109,94,99,101,103,114,113,112,124,129,115,116,125,118,119,107,112,103,99,95,94,91,97,101,103,110,116,118,118,114,115,114,113,110,109,107,99,101",
        "31|vulkan-w6-m3|122,128,130,133,144,134,127,125,130,131,137,130,125,122,125,123,124,123,127,128,127,125,105,90,95,101,101,112,114,112,123,125,113,118,126,124,122,110,114,107,99,96,95,95,99,103,102,109,116,117,118,116,117,115,115,113,111,110,108,107",
        "32|vulkan-w6-m6|129,138,136,140,145,141,136,134,133,133,138,134,130,127,130,131,134,136,141,137,127,123,106,90,94,99,100,108,112,112,120,128,109,112,119,116,117,103,110,104,99,97,94,92,99,101,101,109,116,118,118,116,117,115,114,111,109,108,107,99",
    };

    public static List<(int Index, string Config, int[] Trace)> RealRuns() => RealTune.Select(l =>
    {
        var p = l.Split('|');
        return (int.Parse(p[0], CultureInfo.InvariantCulture), p[1], p[2].Split(',').Select(x => int.Parse(x, CultureInfo.InvariantCulture)).ToArray());
    }).ToList();

    /// <summary>
    /// The runs a tune in order would flag, as the tuner checks them: against the earlier counted runs of the same
    /// config, or for a config's first run against the other configs with the same graphics API (wider limits).
    /// </summary>
    public static List<(int Index, DisturbanceFinding Finding)> Replay(List<(int Index, string Config, int[] Trace)> runs)
    {
        var flagged = new List<(int, DisturbanceFinding)>();
        var counted = new List<(string Config, int[] Trace)>();
        static string Api(string config) => config.Split('-')[0];
        foreach (var (index, config, trace) in runs)
        {
            var same = counted.Where(c => c.Config == config).TakeLast(Disturbance.MaxReferences).Select(c => (IReadOnlyList<int>)c.Trace).ToList();
            var other = counted.Where(c => c.Config != config && Api(c.Config) == Api(config)).TakeLast(Disturbance.MaxReferences).Select(c => (IReadOnlyList<int>)c.Trace).ToList();
            var f = same.Count > 0 ? Disturbance.Check(trace, same) : other.Count > 0 ? Disturbance.Check(trace, other, Disturbance.OtherSettingsFactor) : null;
            if (f != null) { flagged.Add((index, f)); continue; }
            counted.Add((config, trace));
        }
        return flagged;
    }

    /// <summary>A course like the real one (the median shape of the real Vulkan runs) at <paramref name="fps"/>, with 2% noise per second.</summary>
    public static int[] Course(double fps, Random rng, double noise = 0.02)
    {
        return Shape.Value.Select(v =>
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            return (int)Math.Round(fps * v * (1 + noise * z));
        }).ToArray();
    }

    /// <summary>One comparison: the rule-based Vulkan config against one more job worker.</summary>
    private static (TuneState State, SimExecutor Exec, ComparisonRecord Rec) Compare(SimExecutor exec, bool tolerate = false)
    {
        var p = ProfileTests.Ryzen7600X();
        var a = PriorRules.For(GraphicsApi.Vulkan, p).Config;
        var state = new TuneState { SessionId = "d", Profile = p };
        var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true }, state, exec, new SilentUi(), new NullStore());
        var rec = tuner.CompareAsync("x", "x", a, new[] { a with { Workers = a.Workers + 1 } }, CancellationToken.None, tolerateCandidateFailures: tolerate)
                       .GetAwaiter().GetResult();
        return (state, exec, rec);
    }

    private static readonly Lazy<double[]> Shape = new(() =>
    {
        var runs = RealRuns().Where(r => r.Config == "vulkan-w4-m6").Select(r => r.Trace).ToList();
        var shape = new double[60];
        for (int s = 0; s < 60; s++)
        {
            var col = runs.Select(r => r[s] / r.Average()).OrderBy(x => x).ToList();
            shape[s] = col[col.Count / 2];
        }
        return shape;
    });

    private static int[] Dip(int[] trace, int start, int length, double drop)
        => trace.Select((v, s) => s >= start && s < start + length ? (int)Math.Round(v * (1 - drop)) : v).ToArray();

    public static void All()
    {
        T.Section("disturbed runs (the course of the frame rate)");

        T.Run("the real tune: only the run disturbed after the game crash is flagged, at the moment it lost frames", () =>
        {
            var flagged = Replay(RealRuns());
            foreach (var (i, f) in flagged)
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        run {i}: {f.DeficitPct:0.0}% below its course for {f.LengthSec} s at {f.StartSec}-{f.EndSec} s ({f.References} references)"));
            T.Eq(1, flagged.Count, "flagged runs");
            T.Eq(21, flagged[0].Index, "the disturbed run");
            T.True(flagged[0].Finding.StartSec >= 32 && flagged[0].Finding.StartSec <= 40, "flagged where it lost frames (35-41 s)");
        });

        T.Run("the real tune: every undisturbed run keeps a clear margin to the limits", () =>
        {
            var counted = new List<(string Config, int[] Trace)>();
            double worstSame = 0, worstOther = 0;
            static string Api(string config) => config.Split('-')[0];
            foreach (var (index, config, trace) in RealRuns())
            {
                var same = counted.Where(c => c.Config == config).TakeLast(Disturbance.MaxReferences).Select(c => (IReadOnlyList<int>)c.Trace).ToList();
                var other = counted.Where(c => c.Config != config && Api(c.Config) == Api(config)).TakeLast(Disturbance.MaxReferences).Select(c => (IReadOnlyList<int>)c.Trace).ToList();
                foreach (var (refs, factor) in new[] { (same, 1.0), (other, Disturbance.OtherSettingsFactor) })
                {
                    var dev = Disturbance.Deviation(trace, refs, out int used);
                    if (dev == null || index == 21) continue;
                    foreach (int len in new[] { Disturbance.ShortSec, Disturbance.LongSec })
                        for (int k = 0; k + len <= dev.Length; k++)
                        {
                            double ratio = -dev.Skip(k).Take(len).Average() * 100 / (Disturbance.LimitPct(len, used) * factor);
                            if (factor == 1.0) worstSame = Math.Max(worstSame, ratio);
                            else worstOther = Math.Max(worstOther, ratio);
                        }
                }
                if (index != 21) counted.Add((config, trace));
            }
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"        largest drop of an undisturbed run: {worstSame * 100:0}% of its limit (against its own settings), {worstOther * 100:0}% (against other settings)"));
            T.True(worstSame < 0.75 && worstOther < 0.75, "undisturbed runs stay below 75% of the limit");
        });

        T.Run("a dip is found where it is; small wobbles, a slower run and a dip the references share are not", () =>
        {
            var rng = new Random(5);
            var refs = Enumerable.Range(0, 4).Select(_ => (IReadOnlyList<int>)Course(118, rng)).ToList();
            var run = Dip(Course(118, rng), 35, 4, 0.18);
            var f = Disturbance.Check(run, refs);
            T.True(f != null && f.StartSec >= 33 && f.StartSec <= 36 && f.DeficitPct > 12, $"an 18% dip for 4 s at 35 s ({f})");
            T.True(Disturbance.Check(Dip(Course(118, rng), 35, 3, 0.05), refs) == null, "a 5% wobble for 3 s is normal");
            T.True(Disturbance.Check(Course(110, rng), refs) == null, "a uniformly slower run is not a dip (its level is its own)");
            var shared = Enumerable.Range(0, 4).Select(_ => (IReadOnlyList<int>)Dip(Course(118, rng), 20, 5, 0.3)).ToList();
            T.True(Disturbance.Check(Dip(Course(118, rng), 20, 5, 0.3), shared) == null, "a dip every run of these settings has belongs to them");
            T.True(Disturbance.Check(Dip(Course(118, rng), 10, 10, 0.09), refs) is { LengthSec: 10 }, "9% lower for 10 s: found over 10 s");
            T.True(Disturbance.Check(run, Array.Empty<IReadOnlyList<int>>()) == null, "nothing to compare with: not judged");
            T.True(Disturbance.Check(run.Take(10).ToArray(), refs) == null, "too short to judge");
        });

        T.Run("fewer references: a wider limit", () =>
        {
            T.Near(Disturbance.ShortLimitPct * Math.Sqrt(2), Disturbance.LimitPct(3, 1), 1e-9, "one reference");
            T.Near(Disturbance.LongLimitPct * Math.Sqrt(1 + 1.0 / 6), Disturbance.LimitPct(10, 6), 1e-9, "six references");
            var rng = new Random(9);
            var one = new List<IReadOnlyList<int>> { Course(118, rng) };
            T.True(Disturbance.Check(Dip(Course(118, rng), 30, 3, 0.11), one) == null, "11% for 3 s against one run: within its wider limit");
            T.True(Disturbance.Check(Dip(Course(118, rng), 30, 3, 0.25), one) != null, "25% for 3 s against one run: found");
        });

        T.Run("a second without frames in the references is not judged; a hitch in the run is a dip", () =>
        {
            var rng = new Random(11);
            var refs = Enumerable.Range(0, 3).Select(_ =>
            {
                var c = Course(118, rng);
                c[40] = 0;
                return (IReadOnlyList<int>)c;
            }).ToList();
            var run = Course(118, rng);
            run[40] = 0;
            T.True(Disturbance.Check(run, refs) == null, "the same empty second in every run");
            var hitch = Course(118, rng);
            hitch[20] = 0;
            hitch[21] = 30;
            T.True(Disturbance.Check(hitch, refs) != null, "a 1.5 s stall the references don't have");
        });

        T.Run("frames per second of the measurement window", () =>
        {
            var presents = new List<double>();
            for (double t = 99.0; t < 160.5; t += 0.01) presents.Add(t);
            var c = Disturbance.FramesPerSecond(presents, 100.0, 160.0);
            T.Eq(60, c.Length, "seconds");
            T.True(c.All(x => x >= 99 && x <= 101), "100 frames each");
            T.Eq(59, Disturbance.FramesPerSecond(presents, 100.0, 159.90).Length, "a part-second short of 60: 59");
            T.Eq(60, Disturbance.FramesPerSecond(presents, 100.0, 159.97).Length, "30 ms short of 60: still 60");
            T.Eq(0, Disturbance.FramesPerSecond(Array.Empty<double>(), 1, 0.5).Length, "an empty window");
        });

        T.Section("disturbed runs in a comparison");

        // Launch order of one comparison: 1 = the API's unmeasured warm-up launch, then B1 A1 B2 A2 B3 (2...6).
        T.Run("a disturbed baseline run is measured again and never counted", () =>
        {
            var (state, exec, rec) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 31)
            {
                Traces = true,
                DipOnLaunch = n => n == 4 ? (35, 5, 0.25) : null,
            });
            var bad = state.Runs.Where(r => r.Disturbed).ToList();
            T.Eq(1, bad.Count, "disturbed runs");
            T.True(!bad[0].Counted && !bad[0].Valid && bad[0].Role == "baseline", "not counted");
            T.True(bad[0].FailReason!.Contains("below its usual course", StringComparison.Ordinal) && bad[0].FailReason!.Contains("35-", StringComparison.Ordinal),
                "says where the frame rate fell: " + bad[0].FailReason);
            T.True(!rec.RunIndexes.Contains(bad[0].Index), "the comparison does not use it");
            T.Eq(6, exec.MeasuredRuns, "one run more");
            T.Eq(4, rec.RunIndexes.Count(i => state.Runs[i - 1].Role == "baseline") + 1, "B1 B2 B3 counted, plus the disturbed one measured");
            T.Eq(exec.Launches, exec.QuietChecks, "every launch waits for a quiet PC first");
            T.True(state.Runs.Where(r => r.Counted).All(r => r.FramesPerSecond is { Length: 60 }), "every counted run keeps its course");
        });

        T.Run("the first run of new settings is checked against other settings with the same graphics API", () =>
        {
            var (state, exec, rec) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 37)
            {
                Traces = true,
                DipOnLaunch = n => n == 3 ? (20, 5, 0.3) : null,
            });
            var bad = state.Runs.Where(r => r.Disturbed).ToList();
            T.Eq(1, bad.Count, "A1 measured again");
            T.True(bad[0].Role == "candidate" && bad[0].FailReason!.Contains("other settings with this graphics API", StringComparison.Ordinal), bad[0].FailReason!);
            T.Eq(2, rec.Candidates.Single().Rounds.Count, "both rounds count");
        });

        T.Run("a droppable candidate is measured again without using up its tries; after two repeats it counts", () =>
        {
            var (state, exec, rec) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 32)
            {
                Traces = true,
                DipOnLaunch = n => n switch { 5 => (35, 5, 0.25), 6 => (10, 5, 0.25), 7 => (50, 5, 0.25), _ => null },
            }, tolerate: true);
            var cand = rec.Candidates.Single();
            T.True(cand.FailReason == null, "not dropped: " + cand.FailReason);
            T.Eq(2, state.Runs.Count(r => r.Disturbed), "two repeats");
            T.Eq(4, exec.Launched.Count(l => l.Config.Hash == cand.Config.Hash), "A1, A2 and its two repeats");
            T.Eq(2, cand.Rounds.Count, "both rounds count");
        });

        T.Run("a dip that comes back at the same moment belongs to the settings: counted on the repeat", () =>
        {
            var (state, exec, rec) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 33)
            {
                Traces = true,
                DipOnLaunch = n => n is 4 or 5 ? (35, 5, 0.25) : null,
            });
            T.Eq(1, state.Runs.Count(r => r.Disturbed), "one repeat only");
            T.Eq(6, exec.MeasuredRuns, "then counted");
        });

        T.Run("other programs' CPU: a burst is measured again, a load that stays is the new normal after two runs", () =>
        {
            var (state, _, _) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 34)
            {
                BackgroundOnLaunch = n => n == 6 ? 1.8 : 0.2,
            });
            var bad = state.Runs.Where(r => r.Disturbed).ToList();
            T.Eq(1, bad.Count, "the burst");
            T.True(bad[0].FailReason!.Contains("other programs used 1.8 CPU cores", StringComparison.Ordinal), bad[0].FailReason!);
            T.Eq(1.8, bad[0].BackgroundCores ?? 0, "recorded");

            var (steady, se, _) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 35)
            {
                BackgroundOnLaunch = n => n >= 4 ? 1.8 : 0.2,
            });
            T.Eq(2, steady.Runs.Count(r => r.Disturbed), "two runs, then it is the PC's normal");
            T.Eq(7, se.MeasuredRuns, "five counted runs and two repeats");

            var (quiet, _, _) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 36)
            {
                BackgroundOnLaunch = n => n == 4 ? 0.9 : 0.2,
            });
            T.Eq(0, quiet.Runs.Count(r => r.Disturbed), "0.7 cores more is within the step (0.75 cores on 12 threads)");
        });

        T.Run("quick tunes with a disturbed run every 7 launches still find the known best", () =>
        {
            int ok = 0, n = 40, disturbed = 0;
            for (int i = 0; i < n; i++)
            {
                var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3700 + i)
                {
                    Traces = true,
                    DipOnLaunch = k => k % 7 == 0 ? (5 + (k * 11) % 45, 5, 0.25) : null,
                };
                var state = new TuneState { SessionId = "q", Profile = ProfileTests.Ryzen7600X() };
                var res = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                    .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                if (res.Final.ShortName == "vulkan w4 m6") ok++;
                disturbed += state.Runs.Count(r => r.Disturbed);
                T.True(state.Comparisons.All(c => c.RunIndexes.All(x => !state.Runs[x - 1].Disturbed)), "no comparison uses a disturbed run");
            }
            Console.WriteLine($"        known best in {ok}/{n}; {disturbed} disturbed runs measured again");
            T.True(ok >= n * 0.9, $"known best in {ok}/{n}");
            T.True(disturbed > n, "disturbed runs were found");
        });

        T.Run("disturbed runs in the report and in session.json", () =>
        {
            var (state, _, _) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 38)
            {
                Traces = true,
                DipOnLaunch = n => n == 4 ? (35, 5, 0.25) : null,
                BackgroundOnLaunch = _ => 0.25,
            });
            string text = SLAutoTune.Core.Report.ReportBuilder.Text(state);
            T.True(text.Contains("not counted: something slowed it down", StringComparison.Ordinal), "the run table says why");
            T.True(text.Contains("other CPU", StringComparison.Ordinal), "other programs' CPU column");
            string html = SLAutoTune.Core.Report.ReportBuilder.Html(state);
            T.True(html.Contains("not counted: something slowed it down", StringComparison.Ordinal), "html too");
            var back = SLAutoTune.Core.Util.Json.Deserialize<TuneState>(SLAutoTune.Core.Util.Json.Serialize(state))!;
            var r0 = state.Runs.First(r => r.Disturbed);
            var r1 = back.Runs.Single(r => r.Index == r0.Index);
            T.True(r1.Disturbed && r1.FailReason == r0.FailReason && r1.BackgroundCores == 0.25, "round trip: disturbed, reason, other CPU");
            T.True(r1.FramesPerSecond != null && r1.FramesPerSecond.SequenceEqual(r0.FramesPerSecond!), "round trip: the course");
        });

        T.Run("the benchmark server's CPU: recorded per run, summed up in the report, kept in session.json", () =>
        {
            // The Dec 8 tune (8 cores): game 2.3, server 0.6, other programs 0.2 cores; ~4.9 cores idle. The reference
            // PC has 6 cores: 2.3 + 0.6 + 0.2 leaves 2.9 idle; a game using 4.6 leaves 0.6 and the server competes.
            // The i7-8086K (6 cores, 1.4): server 1.4, game 2.3, others 0.3 leave 2.0 idle: it may have competed at busy moments.
            foreach (var (game, srv, competes, effect, idle) in new[]
                     {
                         (2.3, 0.6, false, "so it did not take CPU time from the game", "2.9"),
                         (4.6, 0.6, true, "so the server took CPU time from the game", "0.6"),
                         (2.3, 1.4, true, "so at busy moments the server may have taken CPU time from the game", "2.1"),
                     })
            {
                var (state, _, _) = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 39)
                {
                    Traces = true, ServerCores = srv, GameCores = game, BackgroundOnLaunch = _ => 0.2,
                });
                T.True(state.Runs.Where(r => r.Counted).All(r => r.ServerCores == srv), "every counted run recorded it");
                var line = SLAutoTune.Core.Report.TuneSummary.Server(state);
                T.True(line != null && Math.Abs(line.Value.Cores - srv) < 1e-9, "median of the runs");
                T.Eq(competes, line!.Value.Competes, $"game {game} cores of 6: {(competes ? "competes" : "does not compete")}");
                T.True(line.Value.Text.Contains(effect, StringComparison.Ordinal), line.Value.Text);
                T.True(line.Value.Text.Contains($"about {idle} of the 6 cores stayed idle", StringComparison.Ordinal), line.Value.Text);
                string text = SLAutoTune.Core.Report.ReportBuilder.Text(state);
                T.True(text.Contains($"Server   The local benchmark server used about {srv.ToString("0.0", CultureInfo.InvariantCulture)} CPU cores per run", StringComparison.Ordinal), "summary line");
                T.True(text.Contains(" server  status", StringComparison.Ordinal), "run table column");
                T.True(SLAutoTune.Core.Report.ReportBuilder.Html(state).Contains(">server</th>", StringComparison.Ordinal), "html column");
                var back = SLAutoTune.Core.Util.Json.Deserialize<TuneState>(SLAutoTune.Core.Util.Json.Serialize(state))!;
                T.True(back.Runs.Where(r => r.Counted).All(r => r.ServerCores == srv), "round trip");
            }
            var none = Compare(new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 40)).Item1;
            T.True(SLAutoTune.Core.Report.TuneSummary.Server(none) == null, "not recorded: no line");
        });

        T.Run("calibration: limits widen on a PC whose frame rate wobbles more, never narrow", () =>
        {
            T.Eq(1.0, Disturbance.Calibration(new[] { 0.9, 0.9, 0.9, 0.9 }), "fewer than five runs: the reference limits");
            T.Near(1.5, Disturbance.Calibration(new[] { 0.45, 0.2, 0.6, 0.45, 0.5 }), 1e-9, "median 0.45 -> x1.5");
            T.Eq(Disturbance.MaxCalibration, Disturbance.Calibration(Enumerable.Repeat(0.9, 9)), "at most x2");
            T.Eq(1.0, Disturbance.Calibration(Enumerable.Repeat(0.1, 9)), "a steadier PC keeps the reference limits");
        });

        T.Run("a PC whose frame rate wobbles up to four times as much: few runs measured again once the session knows it (31.9% without calibration)", () =>
        {
            foreach (var (noise, maxPct) in new[] { (0.02, 2.0), (0.04, 2.0), (0.08, 8.0) })
            {
                int measured = 0, disturbed = 0;
                for (int i = 0; i < 20; i++)
                {
                    var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3900 + i) { Traces = true, TraceNoise = noise };
                    var state = new TuneState { SessionId = "w", Profile = ProfileTests.Ryzen7600X() };
                    new Tuner(new TuneOptions { RetryCooldownSeconds = 0, Api = ApiChoice.Vulkan, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore())
                        .RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                    measured += exec.MeasuredRuns;
                    disturbed += state.Runs.Count(r => r.Disturbed);
                }
                double pct = 100.0 * disturbed / measured;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"        {noise * 100:0}% wobble per second: {pct:0.0}% of {measured} measured runs measured again (nothing disturbed them)"));
                T.True(pct <= maxPct, $"{pct:0.0}% measured again");
            }
        });

        T.Run("the same moment: overlapping or within 3 s", () =>
        {
            var a = new DisturbanceFinding(30, 3, 15, 4);
            T.True(a.SameMomentAs(new DisturbanceFinding(31, 3, 12, 4)), "overlapping");
            T.True(a.SameMomentAs(new DisturbanceFinding(36, 3, 12, 4)), "3 s apart");
            T.True(!a.SameMomentAs(new DisturbanceFinding(40, 3, 12, 4)), "7 s apart");
            T.True(a.SameMomentAs(new DisturbanceFinding(25, 10, 7, 4)), "a 10 s stretch around it");
        });
    }
}
