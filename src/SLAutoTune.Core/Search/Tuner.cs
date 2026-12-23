using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Stats;

namespace SLAutoTune.Core.Search;

/// <summary>
/// Prior-first coordinate descent over the managed boot.config keys (spec section 7).
/// Every comparison is interleaved with the current best as baseline (B A B A B), each candidate run is
/// compared with the linear interpolation of the baselines around it, and the decision rule of section 6
/// decides. Completed comparisons are cached by config hash, so a resumed session replays them instantly.
/// </summary>
public sealed class Tuner
{
    private readonly TuneOptions _o;
    private readonly TuneState _s;
    private readonly IRunExecutor _exec;
    private readonly ITunerUi _ui;
    private readonly ISessionStore _store;
    private readonly string _continuity = Guid.NewGuid().ToString("N");
    /// <summary>APIs the game already ran with in this process (a session resumed later starts cold again).</summary>
    private readonly HashSet<GraphicsApi> _launched = new();
    private int _blockIndex;
    private int _blockTotal;
    private int _futureRunsEstimate;

    public Tuner(TuneOptions options, TuneState state, IRunExecutor executor, ITunerUi ui, ISessionStore store)
    {
        _o = options;
        _s = state;
        _exec = executor;
        _ui = ui;
        _store = store;
        if (_o.Rounds < 2) throw new ArgumentException("At least 2 rounds are required.", nameof(options));
    }

    private SystemProfile P => _s.Profile;

    private IReadOnlySet<string>? Keys => _o.SupportedKeys;

    public async Task<TuneResult> RunAsync(CancellationToken ct)
    {
        _s.Kind = "tune";
        _s.Mode = _o.Mode;
        _s.ApiChoice = _o.Api;
        _s.Rounds = _o.Rounds;
        _s.Extras = _o.Extras.Text;
        _s.TryBorderless = _o.TryBorderless;
        _s.TryTweaks = _o.TryTweaks;
        if (_s.CreatedUtc == default) _s.CreatedUtc = DateTime.UtcNow;

        // ---- Prepare: rule-based starting config ------------------------------------------------
        // The full tune compares all three graphics APIs. A quick tune on DirectX 12 or Vulkan that the user lets decide
        // (ApiChoice.Auto) compares it with DirectX 11 only: DirectX 11 was the fastest or tied in most tunes users sent in
        // that compared the APIs, and in every one that ran it borderless (see PriorRules.Evidence; Vulkan and DirectX 12 won
        // only against a DirectX 11 in exclusive full screen), but it is measured, not assumed.
        bool compareApis = _o.Api == ApiChoice.Auto && (_o.Mode == TuneMode.Full || CurrentApi != GraphicsApi.DX11);
        GraphicsApi apiPrior;
        string apiReason;
        switch (_o.Api)
        {
            case ApiChoice.Vulkan: apiPrior = GraphicsApi.Vulkan; apiReason = "chosen for this tune"; break;
            case ApiChoice.DX11: apiPrior = GraphicsApi.DX11; apiReason = "chosen for this tune"; break;
            case ApiChoice.DX12: apiPrior = GraphicsApi.DX12; apiReason = "chosen for this tune"; break;
            default:
                apiPrior = CurrentApi;
                apiReason = (_o.CurrentApi == null ? "the game's default, which the game uses now" : "the API the game uses now") +
                            (!compareApis ? ""
                             : _o.Mode == TuneMode.Full ? ". The tune measures Vulkan, DirectX 12 and DirectX 11 against each other; a tie keeps this one"
                             : ". The tune measures it against DirectX 11, the fastest on most PCs; a tie keeps this one");
                break;
        }
        var prior = PriorRules.For(apiPrior, P, Keys);
        _s.Prior = prior.Config;
        _s.PriorReasons = new List<string> { $"graphics API {apiPrior.DisplayName()}: {apiReason}." };
        _s.PriorReasons.AddRange(prior.Reasons);
        Save();

        // The reasons for each setting go into the report (STARTING POINT); here the start in one line.
        _ui.Phase("Prepare", $"Starting point, from what measured best on users' PCs: {ConfigText.Describe(prior.Config)} ({prior.Config.ShortName}). " +
                             "The report says why for each setting.");

        TuneConfig best = prior.Config;

        // ---- Screen mode (the game is set to exclusive full screen, which holds DirectX 11 back) -
        if (_o.TryBorderless && best.Api == GraphicsApi.DX11)
        {
            best = await ScreenPhaseAsync(best, ct);
            Checkpoint(best, ScreenPhase);
        }

        // ---- Game settings (animation quality, hotkey icons), if the player agreed ---------------
        if (_o.TryTweaks != GameTweak.None)
        {
            best = await GameSettingsPhaseAsync(best, ct);
            Checkpoint(best, GameSettingsPhase);
        }

        // ---- Graphics API (full tune) ----------------------------------------------------------
        if (compareApis)
            best = await ApiPhaseAsync(best, ct);
        Checkpoint(best, "api");

        // ---- job-worker-count -----------------------------------------------------------------
        int radius = _o.Mode == TuneMode.Full ? 2 : 1;
        var far = WorkerCandidates(best.Workers, radius).Except(WorkerCandidates(best.Workers, 1)).ToList();
        _ui.Phase("Job workers", $"job-worker-count: {best.Workers} (start) vs {Words(WorkerCandidates(best.Workers, 1))}; one that wins is followed " +
                                 "further." + (far.Count > 0 ? $" If neither wins, {Words(far)} {(far.Count == 1 ? "gets" : "get")} a quick round where the count between wasn't slower." : ""));
        _futureRunsEstimate = EstimateAfter("workers", best);
        best = await TuneWorkersAsync(best, radius, "workers", ct);
        Checkpoint(best, "workers");

        // ---- gfx-threading-mode (modern APIs) -------------------------------------------------
        if (best.Api.IsModern())
        {
            var cands = new[] { 3, 6 }.Where(m => m != best.ThreadingMode).Select(m => best with { ThreadingMode = m }).ToList();
            // Mode 2 (render thread) only exists without graphics jobs: with gfx-enable-gfx-jobs=1 Unity runs it as mode 3
            // (seen in a 1.2 full tune), so a full tune tests it the way the engine can run it, in one quick round. Only on a CPU
            // with few cores, where nobody has measured it: with 6 to 20 cores it was slower in all 6 tunes that did (by 1.8-7.4%).
            var renderThread = _o.Mode == TuneMode.Full && best.GfxJobs == 1 && P.Cpu.PhysicalCores <= RenderThreadMaxCores
                ? best with { ThreadingMode = 2, GfxJobs = 0 } : null;
            _ui.Phase("Threading mode", $"gfx-threading-mode: {ModeWords(best)} (start) vs {Words(cands.Select(ModeWords))}" +
                                        (renderThread != null ? $", then {ModeWords(renderThread)} in a quick round" : "") +
                                        ". Clearly better 1% lows count as a win too.");
            _futureRunsEstimate = EstimateAfter("mode", best);
            var rec = await CompareAsync("mode", "gfx-threading-mode", best, cands, ct, tolerateCandidateFailures: true);
            var modeWinner = rec.Winner;
            if (renderThread != null)
            {
                var start = modeWinner ?? best;
                _futureRunsEstimate = EstimateAfter("mode", start) - 2 * _o.Rounds;
                modeWinner = await QuickThenFullAsync("mode", "gfx-threading-mode 2 (render thread)", start,
                    new[] { start with { ThreadingMode = 2, GfxJobs = 0 } }, ct) ?? modeWinner;
            }
            if (modeWinner != null)
            {
                best = modeWinner;
                if (_o.Mode == TuneMode.Full)
                {
                    _ui.Section("Job workers re-check", $"the threading mode changed to {best.ThreadingMode}, so {best.Workers} job workers are checked against " +
                                                        $"{Words(WorkerCandidates(best.Workers, 1))} again");
                    best = await TuneWorkersAsync(best, 1, "workers-recheck", ct);
                }
            }
        }
        Checkpoint(best, "mode");

        // gfx-jobs-sync, background-job-worker-count and job-system-wait-spin-time-ns used to get comparisons of their own
        // here (until 1.4). No other value of background workers or the spin wait was ever faster (82 checks on 9 PCs), and
        // late-update sync never in 25 checks on 14 PCs: all three are fine-tuning checks that only --extras all runs.

        // ---- fine-tuning (--extras all): job batching, graphics-jobs sync, DX11 flip model... ------------
        // 1.7: job batching and graphics-jobs sync joined the checks only --extras all runs. In the 22 tunes users sent in
        // (14 PCs) neither ever won (33 and 25 checks), and they took about 15 of a full tune's 90 minutes.
        if (!_o.Extras.IsNone && ExtraParameters.All.Any(_o.Extras.Includes))
        {
            best = await ExtrasPhaseAsync(best, ct);
            Checkpoint(best, "extras");
        }
        else if (!_o.Extras.IsNone)
        {
            NoteLeftOutExtras(_o.Extras);
            Save();
        }

        // ---- final check vs stock and vs the rule-based config ---------------------------------
        var result = await ConfirmAsync(best, ct);

        // ---- CPU affinity and high priority (informational: never change the result) -----------
        await AffinityCheckAsync(result.Final, ct);
        await PriorityCheckAsync(result.Final, ct);

        _s.Finished = true;
        _s.CurrentPhase = "done";
        Save();
        return result;
    }

    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The APIs a graphics API comparison measures, <paramref name="first"/> first: it is the baseline, so a tie keeps
    /// it (the full tune and the API test pass the API the game uses now).
    /// </summary>
    public static IReadOnlyList<GraphicsApi> ApiOrder(GraphicsApi first)
        => new[] { first }.Concat(new[] { GraphicsApi.Vulkan, GraphicsApi.DX12, GraphicsApi.DX11 }.Where(a => a != first)).ToList();

    /// <summary>The API the game uses now; not set means the game's default, DirectX 11.</summary>
    private GraphicsApi CurrentApi => _o.CurrentApi ?? GraphicsApi.DX11;

    /// <summary>A full tune on Vulkan or DirectX 12 measures threading mode 2 without graphics jobs on CPUs with up to this many cores.</summary>
    public const int RenderThreadMaxCores = 4;

    /// <summary>"6 = split graphics jobs", "2 = render thread with graphics jobs off".</summary>
    private static string ModeWords(TuneConfig c)
        => $"{c.ThreadingMode} = {ConfigText.ModeName(c.ThreadingMode)}" + (c.GfxJobs == 0 ? " with graphics jobs off" : "");

    /// <summary>The screen mode step's phase name in session files (its quick checks would end in "-screen").</summary>
    public const string ScreenPhase = "display";

    /// <summary>
    /// DirectX 11 in borderless full screen vs in exclusive full screen, which the game is set to: on the PCs that sent in
    /// tunes with it, exclusive made the game's main thread wait in every frame (see <see cref="ScreenModes"/>), about 10%
    /// of the frame rate, and made DirectX 11 lose to DirectX 12 and Vulkan. Measured first, so the steps after it tune (and
    /// compare) DirectX 11 in the mode it will be played in. Only with the player's yes (<see cref="TuneOptions.TryBorderless"/>);
    /// a tie keeps exclusive. A clear first round decides it (<see cref="Settled"/>), and the borderless runs come first and
    /// last, so that when borderless wins, the next step starts from the last of them.
    /// </summary>
    /// <returns><paramref name="yours"/>, or the same settings in borderless full screen when that was clearly faster.</returns>
    public async Task<TuneConfig> ScreenPhaseAsync(TuneConfig yours, CancellationToken ct)
    {
        _ui.Phase("Screen mode", $"{yours.Api.DisplayName()} in borderless full screen vs exclusive full screen, which your game is set to. The faster " +
                                 "one is tuned further; a tie keeps yours. One round is enough when the difference is clear.");
        _futureRunsEstimate = EstimateAfter(ScreenPhase, yours);
        var rec = await CompareAsync(ScreenPhase, "borderless vs exclusive full screen", yours, new[] { yours with { Borderless = true } }, ct,
            tolerateCandidateFailures: true, candidateAround: true, settleEarly: true);
        return rec.Winner ?? yours;
    }

    /// <summary>The game settings step's phase name in session files.</summary>
    public const string GameSettingsPhase = "game";

    /// <summary>
    /// The game settings the player agreed to change if that is faster (<see cref="GameTweaks"/>), each against the settings so
    /// far. Measured before everything in boot.config: they can be worth more than all of it, and what is best there is then
    /// found for the game as it will be played. The two save different work, so every one that is faster is kept. A clear
    /// first round decides one, from <see cref="SettledTweakPct"/> on, and one with less than <see cref="LeastTweakPct"/> in it
    /// is left: what the player sees is not changed for that.
    /// </summary>
    /// <returns><paramref name="best"/> with the ones that were clearly faster.</returns>
    public async Task<TuneConfig> GameSettingsPhaseAsync(TuneConfig best, CancellationToken ct)
    {
        var tweaks = GameTweaks.Each(_o.TryTweaks & ~best.Tweaks).ToList();
        _ui.Phase("Game settings", $"{Cap(string.Join(" and ", tweaks.Select(GameTweaks.Words)))} vs as you have {(tweaks.Count == 1 ? "it" : "them")}. " +
                                   (tweaks.Count == 1 ? "It stays" : "Each one stays") + " only if it is clearly faster; one round is enough when the difference is clear.");
        _futureRunsEstimate = EstimateAfter(GameSettingsPhase, best);
        var rec = await CompareAsync(GameSettingsPhase, "game settings", best, tweaks.Select(t => best with { Tweaks = best.Tweaks | t }).ToList(), ct,
            tolerateCandidateFailures: true, settleEarly: true, settleAtPct: SettledTweakPct, leastPct: LeastTweakPct,
            combine: winners => best with { Tweaks = winners.Aggregate(best.Tweaks, (t, w) => t | w.Config.Tweaks) });
        return rec.Winner ?? best;
    }

    /// <summary>
    /// Vulkan vs DX12 vs DX11 (full tune), or the API the game uses now vs DX11 (quick tune), each with its rule-based
    /// settings for this PC. DirectX 11 runs in the screen mode that won (<paramref name="start"/>); a game on DirectX 12 or
    /// Vulkan has not measured that, so with the player's yes it runs borderless there: what is compared is then the game as
    /// it is played now with the best DirectX 11 can do.
    /// </summary>
    private async Task<TuneConfig> ApiPhaseAsync(TuneConfig start, CancellationToken ct)
    {
        var apis = _o.Mode == TuneMode.Full ? ApiOrder(CurrentApi) : new[] { CurrentApi, GraphicsApi.DX11 };
        bool borderless = start.Api == GraphicsApi.DX11 ? start.Borderless : _o.TryBorderless;
        var configs = apis.Select(a => PriorRules.For(a, P, Keys).Config with { Borderless = borderless && a == GraphicsApi.DX11, Tweaks = start.Tweaks }).ToList();
        var baseline = configs[0];
        var cands = configs.Skip(1).ToList();
        _ui.Phase("Graphics API", $"{string.Join(" vs ", configs.Select(c => c.Api.DisplayName()))}, each with the settings that suit it on this PC " +
                                  $"({string.Join(", ", configs.Select(c => c.ShortName))}). The fastest is tuned further; a tie keeps {baseline.Api.DisplayName()}." +
                                  (borderless && start.Api != GraphicsApi.DX11
                                      ? " DirectX 11 runs in borderless full screen here: exclusive full screen, which your game is set to, holds it back." : "") +
                                  (_o.Mode == TuneMode.Full ? "" : " (The full tune also measures the third API.)"));
        _futureRunsEstimate = EstimateAfter("api", baseline);
        // The API the game uses now is the baseline (a tie keeps it). When the game cannot run it at all (on one PC every
        // Vulkan launch crashed inside two capture hooks), an API that runs takes its place, DirectX 11 first, so one API
        // that fails does not stop the tune; the comparison then decides among the ones that run.
        var unusable = await EnsureReadyAsync(baseline, cands, ct);
        if (unusable.TryGetValue(baseline.Api, out var baseWhy))
        {
            var running = configs.Where(c => !unusable.ContainsKey(c.Api)).ToList();
            if (running.Count == 0) throw new TuneAbortedException(NoApiRan(configs, unusable));
            var next = running.FirstOrDefault(c => c.Api == GraphicsApi.DX11) ?? running[0];
            string note = $"the tool {CouldNot(baseline.Api)} {baseline.Api.DisplayName()} on this PC ({baseWhy}), so the graphics API comparison " +
                          $"started from {next.Api.DisplayName()} instead";
            _ui.Warn(Cap(note) + ".");
            if (!_s.Notes.Contains(note)) _s.Notes.Add(note);
            Save();
            baseline = next;
            cands = running.Where(c => c.Hash != next.Hash).ToList();
            if (cands.Count == 0)
            {
                _ui.Outcome($"only {next.Api.DisplayName()} runs: it is tuned further");
                return next;
            }
        }
        var rec = await CompareAsync("api", "graphics API", baseline, cands, ct, tolerateCandidateFailures: true);
        return rec.Winner ?? baseline;
    }

    /// <summary>The reason a tune stops when the game could run none of the graphics APIs it tried, each with its own.</summary>
    private static string NoApiRan(IReadOnlyList<TuneConfig> configs, IReadOnlyDictionary<GraphicsApi, string> unusable)
        => "no graphics API could be run and measured: " +
           string.Join("; ", configs.Where(c => unusable.ContainsKey(c.Api)).Select(c => $"{c.Api.DisplayName()}: {unusable[c.Api]}"));

    /// <summary>Worker counts within <paramref name="radius"/> of <paramref name="start"/> that this CPU allows.</summary>
    private List<int> WorkerCandidates(int start, int radius)
    {
        int min = PriorRules.MinWorkers, max = PriorRules.MaxWorkers(P);
        return Enumerable.Range(start - radius, 2 * radius + 1).Where(w => w != start && w >= min && w <= max).ToList();
    }

