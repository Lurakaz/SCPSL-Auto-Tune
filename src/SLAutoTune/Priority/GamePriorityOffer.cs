using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Priority;

/// <summary>
/// Offers Game priority at the end of every tuning (quick and full tune, the graphics API test, the CPU affinity and
/// priority test), like the measured game settings: high priority whenever you play, and the CPUs the session measured
/// faster. Conflicting settings of other programs are shown, and each is overridden only when the user says so.
/// </summary>
public static class GamePriorityOffer
{
    /// <summary>A set of CPUs the session found faster, or null.</summary>
    private static AffinityResult? FasterCpus(TuneState s)
        => s.Affinity is { Outcome: AffinityOutcome.Faster } a ? a : s.AffinityResults.FirstOrDefault(r => r.Best && r.Outcome == AffinityOutcome.Faster);

    /// <summary>The session measured sets of CPUs (so "none was faster" is a finding).</summary>
    private static bool CpusMeasured(TuneState s)
        => s.Affinity is { Outcome: AffinityOutcome.Faster or AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed or AffinityOutcome.Slower } ||
           s.AffinityResults.Any(r => r.Outcome is AffinityOutcome.Faster or AffinityOutcome.NoGain or AffinityOutcome.NotConfirmed or AffinityOutcome.Slower);

    public static void AfterTuning(App app, GameInstall game, TuneState s)
    {
        var a = app.Args;
        if (a.Has("no-game-priority")) return;
        // --yes alone never installs a background task: that takes --game-priority.
        if (a.Has("yes") && !a.Has("game-priority")) return;
        try
        {
            Offer(app, game, s);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            app.Ui.Error(ex.Message);
        }
    }

    private static void Offer(App app, GameInstall game, TuneState s)
    {
        var ui = app.Ui;
        bool force = app.Args.Has("game-priority");
        var thisSession = PriorityMeasurement.FromState(s, TuneSummary.Title(s));
        var measured = thisSession ?? app.Tool.LastPriorityMeasurement;
        var cpus = FasterCpus(s);
        var state = GamePriorityService.Read();
        var current = state.On ? state.Settings : null;

        bool slower = measured?.Outcome == AffinityOutcome.Slower;
        string measuredText = measured != null ? "Measured on this PC: " + measured.Words() + "."
            : "Not measured on this PC yet: the quick and full tunes check it, and the CPU affinity and priority test (menu 4) measures it with more rounds.";

        bool high;
        ulong mask;
        if (current == null)
        {
            ui.Section("Game priority", "high priority whenever you play" + (cpus != null ? ", and the CPUs that measured faster" : ""));
            ui.Wrapped("    ", $"Runs SCP:SL at {GamePriority.Title} each time it starts: {GamePriority.Words}. {GamePriority.Why}. " +
                               "It matters most when other programs (Discord, a browser, OBS) are busy while you play; programs beside the game then " +
                               "get less CPU time when the game needs all of it.", Text);
            ui.Wrapped("    ", measuredText, slower ? Neutral : Dim);
            ui.Wrapped("    ", $"How: a scheduled task ({Core.Util.GamePriorityTask.Name}) starts with Windows as SYSTEM, from a copy of SL Auto-Tune in " +
                               $"{GamePriorityService.InstallDir}, and sets them when the game starts (it leaves the dedicated server and SL Auto-Tune's " +
                               "own benchmark runs alone). Turn it off in Game priority (menu 7) or with Restore (menu 11).", Dim);
            high = force || ui.AskYesNo("Turn on Game priority (run the game at high priority whenever you play)?", defaultYes: !slower);
            mask = 0;
            if (cpus != null && CpuAffinity.TryParseHex(cpus.Mask, out ulong m) && m != 0)
            {
                if (force || ui.AskYesNo($"Also keep the game on {cpus.Title} (CPUs {cpus.Cpus}), which measured faster ({cpus.Note})?", defaultYes: true))
                    mask = m;
            }
            if (!high && mask == 0)
            {
                ui.Info("  Game priority stays off. Turn it on any time in Game priority (menu 7).");
                return;
            }
        }
        else
        {
            high = current.HighPriority;
            mask = current.CpuMask;
            var changes = new List<string>();
            if (high && thisSession?.Outcome == AffinityOutcome.Slower &&
                ui.AskYesNo($"Game priority runs the game at high priority, but it measured slower in this session ({thisSession.Words()}). " +
                            "Turn high priority off?", defaultYes: true))
            {
                high = false;
                changes.Add("high priority off");
            }
            if (cpus != null && CpuAffinity.TryParseHex(cpus.Mask, out ulong m) && m != 0 && m != mask &&
                (force || ui.AskYesNo($"Keep the game on {cpus.Title} (CPUs {cpus.Cpus}), which measured faster ({cpus.Note}), instead of " +
                                      $"{CpuAffinity.Words(mask)}?", defaultYes: true)))
            {
                mask = m;
                changes.Add("the game kept on " + CpuAffinity.Words(m));
            }
            else if (cpus == null && mask != 0 && CpusMeasured(s) &&
                     ui.AskYesNo($"Game priority keeps the game on {CpuAffinity.Words(mask)}, but this session found no set of CPUs clearly faster. " +
                                 "Leave the CPUs to Windows from now on?", defaultYes: true))
            {
                mask = 0;
                changes.Add("the CPUs left to Windows");
            }
            if (changes.Count == 0)
            {
                Status(ui, state, compact: true);
                return;
            }
        }

        var wanted = new GamePrioritySettings
        {
            GameExe = game.ExePath,
            HighPriority = high,
            Cpus = mask != 0 ? CpuAffinity.Hex(mask) : null,
            Insist = current?.Insist ?? false,
        };
        ResolveConflicts(app, game, wanted);
        if (!wanted.DoesAnything)
        {
            foreach (var r in GamePriorityService.Remove()) ui.Ok(r);
            ui.Ok("Game priority is off.");
            return;
        }
        GamePriorityService.Install(ui, wanted);
        ui.Ok($"Game priority is on: {wanted.Words}, each time the game starts.");
        if (GameRunning(game)) ui.Info("  SCP:SL runs now: it gets them within a second.");
    }

