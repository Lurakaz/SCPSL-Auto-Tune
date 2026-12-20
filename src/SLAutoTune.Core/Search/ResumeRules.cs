using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Core.Search;

/// <summary>Whether an unfinished tune can be resumed by this version of the tool on this PC as it is now.</summary>
public static class ResumeRules
{
    public enum Block
    {
        /// <summary>Can be resumed.</summary>
        None,
        /// <summary>Another major version, or one from before the search last changed (<see cref="SearchChanged"/>): it searches differently.</summary>
        Version,
        /// <summary>Its runs were measured in another benchmark scene: they can't be mixed with new ones.</summary>
        Scene,
        /// <summary>The game build or the GPU driver changed since: its runs measured another game or driver.</summary>
        Environment,
    }

    /// <param name="now">The PC as detected now (null: not checked).</param>
    public static Block Check(TuneState state, string appVersion, SystemProfile? now = null)
    {
        if (Major(state.ToolVersion) != Major(appVersion)) return Block.Version;
        if (Older(state.ToolVersion, SearchChanged) && !Older(appVersion, SearchChanged)) return Block.Version;
        if (state.SceneVersion != BenchScene.Version) return Block.Scene;
        if (now != null && EnvironmentChange(state.Profile, now) != null) return Block.Environment;
        return Block.None;
    }

    /// <summary>
    /// "the game was updated from build 1 to 2" or "the GPU driver changed from 566.14 to 566.36", or null (also when
    /// either side is unknown).
    /// </summary>
    public static string? EnvironmentChange(SystemProfile? then, SystemProfile? now)
    {
        string a = then?.Game?.BuildId ?? "", b = now?.Game?.BuildId ?? "";
        if (a.Length > 0 && b.Length > 0 && a != b) return $"the game was updated from build {a} to {b}";
        string d = then?.Gpu?.DriverDisplay ?? "", e = now?.Gpu?.DriverDisplay ?? "";
        if (d.Length > 0 && e.Length > 0 && d != e) return $"the GPU driver changed from {d} to {e}";
        return null;
    }

    /// <summary>
    /// The version whose search a tune from an earlier version cannot continue: 1.7 checks job batching and graphics-jobs
    /// sync only with --extras all, gives the outer worker counts and mode 2 a quick round before a full comparison, and
    /// re-checks the workers after a mode change, so the steps a 1.6 tune recorded no longer line up with the ones 1.7
    /// runs. (1.6 had changed the DirectX 11 start and the final check; 1.5 the starting values.)
    /// </summary>
    public static readonly System.Version SearchChanged = new(1, 7, 0);

    private static string Major(string version) => version.Split('.')[0];

    /// <summary>Whether <paramref name="version"/> is before <paramref name="than"/> (an unreadable one counts as before).</summary>
    private static bool Older(string version, System.Version than)
        => !System.Version.TryParse(version.Split('-', '+')[0], out var v) || v < than;
}
