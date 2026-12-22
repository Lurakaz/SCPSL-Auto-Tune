namespace SLAutoTune.Core.Util;

/// <summary>
/// Checks that a benchmark run had the standard scene, so every counted run measures the same load: every dummy
/// spawned and still there at the end of the measurement, the same HCZ room and the same scene layout as the
/// session's other runs, and a map that did not change during the run (no window or door broken).
/// </summary>
public static class BenchScene
{
    /// <summary>
    /// Version of the benchmark scene. Raised whenever the scene changes, so a tune is only resumed with the scene it
    /// started with. 0 and 1 are earlier test scenes; 2 brought the MicroHID room and the helipad yard (every spot a
    /// checked floor spot, items and bodies frozen between frags); 3: the same, with CASSIE's announcements free of the
    /// game's random glitches, so the scene has nothing random left; 4 is the current one: the same scene measured for 40
    /// seconds instead of 60 (<see cref="MeasureSec"/>), without the flashbang that would go off at their very end.
    /// </summary>
    public const int Version = 4;

    /// <summary>
    /// The measured part of a run, in seconds: 20 at the HCZ station, then 20 at the surface one. What separates two runs
    /// of the same settings is the launch, not the length: over 634 pairs of runs users sent in, the average FPS of the
    /// first 40 seconds varied as much from launch to launch as that of the whole 60 (1.07% against 1.05%), the 1% lows a
    /// little more (2.6% against 2.4%). The time saved is better spent on more launches.
    /// </summary>
    public const int MeasureSec = 40;

    /// <summary>
    /// The scene runs this long before the measurement (seconds), 10 at each station: the first visit of a station stutters
    /// on many PCs, its last 5 seconds hardly more than later ones.
    /// </summary>
    public const int WarmupSec = 20;

    /// <summary>
    /// A measured run from start to start and an unmeasured warm-up launch, in minutes, for time estimates: users' runs of
    /// 1.8 took 2.05 to 2.35 minutes, and this scene saves 27 seconds (20 measured less, 7 waiting for the elevators).
    /// </summary>
    public const double RunMinutes = 1.8, UnmeasuredRunMinutes = 1.25;

    /// <summary>Null when the scenario's "ready" line shows the full scene; else why not.</summary>
    /// <param name="sessionHcz">The HCZ room of the session's earlier runs (null for the first run).</param>
    /// <param name="sessionScene">The scene fingerprint of the session's earlier runs (null for the first run).</param>
    public static string? ReadyProblem(StatusLine ready, int expectedBots, string? sessionHcz, string? sessionScene)
    {
        int? bots = ready.IntArg("bots"), failed = ready.IntArg("failed");
        if (bots is int b && failed is int f && (f > 0 || b < expectedBots))
        {
            int missing = Math.Max(f, expectedBots - b);
            return $"the benchmark scene was incomplete: {missing} of {expectedBots} dummies could not be spawned";
        }
        string? hcz = ready.Arg("hcz");
        if (sessionHcz != null && hcz != null && !string.Equals(hcz, sessionHcz, StringComparison.Ordinal))
            return $"the benchmark used the room {hcz} instead of {sessionHcz}, the room of the session's other runs";
        string? scene = ready.Arg("scene");
        if (sessionScene != null && scene != null && scene != "error" && !string.Equals(scene, sessionScene, StringComparison.Ordinal))
            return $"the benchmark scene was laid out differently than in the session's other runs (scene {scene} instead of {sessionScene}), " +
                   "so this run can't be compared with them. If the game was updated, start a new tune or test";
        return null;
    }

    /// <summary>
    /// Why the plugin could not build the scene ("ready ... scene=error", with the reason on its "scene-error" line), or
    /// null. Retrying would not help: the same map gives the same result.
    /// </summary>
    public static string? BuildProblem(StatusLine ready, IEnumerable<StatusLine> lines)
    {
        if (ready.Arg("scene") != "error") return null;
        string? why = lines.LastOrDefault(l => l.Event == "scene-error")?.Args;
        return "the benchmark scene could not be built" + (string.IsNullOrWhiteSpace(why) ? "" : ": " + why) +
               ". A game update may have changed the station rooms; please report this with the run's status.log";
    }

    /// <summary>
    /// Null when every dummy was still there at the end of the measurement and the map did not change
    /// ("measure-end ... bots=20 broken=0": windows and doors broken since "ready").
    /// </summary>
    public static string? EndProblem(StatusLine end, int expectedBots)
    {
        if (end.IntArg("bots") is int b && b < expectedBots)
            return $"{expectedBots - b} of {expectedBots} dummies were gone before the end of the measurement";
        if (end.IntArg("broken") is int k && k > 0)
            return $"the map changed during the run: {k} {(k == 1 ? "window or door was" : "windows or doors were")} broken";
        return null;
    }
}
