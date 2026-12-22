using System.Text;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>Frame-rate limits: found in a run's frames, the game's own switched off for the runs, the driver's read, and what the tuner does.</summary>
public static class LimitTests
{
    private static double Gauss(Random rng)
        => Math.Sqrt(-2.0 * Math.Log(1.0 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());

    /// <summary>
    /// A benchmark run's frame times: each second has its own frame rate (the scene's course around
    /// <paramref name="fps"/>, with the flashbangs' slow stretches), every frame varies on top; with <paramref name="cap"/>
    /// the game waits for the next tick of a limiter, and what is presented jitters by <paramref name="jitterMs"/>.
    /// </summary>
    private static List<double> Run(int seconds, double fps, double? cap, double jitterMs, int seed, double course = 0.10)
    {
        var rng = new Random(seed);
        var presents = new List<double>();
        double t = 0, tick = 0;
        var level = Enumerable.Range(0, seconds + 1).Select(s =>
            (s % 17 is >= 5 and <= 12 ? 0.74 : 1.0) * Math.Exp(course * Math.Sin(s * 0.9) + 0.03 * Gauss(rng))).ToArray();
        while (t < seconds)
        {
            double ms = 1000.0 / (fps * level[Math.Min(seconds, (int)t)]) * Math.Exp(0.17 * Gauss(rng));
            t += ms / 1000;
            if (cap is double c)
            {
                // The limiter: no frame earlier than one period after the last one's slot.
                tick = Math.Max(tick + 1.0 / c, t);
                t = tick;
            }
            presents.Add(t + jitterMs / 1000 * Gauss(rng));
        }
        presents.Sort();
        return presents.Zip(presents.Skip(1), (a, b) => (b - a) * 1000).ToList();
    }

    private static byte[] Reg(params string[] lines) => Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");

    public static void All()
    {
        T.Section("frame-rate limits");

        T.Run("a frame rate pinned all the time is a limit, a free one is not", () =>
        {
            var rng = new Random(1);
            var capped = Enumerable.Range(0, 5000).Select(_ => 1000.0 / 144 * (1 + (rng.NextDouble() - 0.5) * 0.01)).ToList();
            T.True(FrameMath.FindCap(capped) is { Fps: 144 }, "144 cap");
            var free = Enumerable.Range(0, 5000).Select(_ => 1000.0 / 133 * (0.7 + rng.NextDouble() * 0.6)).ToList();
            T.True(FrameMath.FindCap(free) == null, "uncapped");
            var rtss = Enumerable.Range(0, 5000).Select(_ => 1000.0 / 141 * (1 + (rng.NextDouble() - 0.5) * 0.02)).ToList();
            T.True(FrameMath.FindCap(rtss) is { Fps: 141 }, "a 141 FPS cap (G-SYNC/RTSS style) is not a common refresh rate but is found");
        });

        T.Run("a limit that holds only the scene's lighter moments is found, on short windows too", () =>
        {
            foreach (int seconds in new[] { 60, 40, 30 })
            {
                int uneven = 0;
                for (int seed = 1; seed <= 20; seed++)
                {
                    var smooth = FrameMath.FindCap(Run(seconds, 90, 80, 0.05, seed));
                    T.True(smooth is { Fps: >= 78 and <= 81 }, $"{seconds} s, an exact limiter, seed {seed}: {smooth}");
                    // DirectX 11 under VSync: single frames swing by milliseconds, their number per second does not.
                    var jittery = FrameMath.FindCap(Run(seconds, 125, 80, 1.8, seed));
                    T.True(jittery is null or { Fps: >= 77 and <= 81 }, $"{seconds} s, uneven frames, seed {seed}: {jittery}");
                    if (jittery != null) uneven++;
                }
                T.True(uneven >= 17, $"{seconds} s, uneven frames: found in {uneven} of 20 runs");
            }
        });

        T.Run("runs without a limit are never taken for one, whatever their frame rate", () =>
        {
            int n = 0;
            foreach (double fps in new[] { 45.0, 74, 118, 160, 240, 330 })
                foreach (int seconds in new[] { 60, 40, 30, 20, 15 })
                    for (int seed = 1; seed <= 12; seed++, n++)
                        if (FrameMath.FindCap(Run(seconds, fps, null, 0.2, seed * 7 + seconds)) is { } c)
                            throw new AssertException($"{fps} FPS, {seconds} s, seed {seed}: taken for a limit at {c.Fps} FPS ({c.Share:0.00})");
            T.Eq(360, n, "runs");
            T.True(FrameMath.FindCap(new List<double>()) == null && FrameMath.FindCap(Enumerable.Repeat(8.0, 150).ToList()) == null, "too few frames to say");
            var held = Run(40, 125, 80, 0.05, 11);
            T.True(FrameMath.FindCap(held, 43) is { Fps: 80 } && FrameMath.FindCap(held, null) is { Fps: 80 }, "a limiter leaves the GPU time to spare (or that is not known)");
            T.True(FrameMath.FindCap(held, 98) == null, "a GPU that never rests holds the frame rate itself: no limiter");
            T.True(FrameMath.FindCap(Run(8, 96, 80, 0.3, 3)) == null, "8 seconds: too short for a limit that holds part of the time");
        });

        T.Run("a limit the game hardly reaches is left alone", () =>
        {
            // 240 FPS limit, 130 FPS game: it never holds a frame back worth mentioning.
            for (int seed = 1; seed <= 10; seed++)
                T.True(FrameMath.FindCap(Run(40, 130, 240, 0.2, seed)) == null, $"seed {seed}");
        });

        T.Run("the game's own limits: read from registry.txt, switched off the way its menu does", () =>
        {
            T.Eq("07UserSettings_0A50_3000", FrameLimits.VSyncKey, "VSync key");
            T.Eq("00UserSettings_0A50_4000", FrameLimits.LimiterKey, "limiter key");
            T.Eq("06UserSettings_0A50_4000", FrameLimits.LimiterFpsKey, "limiter FPS key");
            const string S = "::-%(|::";
            T.Eq(new FrameLimits(true, null), FrameLimits.Read((byte[]?)null), "no file: the game's default is VSync on");
            T.Eq(new FrameLimits(true, null), FrameLimits.Read(Reg("07x" + S + "1")), "no VSync line: on");
            T.Eq(FrameLimits.None, FrameLimits.Read(Reg(FrameLimits.VSyncKey + S + "0", FrameLimits.LimiterKey + S + "false", FrameLimits.LimiterFpsKey + S + "240")), "both off");
            T.Eq(new FrameLimits(false, 240), FrameLimits.Read(Reg(FrameLimits.VSyncKey + S + "0", FrameLimits.LimiterKey + S + "True", FrameLimits.LimiterFpsKey + S + "240")), "limiter on");
            T.Eq(new FrameLimits(true, 60), FrameLimits.Read(Reg(FrameLimits.VSyncKey + S + "2", FrameLimits.LimiterKey + S + "true")), "half refresh rate; limiter on without a number: 60");
            T.Eq("VSync and a 240 FPS limit", new FrameLimits(true, 240).Words, "words");
            T.Eq("a 144.5 FPS limit", new FrameLimits(false, 144.5).Words, "words, limiter only");
            T.Eq("", FrameLimits.None.Words, "words, none");

            var doc = RegistryTxtDocument.Parse(Reg("07x" + S + "1", FrameLimits.VSyncKey + S + "1", FrameLimits.LimiterKey + S + "true", FrameLimits.LimiterFpsKey + S + "240"));
            T.True(FrameLimits.SwitchOff(doc), "changed");
            T.Eq($"07x{S}1\r\n{FrameLimits.VSyncKey}{S}0\r\n{FrameLimits.LimiterKey}{S}false\r\n{FrameLimits.LimiterFpsKey}{S}240\r\n", Encoding.UTF8.GetString(doc.ToBytes()), "off, the number stays");
            T.True(!FrameLimits.SwitchOff(doc) && !FrameLimits.Read(doc).Any, "off stays off, nothing written again");
            var fresh = RegistryTxtDocument.Empty();
            T.True(FrameLimits.SwitchOff(fresh) && fresh.Get(FrameLimits.VSyncKey) == "0" && fresh.Get(FrameLimits.LimiterKey) == null, "a file without the line gets VSync off, no limiter line");
        });

        T.Run("limits outside the game: NVIDIA's settings and RivaTuner's profile in words", () =>
        {
            T.Eq("a 141 FPS limit (Max Frame Rate)", OutsideLimits.NvidiaWords(141, 0x60925292) ?? "", "Max Frame Rate");
            T.True(OutsideLimits.NvidiaWords(0, 0x60925292) == null, "both at their defaults");
            T.True(OutsideLimits.NvidiaWords(null, null) == null, "not set");
            T.True(OutsideLimits.NvidiaWords(null, 0x18888888) == null, "Fast Sync does not hold the game back");
            T.True(OutsideLimits.NvidiaWords(null, 0x08416747) == null, "forced off");
            T.Eq("vertical sync, forced on", OutsideLimits.NvidiaWords(0, 0x47814940) ?? "", "forced on");
            T.Eq("a 60 FPS limit (Max Frame Rate) and vertical sync at half the refresh rate", OutsideLimits.NvidiaWords(60, 0x32610244) ?? "", "both");
            T.True(OutsideLimits.NvidiaWords(0x80000090, null) == null, "a value the driver's header does not know: not claimed");

            var profile = new[] { "[OSD]", "Limit=7", "[Framerate]", "Limit=141", "LimitDenominator=1", "LimitTime=0", "[Hooking]", "Limit=9" };
            T.Eq(141.0, OutsideLimits.RivaTunerLimit(profile) ?? 0, "RivaTuner: only its [Framerate] section");
            T.Eq(59.94, OutsideLimits.RivaTunerLimit(new[] { "[Framerate]", "Limit=5994", "LimitDenominator=100" }) ?? 0, "a fraction");
            T.True(OutsideLimits.RivaTunerLimit(new[] { "[Framerate]", "Limit=0" }) == null && OutsideLimits.RivaTunerLimit(Array.Empty<string>()) == null, "off, empty");
            string stop = OutsideLimits.Stopped(new FrameCap(141, 0.4), GpuVendor.Nvidia);
            T.True(stop.Contains("141 FPS") && stop.Contains("NVIDIA app") && stop.Contains("RivaTuner") && stop.Contains("--ignore-cap"), stop);
            T.True(OutsideLimits.Stopped(new FrameCap(141, 0.4), GpuVendor.Amd).Contains("Radeon Chill"), "AMD's names");
        });

        T.Run("the ready check: what it says", () =>
        {
            T.True(ReadyRules.Limits(new FrameLimits(true, null)) is { Ok: true } v && v.Text == "VSync is on in your game: off during the runs, back on afterwards", ReadyRules.Limits(new FrameLimits(true, null)).Text);
            T.Eq("VSync and a 240 FPS limit are on in your game: off during the runs, back on afterwards", ReadyRules.Limits(new FrameLimits(true, 240)).Text, "both");
            T.Eq("A 240 FPS limit is on in your game: off during the runs, back on afterwards", ReadyRules.Limits(new FrameLimits(false, 240)).Text, "limiter");
            T.Eq("None on in your game", ReadyRules.Limits(FrameLimits.None).Text, "none");
            T.True(ReadyRules.Driver(null) == null && ReadyRules.Driver("a 141 FPS limit (Max Frame Rate)") is { Ok: false }, "driver");
            T.True(ReadyRules.Power(null, null) == null && ReadyRules.Power(false, false) is { Ok: true } && ReadyRules.Power(true, false) is { Ok: false } && ReadyRules.Power(false, true) is { Ok: false }, "power");
            T.True(ReadyRules.Background(null, "", 0.75) == null && ReadyRules.Background(0.3, "chrome 0.2", 0.75) is { Ok: true } && ReadyRules.Background(1.9, "chrome 1.2", 0.75) is { Ok: false } b && b.Text.Contains("chrome 1.2"), "other programs");
            T.True(ReadyRules.Monitor(null) == null && ReadyRules.Monitor(new MonitorInfo(1920, 1080, 60, 165)) is { Ok: false } m && m.Text.Contains("165 Hz"), "monitor below its maximum");
            foreach (var (hz, max) in new[] { (59, 60), (143, 144), (144, 144), (60, 60), (165, 170), (1, 144) })
                T.True(!new MonitorInfo(1920, 1080, hz, max).BelowMax, $"{hz} of {max} Hz is fine");
            T.True(new MonitorInfo(2560, 1440, 120, 144).BelowMax, "120 of 144 Hz is not");
        });

        T.Run("tuner: a limit outside the game stops the tune, one a setting brings drops that setting", () =>
        {
            // Frames per second of a run, the same for every config but the level.
            static int[] Trace(double avg, double? cap)
                => Enumerable.Range(0, 40).Select(s => (int)Math.Round(Math.Min(cap ?? 1e9, avg * (s % 20 is >= 5 and <= 12 ? 0.75 : 1.12)))).ToArray();
            static RunOutcome Ok(double avg, double? cap) => new()
            {
                Ok = true, FocusPct = 100, FramesPerSecond = Trace(avg, cap),
                Stats = new FrameStats { Frames = 4000, AvgFps = Trace(avg, cap).Average(), Low1Fps = avg * 0.6, Low01Fps = avg * 0.4 },
            };
            static RunOutcome Held(double avg, double cap) { var o = Ok(avg, cap); o.Ok = false; o.Fatal = true; o.Capped = true; o.CapFps = cap; o.FailReason = $"something outside the game holds it at about {cap} FPS"; return o; }

            // The faster setting (5 workers) reaches the driver's 150 FPS limit often enough to be found, the baseline does not:
            // that is the PC's limit, not the setting's.
            TuneState Go(Func<int, TuneConfig, RunPurpose, RunOutcome?> outcome, out string? aborted)
            {
                var state = new TuneState { SessionId = "cap", Profile = ProfileTests.Ryzen7600X() };
                var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 11) { OutcomeOnLaunch = outcome };
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true }, state, exec, new SilentUi(), new NullStore());
                var a = PriorRules.For(GraphicsApi.DX11, state.Profile).Config;
                aborted = null;
                try { tuner.CompareAsync("workers", "job workers", a, new[] { a with { Workers = 5 } }, CancellationToken.None, tolerateCandidateFailures: true).GetAwaiter().GetResult(); }
                catch (TuneAbortedException ex) { aborted = ex.Message; }
                return state;
            }
            int w0 = PriorRules.For(GraphicsApi.DX11, ProfileTests.Ryzen7600X()).Config.Workers;
            T.True(w0 != 5, "the candidate differs from the start");
            Go((_, c, p) => p == RunPurpose.Throwaway ? Ok(134, 150) : c.Workers == 5 ? Held(142, 150) : Ok(134, 150), out string? outside);
            T.True(outside != null && outside.Contains("150 FPS"), "the baseline never passes the limit either: the tune stops (" + outside + ")");
            var own = Go((_, c, p) => p == RunPurpose.Throwaway ? Ok(134, null) : c.Workers == 5 ? Held(142, 120) : Ok(134, null), out string? none);
            T.True(none == null, "the baseline runs faster than the limit: the tune goes on (" + none + ")");
            var rec = own.Comparisons.Single();
            T.True(rec.Winner == null || rec.Winner.Workers != 5, "the setting that limits the frame rate is not adopted");
            T.True((rec.Candidates.Single().FailReason ?? "").Contains("held at a limit"), rec.Candidates.Single().FailReason ?? "-");
            T.True(own.Runs.Any(r => r.CapFps == 120), "the limit is on the run's record");
        });

        T.Run("live frame rate: right although the frames arrive in late bursts", () =>
        {
            // 140 FPS; the count is read once a second, and Windows hands the frames over once a second at its own moment.
            foreach (double phase in new[] { 0.0, 0.3, 0.61, 0.97 })
            {
                var rate = new LiveRate();
                double? shown = null;
                for (int s = 1; s <= 20; s++)
                {
                    double now = s, handedOver = Math.Floor(now * 1.013 - phase) / 1.013 + phase / 1.013;   // the last hand-over before now
                    long count = (long)Math.Floor(Math.Max(0, handedOver) * 140);
                    shown = rate.Add(count, count / 140.0, now);
                    if (s >= 5) T.Near(140, shown ?? 0, 1.5, $"phase {phase}, second {s}");
                }
            }
            var r = new LiveRate();
            T.True(r.Add(0, 0, 1) == null, "no frames yet");
            T.True(r.Add(100, 1, 1) == null, "one reading says nothing");
            T.Near(100, r.Add(200, 2, 2.1) ?? 0, 0.01, "two do");
            T.Near(100, r.Add(200, 2, 4.9) ?? 0, 0.01, "frames not handed over yet: the last figure stays");
            T.Near(0, r.Add(200, 2, 5.2) ?? -1, 0.01, "no frame for over 3 seconds: the game is not drawing");
            T.Near(50, r.Add(450, 7, 7) ?? 0, 0.01, "over the seconds since");
            T.True(r.Add(30, 8, 8) == null, "another counter: starts over");
            T.Near(60, r.Add(90, 9, 9) ?? 0, 0.01, "and counts on from there");
            // Only the last three seconds count: a rate that changed is shown soon.
            var c = new LiveRate();
            long n = 0;
            for (int s = 1; s <= 10; s++) c.Add(n += 100, s, s);
            double? now2 = null;
            for (int s = 11; s <= 14; s++) now2 = c.Add(n += 200, s, s);
            T.Near(200, now2 ?? 0, 0.01, "after three seconds only the new rate");
        });

        T.Run("the limits a match was played with, in words", () =>
        {
            var m = new MonitorInfo(1920, 1080, 144, 144);
            T.Eq("", FrameLimits.InPlay(FrameLimits.None, m, null), "none");
            T.Eq("VSync (144 Hz)", FrameLimits.InPlay(new FrameLimits(true, null), m, null), "VSync with the monitor's rate");
            T.Eq("VSync", FrameLimits.InPlay(new FrameLimits(true, null), null, null), "monitor unknown");
            T.Eq("VSync (144 Hz) and a 120 FPS limit; NVIDIA's driver: a 141 FPS limit (Max Frame Rate)",
                FrameLimits.InPlay(new FrameLimits(true, 120), m, OutsideLimits.NvidiaWords(141, null)), "all of them");
            T.Eq("NVIDIA's driver: vertical sync, forced on", FrameLimits.InPlay(FrameLimits.None, m, OutsideLimits.NvidiaWords(null, 0x47814940)), "the driver alone");
        });

        T.Run("a PC limited by its GPU hears so after the first measured run, once, and only in a tune", () =>
        {
            List<string> Said(double? gpu, double? main, string kind, out TuneState state)
            {
                state = new TuneState { Kind = kind, Profile = ProfileTests.Ryzen7600X() };
                var ui = new SilentUi();
                var exec = new SimExecutor(SimulationTests.ReferenceTruth, SimulationTests.Gauss1, 3) { GpuPct = gpu, MainThreadPct = main };
                var tuner = new Tuner(new TuneOptions { RetryCooldownSeconds = 0, ShaderCacheWarm = true, AssumeYes = true, Api = ApiChoice.DX11, Rounds = 2 }, state, exec, ui, new NullStore());
                if (kind == "tune") tuner.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                else
                {
                    var a = PriorRules.For(GraphicsApi.DX11, state.Profile).Config;
                    tuner.CompareAsync(kind, kind, a, new[] { a with { Workers = 5 } }, CancellationToken.None).GetAwaiter().GetResult();
                }
                return ui.Warnings.Where(w => w.Contains("The GPU is the limit", StringComparison.Ordinal)).ToList();
            }
            var said = Said(98.4, 61.7, "tune", out var tuned);
            T.Eq(1, said.Count, "once");
            T.True(said[0].StartsWith("The GPU is the limit on this PC: busy 98% of the first run (the game's main thread 62%). ", StringComparison.Ordinal), said[0]);
            T.Eq(1, tuned.Notes.Count(n => n.Contains("The GPU is the limit", StringComparison.Ordinal)), "in the report too");
            T.True(Said(98, null, "tune", out _).Single().Contains("busy 98% of the first run. These", StringComparison.Ordinal), "main thread not measured");
            T.Eq(0, Said(56, 98.5, "tune", out _).Count, "the CPU is the limit, as on every PC so far");
            T.Eq(0, Said(97, 96, "tune", out _).Count, "both busy: the settings can still gain");
            T.Eq(0, Said(90, 80, "tune", out _).Count, "a GPU with time left");
            T.Eq(0, Said(null, null, "tune", out _).Count, "not measured");
            T.Eq(0, Said(98, 60, "bench", out _).Count, "an A/B or game settings test: that may be what it is about");
        });
    }
}