    /// <summary>
    /// Shows the conflicts with <paramref name="wanted"/> and asks, for each, whether Game priority should override it;
    /// adjusts <paramref name="wanted"/> (and removes Image File Execution Options values when the user agrees).
    /// </summary>
    public static void ResolveConflicts(App app, GameInstall game, GamePrioritySettings wanted)
    {
        var ui = app.Ui;
        var conflicts = GamePriorityConflicts.Find(game, wanted);
        if (conflicts.Count == 0) return;
        ui.Heading("Settings that conflict with Game priority");
        foreach (var c in conflicts)
        {
            ui.Bullet($"{Cap(c.Source)}: {c.What}.");
            if (c.Override.Length == 0) continue;
            switch (c.Kind)
            {
                case GamePriorityConflicts.Kind.Ifeo:
                    if (ui.AskYesNo($"{Cap(c.Override)}?", defaultYes: true) && c.IfeoValues is { Count: > 0 } values)
                    {
                        GamePriorityConflicts.RemoveIfeo(values, app.Tool);
                        ui.Ok("Removed: " + string.Join(", ", values.Select(v => $"{v.Name} {v.Data}")));
                    }
                    break;
                case GamePriorityConflicts.Kind.ProcessLasso:
                    if (ui.AskYesNo($"{Cap(c.Override)}?", defaultYes: true)) wanted.Insist = true;
                    break;
                case GamePriorityConflicts.Kind.LaunchOptionCpus:
                    if (!ui.AskYesNo($"{Cap(c.Override)}?", defaultYes: true))
                    {
                        wanted.Cpus = null;
                        ui.Info("  The launch option keeps deciding the game's CPUs; Game priority leaves them alone.");
                    }
                    break;
                case GamePriorityConflicts.Kind.LaunchOptionPriority:
                    if (!ui.AskYesNo($"{Cap(c.Override)}?", defaultYes: true))
                    {
                        wanted.HighPriority = false;
                        ui.Info("  The launch option keeps deciding the game's priority; Game priority does not set it.");
                    }
                    break;
            }
        }
    }

    /// <summary>Game priority's state in a few lines: on or off, what it sets, and what happened at the last game start.</summary>
    public static void Status(ConsoleUi ui, GamePriorityService.State state, bool compact = false)
    {
        if (!state.Installed)
        {
            ui.Info("  Game priority is off.");
            return;
        }
        if (state.Problem != null) ui.Warn("Game priority: " + state.Problem);
        var settings = state.Settings;
        if (settings == null) return;
        string running = state.AgentRunning ? "its background task runs" : state.TaskExists ? "its background task is not running now (it starts with Windows)"
            : "its scheduled task is missing: turn Game priority on again (menu 7)";
        ui.Ok($"Game priority is on: {settings.Words}{(settings.Insist ? ", set again whenever another program changes them" : "")}; {running}.");
        if (state.Status?.LastGame is { } g)
        {
            string when = g.StartedUtc.ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            ui.Wrapped("    ", $"Last game start ({when}{(g.StartedBy.Length > 0 ? ", by " + g.StartedBy : "")}): set {string.Join(", ", g.Set)}" +
                               (g.Problems.Count > 0 ? "; could not set " + string.Join("; ", g.Problems) : "") +
                               (g.Changes.Count > 0 ? ". Since then: " + string.Join("; ", g.Changes.TakeLast(3)) : "") + ".",
                g.Problems.Count > 0 || g.Changes.Count > 0 ? Neutral : Dim);
        }
        else if (!compact)
        {
            ui.Wrapped("    ", "The game has not started since Game priority was turned on.", Dim);
        }
    }

    /// <summary>The game (this client exe) runs now.</summary>
    public static bool GameRunning(GameInstall game) => GameProcesses.All().Any(p => GamePrioritySettings.SamePath(p.Path, game.ExePath));

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
