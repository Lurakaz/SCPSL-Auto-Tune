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
    /// <summary>
    /// DirectX 11 ran in borderless full screen there (false: in exclusive full screen). Null: measured before 1.9 recorded it
    /// (the session's logs may still say; see the app's ScreenModeStep), or DirectX 11 could not be measured.
    /// </summary>
    public bool? Dx11Borderless { get; set; }

    /// <summary>
    /// The result still holds when DirectX 11 runs borderless (or not) now: exclusive full screen costs it about 10% on some
    /// PCs, so another API that was faster than DirectX 11 in one screen mode says nothing about the other. Not known counts as
    /// exclusive: borderless, DirectX 11 never lost a comparison users sent in.
    /// </summary>
    public bool HoldsFor(bool dx11Borderless) => Fastest == GraphicsApi.DX11 || (Dx11Borderless ?? false) == dx11Borderless;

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
            Dx11Borderless = Borderless(s, rec),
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

    /// <summary>Whether DirectX 11 ran borderless: the comparison switched it, or the game is set to it (its runs' logs say so).</summary>
    private static bool? Borderless(TuneState s, ComparisonRecord rec)
    {
        var dx11 = rec.Candidates.Select(c => c.Config).Prepend(rec.Baseline).FirstOrDefault(c => c.Api == GraphicsApi.DX11);
        if (dx11 == null) return null;
        if (dx11.Borderless) return true;
        var screen = rec.RunIndexes.Where(i => i >= 1 && i <= s.Runs.Count).Select(i => s.Runs[i - 1])
                        .Where(r => r.Valid && r.ConfigHash == dx11.Hash).Select(r => r.Screen).FirstOrDefault(x => x != null);
        return screen == null ? null : screen == ScreenModes.LogBorderless;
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
    /// no API comparison was measured on this PC yet. DirectX 11 was the fastest or tied in most tunes users sent in that
    /// compared the APIs, and in every one that ran it borderless (see <see cref="PriorRules.Evidence"/>), so that is the
    /// comparison most worth the time; it is measured all the same, never picked without.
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
