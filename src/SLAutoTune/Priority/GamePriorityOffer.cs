using System.Globalization;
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
        // --yes alone never installs a background task: that takes --game-priority or --keep-boot-config.
        if (a.Has("yes") && !a.Has("game-priority") && !a.Has("keep-boot-config")) return;
        try
        {
            Offer(app, game, s);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            app.Ui.Error(ex.Message);
        }
    }

    /// <summary>What to set up, from the questions.</summary>
    public sealed record Plan(bool High, ulong Mask, int? Workers, bool Keep, bool Insist)
    {
        /// <summary>Set the CPUs' job workers again although the CPUs stay (a tune's result replaced the count).</summary>
        public bool ReapplyWorkers { get; init; }
        /// <summary>A tune's result replaced the CPUs' job workers: the count from before them is not put back.</summary>
        public bool WorkersReplaced { get; init; }
    }

    public const string KeepQuestion = "Keep your tuned boot.config after game updates?";

    /// <summary>What Keep boot.config does, before it is asked.</summary>
    public static void KeepText(ConsoleUi ui)
    {
        ui.Wrapped("    ", "Keep boot.config: every SCP:SL update (and Steam's Verify integrity of game files) puts the game's own boot.config back, " +
                           "which loses your tuned settings until you tune or apply again. With this on, the background task sets the tuned lines " +
                           "again within seconds, and checks them each time the game starts; every other line stays as the game ships it. After " +
                           "an update to a new Unity version it stops (the lines were measured on the old one) until you tune again.", Text);
        ui.Wrapped("    ", "Restore (menu 11) turns it off and puts back your original files; Game priority (menu 7) turns it on or off.", Dim);
    }

    /// <summary>"Keep the game on ... (CPUs 12-15)": with the job workers measured with the set, and what happens to them.</summary>
    public static string CpusOffer(string title, string cpus, int? workers, string? workersNow)
        => $"{title} (CPUs {cpus})" + (workers is int w
            ? $" (boot.config's job-worker-count becomes {w}, as measured with them, and goes back to {(string.IsNullOrEmpty(workersNow) ? "Unity's default" : workersNow)} " +
              "when the game is no longer kept on them)"
            : "");

    private static void Offer(App app, GameInstall game, TuneState s)
    {
        var ui = app.Ui;
        var a = app.Args;
        bool yes = a.Has("yes");
        bool forcePriority = a.Has("game-priority");
        bool forceKeep = a.Has("keep-boot-config");
        // With --yes only the options decide: --game-priority (high priority, the faster CPUs), --keep-boot-config.
        bool Ask(string question, bool defaultYes, bool force) => yes ? force : force || ui.AskYesNo(question, defaultYes);

        var thisSession = PriorityMeasurement.FromState(s, TuneSummary.Title(s));
        var measured = thisSession ?? app.Tool.LastPriorityMeasurement;
        var cpus = FasterCpus(s);
        ulong cpusMask = cpus != null && CpuAffinity.TryParseHex(cpus.Mask, out ulong cm) ? cm : 0;
        var state = GamePriorityService.Read();
        var current = state.On ? state.Settings : null;
        string? workersNow = WorkersNow(game);
        // Keep boot.config: offered when this session put its result in boot.config and it is not on yet (when it is,
        // applying the result already made it keep the new file).
        bool offerKeep = s.Applied && current is not { KeepsBootConfig: true } && !a.Has("no-keep-boot-config");

        bool slower = measured?.Outcome == AffinityOutcome.Slower;
        string measuredText = measured != null ? "Measured on this PC: " + measured.Words() + "."
            : "Not measured on this PC yet: every tune checks it, and the CPU affinity and priority test (menu 4) measures it with more rounds.";

        Plan plan;
        if (current == null)
        {
            ui.Section("Game priority", "high priority whenever you play" + (cpusMask != 0 ? ", the CPUs that measured faster" : "") +
                                        (offerKeep ? ", your tuned boot.config kept" : ""));
            ui.Wrapped("    ", $"Runs SCP:SL at {GamePriority.Title} each time it starts: {GamePriority.Words}. {GamePriority.Why}. " +
                               "It matters most when other programs (Discord, a browser, OBS) are busy while you play; programs beside the game then " +
                               "get less CPU time when the game needs all of it.", Text);
            ui.Wrapped("    ", measuredText, slower ? Neutral : Dim);
            ui.Wrapped("    ", $"How: a scheduled task ({Core.Util.GamePriorityTask.Name}) starts with Windows as SYSTEM, from a copy of SCPSL Auto-Tune in " +
                               $"{GamePriorityService.InstallDir}, and sets them when the game starts (it leaves the dedicated server and SCPSL Auto-Tune's " +
                               "own benchmark runs alone). Turn it off in Game priority (menu 7) or with Restore (menu 11).", Dim);
            bool high = Ask("Turn on Game priority (run the game at high priority whenever you play)?", !slower, forcePriority);
            ulong mask = 0;
            int? workers = null;
            if (cpusMask != 0 && Ask($"Also keep the game on {CpusOffer(cpus!.Title, cpus.Cpus, cpus.Workers, workersNow)}, which measured faster ({cpus.Note})?",
                    true, forcePriority))
            {
                mask = cpusMask;
                workers = cpus.Workers;
            }
            bool keep = false;
            if (offerKeep)
            {
                KeepText(ui);
                keep = Ask(KeepQuestion, true, forceKeep);
            }
            if (!high && mask == 0 && !keep)
            {
                ui.Info("  Game priority stays off. Turn it on any time in Game priority (menu 7).");
                return;
            }
            plan = new Plan(high, mask, workers, keep, false);
        }
        else
        {
            bool high = current.HighPriority;
            ulong mask = current.CpuMask;
            int? workers = current.CpusWorkers;
            bool keep = current.KeepsBootConfig;
            // This session put its own result in boot.config: the job workers of a set of few cores were replaced, and
            // what to put back when the game leaves those CPUs is now this session's count.
            bool reapply = false, replaced = s.Applied && current.CpusWorkers != null;
            var changes = new List<string>();
            if (high && thisSession?.Outcome == AffinityOutcome.Slower &&
                Ask($"Game priority runs the game at high priority, but it measured slower in this session ({thisSession.Words()}). " +
                    "Turn high priority off?", true, forcePriority))
            {
                high = false;
                changes.Add("high priority off");
            }
            if (cpusMask != 0 && cpusMask != mask &&
                Ask($"Keep the game on {CpusOffer(cpus!.Title, cpus.Cpus, cpus.Workers, current.CpusWorkers != null ? current.WorkersBefore : workersNow)}, " +
                    $"which measured faster ({cpus.Note}), instead of {(mask != 0 ? CpuAffinity.Words(mask) : "every CPU")}?", true, forcePriority))
            {
                mask = cpusMask;
                workers = cpus.Workers;
                changes.Add("the game kept on " + CpuAffinity.Words(mask));
            }
            else if (cpusMask == 0 && mask != 0 && CpusMeasured(s) &&
                     Ask($"Game priority keeps the game on {CpuAffinity.Words(mask)}, but this session found no set of CPUs clearly faster. " +
                         "Leave the CPUs to Windows from now on?", true, forcePriority))
            {
                mask = 0;
                workers = null;
                changes.Add("the CPUs left to Windows");
            }
            else if (mask != 0 && current.CpusWorkers is int cw && s.Applied && WorkersNow(game) != cw.ToString(CultureInfo.InvariantCulture))
            {
                // This session's result put its own job worker count in boot.config, measured on every CPU.
                if (Ask($"Game priority keeps the game on {CpuAffinity.Words(mask)} with {cw} job workers, as the CPU affinity test measured them; " +
                        $"this {TuneSummary.Title(s).ToLowerInvariant()} set {WorkersNow(game) ?? "Unity's default"} job workers, measured on every CPU. " +
                        $"Keep the game on those CPUs with {cw} job workers (no: every CPU, with this session's count)?", true, forcePriority))
                {
                    reapply = true;
                    changes.Add($"{cw} job workers set again for {CpuAffinity.Words(mask)}");
                }
                else
                {
                    mask = 0;
                    workers = null;
                    changes.Add("the CPUs left to Windows");
                }
            }
            if (offerKeep)
            {
                KeepText(ui);
                if (Ask(KeepQuestion, true, forceKeep))
                {
                    keep = true;
                    changes.Add("your tuned boot.config kept after game updates");
                }
            }
            // The same few cores stay: their job workers are set again (a no-op when the session's count is theirs), and what
            // to put back later becomes this session's count.
            bool sameFewCores = replaced && mask != 0 && mask == current.CpuMask;
            if (changes.Count == 0 && !sameFewCores)
            {
                Status(ui, state, compact: true);
                return;
            }
            plan = new Plan(high, mask, workers, keep, current.Insist) { ReapplyWorkers = reapply || sameFewCores, WorkersReplaced = replaced };
        }
        Commit(app, game, current, plan);
    }

    /// <summary>boot.config's job-worker-count now, or null when the line is absent (or the file cannot be read).</summary>
    public static string? WorkersNow(GameInstall game)
    {
        try { return BootConfigDocument.Parse(File.ReadAllBytes(game.BootConfigPath)).Get(ManagedKeys.JobWorkerCount); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Sets up <paramref name="plan"/> over <paramref name="current"/> (null when Game priority is off): asks about
    /// conflicting settings, puts back or sets the job workers of a set of only a few cores, takes the boot.config lines
    /// to keep (from the file as it is then), and installs the background task, or removes it when nothing is left to
    /// set. The settings installed, or null.
    /// </summary>
    public static GamePrioritySettings? Commit(App app, GameInstall game, GamePrioritySettings? current, Plan plan)
    {
        var ui = app.Ui;
        var wanted = new GamePrioritySettings
        {
            GameExe = game.ExePath,
            HighPriority = plan.High,
            Cpus = plan.Mask != 0 ? CpuAffinity.Hex(plan.Mask) : null,
            Insist = plan.Insist,
        };
        ResolveConflicts(app, game, wanted);

        // A set of only a few cores goes with the job worker count it was measured with.
        bool sameCpus = current != null && current.CpuMask != 0 && current.CpuMask == wanted.CpuMask;
        bool setWorkers = false;
        if (sameCpus && !plan.ReapplyWorkers)
        {
            wanted.CpusWorkers = current!.CpusWorkers;
            wanted.WorkersBefore = current.WorkersBefore;
        }
        else
        {
            if (current?.CpusWorkers != null && !sameCpus && !plan.WorkersReplaced && CpuWorkers.Restore(game, current) is string back)
                ui.Ok(back + " (the job workers from before the CPUs)");
            int? workers = plan.ReapplyWorkers ? current?.CpusWorkers : plan.Workers;
            if (wanted.CpuMask != 0 && workers is int w)
            {
                if (CpuWorkers.Set(game, wanted, w, plan.ReapplyWorkers || plan.WorkersReplaced ? null : current) is string set)
                    ui.Ok(set + " (measured with these CPUs)");
                setWorkers = true;
            }
        }

        // Keep boot.config: the lines to keep (already on: as kept, with the job workers above).
        if (plan.Keep)
        {
            if (current is { KeepsBootConfig: true })
            {
                var installed = GamePriorityService.Read(checkTask: false).Settings;
                wanted.BootConfig = installed?.BootConfig ?? current.BootConfig;
                wanted.BootConfigEngine = installed?.BootConfigEngine ?? current.BootConfigEngine;
            }
            else if (GamePriorityService.TunedBootLines(game) is { } lines)
            {
                wanted.BootConfig = lines;
                wanted.BootConfigEngine = Platform.GameEngine.Version(game.ExePath);
            }
            else
            {
                ui.Info("  Keep boot.config: your boot.config has no tuned settings to keep (it matches the original); apply a tune's result first.");
            }
        }

        if (!wanted.DoesAnything)
        {
            foreach (var r in GamePriorityService.Remove()) ui.Ok(r);
            ui.Ok("Game priority is off.");
            return null;
        }
        try
        {
            GamePriorityService.Install(ui, wanted);
        }
        catch
        {
            // Nothing half-done: the CPUs are not kept now, so their job workers go back.
            if (setWorkers) CpuWorkers.Restore(game, wanted);
            throw;
        }
        ui.Ok($"Game priority is on: {wanted.Words}, each time the game starts.");
        if (GameRunning(game)) ui.Info("  SCP:SL runs now: it gets them within a second" + (setWorkers ? " (its job workers from its next start)." : "."));
        return wanted;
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