    /// <summary>"3", "3 and 5", "2, 3, 5 and 6".</summary>
    private static string Words<T>(IEnumerable<T> items)
    {
        var l = items.Select(x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToList();
        return l.Count switch
        {
            0 => "nothing",
            1 => l[0],
            _ => string.Join(", ", l.Take(l.Count - 1)) + " and " + l[^1],
        };
    }

    /// <summary>
    /// job-worker-count: one more and one fewer get a full comparison, and one that wins is followed further in its
    /// direction. In a full tune (<paramref name="radius"/> 2), when neither wins, two more and two fewer get a quick
    /// round each and a full comparison only when one looks faster, but only on a side whose next count was not slower
    /// (<see cref="WorthGoingOn"/>): in the worker comparisons of the tunes users sent in, one PC's start was beaten (by one
    /// and by two more; its rule has changed since), so the outer steps rarely pay.
    /// </summary>
    private async Task<TuneConfig> TuneWorkersAsync(TuneConfig best, int radius, string phase, CancellationToken ct)
    {
        int min = PriorRules.MinWorkers;
        int max = PriorRules.MaxWorkers(P);
        int start = best.Workers;
        var near = WorkerCandidates(start, 1).Select(w => best with { Workers = w }).ToList();
        var far = radius >= 2
            ? WorkerCandidates(start, radius).Except(WorkerCandidates(start, 1)).Select(w => best with { Workers = w }).ToList()
            : new List<TuneConfig>();
        if (near.Count == 0 && far.Count == 0)
        {
            _ui.Note($"nothing to test: the worker count can only be {min}...{max} on this CPU");
            return best;
        }
        var notWinning = new HashSet<int>();
        TuneConfig? winner = null;
        if (near.Count > 0)
        {
            var rec = await CompareAsync(phase, $"job-worker-count around {start}", best, near, ct, tolerateCandidateFailures: true);
            notWinning.UnionWith(rec.Candidates.Where(c => c.Decision.Verdict != Verdict.Win).Select(c => c.Config.Workers));
            winner = rec.Winner;
            if (winner == null && far.Count > 0)
            {
                var skip = far.Where(f => rec.Candidates.FirstOrDefault(c => c.Config.Workers == start + Math.Sign(f.Workers - start)) is { } next && !WorthGoingOn(next)).ToList();
                if (skip.Count > 0)
                {
                    far = far.Except(skip).ToList();
                    _ui.Note($"{Words(skip.Select(c => c.Workers))} job workers: not measured, because {(skip.Count == 1 ? "the count between was" : "the counts between were")} slower already");
                }
            }
        }
        if (winner == null && far.Count > 0)
        {
            _futureRunsEstimate = EstimateAfter(phase, best) - 2 * _o.Rounds * 2;
            winner = await QuickThenFullAsync(phase, $"job-worker-count {Words(far.Select(c => c.Workers))}", best, far, ct);
            notWinning.UnionWith(far.Where(c => c.Hash != winner?.Hash).Select(c => c.Workers));
        }
        if (winner == null) return best;

        int dir = Math.Sign(winner.Workers - start);
        best = winner;
        while (true)
        {
            int next = best.Workers + dir;
            if (next < min || next > max || notWinning.Contains(next)) break;
            _futureRunsEstimate = EstimateAfter(phase, best);
            var step = await CompareAsync(phase, $"job-worker-count {best.Workers} -> {next}", best, new[] { best with { Workers = next } }, ct,
                tolerateCandidateFailures: true);
            if (step.Winner == null) break;
            best = step.Winner;
        }
        return best;
    }

    /// <summary>
    /// Whether the worker count behind <paramref name="next"/> (two from the start) is worth a quick round: only when the
    /// one next to the start was no slower on average, or smoother (1% lows 2% better or more), or could not be measured. In
    /// 36 cases users' tunes measured both. Where the nearer count was slower (20), the farther one was 1.2% slower on average,
    /// 0.2% faster at best, and never won; where it was not (16), the farther one won three times.
    /// </summary>
    private static bool WorthGoingOn(CandidateResult next)
        => next.FailReason != null || next.Rounds.Count == 0 || next.Decision.MeanAvgPct >= 0 || next.Decision.MeanLow1Pct >= 2.0;

    /// <summary>
    /// One quick round for each of <paramref name="cands"/> against <paramref name="best"/> (phase "<paramref name="phase"/>-screen"),
    /// then a full comparison (<paramref name="phase"/>) of the ones that look faster or smoother. Returns its winner, or null.
    /// </summary>
    private async Task<TuneConfig?> QuickThenFullAsync(string phase, string title, TuneConfig best, IReadOnlyList<TuneConfig> cands, CancellationToken ct)
    {
        _ui.Section("Quick round: " + title, (cands.Count == 1 ? "one round" : "one round each") +
                                             "; a full comparison only if it looks faster or smoother");
        var screen = await CompareAsync(phase + "-screen", title, best, cands, ct, decideWinner: false, rounds: 1, tolerateCandidateFailures: true);
        var promising = screen.Candidates
            .Where(c => c.FailReason == null && c.Rounds.FirstOrDefault() is { } r1 && IsPromising(r1))
            .Select(c => c.Config).ToList();
        if (promising.Count == 0) return null;
        var conf = await CompareAsync(phase, title, best, promising, ct, tolerateCandidateFailures: true);
        return conf.Winner;
    }

    private async Task<TuneResult> ConfirmAsync(TuneConfig best, CancellationToken ct)
    {
        // Northwood's stock config and your settings run in the screen mode and with the game settings the game has; a tuned
        // config in borderless full screen or with other game settings (they won their step) keeps those, and so does its
        // starting config.
        var stock = TuneConfig.Stock(best.Api);
        var priorForApi = PriorRules.For(best.Api, P, Keys).Config with { Borderless = best.Borderless, Tweaks = best.Tweaks };
        // What the game had before the tune decides whether anything changes: measured here when it is none of the configs
        // measured anyway (it then takes the rule-based config's place, which only served as a fallback).
        var had = WhatTheGameHad(best, stock, priorForApi, out var hadIs);
        var cands = new List<TuneConfig> { stock };
        if (had != null) cands.Add(had);
        else if (priorForApi.Hash != best.Hash) cands.Add(priorForApi);
        string Named(TuneConfig c) => c.IsStock ? "Northwood's stock config"
            : c.IsCurrent ? $"your settings before the tune (your boot.config as it was, on {c.Api.DisplayName()})"
            : "the rule-based starting config (" + c.ShortName + ")";
        int asYouHadIt = cands.Count(c => c.Borderless != best.Borderless || c.Tweaks != best.Tweaks);
        string inYourMode = asYouHadIt == 0 ? "" : $", {(asYouHadIt == 1 ? "" : "both ")}{ConfigText.AsYouHadIt(best)}";
        _ui.Phase("Final check", $"The tuned config ({best.ShortName}) vs {string.Join(" and ", cands.Select(Named))}{inYourMode}, on fresh runs. " +
                                 (had != null || hadIs == HadIs.Prior
                                     ? "Your settings are only replaced by something clearly faster than them."
                                     : "If it doesn't clearly beat stock, the safer config is kept."));
        _futureRunsEstimate = AffinityRunsEstimate() + PriorityRunsEstimate();
        var rec = await CompareAsync("confirm", "tuned config vs " + string.Join(" and ", cands.Select(c => c.IsStock ? "Northwood's stock config"
                : c.IsCurrent ? "your settings before the tune" : "the rule-based starting config")),
            best, cands, ct, decideWinner: false, invertDecision: true, mayFail: c => c.IsCurrent);

        var stockRes = rec.Candidates.First(c => c.Config.Hash == stock.Hash);
        var finalOverStock = stockRes.Decision;
        double vsStock = finalOverStock.MeanAvgPct;
        double vsPrior = 0;
        var priorRes = rec.Candidates.FirstOrDefault(c => c.Config.Hash == priorForApi.Hash);
        if (priorRes != null) vsPrior = InvertMean(priorRes.Rounds);
        // The tuned config vs what the game had: measured as itself, or as the rule-based config it is the same as.
        var hadRes = had != null ? rec.Candidates.First(c => c.Config.Hash == had.Hash) : hadIs == HadIs.Prior ? priorRes : null;
        if (hadRes?.FailReason != null)
        {
            string note = $"your settings before the tune could not be measured in the final check ({hadRes.FailReason}), so the result is " +
                          "decided against stock alone";
            _ui.Warn(Cap(note) + ".");
            if (!_s.Notes.Contains(note)) _s.Notes.Add(note);
            hadRes = null;
        }

        // A small gain over your settings that these rounds alone leave open can be certain with the rounds the search measured.
        if (hadRes != null) WithEarlierRounds(rec, best, hadRes);

        TuneConfig final;
        string reason;
        bool kept = false, stockOverYours = false;
        string vsStockText = "vs Northwood's stock config, " + ConfigText.Explain(rec, stockRes);
        bool stockClearlyFaster = finalOverStock.Verdict == Verdict.Loss;
        if (hadRes != null)
        {
            // Your boot.config had settings of its own (an earlier tune, a guide, another API): they stay unless the tuned
            // config is clearly faster than them. Stock clearly faster than a tuned config that is clearly faster than
            // them is faster than them by more than either: then stock.
            string vsHadText = "vs your settings before the tune, " + ConfigText.Explain(rec, hadRes);
            if (hadRes.Decision.Verdict == Verdict.Win && stockClearlyFaster)
            {
                final = stock;
                stockOverYours = true;
                reason = $"{vsHadText}; {vsStockText}: Northwood's stock config was clearly faster than both, so it replaces your settings";
            }
            else if (hadRes.Decision.Verdict == Verdict.Win)
            {
                final = best;
                reason = $"{vsHadText}; {vsStockText}";
            }
            else
            {
                final = TuneConfig.Current(HadApi);
                kept = true;
                reason = $"{vsHadText}: not a clear win, so your settings stay as they were ({vsStockText})";
            }
        }
        else if (hadIs == HadIs.Tuned && stockClearlyFaster)
        {
            // Your boot.config had the tuned config's settings, and stock was clearly faster than them.
            final = stock;
            stockOverYours = true;
            reason = $"{vsStockText}: your boot.config had these settings, and Northwood's stock config was clearly faster than them, so it " +
                     "replaces them";
        }
        else if (hadIs == HadIs.Tuned)
        {
            // Your boot.config already had the tuned config's settings: nothing changes.
            final = best;
            reason = vsStockText + "; your boot.config already had these settings";
        }
        else if (finalOverStock.Verdict == Verdict.Win)
        {
            final = best;
            reason = vsStockText;
        }
        else
        {
            double priorOverStock = priorForApi.Hash == best.Hash
                ? vsStock
                : ((1 + vsStock / 100.0) / (1 + vsPrior / 100.0) - 1) * 100.0;
            if (priorOverStock >= 0)
            {
                final = priorForApi;
                reason = $"{vsStockText}: not a clear win, so the rule-based starting config ({priorForApi.ShortName}) is kept " +
                         $"(it measured {DecisionRule.Fmt(priorOverStock)} vs stock; a tie keeps it)";
            }
            else
            {
                final = stock;
                reason = $"{vsStockText}: not a clear win, and the rule-based starting config measured {DecisionRule.Fmt(priorOverStock)} " +
                         "vs stock, so Northwood's stock config is kept";
            }
        }

        rec.Winner = final;
        rec.Summary = kept
            ? $"your settings stay: the tuned config measured {DecisionRule.Fmt(InvertMean(hadRes!.Rounds))} vs them, not a clear win"
            : stockOverYours
                ? $"Northwood's stock config replaces your settings: the tuned config measured {DecisionRule.Fmt(vsStock)} vs stock, a clear loss" +
                  (hadRes != null ? $", and {DecisionRule.Fmt(InvertMean(hadRes.Rounds))} vs your settings" : ", and your settings were the same")
            : final.Hash == best.Hash
                ? $"the tuned config stays: {DecisionRule.Fmt(vsStock)} avg vs stock" +
                  (hadRes != null ? $", {DecisionRule.Fmt(InvertMean(hadRes.Rounds))} vs your settings before the tune"
                   : priorRes != null ? $", {DecisionRule.Fmt(vsPrior)} vs the rule-based config" : "")
                : final.IsStock
                    ? "stock measured better than the rule-based config: Northwood's stock config is kept"
                    : $"the tuned config did not clearly beat stock: the rule-based starting config ({final.ShortName}) is kept";
        _ui.Outcome(rec.Summary);
        _s.Final = final;
        _s.FinalReason = reason;
        _s.KeptCurrent = kept;
        _s.StockReplacesYours = stockOverYours;
        _s.FinalVsStockPct = final.Hash == best.Hash ? vsStock : null;
        _s.FinalVsStockLow1Pct = final.Hash == best.Hash ? finalOverStock.MeanLow1Pct : null;
        // Only when it was measured: a tuned config that is the rule-based one has nothing to compare with.
        _s.FinalVsPriorPct = final.Hash == best.Hash && priorRes != null ? vsPrior : null;
        // The tuned config's figures: of the result too, unless stock replaces it (its reason has both comparisons).
        _s.FinalVsCurrentPct = hadRes != null && !stockOverYours ? InvertMean(hadRes.Rounds) : null;
        _s.FinalVsCurrentLow1Pct = hadRes != null && !stockOverYours ? hadRes.Decision.MeanLow1Pct : null;
        Save();
        return new TuneResult(final, reason, _s.FinalVsStockPct, _s.FinalVsPriorPct, kept);
    }

    /// <summary>Fresh rounds that point the same way: the average FPS and the 1% lows, each in units of its margin, add up to this at least.</summary>
    private const double FreshAgrees = 1.0;

    /// <summary>
    /// The final check found no clear difference between the tuned config and your settings (<paramref name="had"/>), but the
    /// search has often measured the same two against each other already, which is why the tuned config is the tuned one: 4
    /// job workers against your 6, say, over five rounds. Its fresh rounds must point the same way by themselves (the
    /// search picked what looked best, so its rounds alone prove less than they seem to); then all of them together decide by
    /// the same rule. Without this a small gain the search had found for certain was dropped in every other tune: a second
    /// proof from two to six rounds alone often fails for a gain of 1% (simulated on an i7-14700K's figures).
    /// </summary>
    private void WithEarlierRounds(ComparisonRecord confirm, TuneConfig best, CandidateResult had)
    {
        if (had.Decision.Verdict != Verdict.Tie || !_o.Decision.ConfirmMarginalWins || _o.Decision.CertainRounds == int.MaxValue) return;
        if (had.MarginAvgPct is not > 0 || had.MarginLow1Pct is not > 0) return;
        double avg = had.Decision.MeanAvgPct, low = had.Decision.MeanLow1Pct;   // inverted: the tuned config against your settings
        if (!(avg > 0) || !(low >= 0) || avg / had.MarginAvgPct.Value + low / had.MarginLow1Pct.Value < FreshAgrees) return;

        var noise = CurrentNoise(null);
        var all = new List<RoundDelta>();
        double varAvg = 0, varLow = 0;
        void Add(ComparisonRecord rec, TuneConfig baseline, TuneConfig cand, bool invert)
        {
            var (rounds, points) = Deltas(rec, baseline, cand);
            if (rounds.Count == 0) return;
            all.AddRange(invert ? rounds.Select(Invert) : rounds);
            varAvg += Math.Pow(rounds.Count * SessionNoise.Margin95(rounds, points, noise.AvgPct), 2);
            varLow += Math.Pow(rounds.Count * SessionNoise.Margin95(rounds, points, noise.Low1Pct), 2);
        }
        foreach (var rec in _s.Comparisons.Where(r => !ReferenceEquals(r, confirm) && !r.CandidateAround))
            foreach (var c in rec.Candidates.Where(c => c.FailReason == null))
            {
                if (rec.Baseline.Hash == best.Hash && SameAsTheGameHad(c.Config)) Add(rec, rec.Baseline, c.Config, invert: true);
                else if (c.Config.Hash == best.Hash && SameAsTheGameHad(rec.Baseline)) Add(rec, rec.Baseline, c.Config, invert: false);
            }
        int earlier = all.Count;
        if (earlier == 0) return;
        Add(confirm, best, had.Config, invert: true);
        double marginAvg = Math.Sqrt(varAvg) / all.Count, marginLow = Math.Sqrt(varLow) / all.Count;
        if (!double.IsFinite(marginAvg) || !double.IsFinite(marginLow)) return;
        var d = DecisionRule.Decide(all, _o.Decision with
        {
            NoiseAvgPct = noise.AvgPct, NoiseLow1Pct = noise.Low1Pct, QuietAvgPct = noise.Samples >= MinQuietSamples ? noise.AvgPct : null,
            EscalateNearMisses = false, MarginAvgPct = marginAvg, MarginLow1Pct = marginLow,
        });
        if (d.Verdict != Verdict.Win) return;
        had.WithEarlier = new PooledRounds(all.Count, earlier, d.MeanAvgPct, Math.Round(marginAvg, 2), d.MeanLow1Pct, Math.Round(marginLow, 2));
        had.Decision = had.Decision with { Verdict = Verdict.Win, Reason = $"{DecisionRule.CertainReason} with the {earlier} rounds measured before: {d.Reason}" };
        Save();
    }

    /// <summary>What the game had before the tune is the same as one of the configs the final check measures anyway.</summary>
    private enum HadIs { Unknown, Other, Stock, Prior, Tuned }

    /// <summary>
    /// What the game had before the tune: your boot.config as it was, on the API the game used, as a config to measure
    /// (<see cref="TuneConfig.Current(GraphicsApi)"/>). Null when it is not known, when its API could not run in this
    /// session, or when it is the same as stock, the rule-based config or the tuned config (<paramref name="hadIs"/>
    /// says which): those are measured or decided anyway.
    /// </summary>
    private TuneConfig? WhatTheGameHad(TuneConfig best, TuneConfig stock, TuneConfig prior, out HadIs hadIs)
    {
        hadIs = HadIs.Unknown;
        if (_o.CurrentValues == null) return null;
        if (SameAsTheGameHad(best)) { hadIs = HadIs.Tuned; return null; }
        if (SameAsTheGameHad(stock)) { hadIs = HadIs.Stock; return null; }
        if (SameAsTheGameHad(prior)) { hadIs = HadIs.Prior; return null; }
        if (_unusable.TryGetValue(HadApi, out var why))
        {
            string note = $"your settings before the tune were not measured in the final check: the game could not run {HadApi.DisplayName()} " +
                          $"in this session ({why})";
            if (!_s.Notes.Contains(note)) _s.Notes.Add(note);
            return null;
        }
        hadIs = HadIs.Other;
        return TuneConfig.Current(HadApi);
    }

    /// <summary>
    /// The graphics API of "what the game had" (<see cref="WhatTheGameHad"/>): the one the game used, or the one chosen for
    /// this tune (a choice the tune was told to make, not one it measured).
    /// </summary>
    private GraphicsApi HadApi => _o.Api switch
    {
        ApiChoice.Vulkan => GraphicsApi.Vulkan,
        ApiChoice.DX11 => GraphicsApi.DX11,
        ApiChoice.DX12 => GraphicsApi.DX12,
        _ => CurrentApi,
    };

    /// <summary>
    /// True when <paramref name="c"/> makes the game run the way it did before the tune: the same graphics API and screen
    /// mode, and the same value of every key the tool manages (a key's absence and its engine default count as the same).
    /// </summary>
    private bool SameAsTheGameHad(TuneConfig c)
    {
        if (_o.CurrentValues == null || c.Api != HadApi || c.AffinityMask != 0 || c.HighPriority || c.Borderless || c.Tweaks != GameTweak.None) return false;
        if (c.IsCurrent) return c.Extras.Length == 0;
        foreach (var key in ManagedKeys.All.Concat(ExtraParameters.OwnedKeys).Distinct())
        {
            if (Keys != null && !Keys.Contains(key) && ManagedKeys.All.Contains(key)) continue;   // not in this build: never written
            if (EngineValue(key, Effective(c, key)) != EngineValue(key, _o.CurrentValues.GetValueOrDefault(key))) return false;
        }
        return true;
    }

    /// <summary>The value <paramref name="key"/> gets in the game's file when <paramref name="c"/> runs (null = absent).</summary>
    private string? Effective(TuneConfig c, string key)
    {
        foreach (var x in c.ExtraSettings)
            if (string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase)) return x.Value;
        foreach (var (k, v) in c.CoreValues())
            if (k == key) return v;
        // Not written by this config: the file's own value (an earlier tune's leftovers put back, as a run does).
        return _o.BaseExtraValues?.GetValueOrDefault(key) ?? _o.CurrentValues?.GetValueOrDefault(key);
    }

