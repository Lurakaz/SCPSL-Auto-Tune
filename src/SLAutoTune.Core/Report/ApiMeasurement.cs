using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Core.Report;

/// <summary>
/// The last graphics API comparison measured on this PC: the graphics API test or a full tune's API step. It is the
/// only basis for recommending an API; the tool never recommends one from the reference PC's results.
/// </summary>
public sealed class ApiMeasurement
{
    public sealed class Entry
    {
        public GraphicsApi Api { get; set; }
        /// <summary>Average FPS relative to <see cref="Fastest"/>, in percent (0 for the fastest itself).</summary>
        public double VsFastestPct { get; set; }
        public bool Failed { get; set; }
        /// <summary>Lost its comparison (clearly slower than the baseline API).</summary>
        public bool Slower { get; set; }
    }

    public DateTime MeasuredUtc { get; set; }
    /// <summary>"graphics API test" or "full tune".</summary>
    public string Source { get; set; } = "";
    public string SessionDir { get; set; } = "";
    public string Driver { get; set; } = "";
    public string GameBuild { get; set; } = "";
    /// <summary>The API the comparison picked: the winner, or the baseline when nothing was clearly faster.</summary>
    public GraphicsApi Fastest { get; set; }
    /// <summary>True when the pick won its comparison or every other API lost: a clear result to recommend.</summary>
    public bool Clear { get; set; }
    public List<Entry> Apis { get; set; } = new();

    /// <summary>The API to recommend, or null when the measurement found no clear winner.</summary>
    public GraphicsApi? Recommended => Clear ? Fastest : null;

    public Entry? For(GraphicsApi api) => Apis.FirstOrDefault(e => e.Api == api);

    /// <summary>"Dec 1".</summary>
    public string When => MeasuredUtc.ToLocalTime().ToString("MMM d", CultureInfo.InvariantCulture);

    /// <summary>True when the GPU driver or the game build changed since the measurement.</summary>
    public bool IsOutdated(SystemProfile p)
        => (Driver.Length > 0 && p.Gpu.DriverDisplay.Length > 0 && Driver != p.Gpu.DriverDisplay) ||
           (GameBuild.Length > 0 && (p.Game?.BuildId ?? "").Length > 0 && GameBuild != p.Game!.BuildId);

    /// <summary>The API comparison of a finished session, or null when it has none.</summary>
    public static ApiMeasurement? FromState(TuneState s, string source)
    {
        var rec = s.Comparisons.LastOrDefault(c => c.Phase is "api" or "apitest");
        if (rec == null || rec.Candidates.Count == 0) return null;
        var valid = rec.Candidates.Where(c => c.FailReason == null).ToList();
        var ranks = TuneSummary.RankApis(s, rec);
        var pick = ranks.First(r => r.IsPick);
        return new ApiMeasurement
        {
            MeasuredUtc = rec.CompletedUtc == default ? DateTime.UtcNow : rec.CompletedUtc,
            Source = source,
            SessionDir = s.SessionDir,
            Driver = s.Profile.Gpu.DriverDisplay,
            GameBuild = s.Profile.Game?.BuildId ?? "",
            Fastest = pick.Api,
            Clear = rec.Winner != null || (valid.Count > 0 && valid.All(c => c.Decision.Verdict == Verdict.Loss)),
            Apis = ranks.Select(r => new Entry
            {
                Api = r.Api,
                VsFastestPct = r.IsPick ? 0 : r.VsPickPct,
                Failed = r.Failed,
                Slower = !r.IsPick && !r.Failed && r.Tone == Tone.Bad,
            }).ToList(),
        };
    }
}

/// <summary>The graphics API a quick tune uses when it is left to decide (--api auto, or the question's default).</summary>
public static class QuickApi
{
    public static ApiChoice ToChoice(GraphicsApi api) => api switch
    {
        GraphicsApi.Vulkan => ApiChoice.Vulkan,
        GraphicsApi.DX12 => ApiChoice.DX12,
        _ => ApiChoice.DX11,
    };

    /// <summary>
    /// A quick tune measures the API the game uses now against DirectX 11 first: the game is on DirectX 12 or Vulkan and
    /// no API comparison was measured on this PC yet. DirectX 11 was the fastest or tied in 9 of the 12 tunes users sent
    /// in that compared the APIs, so that is the comparison most worth the time; Vulkan won on the reference PC and
    /// DirectX 12 on another, so nothing is picked without measuring it on this one.
    /// </summary>
    public static bool CompareWithDx11(GraphicsApi? current, ApiMeasurement? measured)
        => measured?.Recommended == null && (current ?? GraphicsApi.DX11) != GraphicsApi.DX11;

    /// <summary>
    /// The API a quick tune uses without asking (--api auto, --yes): the measured fastest; else, on DirectX 12 or Vulkan,
    /// that against DirectX 11 (<see cref="ApiChoice.Auto"/>); else DirectX 11, the game's default.
    /// </summary>
    public static ApiChoice Default(GraphicsApi? current, ApiMeasurement? measured)
        => measured?.Recommended is { } r ? ToChoice(r)
         : CompareWithDx11(current, measured) ? ApiChoice.Auto
         : ToChoice(current ?? GraphicsApi.DX11);
}
