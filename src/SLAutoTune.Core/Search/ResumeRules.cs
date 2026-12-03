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
        /// <summary>Another major version: it searches differently.</summary>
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

    private static string Major(string version) => version.Split('.')[0];
}