    /// <summary>A key's value as the engine reads it: booleans as 1/0, and the engine's default written out the same as the key left out.</summary>
    private static string? EngineValue(string key, string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) value = null;
        bool isBool = key == ManagedKeys.GfxEnableGfxJobs || key == ManagedKeys.JobBatching ||
                      ExtraParameters.All.Any(p => p.IsBool && p.Keys.Contains(key)) || ExtraKeys.D3D11Present.Contains(key);
        if (isBool && value != null && ExtraParameters.ParseBool(value) is bool b) value = b ? "1" : "0";
        string? engineDefault = key switch
        {
            ManagedKeys.GfxEnableGfxJobs => "0",
            ManagedKeys.JobBatching => "1",
            ManagedKeys.JobSystemWaitSpinTimeNs => "500000",
            _ when ExtraKeys.D3D11Present.Contains(key) => "0",
            _ => null,
        };
        return value == engineDefault ? null : value;
    }

    // ---- CPU affinity ------------------------------------------------------------------------------------

    /// <summary>The CPUs the affinity check measures in this tune, or null (<paramref name="skip"/> says why).</summary>
    private AffinityOption? AffinityPlan(out string skip)
    {
        if (_o.AffinityCheck == AffinityCheck.Off)
        {
            skip = "turned off with --no-affinity-check";
            return null;
        }
        // Another program (such as Process Lasso) already limits the game's CPUs in this session's runs: the check would
        // compare its limit with this one, not with Windows' own scheduling.
        if (_s.Runs.LastOrDefault(r => r.Counted && r.Valid) is { CpuLimit: string limit })
        {
            skip = $"the game could use only CPUs {limit} in this tune's runs (another program, such as Process Lasso, limits it, or " +
                   "SCPSL Auto-Tune itself was started on those CPUs), so there is no run on every CPU to compare with";
            return null;
        }
        return CpuAffinity.Plan(P.Cpu, closer: _o.AffinityCheck == AffinityCheck.On, out skip);
    }

    /// <summary>
    /// Rough number of runs the affinity check will need: a quick check, and a full comparison after about half of them
    /// (half of the quick checks of a setting without an effect look promising at 1% noise).
    /// </summary>
    private int AffinityRunsEstimate()
        => AffinityPlan(out _) == null ? 0 : LaunchCheckRunsEstimate;

    /// <summary>Rough number of runs the high priority check will need (as <see cref="AffinityRunsEstimate"/>).</summary>
    private int PriorityRunsEstimate() => _o.PriorityCheck ? LaunchCheckRunsEstimate : 0;

    private int LaunchCheckRunsEstimate => (int)Math.Ceiling(3 + 0.5 * (2 * _o.Rounds + 1));

    /// <summary>Runs a full comparison after a promising quick check needs, half of the time (see <see cref="AffinityRunsEstimate"/>).</summary>
    private int FullAfterScreenEstimate => (int)Math.Ceiling(0.5 * (2 * _o.Rounds + 1));

    /// <summary>
    /// After the final check: the result on every CPU, as Windows schedules it, vs the game kept on the CPUs of
    /// <see cref="CpuAffinity.Plan"/>: a one-round quick check and, if that looks faster or smoother, a full comparison.
    /// Informational: boot.config cannot set the CPUs, so this never changes the result; when the game is faster on
    /// them, the result shows the Steam launch option that does it. A failure here never stops the tune.
    /// </summary>
    private async Task AffinityCheckAsync(TuneConfig final, CancellationToken ct)
    {
        var plan = AffinityPlan(out string skip);
        if (plan == null)
        {
            _s.Affinity = new AffinityResult { Outcome = AffinityOutcome.Skipped, Note = skip };
            _ui.Phase("CPU affinity", "skipped: " + skip);
            Save();
            return;
        }
        var cand = final with { AffinityMask = plan.Mask };
        var res = new AffinityResult
        {
            Kind = plan.Kind,
            Title = plan.Title,
            Why = plan.Why,
            Cpus = plan.Cpus,
            Mask = plan.Hex,
            LaunchOption = plan.LaunchOption,
            BaselineHash = final.Hash,
            ConfigHash = cand.Hash,
            Outcome = AffinityOutcome.Pending,
        };
        _s.Affinity = res;
        Save();
        _ui.Phase("CPU affinity", $"The result on every CPU vs the game kept on {plan.Title} ({CpuAffinity.Words(plan.Mask)}): {plan.Why}. " +
                                  "One quick round; a full comparison only if it looks faster or smoother. It changes nothing by itself: if it is " +
                                  "faster, the result says how to keep the game on these CPUs when you play.");
        var ids = new List<string>();
        string title = $"the result on every CPU vs on {plan.Title} ({CpuAffinity.Words(plan.Mask)})";
        try
        {
            await ScreenThenCompareAsync("affinity-screen", "affinity", title, final, cand, res, ids, "on these CPUs", PriorityRunsEstimate(),
                () => $"the game kept on {plan.Title} ({CpuAffinity.Words(plan.Mask)}): {res.Note}",
                () => $"the game stays on every CPU: {res.Note}", ct);
        }
        catch (TuneAbortedException ex)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.FailReason = ex.Message;
            res.Note = "not measured: " + ex.Message;
            _ui.Warn($"The CPU affinity check stopped ({ex.Message}). It never changes the result, so the tune is complete without it.");
        }

        // Runs on "every CPU" that another program had limited compare two limits, not Windows' own scheduling.
        var limited = _s.Runs.FirstOrDefault(r => ids.Contains(r.ComparisonId) && r.ConfigHash == final.Hash && r.CpuLimit != null);
        if (limited != null && res.Outcome != AffinityOutcome.NotMeasured)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.Note = $"not measured: the game could use only CPUs {limited.CpuLimit} in the runs that should have used every CPU " +
                       "(another program, such as Process Lasso, limits it, or SCPSL Auto-Tune itself was started on those CPUs)";
        }

        _ui.Outcome(res.Outcome switch
        {
            AffinityOutcome.Faster => $"the game kept on {plan.Title} ({CpuAffinity.Words(plan.Mask)}): {res.Note}. The boot.config result stays as " +
                                      "it is; how to keep the game on these CPUs when you play is shown with the result",
            AffinityOutcome.Failed or AffinityOutcome.NotMeasured => res.Note,
            _ => $"the game stays on every CPU: {res.Note}",
        });
        Save();
    }

    /// <summary>
    /// After the CPU affinity check: the result at Windows' default priorities vs at high priority
    /// (<see cref="GamePriority"/>: CPU, GPU and I/O priority High, priority boost on), on every CPU: a one-round quick
    /// check and, if that looks faster or smoother, a full comparison. Informational, like the CPU affinity check: the
    /// result offers Game priority (a background task that sets it when you play). A failure here never stops the tune.
    /// </summary>
    private async Task PriorityCheckAsync(TuneConfig final, CancellationToken ct)
    {
        if (!_o.PriorityCheck)
        {
            const string why = "turned off with --no-priority-check";
            _s.Priority = new AffinityResult { Kind = GamePriority.KindPriority, Title = GamePriority.Title, Outcome = AffinityOutcome.Skipped, Note = why };
            _ui.Phase("High priority", "skipped: " + why);
            Save();
            return;
        }
        var cand = final with { HighPriority = true };
        var res = NewPriorityResult(final, cand);
        _s.Priority = res;
        // Another program set the game's priority in the session's runs (left to it, see RunRecord.PriorityLeft): there
        // is no run at Windows' defaults to compare high priority with.
        if (_s.Runs.LastOrDefault(r => r.Counted && r.PriorityLeft != null) is { } left)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.Note = $"not measured: another program kept setting the game's priority ({left.PriorityLeft}), so the runs measured the game " +
                       "the way it sets it; close that program and run the CPU affinity & priority test (menu 5) to measure high priority";
            _ui.Phase("High priority", "skipped: " + res.Note[14..]);
            Save();
            return;
        }
        Save();
        _ui.Phase("High priority", $"The result at normal vs at high priority ({GamePriority.Words}). One quick round; a full comparison " +
                                   "only if it looks faster or smoother. It changes nothing by itself: Game priority (menu 8) sets it when you play.");
        var ids = new List<string>();
        string title = "the result at normal vs at high priority";
        try
        {
            await ScreenThenCompareAsync("priority-screen", "priority", title, final, cand, res, ids, "at high priority", 0,
                () => $"the game at high priority: {res.Note}",
                () => $"no clear gain at high priority: {res.Note}", ct);
        }
        catch (TuneAbortedException ex)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.FailReason = ex.Message;
            res.Note = "not measured: " + ex.Message;
            _ui.Warn($"The high priority check stopped ({ex.Message}). It never changes the result, so the tune is complete without it.");
        }
        PriorityNotMeasuredIfOthers(res, ids, final);
        _ui.Outcome(res.Outcome switch
        {
            AffinityOutcome.Faster => $"the game at high priority: {res.Note}. The boot.config result stays as it is; Game priority (offered with the " +
                                      "result, menu 8) sets high priority when you play",
            AffinityOutcome.Failed or AffinityOutcome.NotMeasured => res.Note,
            _ => $"no clear gain at high priority: {res.Note}",
        });
        Save();
    }

    private static AffinityResult NewPriorityResult(TuneConfig baseline, TuneConfig cand) => new()
    {
        Kind = GamePriority.KindPriority,
        Title = GamePriority.Title,
        Why = GamePriority.Why,
        BaselineHash = baseline.Hash,
        ConfigHash = cand.Hash,
        Outcome = AffinityOutcome.Pending,
    };

    /// <summary>
    /// Runs whose priorities another program kept changing (Process Lasso, Game priority's task, Windows' Image File
    /// Execution Options in older versions, which did not set it back during the run) compare a mix, not Windows'
    /// defaults with high priority: the result is not measured then. A change the run set back within a second is noted.
    /// </summary>
    private void PriorityNotMeasuredIfOthers(AffinityResult res, List<string> ids, TuneConfig baseline)
    {
        var runs = _s.Runs.Where(r => ids.Contains(r.ComparisonId) && r.Counted && r.PriorityOther != null).ToList();
        var contested = runs.FirstOrDefault(r => r.PriorityContested);
        string By(RunRecord r) => r.PriorityBy != null ? $" (set by {r.PriorityBy})" : " (another program, such as Process Lasso, or Game priority's task sets it)";
        // Runs that left the priority to another program (it kept setting it) measured that program's priority, not Windows' defaults.
        if (_s.Runs.FirstOrDefault(r => ids.Contains(r.ComparisonId) && r.Counted && r.PriorityLeft != null) is { } left &&
            res.Outcome != AffinityOutcome.NotMeasured)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.Note = $"not measured: another program kept setting the game's priority ({left.PriorityLeft}){(left.PriorityBy != null ? $" (set by {left.PriorityBy})" : "")}, " +
                       "so the runs at normal priority measured its priority instead of Windows' defaults";
            return;
        }
        if (contested != null && res.Outcome != AffinityOutcome.NotMeasured)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.Note = contested.ConfigHash == baseline.Hash
                ? $"not measured: in the runs that should have run at Windows' default priorities the game had {contested.PriorityOther}{By(contested)}"
                : $"not measured: in the runs at high priority the game had {contested.PriorityOther}{By(contested)}";
            if (contested.PriorityResets is int n) res.Note += $"; it was set back {n} times in one run";
            return;
        }
        if (runs.Count > 0 && res.Outcome != AffinityOutcome.NotMeasured)
            res.Note = (res.Note ?? "") + $" (in {runs.Count} run{(runs.Count == 1 ? "" : "s")} the game briefly had {runs[0].PriorityOther}{By(runs[0])}; each run set its own " +
                        "priority back within a second)";
        // Parts of high priority Windows did not keep (the GPU priority on some drivers): the result is about the rest.
        var partial = _s.Runs.Where(r => ids.Contains(r.ComparisonId) && r.ConfigHash == res.ConfigHash && r.Counted && r.PriorityPartial != null)
                             .Select(r => r.PriorityPartial!).Distinct().ToList();
        if (partial.Count > 0 && res.Outcome is not (AffinityOutcome.NotMeasured or AffinityOutcome.Failed))
            res.Note += $" (Windows did not keep all of high priority: {string.Join("; ", partial)}; this measured the rest)";
    }

    /// <summary>
    /// A one-round quick check of <paramref name="cand"/> against <paramref name="final"/> and, when that looks faster or
    /// smoother, a full comparison: fills <paramref name="res"/> and adds the comparisons' ids to <paramref name="ids"/>
    /// (a comparison that stops throws <see cref="TuneAbortedException"/> to the caller). <paramref name="after"/> is
    /// the runs the checks after this one will need (for the time left).
    /// </summary>
    private async Task ScreenThenCompareAsync(string screenPhase, string phase, string title, TuneConfig final, TuneConfig cand,
        AffinityResult res, List<string> ids, string where, int after, Func<string> fasterSummary, Func<string> keptSummary, CancellationToken ct)
    {
        _futureRunsEstimate = FullAfterScreenEstimate + after;
        var screen = await CompareAsync(screenPhase, title, final, new[] { cand }, ct,
            decideWinner: false, rounds: 1, tolerateCandidateFailures: true);
        ids.Add(screen.Id);
        var sc = screen.Candidates[0];
        var r1 = sc.Rounds.FirstOrDefault();
        if (r1 != null)
        {
            res.ScreenAvgPct = r1.DAvgPct;
            res.ScreenLow1Pct = r1.DLow1Pct;
        }
        if (sc.FailReason != null)
        {
            LaunchCheckFailed(res, sc, where);
            return;
        }
        if (r1 == null)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.Note = "not measured: the quick check has no valid round";
            return;
        }
        if (!IsPromising(r1))
        {
            bool slower = sc.SlowerInQuickRound;
            res.Outcome = slower ? AffinityOutcome.Slower : AffinityOutcome.NoGain;
            res.Note = slower ? "slower in the quick check" : "no gain in the quick check";
            return;
        }
        _futureRunsEstimate = after;
        var conf = await CompareAsync(phase, title, final, new[] { cand }, ct, decideWinner: false,
            tolerateCandidateFailures: true);
        ids.Add(conf.Id);
        var cc = conf.Candidates[0];
        if (cc.FailReason != null)
        {
            LaunchCheckFailed(res, cc, where);
        }
        else
        {
            res.Rounds = cc.Rounds.Count;
            res.ConfirmAvgPct = cc.Decision.MeanAvgPct;
            res.ConfirmLow1Pct = cc.Decision.MeanLow1Pct;
            res.ConfirmLow01Pct = cc.Decision.MeanLow01Pct;
            res.ConfirmMarginAvgPct = cc.MarginAvgPct;
            res.Outcome = cc.Decision.Verdict switch
            {
                Verdict.Win => AffinityOutcome.Faster,
                Verdict.Loss => AffinityOutcome.Slower,
                _ => AffinityOutcome.NotConfirmed,
            };
            res.Note = ConfigText.Explain(conf, cc);
        }
        conf.Summary = res.Outcome == AffinityOutcome.Faster ? fasterSummary() : keptSummary();
    }

    /// <summary>
    /// What a smaller set of CPUs (<see cref="CpuAffinity.KindCompact"/>) adds beyond its job workers: its rounds against
    /// those of the same workers on every CPU, round by round over the comparisons given, decided by the usual rule
    /// (with the noise of a difference of two runs); null when they were not measured side by side.
    /// </summary>
    private DecisionResult? CompactShare(AffinityResult res, params ComparisonRecord[] recs)
    {
        var control = _s.AffinityResults.FirstOrDefault(r => r.Kind == CpuAffinity.KindWorkers && r.Workers == res.Workers);
        if (control == null) return null;
        static double Ratio(double a, double b) => ((1 + a / 100.0) / (1 + b / 100.0) - 1) * 100.0;
        var deltas = new List<RoundDelta>();
        foreach (var rec in recs)
        {
            var c = rec.Candidates.FirstOrDefault(x => x.Config.Hash == res.ConfigHash);
            var w = rec.Candidates.FirstOrDefault(x => x.Config.Hash == control.ConfigHash);
            if (c == null || w == null || c.FailReason != null || w.FailReason != null) continue;
            for (int i = 0; i < Math.Min(c.Rounds.Count, w.Rounds.Count); i++)
                deltas.Add(new RoundDelta
                {
                    RunIndex = c.Rounds[i].RunIndex,
                    DAvgPct = Ratio(c.Rounds[i].DAvgPct, w.Rounds[i].DAvgPct),
                    DLow1Pct = Ratio(c.Rounds[i].DLow1Pct, w.Rounds[i].DLow1Pct),
                    DLow01Pct = Ratio(c.Rounds[i].DLow01Pct, w.Rounds[i].DLow01Pct),
                });
        }
        if (deltas.Count < 2) return null;
        // Two candidate runs instead of one candidate and two baselines: about 15% more noise per round. The threshold does
        // not fall with the rounds here (that is for near misses getting one more look): 6 rounds of a share that is
        // really nothing pass it about once in 500 tests.
        double noise = Math.Max(_s.NoiseAvgPct ?? 1.0, 1.0) * 1.15, noiseLow = Math.Max(_s.NoiseLow1Pct ?? 2.55, 2.55) * 1.15;
        return DecisionRule.Decide(deltas, _o.Decision with
        {
            NoiseAvgPct = noise, NoiseLow1Pct = noiseLow, QuietAvgPct = null, EscalateNearMisses = false, MaxRounds = deltas.Count, RoundsExponent = 0,
        });
    }

    /// <summary>
    /// <paramref name="config"/> with <paramref name="workers"/> job workers (null: as it is). A config that stands for the
    /// user's file as it is (<see cref="TuneConfig.IsCurrent"/>) writes no core keys, so the count goes in as a setting of
    /// its own there.
    /// </summary>
    public static TuneConfig WithWorkers(TuneConfig config, int? workers)
    {
        if (workers is not int w || (!config.IsCurrent && config.Workers == w)) return config;
        return config.IsCurrent
            ? config.WithSettings(new KeySetting(ManagedKeys.JobWorkerCount, w.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : config with { Workers = w };
    }

    /// <summary>
    /// The CPU affinity test (scpsl-auto-tune affinity): <paramref name="config"/> on every CPU, as Windows schedules it, vs
    /// the game kept on each set of <paramref name="options"/>, in one interleaved comparison (each set followed by a
    /// run on every CPU, every round). A set that is clearly faster is compared once more on fresh runs, and counts only
    /// if it wins that too: with several sets, one of them would otherwise win by chance about one test in ten.
    /// Fills <see cref="TuneState.AffinityResults"/> and marks the fastest confirmed set
    /// (<see cref="AffinityResult.Best"/>); it changes nothing on the PC.
    /// </summary>
    /// <param name="runsAfter">Runs the test needs after this part (its high priority comparison), for the time left.</param>
    /// <param name="currentWorkers">job-worker-count of the user's file (for <paramref name="config"/> "as it is now"), or null.</param>
    public async Task<ComparisonRecord> AffinityTestAsync(TuneConfig config, IReadOnlyList<AffinityOption> options, CancellationToken ct,
        int runsAfter = 0, int? currentWorkers = null)
    {
        // A set of only a few cores runs with fewer job workers; the same workers on every CPU tell their share from the
        // CPUs' (measured alongside, never recommended as a set of CPUs). Not when your settings have that count already:
        // then every CPU is that comparison.
        int? baseWorkers = config.IsCurrent ? currentWorkers : config.Workers;
        options = options.Concat(options.Where(o => o.Kind == CpuAffinity.KindCompact && o.Workers != null && o.Workers != baseWorkers)
                                        .Select(o => o.Workers!.Value).Distinct()
                                        .Select(w => new AffinityOption(CpuAffinity.KindWorkers, "every CPU", 0,
                                            $"the {w} job workers of the smaller sets, on every CPU: what they do without the CPUs") { Workers = w }))
                         .ToList();
        var cands = options.Select(o => WithWorkers(config, o.Workers) with { AffinityMask = o.Mask }).ToList();
        _s.AffinityResults = options.Select((o, i) => new AffinityResult
        {
            Kind = o.Kind,
            Title = o.Workers is int w ? $"{o.Title} with {w} job workers" : o.Title,
            Why = o.Why,
            Cpus = o.Mask == 0 ? "every CPU" : o.Cpus,
            Mask = o.Mask == 0 ? "" : o.Hex,
            LaunchOption = o.Mask == 0 ? "" : o.LaunchOption,
            Workers = o.Workers,
            BaselineHash = config.Hash,
            ConfigHash = cands[i].Hash,
            Outcome = AffinityOutcome.Pending,
        }).ToList();
        Save();

        // With several sets, a quick round first: only the sets that look faster or smoother get the full comparison.
        var full = cands;
        ComparisonRecord? screen = null;
        var decided = new HashSet<string>();
        if (cands.Count > 1)
        {
            _futureRunsEstimate = runsAfter + (2 * _o.Rounds + 1) * 2;
            screen = await CompareAsync("affinity-test-screen", $"every CPU vs {cands.Count} sets of CPUs, one quick round", config, cands, ct,
                decideWinner: false, rounds: 1, tolerateCandidateFailures: true);
            foreach (var res in _s.AffinityResults)
            {
                var c = screen.Candidates.FirstOrDefault(x => x.Config.Hash == res.ConfigHash);
                if (c == null) continue;
                if (c.FailReason != null)
                {
                    LaunchCheckFailed(res, c);
                    decided.Add(res.ConfigHash);
                }
                // Only sets that were slower in the quick round stop here (a real gain of 3% looks slower in about one
                // quick round in 200); everything else gets the full comparison.
                else if (c.Rounds.Count > 0 && c.Rounds[0].DAvgPct < 0 && c.Rounds[0].DLow1Pct < _o.ScreenLow1Pct)
                {
                    res.ScreenAvgPct = Math.Round(c.Rounds[0].DAvgPct, 2);
                    res.ScreenLow1Pct = Math.Round(c.Rounds[0].DLow1Pct, 2);
                    res.Rounds = 1;
                    res.Outcome = c.SlowerInQuickRound ? AffinityOutcome.Slower : AffinityOutcome.NoGain;
                    res.Note = $"{(c.SlowerInQuickRound ? "slower" : "not faster")} in the quick round ({DecisionRule.Fmt(c.Rounds[0].DAvgPct)} avg, {DecisionRule.Fmt(c.Rounds[0].DLow1Pct)} 1% lows), " +
                               "so not measured further";
                    decided.Add(res.ConfigHash);
                }
            }
            // A smaller set must beat its own job workers on every CPU too: what it adds beyond them is the CPUs' share.
            // One no faster and no smoother than them in the quick round stops here (a share of 3% looks no faster in
            // about one quick round in 50).
            foreach (var res in _s.AffinityResults.Where(r => r.Kind == CpuAffinity.KindCompact && !decided.Contains(r.ConfigHash)))
            {
                var control = _s.AffinityResults.FirstOrDefault(r => r.Kind == CpuAffinity.KindWorkers && r.Workers == res.Workers);
                var c = screen.Candidates.FirstOrDefault(x => x.Config.Hash == res.ConfigHash);
                var cc = control == null ? null : screen.Candidates.FirstOrDefault(x => x.Config.Hash == control.ConfigHash);
                if (c is not { FailReason: null } || cc is not { FailReason: null } || c.Rounds.Count == 0 || cc.Rounds.Count == 0) continue;
                double dAvg = c.Rounds[0].DAvgPct - cc.Rounds[0].DAvgPct, dLow = c.Rounds[0].DLow1Pct - cc.Rounds[0].DLow1Pct;
                if (dAvg >= 0 || dLow >= _o.ScreenLow1Pct) continue;
                res.ScreenAvgPct = Math.Round(c.Rounds[0].DAvgPct, 2);
                res.ScreenLow1Pct = Math.Round(c.Rounds[0].DLow1Pct, 2);
                res.Rounds = 1;
                res.Outcome = AffinityOutcome.NoGain;
                res.Note = $"in the quick round no faster than its {res.Workers} job workers on every CPU ({DecisionRule.Fmt(c.Rounds[0].DAvgPct)} vs " +
                           $"{DecisionRule.Fmt(cc.Rounds[0].DAvgPct)} avg against your settings), so not measured further";
                decided.Add(res.ConfigHash);
            }
            // A smaller set that goes on takes the same workers on every CPU along (its share is told apart only side by side).
            foreach (var res in _s.AffinityResults.Where(r => r.Kind == CpuAffinity.KindCompact && !decided.Contains(r.ConfigHash)))
            {
                var control = _s.AffinityResults.FirstOrDefault(r => r.Kind == CpuAffinity.KindWorkers && r.Workers == res.Workers);
                if (control != null && decided.Remove(control.ConfigHash))
                {
                    control.Outcome = AffinityOutcome.Pending;
                    control.Note = "";
                }
            }
            full = cands.Where(c => !decided.Contains(c.Hash)).ToList();
            Save();
            if (full.Count == 0 || full.All(c => _s.AffinityResults.First(r => r.ConfigHash == c.Hash).Kind == CpuAffinity.KindWorkers))
            {
                foreach (var res in _s.AffinityResults.Where(r => !decided.Contains(r.ConfigHash) && r.Outcome == AffinityOutcome.Pending))
                {
                    res.Outcome = AffinityOutcome.NoGain;
                    res.Note = "only measured alongside a smaller set of CPUs, and none went on";
                }
                Save();
                return screen;
            }
        }

        string title = $"every CPU vs {full.Count} set{(full.Count == 1 ? "" : "s")} of CPUs";
        // A second comparison follows only when a set wins, which is rare: the progress counts without it.
        _futureRunsEstimate = runsAfter;
        var rec = await CompareAsync("affinity-test", title, config, full, ct, decideWinner: false, tolerateCandidateFailures: true);

        foreach (var res in _s.AffinityResults)
        {
            if (decided.Contains(res.ConfigHash)) continue;
            var c = rec.Candidates.FirstOrDefault(x => x.Config.Hash == res.ConfigHash);
            if (c == null)
            {
                res.Outcome = AffinityOutcome.NotMeasured;
                res.Note = "not measured";
                continue;
            }
            if (c.FailReason != null)
            {
                LaunchCheckFailed(res, c);
                continue;
            }
            SetMeans(res, c.Rounds);
            res.ConfirmMarginAvgPct = c.MarginAvgPct;
            // A winner counts only once the second comparison confirms it (should that one stop, it stays unconfirmed).
            res.Outcome = c.Decision.Verdict switch
            {
                Verdict.Win => AffinityOutcome.NotConfirmed,
                Verdict.Loss => AffinityOutcome.Slower,
                _ => AffinityOutcome.NoGain,
            };
            res.Note = c.Decision.Verdict == Verdict.Win
                ? $"faster in the first comparison ({ConfigText.Explain(rec, c)}); the second comparison did not finish"
                : ConfigText.Explain(rec, c);
        }

        // Runs on "every CPU" that another program had limited compare two limits, not Windows' own scheduling.
        var limited = LimitedBaseline(rec, config);
        // A smaller set's gain counts as the CPUs' only beyond what its job workers gave on every CPU (1% or more).
        foreach (var res in _s.AffinityResults.Where(r => r.Kind == CpuAffinity.KindCompact && !decided.Contains(r.ConfigHash)))
        {
            var c = rec.Candidates.FirstOrDefault(x => x.Config.Hash == res.ConfigHash);
            var control = _s.AffinityResults.FirstOrDefault(r => r.Kind == CpuAffinity.KindWorkers && r.Workers == res.Workers);
            var cc = control == null ? null : rec.Candidates.FirstOrDefault(x => x.Config.Hash == control.ConfigHash);
            if (c == null || c.FailReason != null || cc == null || cc.FailReason != null || c.Decision.Verdict != Verdict.Win) continue;
            // Worth a second comparison only if the CPUs' own share looks like a gain (its decision comes after both).
            double share = c.Decision.MeanAvgPct - cc.Decision.MeanAvgPct;
            if (share >= _o.ScreenAvgPct) continue;
            res.Outcome = AffinityOutcome.NoGain;
            res.Note = $"faster than your settings ({DecisionRule.Fmt(c.Decision.MeanAvgPct)}), but its {res.Workers} job workers did about as much on " +
                       $"every CPU ({DecisionRule.Fmt(cc.Decision.MeanAvgPct)}): the CPUs added {DecisionRule.Fmt(share)}";
            decided.Add(res.ConfigHash);
        }
        // The workers alone are not a set of CPUs: their result is information (the tune's job worker search decides them).
        foreach (var res in _s.AffinityResults.Where(r => r.Kind == CpuAffinity.KindWorkers && !decided.Contains(r.ConfigHash)))
        {
            var c = rec.Candidates.FirstOrDefault(x => x.Config.Hash == res.ConfigHash);
            if (c == null || c.FailReason != null) continue;
            res.Outcome = AffinityOutcome.NoGain;
            res.Note = c.Decision.Verdict == Verdict.Win
                ? $"{ConfigText.Explain(rec, c)}: that is the job worker count, not the CPUs (a tune measures job workers)"
                : ConfigText.Explain(rec, c);
        }
        var winners = limited != null ? new List<CandidateResult>()
            : rec.Candidates.Where(c => c.FailReason == null && c.Decision.Verdict == Verdict.Win && !decided.Contains(c.Config.Hash) &&
                                        _s.AffinityResults.First(r => r.ConfigHash == c.Config.Hash).Kind != CpuAffinity.KindWorkers).ToList();
        var confirmed = new List<CandidateResult>();
        if (winners.Count > 0)
        {
            _ui.Phase("CPU affinity test", (winners.Count == 1 ? "One set of CPUs was" : $"{winners.Count} sets of CPUs were") +
                                           " faster: a second comparison on fresh runs confirms it before it counts.");
            _futureRunsEstimate = runsAfter;
            // A smaller set takes its job workers on every CPU along again: its own share must hold up on fresh runs too.
            var controls = winners.Select(w => _s.AffinityResults.First(r => r.ConfigHash == w.Config.Hash))
                                  .Where(r => r.Kind == CpuAffinity.KindCompact)
                                  .Select(r => _s.AffinityResults.FirstOrDefault(x => x.Kind == CpuAffinity.KindWorkers && x.Workers == r.Workers))
                                  .Where(r => r != null).Select(r => cands.First(c => c.Hash == r!.ConfigHash)).Distinct().ToList();
            var again = await CompareAsync("affinity-confirm", $"every CPU vs {string.Join(", ", winners.Select(w => CpuAffinity.Words(w.Config.AffinityMask)))} again",
                config, winners.Select(w => w.Config).Concat(controls).ToList(), ct, decideWinner: false, tolerateCandidateFailures: true);
            limited = LimitedBaseline(again, config);
            foreach (var w in winners)
            {
                var res = _s.AffinityResults.First(r => r.ConfigHash == w.Config.Hash);
                var c2 = again.Candidates.FirstOrDefault(x => x.Config.Hash == w.Config.Hash);
                if (c2 == null || c2.FailReason != null)
                {
                    res.Outcome = AffinityOutcome.NotConfirmed;
                    res.Note = $"faster in the first comparison ({ConfigText.Explain(rec, w)}), but the second could not measure it" +
                               (c2?.FailReason is string why ? $": {why}" : "");
                    continue;
                }
                // Both comparisons' rounds: the first one alone overstates a set that won it.
                SetMeans(res, w.Rounds.Concat(c2.Rounds).ToList());
                res.ConfirmMarginAvgPct = null;
                var share = res.Kind == CpuAffinity.KindCompact ? CompactShare(res, rec, again) : null;
                if (c2.Decision.Verdict == Verdict.Win && share is { Verdict: not Verdict.Win })
                {
                    res.Outcome = AffinityOutcome.NoGain;
                    res.Note = $"faster than your settings in both comparisons, but mostly through its {res.Workers} job workers: the CPUs themselves " +
                               $"added {DecisionRule.Fmt(share.MeanAvgPct)} over the same workers on every CPU ({share.Reason})";
                }
                else if (c2.Decision.Verdict == Verdict.Win)
                {
                    confirmed.Add(c2);
                    res.Outcome = AffinityOutcome.Faster;
                    res.Note = $"faster in both comparisons ({ConfigText.Explain(rec, w)}; then {ConfigText.Explain(again, c2)})" +
                               (share != null ? $"; the CPUs themselves {DecisionRule.Fmt(share.MeanAvgPct)} over the same {res.Workers} job workers on every CPU" : "");
                }
                else
                {
                    res.Outcome = AffinityOutcome.NotConfirmed;
                    res.Note = $"faster in the first comparison ({ConfigText.Explain(rec, w)}), but not in the second ({ConfigText.Explain(again, c2)})";
                }
            }
            again.Summary = confirmed.Count > 0
                ? $"confirmed: {string.Join(", ", confirmed.Select(c => CpuAffinity.Words(c.Config.AffinityMask)))}"
                : "not confirmed: the game stays on every CPU";
        }
        if (limited != null)
        {
            foreach (var res in _s.AffinityResults.Where(r => r.Outcome is AffinityOutcome.Faster or AffinityOutcome.Slower or
                                                              AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed))
            {
                res.Outcome = AffinityOutcome.NotMeasured;
                res.Note = $"not measured: the game could use only CPUs {limited.CpuLimit} in the runs that should have used every CPU " +
                           "(another program, such as Process Lasso, limits it, or SCPSL Auto-Tune itself was started on those CPUs)";
            }
            confirmed.Clear();
        }
        var best = PickBest(confirmed.Where(c => _s.AffinityResults.First(r => r.ConfigHash == c.Config.Hash).Kind != CpuAffinity.KindWorkers).ToList());
        if (best != null) _s.AffinityResults.First(r => r.ConfigHash == best.Config.Hash).Best = true;
        rec.Summary = best != null
            ? $"the game kept on {CpuAffinity.Words(best.Config.AffinityMask)} is faster (confirmed by a second comparison)"
            : limited != null
                ? $"not measured: another program limited the game to CPUs {limited.CpuLimit}"
                : "the game stays on every CPU: no set of CPUs was clearly faster";
        Save();
        return rec;
    }

    /// <summary>
    /// The high priority part of the CPU affinity and priority test: <paramref name="config"/> at Windows' default
    /// priorities vs at high priority (<see cref="GamePriority"/>), on every CPU, in one interleaved comparison with the
    /// test's rounds. Fills <see cref="TuneState.Priority"/>; it changes nothing on the PC.
    /// </summary>
    public async Task<ComparisonRecord> PriorityTestAsync(TuneConfig config, CancellationToken ct)
    {
        var cand = config with { HighPriority = true };
        var res = NewPriorityResult(config, cand);
        _s.Priority = res;
        Save();
        _futureRunsEstimate = 0;
        var rec = await CompareAsync("priority-test", "normal vs high priority", config, new[] { cand }, ct, decideWinner: false,
            tolerateCandidateFailures: true);
        var c = rec.Candidates.FirstOrDefault();
        if (c == null)
        {
            res.Outcome = AffinityOutcome.NotMeasured;
            res.Note = "not measured";
        }
        else if (c.FailReason != null)
        {
            LaunchCheckFailed(res, c, "at high priority");
        }
        else
        {
            SetMeans(res, c.Rounds);
            res.ConfirmMarginAvgPct = c.MarginAvgPct;
            res.Outcome = c.Decision.Verdict switch
            {
                Verdict.Win => AffinityOutcome.Faster,
                Verdict.Loss => AffinityOutcome.Slower,
                _ => AffinityOutcome.NoGain,
            };
            res.Note = ConfigText.Explain(rec, c);
        }
        PriorityNotMeasuredIfOthers(res, new List<string> { rec.Id }, config);
        rec.Summary = res.Outcome switch
        {
            AffinityOutcome.Faster => "the game is faster at high priority",
            AffinityOutcome.Slower => "the game is slower at high priority",
            AffinityOutcome.Failed or AffinityOutcome.NotMeasured => res.Note,
            _ => "no clear difference at high priority",
        };
        Save();
        return rec;
    }

    /// <summary>A run of <paramref name="baseline"/> in <paramref name="rec"/> that another program kept off some CPUs, or null.</summary>
    private RunRecord? LimitedBaseline(ComparisonRecord rec, TuneConfig baseline)
        => _s.Runs.FirstOrDefault(r => r.ComparisonId == rec.Id && r.ConfigHash == baseline.Hash && r.CpuLimit != null);

    /// <summary>The mean changes over <paramref name="rounds"/> (the rounds of one comparison, or of two).</summary>
    private static void SetMeans(AffinityResult res, IReadOnlyList<RoundDelta> rounds)
    {
        res.Rounds = rounds.Count;
        if (rounds.Count == 0) return;
        res.ConfirmAvgPct = rounds.Average(r => r.DAvgPct);
        res.ConfirmLow1Pct = rounds.Average(r => r.DLow1Pct);
        res.ConfirmLow01Pct = rounds.Average(r => r.DLow01Pct);
    }

    /// <summary>
    /// The candidate kept on the CPUs (or at high priority: <paramref name="where"/>) was dropped in <paramref name="c"/>:
    /// the game failed with it, or could not be kept on them (<see cref="AffinityOutcome.Failed"/>), or kept failing to
    /// start with any settings (not measured).
    /// </summary>
    private static void LaunchCheckFailed(AffinityResult res, CandidateResult c, string where = "on these CPUs")
    {
        res.FailReason = c.FailReason;
        res.Outcome = c.EnvironmentFailure ? AffinityOutcome.NotMeasured : AffinityOutcome.Failed;
        res.Note = (c.EnvironmentFailure ? "not measured: " : $"could not be measured {where}: ") + c.FailReason;
    }

    // ---- fine-tuning: job batching, DX11 flip model ---------------------------------------------------

    private bool Supports(string key) => Keys == null || Keys.Contains(key);

    /// <summary>The fine-tuning checks this tune leaves out, each with why, so the report says what was not measured.</summary>
    private void NoteLeftOutExtras(ExtrasSelection sel)
    {
        // Results of parameters that are no longer in the catalog (a session resumed across versions) would be stale.
        _s.ExtraResults.RemoveAll(r => !ExtraParameters.ById.ContainsKey(r.Id));
        foreach (var p in ExtraParameters.All.Where(x => !sel.Includes(x) && x.Tier == ExtraTier.All))
        {
            var res = ResultFor(p);
            res.Outcome = ExtraOutcome.Skipped;
            res.Note = p.LeftOut ?? p.Why;
            res.LeftOut = true;
        }
    }

    /// <summary>
    /// Runs the fine-tuning checks one at a time on top of <paramref name="best"/> (coordinate descent): a one-round
    /// quick check each, a full comparison for the candidates that look promising, and at the end one combined check
    /// of everything adopted against the config without them.
    /// </summary>
    private async Task<TuneConfig> ExtrasPhaseAsync(TuneConfig best, CancellationToken ct)
    {
        var sel = _o.Extras;
        var plan = ExtraParameters.All.Where(sel.Includes).ToList();
        var before = best;
        _s.BeforeExtras ??= before;
        _ui.Phase("Fine-tuning", $"{Cap(Words(plan.Select(p => p.Title)))}, each checked on top of the settings so far ({best.ShortName}): one quick " +
                                $"round first; anything promising gets a full {_o.Rounds}-round comparison.");

        NoteLeftOutExtras(sel);

        for (int i = 0; i < plan.Count; i++)
        {
            var p = plan[i];
            var res = ResultFor(p);
            string header = $"{Cap(p.Title)} ({i + 1}/{plan.Count})";
            if (!p.AppliesTo(best.Api))
            {
                Skip(res, header, $"{string.Join("/", (p.Apis ?? Array.Empty<GraphicsApi>()).Select(x => x.DisplayName()))} only; this tune runs on {best.Api.DisplayName()}");
                continue;
            }
            if (p.SkipWhen?.Invoke(best) is string skipWhy)
            {
                Skip(res, header, skipWhy);
                continue;
            }
            var ctx = new ExtraContext { Selection = sel, BaseValues = _o.BaseExtraValues };
            var (cands, evidence, skip) = p.Build(best, ctx);
            res.Evidence = evidence;
            res.Kept = StartWords(p, best, ctx);
            var unsupported = cands.Where(c => c.Option.Settings.Any(x => x.Value != null && !Supports(x.Key))).ToList();
            if (unsupported.Count > 0) cands = cands.Except(unsupported).ToList();
            if (cands.Count == 0)
            {
                Skip(res, header, unsupported.Count > 0 ? "this game's UnityPlayer.dll doesn't read the key" : skip ?? "nothing to test");
                continue;
            }

            foreach (var c in cands)
                res.Candidates.Add(new ExtraCandidateResult { Token = c.Option.Token, Settings = c.Option.Describe(), ConfigHash = c.Config.Hash });

            _ui.Section(header, $"tests {string.Join("; ", cands.Select(c => ConfigText.Change(best, c.Config)))}" + (evidence != null ? $" ({evidence})" : ""));
            _futureRunsEstimate = ExtrasRunsEstimate(best, plan, i + 1) + ConfirmRunsEstimate();
            var screen = await CompareAsync("extras-screen", p.Title, best, cands.Select(c => c.Config).ToList(), ct,
                decideWinner: false, rounds: 1, tolerateCandidateFailures: true);

            var promising = new List<TuneConfig>();
            foreach (var cr in screen.Candidates)
            {
                var row = res.Candidates.FirstOrDefault(x => x.ConfigHash == cr.Config.Hash);
                if (row == null) continue;
                row.FailReason = cr.FailReason;
                row.EnvironmentFailure = cr.EnvironmentFailure;
                var r1 = cr.Rounds.FirstOrDefault();
                if (r1 != null)
                {
                    row.ScreenAvgPct = r1.DAvgPct;
                    row.ScreenLow1Pct = r1.DLow1Pct;
                    row.ScreenLow01Pct = r1.DLow01Pct;
                }
                row.Promising = cr.FailReason == null && r1 != null && IsPromising(r1);
                if (row.Promising) promising.Add(cr.Config);
            }

            if (promising.Count == 0)
            {
                if (res.Candidates.All(x => x.FailReason != null))
                {
                    res.Outcome = ExtraOutcome.Failed;
                    var first = res.Candidates.First();
                    res.Note = (first.EnvironmentFailure ? "not measured: " : "the game failed with this setting: ") + first.FailReason;
                    if (res.Candidates.All(x => x.EnvironmentFailure)) res.Outcome = ExtraOutcome.NotMeasured;
                }
                else if (screen.Candidates.Where(x => x.FailReason == null).All(x => x.SlowerInQuickRound))
                {
                    res.Outcome = ExtraOutcome.Slower;
                    res.Note = "slower in the quick check";
                }
                else
                {
                    res.Outcome = ExtraOutcome.NoGain;
                    res.Note = "no gain in the quick check";
                }
                Save();
                continue;
            }

            _futureRunsEstimate = ExtrasRunsEstimate(best, plan, i + 1) + ConfirmRunsEstimate();
            var conf = await CompareAsync("extras", p.Title, best, promising, ct, tolerateCandidateFailures: true);
            foreach (var cr in conf.Candidates)
            {
                var row = res.Candidates.FirstOrDefault(x => x.ConfigHash == cr.Config.Hash);
                if (row == null) continue;
                row.ConfirmVerdict = cr.FailReason != null ? null : cr.Decision.Verdict;
                row.ConfirmAvgPct = cr.Decision.MeanAvgPct;
                row.ConfirmLow1Pct = cr.Decision.MeanLow1Pct;
                if (row.FailReason == null && cr.FailReason != null)
                {
                    row.FailReason = cr.FailReason;
                    row.EnvironmentFailure = cr.EnvironmentFailure;
                }
            }
            if (conf.Winner != null)
            {
                var row = res.Candidates.First(x => x.ConfigHash == conf.Winner.Hash);
                res.Outcome = ExtraOutcome.Adopted;
                res.AdoptedToken = row.Token;
                res.Note = $"{row.Token}: {DecisionRule.Fmt(row.ConfirmAvgPct ?? 0)} avg, {DecisionRule.Fmt(row.ConfirmLow1Pct ?? 0)} 1% low";
                best = conf.Winner;
            }
            else if (conf.Candidates.Any(c => c.FailReason == null && c.Decision.Verdict == Verdict.Loss))
            {
                res.Outcome = ExtraOutcome.Loss;
                res.Note = "lost the full comparison";
            }
            else
            {
                res.Outcome = ExtraOutcome.NotConfirmed;
                res.Note = "promising in the quick check, not confirmed by the full comparison";
            }
            Save();
        }

        if (best.Hash == before.Hash)
        {
            _s.ExtrasSummary = "changes nothing: nothing beat the settings so far";
            _ui.Outcome("fine-tuning " + _s.ExtrasSummary);
            Save();
            return best;
        }

        // Combined check: every adopted setting together vs none of them, on fresh runs. Guards against
        // interactions between them and against a lucky streak across several checks.
        _ui.Section("Fine-tuning: combined check", $"{ConfigText.Change(before, best)} together vs without ({before.ShortName}), on fresh runs");
        _futureRunsEstimate = ConfirmRunsEstimate();
        var hold = await CompareAsync("extras-check", "the adopted settings together vs without them", best, new[] { before }, ct,
            decideWinner: false, invertDecision: true);
        var d = hold.Candidates[0].Decision;
        bool keep = d.Verdict == Verdict.Win || (d.Verdict != Verdict.Loss && d.MeanAvgPct >= -0.5 && d.MeanLow1Pct >= -_o.Decision.MaxLow1LossPct);
        _s.ExtrasGainPct = d.MeanAvgPct;
        _s.ExtrasGainLow1Pct = d.MeanLow1Pct;
        if (keep)
        {
            hold.Winner = best;
            _s.ExtrasSummary = $"keeps {ConfigText.Change(before, best)}: {DecisionRule.Fmt(d.MeanAvgPct)} avg, {DecisionRule.Fmt(d.MeanLow1Pct)} 1% lows together";
        }
        else
        {
            foreach (var r in _s.ExtraResults.Where(r => r.Outcome == ExtraOutcome.Adopted))
            {
                r.Outcome = ExtraOutcome.Reverted;
                r.Note += "; dropped because the combined check did not hold up";
            }
            hold.Winner = before;
            _s.ExtrasSummary = $"drops {ConfigText.Change(before, best)}: together they measured {DecisionRule.Fmt(d.MeanAvgPct)} avg, " +
                               $"{DecisionRule.Fmt(d.MeanLow1Pct)} 1% lows";
            best = before;
        }
        hold.Summary = _s.ExtrasSummary;
        _ui.Outcome("fine-tuning " + _s.ExtrasSummary);
        Save();
        return best;
    }

    /// <summary>The value a fine-tuning check starts from, in a few words (the report says it was kept or replaced).</summary>
    private static string? StartWords(ExtraParam p, TuneConfig best, ExtraContext ctx) => p.Id switch
    {
        "batching" => best.JobBatching == 0 ? "off" : "on",
        "sync" => best.JobsSync == null ? "Unity's default" : best.JobsSync == ManagedKeys.LateUpdateSync ? "late-update" : best.JobsSync,
        "flip" => ExtraKeys.PresentState(k => ctx.Effective(best, k)) switch
        {
            "flip" => "flip forced",
            "bitblt" => "BitBlt forced",
            "mixed" => "both forced",
            _ => "left to the game",
        },
        "bg" => best.BackgroundWorkers.ToString(CultureInfo.InvariantCulture),
        "spin" => ConfigText.SpinWords(best.SpinTimeNs),
        _ => null,
    };

    private bool IsPromising(RoundDelta r)
        => r.DAvgPct >= _o.ScreenAvgPct || (r.DLow1Pct >= _o.ScreenLow1Pct && r.DAvgPct >= _o.Decision.LowsWinAvgFloorPct);

    private ExtraResult ResultFor(ExtraParam p)
    {
        var res = _s.ExtraResults.FirstOrDefault(r => r.Id == p.Id);
        if (res == null)
        {
            res = new ExtraResult { Id = p.Id };
            _s.ExtraResults.Add(res);
        }
        res.Title = p.Title;
        res.Keys = string.Join(", ", p.Keys);
        res.Outcome = ExtraOutcome.Pending;
        res.Note = "";
        res.Evidence = null;
        res.LeftOut = false;
        res.AdoptedToken = null;
        res.Candidates.Clear();
        return res;
    }

    private void Skip(ExtraResult res, string header, string why)
    {
        res.Outcome = ExtraOutcome.Skipped;
        res.Note = why;
        _ui.Section(header, "skipped: " + why);
        Save();
    }

    /// <summary>Rough number of runs the fine-tuning checks from <paramref name="fromIndex"/> on will need.</summary>
    private int ExtrasRunsEstimate(TuneConfig best, IReadOnlyList<ExtraParam> plan, int fromIndex)
    {
        var ctx = new ExtraContext { Selection = _o.Extras, BaseValues = _o.BaseExtraValues };
        double runs = 0;
        int counted = 0;
        for (int i = fromIndex; i < plan.Count; i++)
        {
            var p = plan[i];
            if (!p.AppliesTo(best.Api)) continue;
            int n = p.Build(best, ctx).Candidates.Count;
            if (n == 0) continue;
            counted++;
            runs += 1 + 2 * n;                                 // screen: leading baseline + (candidate, baseline) each
            runs += 0.3 * (2 * _o.Rounds + 1);                 // about a third go on to a full comparison
        }
        if (counted > 0) runs += 0.5 * (2 * _o.Rounds + 1);    // combined check, when something was adopted
        return (int)Math.Ceiling(runs);
    }

    /// <summary>Rough number of runs the final check (and the CPU affinity check after it) will need.</summary>
    private int ConfirmRunsEstimate() => 2 * _o.Rounds * 2 + 1 + AffinityRunsEstimate() + PriorityRunsEstimate();

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Interleaved comparison: B, then for each round each candidate followed by B. Candidates whose two rounds
    /// disagree inside the extra-round band get one more round. <paramref name="rounds"/> overrides the session's
    /// rounds (1 = screening: the decision rule never decides on one round). With
    /// <paramref name="tolerateCandidateFailures"/> a candidate the game fails with twice, or does not run as
    /// requested, is dropped and the comparison goes on without it (a baseline that keeps failing still stops the tune).
    /// <para>
    /// <paramref name="candidateAround"/>, for a single candidate: it runs first and after every baseline run instead (A, B,
    /// A, B, A), so the baseline's runs are compared with the candidate's course. As exact, and when the candidate is
    /// expected to win, the next comparison starts from its last run. <paramref name="settleEarly"/>: a first round that is
    /// clear enough decides (<see cref="Settled"/>), from a difference of <paramref name="settleAtPct"/> on.
    /// <paramref name="leastPct"/>: a first round with less than this gain ends a candidate (else only one that was not faster
    /// does, see <see cref="Futile"/>). <paramref name="combine"/>: when several candidates win, the config that has what each
    /// of them changes (else the best of them wins).
    /// </para>
    /// </summary>
    public async Task<ComparisonRecord> CompareAsync(string phase, string title, TuneConfig baseline,
        IReadOnlyList<TuneConfig> candidates, CancellationToken ct, bool decideWinner = true, bool invertDecision = false,
        int? rounds = null, bool tolerateCandidateFailures = false, Func<TuneConfig, bool>? mayFail = null,
        bool candidateAround = false, bool settleEarly = false, double settleAtPct = SettledAvgPct,
        double? leastPct = null, Func<IReadOnlyList<CandidateResult>, TuneConfig>? combine = null)
    {
        // Candidates the comparison may drop when the game fails with them (all of them, or the ones mayFail names).
        bool Tolerate(TuneConfig c) => tolerateCandidateFailures || (mayFail?.Invoke(c) ?? false);
        int nRounds = Math.Max(1, rounds ?? _o.Rounds);
        // A screening round (1) never gets more; a full comparison up to two more (see DecisionOptions.MaxRounds), and up to
        // four more for a gain that is nearly certain (DecisionOptions.MaxCertainRounds), where near misses get more rounds.
        _nearMisses = NearMissPhases.Contains(phase);
        _maxRounds = nRounds < 2 ? nRounds : nRounds + 2;
        _maxCertainRounds = nRounds < 2 || !_nearMisses ? 0 : nRounds + 4;
        var cands = candidates.Where(c => c.Hash != baseline.Hash).DistinctBy(c => c.Hash).ToList();
        string id = $"{phase}|{baseline.Hash}|{string.Join(",", cands.Select(c => c.Hash))}|r{nRounds}";
        var cached = _s.Comparisons.FirstOrDefault(c => c.Id == id);
        if (cached != null)
        {
            _ui.Note($"{ConfigText.PhaseName(phase)}: already measured before the resume ({cached.Summary})");
            return cached;
        }

        bool around = candidateAround && cands.Count == 1;
        var rec = new ComparisonRecord { Id = id, Phase = phase, Title = title, Baseline = baseline, CandidateAround = around };
        if (cands.Count == 0)
        {
            rec.Summary = "nothing to compare";
            return rec;
        }

        _s.CurrentPhase = phase;
        _blockIndex = 0;
        _blockTotal = 1 + nRounds * cands.Count * 2;
        var failed = new Dictionary<string, string>();
        var notMeasured = new HashSet<string>();   // dropped only because the game kept failing to start on this PC
        var unusable = await EnsureReadyAsync(baseline, cands, ct);
        if (unusable.TryGetValue(baseline.Api, out var baseWhy))
            throw new TuneAbortedException($"the tool {CouldNot(baseline.Api)} {baseline.ShortName} on {baseline.Api.DisplayName()}: {baseWhy}");
        foreach (var c in cands.Where(c => unusable.ContainsKey(c.Api)))
        {
            if (!Tolerate(c))
                throw new TuneAbortedException($"the tool {CouldNot(c.Api)} {c.Api.DisplayName()}: {unusable[c.Api]}");
            failed[c.Hash] = unusable[c.Api];
            _blockTotal -= 2 * nRounds;
            _ui.Warn($"{ConfigText.Change(baseline, c, brief: true)}: dropped, the tool {CouldNot(c.Api)} {c.Api.DisplayName()} ({unusable[c.Api]}). The tune continues without it.");
        }

        // A candidate's run failed for good: out of the comparison.
        void Drop(TuneConfig c, int round)
        {
            failed[c.Hash] = _lastFailReason ?? "failed";
            if (_lastDropEnvironment) notMeasured.Add(c.Hash);
            _blockTotal = Math.Max(_blockIndex, _blockTotal - (2 * Math.Max(0, nRounds - round) + 2));
            _ui.Warn(DroppedMessage(baseline, c));
        }
        // One round: the candidate, then the baseline; around, the baseline, then the candidate. False: the candidate was dropped.
        async Task<bool> RoundAsync(TuneConfig c, int round, bool tolerate)
        {
            if (around) await RunCountedAsync(baseline, phase, id, "baseline", round, rec, ct, rounds: nRounds);
            if (await RunCountedAsync(c, phase, id, "candidate", round, rec, ct, tolerate, nRounds) == null)
            {
                Drop(c, round);
                return false;
            }
            if (!around) await RunCountedAsync(baseline, phase, id, "baseline", round, rec, ct, rounds: nRounds);
            return true;
        }

        if (cands.Any(c => !failed.ContainsKey(c.Hash)))
        {
            // The run every round is measured around: the baseline's (around: the candidate's).
            var outer = around ? cands[0] : baseline;
            var last = _s.Runs.LastOrDefault(r => r.Counted);
            bool lastIsImmediate = last != null && _s.Runs[^1] == last;
            if (last != null && lastIsImmediate && last.Valid && last.ConfigHash == outer.Hash && last.ContinuityToken == _continuity)
            {
                rec.RunIndexes.Add(last.Index);
                _blockTotal--;
                _ui.Note("the previous run already measured these settings, so it is reused as the first baseline run");
            }
            else if (!around)
            {
                await RunCountedAsync(baseline, phase, id, "baseline", 0, rec, ct);
            }
            else if (await RunCountedAsync(outer, phase, id, "candidate", 0, rec, ct, Tolerate(outer), nRounds) == null)
            {
                Drop(outer, 1);
            }
        }

        // Candidates that cannot win any more after their first round (see Futile), or that it settled: no more rounds.
        var futile = new Dictionary<string, (Verdict Verdict, string Reason)>();
        var settled = new Dictionary<string, (Verdict Verdict, string Reason)>();
        bool stopEarly = nRounds >= 2 && decideWinner && !invertDecision && !around;
        for (int round = 1; round <= nRounds; round++)
        {
            foreach (var c in cands)
            {
                if (failed.ContainsKey(c.Hash) || futile.ContainsKey(c.Hash) || settled.ContainsKey(c.Hash)) continue;
                if (!await RoundAsync(c, round, Tolerate(c))) continue;
                if (settleEarly && round == 1 && nRounds >= 2 && Settled(rec, baseline, c, settleAtPct) is { } clear)
                {
                    settled[c.Hash] = clear;
                    _blockTotal = Math.Max(_blockIndex, _blockTotal - 2 * (nRounds - 1));
                    _ui.Note($"{ConfigText.Change(baseline, c, brief: true)}: {clear.Reason}, so one round is enough");
                    continue;
                }
                if (stopEarly && round == 1 && Futile(rec, baseline, c, leastPct) is { } hopeless)
                {
                    futile[c.Hash] = hopeless;
                    _blockTotal = Math.Max(_blockIndex, _blockTotal - 2 * (nRounds - 1));
                    _ui.Note($"{ConfigText.Change(baseline, c, brief: true)}: {hopeless.Reason}, so it gets no more rounds");
                }
            }
        }

        foreach (var c in cands)
        {
            if (failed.TryGetValue(c.Hash, out var why))
            {
                rec.Candidates.Add(Failed(rec, baseline, c, why, invertDecision, notMeasured.Contains(c.Hash)));
                continue;
            }
            var res = Evaluate(rec, baseline, c, invertDecision);
            if (futile.TryGetValue(c.Hash, out var hopeless))
                res.Decision = res.Decision with { Verdict = hopeless.Verdict, Reason = hopeless.Reason };
            if (settled.TryGetValue(c.Hash, out var clear))
                res.Decision = res.Decision with { Verdict = clear.Verdict, Reason = clear.Reason };
            rec.Candidates.Add(res);
        }

        if (nRounds == 1)
        {
            // Screening round: the decision rule never decides on one round; say what happens next instead.
            foreach (var c in rec.Candidates.Where(c => c.FailReason == null))
            {
                var r1 = c.Rounds.FirstOrDefault();
                string reason = r1 == null ? "no valid round"
                    : IsPromising(r1) ? "promising: goes on to a full comparison"
                    : "no gain in the quick check";
                c.Decision = c.Decision with { Reason = reason };
            }
        }

        // Extra rounds for the candidates the rule asks them for (a marginal win to confirm, two rounds that disagree: one; a
        // near miss, a gain that is nearly certain: two), up to the most rounds a comparison gets; each is decided again
        // after its last one.
        var pending = rec.Candidates.Where(c => c.FailReason == null && c.Decision.Verdict == Verdict.NeedExtraRound)
                                    .ToDictionary(c => c.Config.Hash, c => c.Decision.ExtraRounds);
        for (int extraRound = nRounds + 1; extraRound <= Math.Max(_maxRounds, _maxCertainRounds) && pending.Count > 0; extraRound++)
        {
            var extra = rec.Candidates.Where(c => pending.ContainsKey(c.Config.Hash)).ToList();
            _blockTotal += extra.Count * 2;
            foreach (var c in extra)
            {
                if (pending[c.Config.Hash] == c.Decision.ExtraRounds) _ui.Note(ConfigText.ExtraRoundNote(rec, c));
                await RoundAsync(c.Config, extraRound, tolerateCandidateFailures);
            }
            for (int i = 0; i < rec.Candidates.Count; i++)
            {
                var c = rec.Candidates[i];
                if (!pending.ContainsKey(c.Config.Hash)) continue;
                if (failed.TryGetValue(c.Config.Hash, out var why2))
                {
                    rec.Candidates[i] = Failed(rec, baseline, c.Config, why2, invertDecision, notMeasured.Contains(c.Config.Hash));
                    pending.Remove(c.Config.Hash);
                    continue;
                }
                if (--pending[c.Config.Hash] > 0) continue;
                pending.Remove(c.Config.Hash);
                var again = Evaluate(rec, baseline, c.Config, invertDecision);
                rec.Candidates[i] = again;
                if (again.FailReason == null && again.Decision.Verdict == Verdict.NeedExtraRound) pending[again.Config.Hash] = again.Decision.ExtraRounds;
            }
        }
        // Rounds ran out: a candidate still asking for one more stays as it is (a tie).
        for (int i = 0; i < rec.Candidates.Count; i++)
        {
            var c = rec.Candidates[i];
            if (c.FailReason == null && c.Decision.Verdict == Verdict.NeedExtraRound)
                c.Decision = c.Decision with { Verdict = Verdict.Tie, Reason = c.Decision.Reason + "; no rounds left: keep current" };
        }

        if (decideWinner)
        {
            var winners = rec.Candidates.Where(c => c.FailReason == null && c.Decision.Verdict == Verdict.Win).ToList();
            var w = PickBest(winners);
            rec.Winner = combine != null && winners.Count > 1 ? combine(winners) : w?.Config;
            rec.Summary = combine != null && winners.Count > 1
                ? $"switches to {rec.Winner!.ShortName} ({string.Join("; ", winners.Select(x => $"{ConfigText.Change(baseline, x.Config)}: {ConfigText.Explain(rec, x)}"))})"
                : w != null
                ? $"switches to {w.Config.ShortName} ({ConfigText.Change(baseline, w.Config)}): {ConfigText.Explain(rec, w)}"
                : $"keeps {baseline.ShortName}: " + string.Join("; ", rec.Candidates.Select(c =>
                    $"{ConfigText.Change(baseline, c.Config, brief: true)} {ConfigText.Verdict(rec, c).Word.ToLowerInvariant()}" +
                    (c.FailReason == null ? $" ({DecisionRule.Fmt(c.Decision.MeanAvgPct)})" : "")));
        }
        else if (nRounds == 1)
        {
            rec.Summary = "quick check: " + string.Join("; ", rec.Candidates.Select(c => c.FailReason != null
                ? $"{ConfigText.Change(baseline, c.Config, brief: true)} failed"
                : $"{ConfigText.Change(baseline, c.Config, brief: true)} {DecisionRule.Fmt(c.Decision.MeanAvgPct)} avg, {DecisionRule.Fmt(c.Decision.MeanLow1Pct)} 1% low"));
        }
        rec.CompletedUtc = DateTime.UtcNow;
        _s.Comparisons.Add(rec);
        UpdateNoise();
        Save();
        _ui.ComparisonDone(rec);
        AnnounceNoise();
        return rec;
    }

    /// <summary>The most rounds the comparison being measured may get (see <see cref="CompareAsync"/>).</summary>
    private int _maxRounds = 4;
    /// <summary>The same for a gain that is nearly certain (0: no more than <see cref="_maxRounds"/>).</summary>
    private int _maxCertainRounds;

    /// <summary>
    /// Phases whose near misses get two more rounds (<see cref="DecisionOptions.EscalateNearMisses"/>): the settings with
    /// real effects of 1-5% or more (screen mode, game settings, graphics API, job workers, threading mode), the fine-tuning checks' full
    /// comparisons (only what looked faster in a quick round gets one: job batching off measured +1.0% to +1.6% there in
    /// three of four tunes on 3D V-Cache CPUs, each just under the bar), the final check, which decides what is applied, and
    /// the full comparisons of the CPU affinity and high priority checks, whose gains are small when there are any.
    /// Background workers and the spin wait never had a near miss worth it: their values made no difference in any tune so far.
    /// The same phases stop a candidate whose first round was not faster (<see cref="Futile"/>), but for the final check, whose
    /// two rounds are the result's figures.
    /// </summary>
    public static readonly IReadOnlySet<string> NearMissPhases = new HashSet<string>
        { ScreenPhase, GameSettingsPhase, "api", "workers", "workers-recheck", "mode", "extras", "confirm", "affinity", "priority" };

    /// <summary>The comparison being measured gives near misses more rounds (see <see cref="NearMissPhases"/>).</summary>
    private bool _nearMisses;

    /// <summary>The session's noise estimate over every comparison so far (for the report).</summary>
    private void UpdateNoise()
    {
        var n = CurrentNoise(null);
        _s.NoiseAvgPct = n.AvgPct;
        _s.NoiseLow1Pct = n.Low1Pct;
        _s.NoiseSamples = n.Samples;
        _s.NoiseScaled = _o.Decision.ConfirmMarginalWins;
    }

    private string _noiseAnnounced = "";

    /// <summary>Says once (per level) when runs vary clearly more than on a quiet PC, and what that means for the tune.</summary>
    private void AnnounceNoise()
    {
        if (_s.NoiseAvgPct is not double sigma || _s.NoiseSamples < 4) return;
        var est = new NoiseEstimate(sigma, _s.NoiseLow1Pct ?? 0, _s.NoiseSamples);
        if (est.Level == "low" || est.Level == _noiseAnnounced || (_noiseAnnounced == "high")) return;
        _noiseAnnounced = est.Level;
        string pct = sigma.ToString("0.0", CultureInfo.InvariantCulture);
        _ui.Warn(est.Level == "high"
            ? $"Runs of the same settings vary a lot on this PC (about {pct}% per run; a quiet PC: about 1%). Only clear differences can be measured, " +
              "so close calls are kept as they are. Closing background programs (browser, launchers, overlays, downloads) makes the results more certain."
            : $"Runs of the same settings vary more than usual on this PC (about {pct}% per run; a quiet PC: about 1%). Close calls get a confirming " +
              "round or are kept as they are, so the tune may take a little longer. Closing background programs helps.");
    }

    /// <summary>
    /// After the first measured run of a tune (or CPU affinity test): the GPU was the limit. Everything these change is on
    /// the CPU's side, so they can gain little there; said now, not after the last run.
    /// </summary>
    private void AnnounceGpuLimit(RunRecord run)
    {
        if (_s.Runs.Count(r => r.Counted) != 1 || TuneSummary.KindOf(_s) is not ("tune" or "affinity")) return;
        if (!TuneSummary.GpuLimited(run.GpuBusyPct, run.MainThreadCpuPct)) return;
        string thread = run.MainThreadCpuPct is >= 10 and double m ? string.Create(CultureInfo.InvariantCulture, $" (the game's main thread {m:0}%)") : "";
        string said = string.Create(CultureInfo.InvariantCulture, $"The GPU is the limit on this PC: busy {run.GpuBusyPct:0}% of the first run{thread}. ") +
                      "These settings make the CPU's side faster, so they can gain little here; lower graphics settings or a lower resolution gain more " +
                      "(menu 4 measures what each costs).";
        _s.Notes.Add(said);
        _ui.Warn(said + " It goes on; Ctrl+C stops it.");
    }

    private string DroppedMessage(TuneConfig baseline, TuneConfig c)
        => $"{ConfigText.Change(baseline, c, brief: true)}: {(_lastDropEnvironment ? "" : "dropped, ")}{_lastDropWhy}. The tune continues without it.";

    private CandidateResult Failed(ComparisonRecord rec, TuneConfig baseline, TuneConfig cand, string reason, bool invertDecision, bool notMeasured = false)
    {
        var partial = Evaluate(rec, baseline, cand, invertDecision);
        partial.FailReason = reason;
        partial.EnvironmentFailure = notMeasured;
        partial.Decision = new DecisionResult(Verdict.Tie, (notMeasured ? "not measured: " : "failed: ") + reason,
            partial.Decision.MeanAvgPct, partial.Decision.MeanLow1Pct, partial.Decision.MeanLow01Pct);
        return partial;
    }

    private static CandidateResult? PickBest(List<CandidateResult> winners)
    {
        if (winners.Count == 0) return null;
        // Highest mean avg gain; if within 0.5% of each other, the better 1% low, then the better 0.1% low (tie-breaker only).
        var top = winners.Max(c => c.Decision.MeanAvgPct);
        return winners.Where(c => c.Decision.MeanAvgPct >= top - 0.5)
                      .OrderByDescending(c => c.Decision.MeanLow1Pct)
                      .ThenByDescending(c => c.Decision.MeanLow01Pct)
                      .First();
    }

    private CandidateResult Evaluate(ComparisonRecord rec, TuneConfig baseline, TuneConfig cand, bool invertDecision)
    {
        var (deltas, basePts) = Deltas(rec, baseline, cand);
        // The decision also weighs this PC's run-to-run noise, measured on every run of the session so far.
        // (Recorded only when the thresholds use it: --strict-spec-rule decides with the fixed ones.)
        var noise = CurrentNoise(rec);
        bool scaled = _o.Decision.ConfirmMarginalWins;
        rec.NoiseAvgPct = scaled ? noise.AvgPct : null;
        rec.NoiseLow1Pct = scaled ? noise.Low1Pct : null;
        // Lower thresholds on a quiet PC only from the comparisons before this one (see DecisionOptions.QuietAvgPct).
        var earlier = _o.FixedNoise ?? MeasureNoiseBefore(_s, rec, _o.Decision.NoisePriorWeight);
        double? quiet = scaled && (_o.FixedNoise != null || earlier.Samples >= MinQuietSamples) ? earlier.AvgPct : null;
        double ma = SessionNoise.Margin95(deltas, basePts, noise.AvgPct), ml = SessionNoise.Margin95(deltas, basePts, noise.Low1Pct);
        var options = _o.Decision with
        {
            NoiseAvgPct = rec.NoiseAvgPct, NoiseLow1Pct = rec.NoiseLow1Pct, QuietAvgPct = quiet, MaxRounds = _maxRounds,
            EscalateNearMisses = _o.Decision.EscalateNearMisses && _nearMisses,
            // The margins let a gain that is small but certain count (they mean nothing without the measured noise).
            MarginAvgPct = scaled && double.IsFinite(ma) ? ma : null, MarginLow1Pct = scaled && double.IsFinite(ml) ? ml : null,
            MaxCertainRounds = _maxCertainRounds,
        };
        rec.QuietAvgPct = options.AvgScale < 1 ? quiet : null;
        return new CandidateResult
        {
            Config = cand,
            Rounds = deltas,
            Decision = DecisionRule.Decide(invertDecision ? deltas.Select(Invert).ToList() : deltas, options),
            DecisionIsInverted = invertDecision,
            MarginAvgPct = double.IsFinite(ma) ? Math.Round(ma, 2) : null,
            MarginLow1Pct = double.IsFinite(ml) ? Math.Round(ml, 2) : null,
        };
    }

    /// <summary>
    /// Every round of <paramref name="cand"/> against <paramref name="baseline"/> so far, and the runs each one was
    /// interpolated between (the baseline's, or the candidate's when it ran around the baseline).
    /// </summary>
    private (List<RoundDelta> Rounds, List<BaselinePoint> Points) Deltas(ComparisonRecord rec, TuneConfig baseline, TuneConfig cand)
    {
        var runs = rec.RunIndexes.Where(i => i >= 1 && i <= _s.Runs.Count).Select(i => _s.Runs[i - 1]).Where(r => r.Valid && r.Stats != null).ToList();
        var (outer, inner) = rec.CandidateAround ? (cand, baseline) : (baseline, cand);
        var points = runs.Where(r => r.ConfigHash == outer.Hash)
                         .Select(r => new BaselinePoint(r.TimeSec, r.Stats!.AvgFps, r.Stats.Low1Fps, r.Stats.Low01Fps)).ToList();
        if (points.Count == 0) return (new List<RoundDelta>(), points);
        var deltas = runs.Where(r => r.ConfigHash == inner.Hash)
                         .Select(r => Interpolation.Delta(r.Index, r.TimeSec, r.Stats!.AvgFps, r.Stats.Low1Fps, r.Stats.Low01Fps, points));
        return ((rec.CandidateAround ? deltas.Select(TurnRound) : deltas).ToList(), points);
    }

    /// <summary>A baseline run against the candidate's course, turned into the candidate's round against the baseline.</summary>
    private static RoundDelta TurnRound(RoundDelta d) => Invert(d) with
    {
        AvgFps = d.BaseAvgFps, Low1Fps = d.BaseLow1Fps, Low01Fps = d.BaseLow01Fps,
        BaseAvgFps = d.AvgFps, BaseLow1Fps = d.Low1Fps, BaseLow01Fps = d.Low01Fps,
    };

    /// <summary>A first round at least this far from a tie (percent of average FPS) can settle a comparison, however quiet the PC.</summary>
    public const double SettledAvgPct = 6.0;
    /// <summary>
    /// The same for the game settings step: 3% there. A game that does less work per frame can hardly be slower, so a first
    /// round that says faster, by four times what a round varies by, needs no second one.
    /// </summary>
    public const double SettledTweakPct = 3.0;
    /// <summary>The least gain in its first round (percent of average FPS) for which that step goes on measuring a game setting.</summary>
    public const double LeastTweakPct = 1.0;
    /// <summary>How many standard deviations of one round's difference that must be (see <see cref="Settled"/>).</summary>
    public const double SettledSigmas = 4.0;

    /// <summary>
    /// The verdict on <paramref name="c"/> when its first round alone is clear enough: at least 6% faster or slower and four
    /// times what one round varies by on this PC, without 1% lows that say otherwise. Identical settings never differed that
    /// much in 3000 simulated comparisons at 1% noise per run (1 in 100 at 2%, before the session has shown its noise), so a
    /// second round could only cost time. For the screen mode step, where the difference is about 10% or nothing; the final
    /// check measures the result again in any case.
    /// </summary>
    private (Verdict Verdict, string Reason)? Settled(ComparisonRecord rec, TuneConfig baseline, TuneConfig c, double atPct)
    {
        var (rounds, points) = Deltas(rec, baseline, c);
        // Only a round with a run on each side: one side alone is not the drift-free comparison the rule uses.
        return rounds.Count == 1 && points.Count >= 2 && rounds[0].Basis == "interp" ? SettledBy(rounds[0], CurrentNoise(rec), _o.Decision, atPct) : null;
    }

    /// <summary>The rule of <see cref="Settled"/> for one first-round difference <paramref name="d"/> (public for the tests).</summary>
    public static (Verdict Verdict, string Reason)? SettledBy(RoundDelta d, NoiseEstimate noise, DecisionOptions o, double atPct = SettledAvgPct)
    {
        double limit = Math.Max(atPct, SettledSigmas * 1.25 * noise.AvgPct);
        double lowScale = noise.Low1Pct > o.NoiseReferenceLow1Pct ? noise.Low1Pct / o.NoiseReferenceLow1Pct : 1.0;
        string numbers = $"({DecisionRule.Fmt(d.DAvgPct)} avg, {DecisionRule.Fmt(d.DLow1Pct)} 1% lows)";
        if (d.DAvgPct >= limit && d.DLow1Pct >= -o.MaxLow1LossPct * lowScale) return (Verdict.Win, $"clearly faster in the first round {numbers}");
        if (d.DAvgPct <= -limit && d.DLow1Pct < o.LowsWinPct * lowScale) return (Verdict.Loss, $"clearly slower in the first round {numbers}");
        return null;
    }

    /// <summary>
    /// A first round at least this much slower (percent), and beyond its own 95% margin, stops a candidate of the search as
    /// slower (the API and A/B tests: <see cref="FutileTestAvgPct"/> and <see cref="FutileSigmas"/> times its variation).
    /// </summary>
    public const double FutileAvgPct = 1.5;
    /// <summary>A first round at least this much slower stops a candidate of the search as not faster (more on a noisy PC).</summary>
    public const double NotFasterAvgPct = 0.5;
    /// <summary>...unless its 1% lows were at least this much better: then a smoother-game win is still open.</summary>
    public const double NotFasterLow1Pct = 2.0;
    /// <summary>A first round at least this much slower stops a setting of a test the player asked for, however quiet the PC.</summary>
    public const double FutileTestAvgPct = 3.0;
    /// <summary>First-round 1% lows at least this much worse (percent) stop a candidate, however quiet the PC.</summary>
    public const double FutileLow1Pct = 10.0;
    /// <summary>How many standard deviations of one round's difference the first round must be off by (see <see cref="Futile"/>).</summary>
    public const double FutileSigmas = 3.0;

    /// <summary>
    /// Why candidate <paramref name="c"/> gets no more rounds after its first one, or null. A win needs it faster in every
    /// round (all but one from three on), or 1% lows clearly better in every round (see <see cref="DecisionRule"/>), so a
    /// candidate whose first round was slower has next to no way left. Checked on the 33 sessions users sent in (245 candidates
    /// with two or more rounds): 132 were no faster in their first round without 1% lows that made up for it, and none of them
    /// won; stopping the 100 that were 0.5% slower or more saves 204 runs, about 6 per session. Those runs go to the gains that
    /// are nearly certain instead (<see cref="DecisionOptions.MaxCertainRounds"/>).
    /// <para>
    /// "Clearly slower" is a verdict (1.5% or more and beyond the round's own 95% margin), "not faster" is none: the setting
    /// stays as it was. The final check always runs its rounds, and a test the player asked for only stops at 3% and three
    /// times what a round varies by.
    /// </para>
    /// </summary>
    private (Verdict Verdict, string Reason)? Futile(ComparisonRecord rec, TuneConfig baseline, TuneConfig c, double? leastPct = null)
    {
        var runs = rec.RunIndexes.Where(i => i >= 1 && i <= _s.Runs.Count).Select(i => _s.Runs[i - 1]).Where(r => r.Valid && r.Stats != null).ToList();
        var basePts = runs.Where(r => r.ConfigHash == baseline.Hash)
                          .Select(r => new BaselinePoint(r.TimeSec, r.Stats!.AvgFps, r.Stats.Low1Fps, r.Stats.Low01Fps)).ToList();
        var mine = runs.Where(r => r.ConfigHash == c.Hash).ToList();
        if (mine.Count != 1 || basePts.Count < 2) return null;
        var r1 = mine[0];
        var d = Interpolation.Delta(r1.Index, r1.TimeSec, r1.Stats!.AvgFps, r1.Stats.Low1Fps, r1.Stats.Low01Fps, basePts);
        // Only a round with a baseline run on each side: one side alone is not the drift-free comparison the rule uses.
        if (d.Basis != "interp") return null;
        return FutileWhy(d, CurrentNoise(rec), _o.Decision, search: _nearMisses && _o.Decision is { ConfirmMarginalWins: true, StopNotFaster: true }, leastPct);
    }

    /// <summary>The rule of <see cref="Futile"/> for one first-round difference <paramref name="d"/> (public for the tests).</summary>
    public static (Verdict Verdict, string Reason)? FutileWhy(RoundDelta d, NoiseEstimate noise, DecisionOptions o, bool search, double? leastPct = null)
    {
        // One round's difference varies by about 1.22 times the per-run noise (the candidate run and the interpolated baseline).
        double sigma = 1.25 * noise.AvgPct;
        double avgLimit = search ? Math.Max(FutileAvgPct, 1.96 * sigma) : Math.Max(FutileTestAvgPct, FutileSigmas * sigma);
        double lowScale = noise.Low1Pct > o.NoiseReferenceLow1Pct ? noise.Low1Pct / o.NoiseReferenceLow1Pct : 1.0;
        double lowLimit = Math.Max(FutileLow1Pct, 2 * o.MaxLow1LossPct * lowScale + FutileSigmas * 1.25 * noise.Low1Pct);
        string Num(double v) => DecisionRule.Fmt(v);
        if (d.DAvgPct <= -avgLimit && d.DLow1Pct < o.LowsWinPct * lowScale)
            return (Verdict.Loss, $"clearly slower in the first round ({Num(d.DAvgPct)} avg, {Num(d.DLow1Pct)} 1% lows)");
        if (d.DLow1Pct <= -lowLimit)
            return (Verdict.Loss, $"clearly worse 1% lows in the first round ({Num(d.DLow1Pct)} 1% lows, {Num(d.DAvgPct)} avg)");
        if (search && d.DAvgPct <= -NotFasterAvgPct * Math.Max(1, noise.AvgPct) && d.DLow1Pct < NotFasterLow1Pct * lowScale)
            return (Verdict.Tie, $"not faster in the first round ({Num(d.DAvgPct)} avg, {Num(d.DLow1Pct)} 1% lows)");
        if (leastPct is double least && d.DAvgPct < least * Math.Max(1, noise.AvgPct) && d.DLow1Pct < o.LowsWinPct * lowScale)
            return (Verdict.Tie, $"hardly faster in the first round ({Num(d.DAvgPct)} avg, {Num(d.DLow1Pct)} 1% lows)");
        return null;
    }

    /// <summary>The session's noise estimate from the finished comparisons and <paramref name="current"/>.</summary>
    private NoiseEstimate CurrentNoise(ComparisonRecord? current)
        => _o.FixedNoise ?? MeasureNoise(_s, current, _o.Decision.NoisePriorWeight);

    /// <summary>
    /// The run-to-run noise of session <paramref name="s"/>: every comparison's repeated runs of the same config
    /// (see <see cref="SessionNoise"/>), plus <paramref name="current"/> while it is still being measured.
    /// </summary>
    public static NoiseEstimate MeasureNoise(TuneState s, ComparisonRecord? current = null, double priorWeight = SessionNoise.PriorWeight)
    {
        var obs = new List<SessionNoise.Observation>();
        foreach (var rec in s.Comparisons.Where(c => !ReferenceEquals(c, current)).Append(current))
            if (rec != null) obs.AddRange(NoiseObservations(s, rec));
        return SessionNoise.Estimate(obs, priorWeight);
    }

    /// <summary>Observations the earlier comparisons must give before a quiet PC lowers the thresholds.</summary>
    public const int MinQuietSamples = 6;

    /// <summary>The noise of the comparisons finished before <paramref name="current"/> (without its runs).</summary>
    public static NoiseEstimate MeasureNoiseBefore(TuneState s, ComparisonRecord current, double priorWeight = SessionNoise.PriorWeight)
    {
        var obs = new List<SessionNoise.Observation>();
        foreach (var rec in s.Comparisons.Where(c => !ReferenceEquals(c, current)))
            obs.AddRange(NoiseObservations(s, rec));
        return SessionNoise.Estimate(obs, priorWeight);
    }

    /// <summary>Repeated runs of the same config in one comparison (see <see cref="SessionNoise"/>).</summary>
    private static IEnumerable<SessionNoise.Observation> NoiseObservations(TuneState s, ComparisonRecord rec)
    {
        var runs = rec.RunIndexes.Where(i => i >= 1 && i <= s.Runs.Count).Select(i => s.Runs[i - 1])
                                 .Where(r => r.Valid && r.Stats != null).ToList();
        // The runs the others are interpolated between: the baseline's, or the only candidate's when it ran around it.
        bool Outer(RunRecord r) => (r.ConfigHash == rec.Baseline.Hash) != rec.CandidateAround;
        var basePts = runs.Where(Outer).OrderBy(r => r.TimeSec)
                          .Select(r => new BaselinePoint(r.TimeSec, r.Stats!.AvgFps, r.Stats.Low1Fps, r.Stats.Low01Fps)).ToList();
        if (basePts.Count == 0) return Enumerable.Empty<SessionNoise.Observation>();
        var obs = SessionNoise.FromBaselines(basePts).ToList();
        foreach (var g in runs.Where(r => !Outer(r)).GroupBy(r => r.ConfigHash))
        {
            var deltas = g.Select(r => Interpolation.Delta(r.Index, r.TimeSec, r.Stats!.AvgFps, r.Stats.Low1Fps, r.Stats.Low01Fps, basePts)).ToList();
            obs.AddRange(SessionNoise.FromCandidate(deltas, basePts));
        }
        return obs;
    }

    /// <summary>
    /// Before the first measured run of each graphics API: the Vulkan shader warm-up (when the cache is not known to be
    /// warm), then one unmeasured launch per API that has not run yet. The first run after a cold start is often
    /// slower, and an API's first launch compiles its shaders; neither should count against it.
    /// </summary>
    /// <returns>APIs the game could not run (warm-up launch failed every attempt, or another API ran), with the reason.</returns>
    private async Task<Dictionary<GraphicsApi, string>> EnsureReadyAsync(TuneConfig baseline, IReadOnlyList<TuneConfig> cands, CancellationToken ct)
    {
        var unusable = new Dictionary<GraphicsApi, string>();
        var all = new[] { baseline }.Concat(cands).ToList();
        var vulkan = all.FirstOrDefault(c => c.Api == GraphicsApi.Vulkan);
        if (vulkan != null && !_o.SkipShaderWarmup && !_o.ShaderCacheWarm && !_s.ShaderWarmupDone)
        {
            _ui.Section("Vulkan shader warm-up", "one pass over every room, role, item and effect (~8 min), so shader compiles don't slow down the measured runs");
            bool ok = await _exec.ShaderWarmupAsync(vulkan, ct);
            if (ok)
            {
                _s.ShaderWarmupDone = true;
                // The warm-up counts as Vulkan's first launch, unless none of its frames could be read: then the usual
                // unmeasured launch checks that before any measured run does (see the NoFrames case below).
                if (_exec.WarmupReadFrames != false) _launched.Add(GraphicsApi.Vulkan);
                else _ui.Note("none of the game's frames could be read during the shader warm-up: one short launch checks that again");
                Save();
            }
            else
            {
                _ui.Warn("Shader warm-up did not finish; the first Vulkan runs may contain compile hitches.");
            }
        }

        foreach (var cfg in all.GroupBy(c => c.Api).Select(g => g.First()))
        {
            if (_launched.Contains(cfg.Api)) continue;
            // Already failed every warm-up launch in this session: not tried again (the comparison that follows would).
            if (_unusable.TryGetValue(cfg.Api, out var before))
            {
                unusable[cfg.Api] = before;
                continue;
            }
            string? why = null;
            int startupRetries = 0, crashes = 0;
            bool hooksRetried = false;
            for (int attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                await _exec.WaitForQuietPcAsync(ct);
                int tries = attempt + startupRetries + (hooksRetried ? 1 : 0);
                var req = new RunRequest { Index = _s.Runs.Count + 1, Purpose = RunPurpose.Throwaway, Phase = "warmup", Role = "throwaway", Attempt = tries };
                int done = _s.Runs.Count(r => r.Counted);
                var progress = new RunProgress("warmup", 0, 0, cfg, "warmup", 0, 0, tries, Eta())
                {
                    OverallDone = done,
                    OverallTotal = done + Math.Max(1, _blockTotal - _blockIndex) + _futureRunsEstimate,
                };
                _ui.RunStarted(progress);
                var o = await _exec.RunAsync(cfg, req, ct);
                AddRecord(cfg, req, o, counted: false, "warmup");
                _ui.RunFinished(progress, o, null);
                if (o.Ok) { why = null; break; }
                why = o.FailReason ?? "warm-up launch failed";
                if (o.Fatal) throw new TuneAbortedException(why);
                if (o.Rejected) break;   // another API or mode ran: launching again will not change that
                // No frames read twice: the capture can't read this API's frames on this PC (1.6 on an Intel Arc B580 with
                // Vulkan: three 2-minute runs, then the tune stopped). The API is set aside instead, like one that can't run.
                if (o.NoFrames)
                {
                    if (attempt >= 2) { _noFrames.Add(cfg.Api); break; }
                    _ui.Warn($"Warm-up launch: {why} Trying once more.");
                    await CooldownAsync(ct);
                    continue;
                }
                // Another API than the baseline's crashing as the game starts, twice: its driver can't run it here.
                if (cfg.Api != baseline.Api && IsDriverCrash(o) && !OtherApisFailedToStart(cfg.Api) && ++crashes >= 2) break;
                if (o.HooksClosed && !hooksRetried)
                {
                    // The programs whose hooks were in the game are closed now: one more try that does not count.
                    hooksRetried = true;
                    attempt--;
                    _ui.Warn($"Warm-up launch failed ({why}); trying again without them.");
                    await CooldownAsync(ct);
                    continue;
                }
                // The baseline's API is the one the comparison cannot do without: a launch that closed while loading (often a
                // spell of such failures, with any settings) is tried again a few more times before the API counts as unusable.
                // Not a crash that went through an overlay or capture hook: that happens every time until the program is closed.
                if (o.StartupFailure && o.CrashHooks is not { Count: > 0 } && startupRetries < MaxStartupRetries &&
                    (StartupFailuresAreTheEnvironment() || cfg.Api == baseline.Api))
                {
                    startupRetries++;
                    attempt--;
                    await StartupRetryAsync(startupRetries, "The warm-up launch", why, ct);
                    continue;
                }
                if (attempt < MaxAttempts)
                {
                    _ui.Warn($"Warm-up launch failed ({why}); retrying ({attempt + 1} of {MaxAttempts}).");
                    await CooldownAsync(ct);
                }
            }
            if (why == null) _launched.Add(cfg.Api);
            else unusable[cfg.Api] = _unusable[cfg.Api] = why;
        }
        return unusable;
    }

    /// <summary>APIs whose warm-up launches all failed in this session, with the reason (see <see cref="EnsureReadyAsync"/>).</summary>
    private readonly Dictionary<GraphicsApi, string> _unusable = new();

    /// <summary>Of <see cref="_unusable"/>: the APIs the game ran with, but whose frames could not be read.</summary>
    private readonly HashSet<GraphicsApi> _noFrames = new();

    /// <summary>"could not run" or, for an API whose frames could not be read, "could not measure".</summary>
    private string CouldNot(GraphicsApi api) => _noFrames.Contains(api) ? "could not measure" : "could not run";

    /// <summary>
    /// The game crashed (or a fatal error check stopped it) before it began to connect to the benchmark server: where a
    /// graphics API the GPU driver can't run fails (Vulkan on an AMD Radeon RX 6600, in amdvlk64.dll). Not with a capture hook
    /// in the crash: the driver it ends in is then only where the hook's call went.
    /// </summary>
    private static bool IsDriverCrash(RunOutcome o)
        => o.StartupFailure && o.BeforeConnect && o.CrashHooks is not { Count: > 0 } &&
           (o.CrashModule != null || o.CrashCode != null || o.ExitCode is int ec && (uint)ec >= 0xC0000000u);

    /// <summary>
    /// A launch with another graphics API than <paramref name="api"/> failed to start in this session: then a crash as the
    /// game starts can be the PC's (an overlay, a spell of failed launches), not the driver's, and gets the usual retries.
    /// </summary>
    private bool OtherApisFailedToStart(GraphicsApi api) => _s.Runs.Any(r => r.StartupFailure && r.Config.Api != api);

    /// <summary>Attempts for a run the comparison cannot do without (baselines, warm-up launches, final check).</summary>
    private const int MaxAttempts = 3;

    private Task CooldownAsync(CancellationToken ct)
        => _o.RetryCooldownSeconds > 0 ? Task.Delay(TimeSpan.FromSeconds(_o.RetryCooldownSeconds), ct) : Task.CompletedTask;

    private string? _lastFailReason;
    /// <summary>Why the last candidate was dropped, for the console ("the game failed twice with this setting (...)").</summary>
    private string _lastDropWhy = "";

    /// <summary>
    /// How many times one run is measured again because something outside the game slowed it down (see
    /// <see cref="DisturbedWhy"/>). The next one is counted, with a note: the PC stays busy, and the tune must go on.
    /// </summary>
    public const int MaxDisturbedRepeats = 2;

    /// <summary>
    /// How many times in a row one run may lose the game window's focus (see <see cref="RunOutcome.FocusLost"/>) before
    /// the tune stops to be resumed later: each time it waits for the PC to be left alone first.
    /// </summary>
    public const int MaxFocusLosses = 6;

    /// <summary>A frame at least this long (ms) is a freeze the console names when a run is measured again.</summary>
    private const double FreezeMs = 250;

    /// <summary>
    /// Extra tries for a run whose game failed before the benchmark started (<see cref="RunOutcome.StartupFailure"/>:
    /// it closed or crashed while starting or loading the map, or did not join in time) once the session has seen
    /// that with settings that run fine. Such failures are the PC's, Steam's or the login servers', not the setting's:
    /// in three real tunes 6-15% of launches failed that way, in spells (5 in a row) and one by one, and two tries per
    /// candidate dropped settings that had already measured fine and stopped a tune. Each retry waits longer
    /// (<see cref="StartupPause"/>), since the failures come in spells: with the tries, a run outlasts 7 failed launches
    /// in a row and about 4 minutes of waiting.
    /// </summary>
    public const int MaxStartupRetries = 4;

    /// <summary>The wait before startup retry n (1-based): 15, 30, 60, 120 s with the default 5 s cooldown.</summary>
    private TimeSpan StartupPause(int retry) => TimeSpan.FromSeconds(_o.RetryCooldownSeconds * 3 * (1 << Math.Clamp(retry - 1, 0, 4)));

    /// <summary>Says why a launch that failed before the benchmark started is tried again, then waits <see cref="StartupPause"/>.</summary>
    private async Task StartupRetryAsync(int retry, string what, string? reason, CancellationToken ct)
    {
        var pause = StartupPause(retry);
        // A run the tune can't do without (a baseline, the final check) is retried before such a spell has been seen too.
        string why = StartupFailuresAreTheEnvironment()
            ? "The game does that on this PC with settings that run fine too, so this doesn't count against the setting"
            : "The tune needs this run, so it doesn't count against the setting";
        _ui.Warn($"{what} failed before the benchmark started ({reason}). {why}; trying again" +
                 (pause > TimeSpan.Zero ? $" in {pause.TotalSeconds:0} s." : "."));
        if (pause > TimeSpan.Zero) await Task.Delay(pause, ct);
    }

    /// <summary>The launch got the game going: it measured, or failed only after the benchmark scene was ready.</summary>
    private static bool LaunchedFine(RunRecord r) => r.FailReason == null || r.Stats != null || r.Disturbed;

    /// <summary>
    /// True once the game has failed before the benchmark started with settings that also ran fine in this session:
    /// startup failures are then the environment's and count against no setting.
    /// </summary>
    private bool StartupFailuresAreTheEnvironment()
    {
        var fine = _s.Runs.Where(LaunchedFine).Select(r => r.ConfigHash).ToHashSet();
        return _s.Runs.Any(r => r.StartupFailure && fine.Contains(r.ConfigHash));
    }

    /// <summary>
    /// One unmeasured launch with settings that are known to run (the comparison's baseline), after a candidate
    /// failed to start twice before anything else had: a setting the game cannot start with fails alone, a spell of
    /// failed launches fails this too. Returns true when it failed.
    /// </summary>
    private async Task<bool> ControlLaunchFailsAsync(TuneConfig control, string phase, string comparisonId, CancellationToken ct)
    {
        _ui.Note($"checking that the game still starts with the settings that ran before ({control.ShortName}), " +
                 "to tell a setting the game cannot start with from a spell of failed launches");
        await CooldownAsync(ct);
        await _exec.WaitForQuietPcAsync(ct);
        var req = new RunRequest { Index = _s.Runs.Count + 1, Purpose = RunPurpose.Throwaway, Phase = phase, Role = "control", Attempt = 1 };
        int done = _s.Runs.Count(r => r.Counted);
        var progress = new RunProgress(phase, 0, 0, control, "control", 0, 0, 1, Eta())
        {
            OverallDone = done,
            OverallTotal = done + Math.Max(1, _blockTotal - _blockIndex) + _futureRunsEstimate,
        };
        _ui.RunStarted(progress);
        var o = await _exec.RunAsync(control, req, ct);
        AddRecord(control, req, o, counted: false, comparisonId);
        _ui.RunFinished(progress, o, null);
        if (o.Fatal) throw new TuneAbortedException(o.FailReason ?? "run failed");
        return !o.Ok;
    }

    /// <summary>Set with <see cref="_lastDropWhy"/>: the candidate was dropped because the game kept failing to start on this PC.</summary>
    private bool _lastDropEnvironment;

    /// <summary>
    /// One counted run. A failed run is retried after a short pause: a candidate the comparison may drop gets two
    /// tries, everything else three. A candidate the game does not run as requested, or that limits the frame rate by
    /// itself, is dropped at once; a failure of the environment (a frame-rate limit outside the game, files) stops the tune.
    /// A run that measured fine but was slowed down by something outside the game is not counted and is measured again
    /// (at most <see cref="MaxDisturbedRepeats"/> times); that uses none of the tries, since the settings did nothing wrong.
    /// Neither does a launch that failed before the benchmark started once the session has seen that with settings that
    /// run fine (at most <see cref="MaxStartupRetries"/> times, see <see cref="StartupFailuresAreTheEnvironment"/>); a
    /// candidate that fails to start twice before that is only dropped if the game still starts without it
    /// (<see cref="ControlLaunchFailsAsync"/>).
    /// </summary>
    private async Task<RunRecord?> RunCountedAsync(TuneConfig config, string phase, string comparisonId, string role, int round,
        ComparisonRecord rec, CancellationToken ct, bool tolerateFailure = false, int? rounds = null)
    {
        string? lastReason = null;
        bool droppable = tolerateFailure && role == "candidate";
        int maxAttempts = droppable ? 2 : MaxAttempts;
        int repeats = 0, startupRetries = 0, focusLosses = 0, driverCrashes = 0;
        bool lastStartup = false, controlled = false, hooksRetried = false;
        DisturbanceFinding? lastDip = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await _exec.WaitForQuietPcAsync(ct);
            int tries = attempt + repeats + startupRetries + focusLosses + (hooksRetried ? 1 : 0);
            var req = new RunRequest { Index = _s.Runs.Count + 1, Purpose = RunPurpose.Measure, Phase = phase, Role = role, Attempt = tries };
            int done = _s.Runs.Count(r => r.Counted);
            var progress = new RunProgress(phase, _blockIndex + 1, _blockTotal, config, role, round, rounds ?? _o.Rounds, tries, Eta())
            {
                OverallDone = done,
                OverallTotal = done + Math.Max(1, _blockTotal - _blockIndex) + _futureRunsEstimate,
                Baseline = rec.Baseline,
            };
            _ui.RunStarted(progress);
            var outcome = await _exec.RunAsync(config, req, ct);
            if (outcome.Ok && outcome.Stats != null)
            {
                var (why, dip) = DisturbedWhy(config, outcome, lastDip);
                if (why != null && repeats < MaxDisturbedRepeats)
                {
                    outcome.Ok = false;
                    outcome.Disturbed = true;
                    outcome.FailReason = why;
                    lastDip = dip;
                }
                else if (why != null && outcome.ScreenFellBack)
                {
                    // It never gets exclusive full screen here: every run is borderless then, so they still compare.
                    _noExclusive = true;
                    string note = $"the game could not switch to exclusive full screen {repeats + 1} times in a row (a window that stays in front?), so " +
                                  "DirectX 11 is measured in borderless full screen in this session";
                    outcome.Notes.Add(note);
                    if (!_s.Notes.Contains(note)) _s.Notes.Add(note);
                }
                else if (why != null)
                {
                    outcome.Notes.Add($"counted although {why}: the {Ordinal(repeats + 1)} run of these settings in a row that was " +
                                      "slowed down, so the PC stays busy. Close other programs if this keeps happening");
                }
            }
            var record = AddRecord(config, req, outcome, counted: outcome.Ok, comparisonId);
            double? provisional = null;
            if (outcome.Ok && role == "candidate")
            {
                var prevBase = rec.RunIndexes.Select(i => _s.Runs[i - 1]).LastOrDefault(r => r.Valid && r.ConfigHash == rec.Baseline.Hash);
                if (prevBase?.Stats != null && record.Stats != null)
                    provisional = Interpolation.Pct(record.Stats.AvgFps, prevBase.Stats.AvgFps);
            }
            _ui.RunFinished(progress, outcome, provisional);
            if (outcome.Ok)
            {
                rec.RunIndexes.Add(record.Index);
                _blockIndex++;
                AnnounceGpuLimit(record);
                return record;
            }
            if (outcome.Disturbed)
            {
                repeats++;
                attempt--;   // measured again without using up a try
                _ui.Warn($"Run not counted: {outcome.FailReason}. Measuring it again.");
                await CooldownAsync(ct);
                continue;
            }
            if (outcome.FocusLost)
            {
                // Someone used the PC or a program came to the front: the setting did nothing wrong. (1.4 held it against
                // the setting: twice in a row dropped it as one "the game could not run".)
                if (++focusLosses > MaxFocusLosses)
                    throw new TuneAbortedException($"the game window kept losing focus ({outcome.FailReason}). Runs need the game in front and the PC " +
                                                   "left alone; resume the tune (option R) when it can be");
                attempt--;
                _ui.Warn($"Run not counted: {outcome.FailReason}. It says nothing about the setting; measuring it again once the PC is left alone.");
                await _exec.WaitForIdleUserAsync(ct);
                continue;
            }
            if (outcome.HooksClosed && !hooksRetried)
            {
                // The programs whose hooks were in the game are closed now: the next try runs without them, and this one
                // says nothing about the setting.
                hooksRetried = true;
                attempt--;
                _ui.Warn($"Run failed ({outcome.FailReason}); not counted, trying again without them.");
                await CooldownAsync(ct);
                continue;
            }
            lastReason = outcome.FailReason;
            // A frame-rate limit found with a candidate only, while the baseline runs pass it, comes from that setting:
            // drop it. Every other fatal failure is the environment and stops the tune.
            if (outcome.Fatal && !(droppable && outcome.Capped && !HoldsBaselineToo(rec, outcome)))
                throw new TuneAbortedException(lastReason ?? "run failed");
            if (outcome.Rejected || outcome.Capped)
            {
                if (droppable)
                {
                    _lastFailReason = outcome.Capped ? "the frame rate was held at a limit with this setting" : lastReason;
                    _lastDropWhy = outcome.Capped
                        ? "the frame rate was held at a limit with this setting but not without it"
                        : $"the game did not run this setting as requested ({lastReason})";
                    _lastDropEnvironment = false;
                    return null;
                }
                throw new TuneAbortedException(lastReason ?? "the game did not run the config as requested");
            }
            lastStartup = outcome.StartupFailure;
            // A graphics API the game crashes with as it starts, twice in a row, while the baseline's API started fine: the
            // GPU driver can't run it here (1.6: Vulkan on an AMD Radeon RX 6600 failed 7 times in a row this way, retried
            // with growing pauses for 5 minutes, because one warm-up launch had got through).
            if (droppable && config.Api != rec.Baseline.Api && IsDriverCrash(outcome) && !OtherApisFailedToStart(config.Api))
            {
                if (++driverCrashes >= 2)
                {
                    _lastFailReason = lastReason;
                    _lastDropWhy = $"the game failed twice in a row as it started with {config.Api.DisplayName()} ({lastReason}), " +
                                   $"while {rec.Baseline.Api.DisplayName()} started fine";
                    _lastDropEnvironment = false;
                    return null;
                }
                _ui.Warn($"Run failed ({lastReason}); not counted, trying once more.");
                await CooldownAsync(ct);
                attempt--;
                continue;
            }
            if (outcome.StartupFailure && outcome.CrashHooks is not { Count: > 0 } && startupRetries < MaxStartupRetries)
            {
                // A run the comparison can't do without (a baseline, Northwood's stock config in the final check) is never
                // dropped, so a launch of it that failed before the benchmark started is the environment's as well: it is
                // tried again with growing pauses instead of stopping the tune after three (1.7: with the fine-tuning checks
                // gone, the final check can be the first time a launch fails).
                bool environment = StartupFailuresAreTheEnvironment() || !droppable;
                if (!environment && droppable && attempt == maxAttempts && !controlled)
                {
                    controlled = true;
                    environment = await ControlLaunchFailsAsync(rec.Baseline, phase, comparisonId, ct);
                    if (!environment)
                    {
                        // The game starts without it: one last try, so a launch that fails now and then is not
                        // taken for a setting the game cannot start with (twice in a row: 2% at a 15% failure rate).
                        maxAttempts++;
                        _ui.Warn("The game started fine without this setting; one last try with it.");
                        await CooldownAsync(ct);
                        continue;
                    }
                }
                if (environment)
                {
                    startupRetries++;
                    attempt--;   // not held against the setting
                    await StartupRetryAsync(startupRetries, "The run", lastReason, ct);
                    continue;
                }
            }
            if (attempt < maxAttempts)
            {
                _ui.Warn($"Run failed ({lastReason}); not counted, retrying ({attempt + 1} of {maxAttempts}).");
                await CooldownAsync(ct);
            }
        }
        int failures = maxAttempts + startupRetries;
        bool spell = lastStartup && StartupFailuresAreTheEnvironment();
        if (droppable)
        {
            _lastFailReason = spell ? $"the game failed to start {failures} times in a row ({lastReason}), " +
                                      "also with settings that run fine, so this says nothing about the setting"
                                    : lastReason;
            _lastDropEnvironment = spell;
            _lastDropWhy = spell
                ? $"not measured: the game failed to start {failures} times in a row ({lastReason}), and it does that on this PC " +
                  "with settings that run fine too, so this says nothing about the setting"
                : $"the game failed {(failures == 2 ? "twice" : $"{failures} times")} with this setting ({lastReason})" +
                  (controlled ? " but started fine without it" : "");
            return null;
        }
        throw new TuneAbortedException($"the run failed {failures} times in a row: {lastReason}" +
            (spell ? ". The game keeps failing to start on this PC right now (also with settings that ran fine); option R resumes the tune later" : ""));
    }

    /// <summary>
    /// The limit a candidate's run was held at holds the baseline too: next to none of the baseline runs' seconds are
    /// faster than it. Then it is the PC's (the GPU driver, RivaTuner), and only shows with the candidate because that is
    /// the faster setting and reaches it more often: dropping the setting for it would throw a win away.
    /// </summary>
    private bool HoldsBaselineToo(ComparisonRecord rec, RunOutcome o)
    {
        if (o.CapFps is not double cap) return false;
        var baseline = rec.RunIndexes.Select(i => _s.Runs[i - 1])
                          .Where(r => r.Valid && r.ConfigHash == rec.Baseline.Hash && r.FramesPerSecond is { Length: > 0 }).ToList();
        return baseline.Count > 0 && baseline.All(r => r.FramesPerSecond!.Count(f => f > cap * 1.02 + 1) <= r.FramesPerSecond!.Length / 20);
    }

    private RunRecord AddRecord(TuneConfig config, RunRequest req, RunOutcome o, bool counted, string comparisonId)
    {
        if (_s.TimeZeroUtc == default) _s.TimeZeroUtc = o.StartUtc == default ? DateTime.UtcNow : o.StartUtc;
        var mid = o.MeasureMidUtc == default ? o.EndUtc : o.MeasureMidUtc;
        var r = new RunRecord
        {
            Index = _s.Runs.Count + 1,
            Phase = req.Phase,
            ComparisonId = comparisonId,
            Role = req.Role,
            Config = config,
            ConfigHash = config.Hash,
            Valid = o.Ok && o.Stats != null,
            Counted = counted && o.Ok,
            FailReason = o.FailReason,
            Attempt = req.Attempt,
            TimeSec = mid == default ? 0 : (mid - _s.TimeZeroUtc).TotalSeconds,
            StartUtc = o.StartUtc,
            EndUtc = o.EndUtc,
            Stats = o.Stats,
            FocusPct = o.FocusPct,
            GpuBusyPct = o.GpuBusyPct,
            MainThreadCpuPct = o.MainThreadCpuPct,
            ProcessCpuCores = o.ProcessCpuCores,
            CaptureSource = o.CaptureSource,
            RunDir = o.RunDir,
            ContinuityToken = _continuity,
            FramesPerSecond = o.FramesPerSecond,
            BackgroundCores = o.BackgroundCores is double bg ? Math.Round(bg, 2) : null,
            ServerCores = o.ServerCores is double sc ? Math.Round(sc, 2) : null,
            Disturbed = o.Disturbed,
            CourseRatio = o.CourseRatio is double cr ? Math.Round(cr, 3) : null,
            StartupFailure = o.StartupFailure,
            ExitCode = o.ExitCode,
            CrashModule = o.CrashModule,
            CrashCode = o.CrashCode,
            CrashSource = o.CrashSource,
            CpuLimit = o.CpuLimit,
            CrashNote = o.CrashNote,
            PriorityOther = o.PriorityOther,
            PriorityBy = string.IsNullOrEmpty(o.PriorityBy) ? null : o.PriorityBy,
            PriorityResets = o.PriorityOther != null ? o.PriorityResets : null,
            PriorityPartial = o.PriorityPartial,
            CpuMhz = o.CpuMhz is double mhz ? Math.Round(mhz) : null,
            FocusLost = o.FocusLost,
            FocusLostTo = o.FocusLostTo,
            PriorityLeft = o.PriorityLeft,
            Hooks = o.Hooks is { Count: > 0 } hooks ? hooks : null,
            CrashHooks = o.CrashHooks is { Count: > 0 } crashHooks ? crashHooks : null,
            LayersKeptOut = o.LayersKeptOut is { Count: > 0 } keptOut ? keptOut : null,
            LayersKeptOutBy = o.LayersKeptOutBy is { Count: > 0 } keptOutBy ? keptOutBy : null,
            Frozen = o.Frozen,
            CapFps = o.CapFps,
            Screen = o.Screen.Length > 0 ? o.Screen : null,
        };
        if (req.Purpose == RunPurpose.Throwaway) r.Valid = false;
        // The versions the benchmark actually ran: detection reads the Player.log of the last time the game was played,
        // which can be from another build (a beta branch played before switching back).
        if (_s.Profile.Game is { } game)
        {
            if (o.GameVersion.Length > 0) game.GameVersion = o.GameVersion;
            if (o.UnityVersion.Length > 0) game.UnityVersion = o.UnityVersion;
        }
        _s.Runs.Add(r);
        Save();
        return r;
    }

    // ---- disturbed runs ----------------------------------------------------------------------------

    /// <summary>The game never got exclusive full screen in this session: its runs count in borderless full screen (see <see cref="RunOutcome.ScreenFellBack"/>).</summary>
    private bool _noExclusive;

    /// <summary>Other programs may use this much more CPU than in the runs just before (cores; at least 6% of the CPU's threads).</summary>
    public const double BackgroundStepCores = 0.75;

    /// <summary>
    /// Why a run that measured fine says nothing about its settings, or null. Three independent signs:
    /// <list type="bullet">
    /// <item>it was meant for exclusive full screen but ran borderless (see <see cref="RunOutcome.ScreenFellBack"/>);</item>
    /// <item>its frame rate fell clearly below the usual course of the same settings' earlier runs for a while (see
    /// <see cref="Disturbance"/>), unless the previous try of this run (<paramref name="previousDip"/>) dipped at the same
    /// moment: a dip that comes back at the same moment comes with the settings, not from the PC;</item>
    /// <item>other programs used clearly more CPU during its measurement than during the last runs with the same graphics
    /// API (a scan, an update, Windows' crash reporting...). A load that stays is the PC's new normal after two runs.</item>
    /// </list>
    /// </summary>
    private (string? Why, DisturbanceFinding? Dip) DisturbedWhy(TuneConfig config, RunOutcome o, DisturbanceFinding? previousDip)
    {
        if (o.ScreenFellBack && !_noExclusive) return ("the game could not switch to exclusive full screen as it started and ran in borderless full screen instead", null);
        string top = string.IsNullOrWhiteSpace(o.BackgroundTop) ? "" : $" (busiest: {o.BackgroundTop})";
        // The course of these settings' earlier runs; for new settings, of other settings with the same graphics API.
        var counted = _s.Runs.Where(r => r.Valid && r.Counted && r.FramesPerSecond is { Length: > 0 }).ToList();
        var same = counted.Where(r => r.ConfigHash == config.Hash).TakeLast(Disturbance.MaxReferences).Select(r => (IReadOnlyList<int>)r.FramesPerSecond!).ToList();
        var other = counted.Where(r => r.ConfigHash != config.Hash && r.Config.Api == config.Api).TakeLast(Disturbance.MaxReferences)
                           .Select(r => (IReadOnlyList<int>)r.FramesPerSecond!).ToList();
        // A PC whose frame rate wobbles more than the reference PC's gets wider limits (from its own counted runs).
        double calibration = Disturbance.Calibration(counted.Where(r => r.CourseRatio is double).Select(r => r.CourseRatio!.Value));
        bool own = same.Count > 0;
        double factor = own ? 1.0 : Disturbance.OtherSettingsFactor;
        var assessed = own ? Disturbance.Assess(o.FramesPerSecond, same, factor)
            : other.Count > 0 ? Disturbance.Assess(o.FramesPerSecond, other, factor)
            : null;
        o.CourseRatio = assessed?.Ratio;
        var dip = assessed is { } a && a.Ratio > calibration ? a.Worst with { OtherSettings = !own } : null;
        if (dip != null)
        {
            if (previousDip != null && dip.SameMomentAs(previousDip))
            {
                o.Notes.Add(string.Create(CultureInfo.InvariantCulture,
                    $"the frame rate dipped {dip.DeficitPct:0}% at {dip.StartSec}-{dip.EndSec} s, at the same moment as in the previous try of " +
                    $"these settings: the dip comes with them, so the run is counted"));
                return (null, dip);
            }
            string with = (dip.References == 1 ? "the earlier run" : $"{dip.References} earlier runs") +
                          (dip.OtherSettings ? " of other settings with this graphics API" : " of these settings");
            // A single long frame (a stall of the game, a driver or Windows) is the usual cause of a short dip: say so.
            string freeze = o.Stats is { MaxMs: >= FreezeMs } st ? string.Create(CultureInfo.InvariantCulture, $"; its longest frame took {st.MaxMs:0} ms") : "";
            return (string.Create(CultureInfo.InvariantCulture,
                $"something slowed it down: the frame rate was {dip.DeficitPct:0}% below its usual course for {dip.LengthSec} s " +
                $"({dip.StartSec}-{dip.EndSec} s into the measurement, compared with {with}{freeze}){top}"), dip);
        }
        if (o.BackgroundCores is double bg)
        {
            var before = _s.Runs.Where(r => r.Stats != null && r.BackgroundCores is double && r.Config.Api == config.Api && r.Role != "throwaway")
                                .TakeLast(3).Select(r => r.BackgroundCores!.Value).ToList();
            if (before.Count >= 2)
            {
                double usual = Median(before);
                double step = Math.Max(BackgroundStepCores, 0.06 * Math.Max(1, P.Cpu.Threads));
                if (bg > usual + step)
                    return (string.Create(CultureInfo.InvariantCulture,
                        $"other programs used {bg:0.0} CPU cores during the measurement, against {usual:0.0} in the runs before it{top}"), null);
            }
        }
        return (null, null);
    }

    private static double Median(IReadOnlyList<double> values)
    {
        var v = values.OrderBy(x => x).ToList();
        int m = v.Count / 2;
        return v.Count % 2 == 1 ? v[m] : (v[m - 1] + v[m]) / 2.0;
    }

    private static string Ordinal(int n) => n switch { 1 => "first", 2 => "second", 3 => "third", 4 => "fourth", _ => n + "th" };

    private void Checkpoint(TuneConfig best, string phase)
    {
        _s.Best = best;
        _s.CurrentPhase = phase + "-done";
        Save();
    }

    private void Save() => _store.Save(_s);

    // ---- ETA -------------------------------------------------------------------------------------

    private TimeSpan? Eta()
    {
        int remaining = Math.Max(0, _blockTotal - _blockIndex) + _futureRunsEstimate;
        var durations = _s.Runs.Where(r => r.EndUtc > r.StartUtc && r.StartUtc != default)
                               .Select(r => (r.EndUtc - r.StartUtc).TotalSeconds)
                               .Where(s => s > 20 && s < 900)
                               .ToList();
        double per = durations.Count > 0 ? durations.Average() : _o.EstimatedRunSeconds;
        return TimeSpan.FromSeconds(remaining * per);
    }

    /// <summary>Rough number of runs the phases after <paramref name="phase"/> will need.</summary>
    private int EstimateAfter(string phase, TuneConfig best)
    {
        int r = _o.Rounds;
        bool full = _o.Mode == TuneMode.Full;
        // One more and one fewer (a full comparison each), and in a full tune two more and two fewer in a quick round.
        int workers = 2 * r * 2 + (full ? 5 : 0);
        int modes = best.Api.IsModern() ? 2 * r + (full && P.Cpu.PhysicalCores <= RenderThreadMaxCores ? 3 : 0) : 0;
        int confirm = 2 * r * 2;
        int extras = _o.Extras.IsNone ? 0 : ExtrasRunsEstimate(best, ExtraParameters.All.Where(_o.Extras.Includes).ToList(), 0);
        int affinity = AffinityRunsEstimate();
        int priority = PriorityRunsEstimate();
        // The game settings after the screen mode step only, the other APIs (one in a quick tune) after either: elsewhere they
        // are behind or being measured.
        int game = 2 * GameTweaks.Each(_o.TryTweaks).Count();
        int apis = _o.Api != ApiChoice.Auto ? 0 : full ? 2 * r * 2 + 1 : CurrentApi != GraphicsApi.DX11 ? 2 * r + 1 : 0;
        string[] order = { ScreenPhase, GameSettingsPhase, "api", "workers", "mode", "extras", "confirm", "affinity", "priority" };
        int idx = Array.IndexOf(order, phase.StartsWith("workers") ? "workers" : phase);
        int total = 0;
        for (int i = idx + 1; i < order.Length; i++)
        {
            total += order[i] switch
            {
                GameSettingsPhase => game,
                "api" => apis,
                "workers" => workers,
                "mode" => modes,
                "extras" => extras,
                "confirm" => confirm,
                "affinity" => affinity,
                "priority" => priority,
                _ => 0,
            };
        }
        return total;
    }

    // ---- helpers ---------------------------------------------------------------------------------

    /// <summary>Turns "candidate vs baseline" into "baseline vs candidate".</summary>
    public static RoundDelta Invert(RoundDelta d)
    {
        static double Inv(double pct) => (1.0 / (1.0 + pct / 100.0) - 1.0) * 100.0;
        return d with
        {
            DAvgPct = Inv(d.DAvgPct),
            DLow1Pct = Inv(d.DLow1Pct),
            DLow01Pct = Inv(d.DLow01Pct),
        };
    }

    private static double InvertMean(IReadOnlyList<RoundDelta> rounds)
        => rounds.Count == 0 ? 0 : rounds.Select(Invert).Average(d => d.DAvgPct);
}
