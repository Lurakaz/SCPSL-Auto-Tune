using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.Priority;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// priority [status|on|off] (menu 8): Game priority, which runs SCP:SL at high priority (CPU, GPU and I/O priority
/// High, priority boost on) and optionally on some CPUs each time it starts, and keeps the tuned boot.config after game
/// updates (Keep boot.config), through a background task. Shows its state, what it did the last time the game started,
/// the latest measurements and conflicting settings; turns it on (asking before it overrides a conflicting setting) or off.
/// </summary>
public static class PriorityCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        var a = app.Args;
        string sub = a.Positionals.FirstOrDefault()?.ToLowerInvariant() ?? (ui.InMenu ? "menu" : "status");
        if (sub is not ("status" or "on" or "off" or "menu"))
        {
            ui.Error($"Unknown 'priority {sub}'. Use status, on or off.");
            return 1;
        }
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        ui.Title("Game priority", "SCPSL Auto-Tune " + App.Version);
        var state = GamePriorityService.Read();
        ShowStatus(app, game, state);

        if (sub == "status")
        {
            app.JsonResult = new
            {
                on = state.On,
                settings = state.Settings,
                agentRunning = state.AgentRunning,
                taskExists = state.TaskExists,
                lastGame = state.Status?.LastGame,
                problem = state.Problem,
                measured = app.Tool.LastPriorityMeasurement,
                cpus = app.Tool.LastCpuMeasurement,
            };
            return 0;
        }
        if (sub == "off") return Off(app, game);
        if (sub == "on") return On(app, game, state);

        // The menu: what can be done from here.
        var options = new List<(string Label, string Note)>();
        if (state.On)
        {
            options.Add(("Change", "turn high priority, the CPUs or Keep boot.config on or off"));
            options.Add(("Turn off", "remove the background task"));
            options.Add(("Show the log", "what the background task did lately"));
        }
        else
        {
            options.Add(("Turn on", "high priority each time the game starts, your tuned boot.config kept after updates"));
        }
        int choice = ui.Choose("What do you want to do?", options, 0, allowBack: true);
        string label = options[choice].Label;
        if (label == "Turn off") return Off(app, game);
        if (label == "Show the log")
        {
            ui.Heading("Game priority's log (latest last)");
            var lines = GamePriorityService.LogTail(30);
            if (lines.Count == 0) ui.Info("  The log is empty.");
            foreach (var l in lines) ui.Line(S("    " + l, Dim));
            return 0;
        }
        return On(app, game, state);
    }

    /// <summary>Asks (or takes from the options) what to set, resolves conflicts and installs.</summary>
    private static int On(App app, GameInstall game, GamePriorityService.State state)
    {
        var ui = app.Ui;
        var a = app.Args;
        var profile = Detector.Detect(game, app.Tool, includeGame: false);
        var current = state.On ? state.Settings : null;

        // High priority: on unless --cpus-only or --keep-boot-config-only (asked in the menu).
        bool high;
        if (a.Has("cpus-only") || a.Has("keep-boot-config-only")) high = false;
        else if (!ui.InMenu || a.Has("yes")) high = true;
        else
        {
            var m = app.Tool.LastPriorityMeasurement;
            high = ui.AskYesNo($"Run the game at {GamePriority.Title} ({GamePriority.Words}) each time it starts?" +
                               (m != null ? $" Measured: {m.Words()}." : ""), defaultYes: current?.HighPriority ?? m?.Outcome != Core.Search.AffinityOutcome.Slower);
        }

        // CPUs: --cpus, --every-cpu, else the set a test found faster (asked), else as they are now.
        ulong mask = current?.CpuMask ?? 0;
        int? workers = current?.CpusWorkers;
        if (a.Has("keep-boot-config-only") || a.Has("every-cpu"))
        {
            mask = 0;
            workers = null;
        }
        else if (a.Get("cpus") is string cpus)
        {
            if (!CpuAffinity.TryParseSet(cpus, out mask))
            {
                ui.Error($"'{cpus}': give the CPUs as Task Manager numbers them, e.g. 2-15, 2,4,6,8 or 2-7+10-15 (or a mask in hexadecimal: 0xFFFC).");
                return 1;
            }
            if (CpuAffinity.TestProblem(mask, profile.Cpu) is string problem)
            {
                ui.Error($"'{cpus}' ({CpuAffinity.Words(mask)}): {problem}.");
                return 1;
            }
            // The same CPUs keep their job worker count; the set a test measured gets the count it was measured with.
            workers = mask == current?.CpuMask ? current.CpusWorkers
                : app.Tool.LastCpuMeasurement is { Faster: true } lm && lm.MaskValue == mask ? lm.Workers : null;
        }
        else if (app.Tool.LastCpuMeasurement is { Faster: true } cm && cm.MaskValue != 0 && cm.MaskValue != mask &&
                 CpuAffinity.Problem(cm.MaskValue, profile.Cpu) == null)
        {
            string when = cm.MeasuredUtc.ToLocalTime().ToString("MMM d", System.Globalization.CultureInfo.InvariantCulture);
            string workersNow = current?.CpusWorkers != null ? current.WorkersBefore ?? "" : GamePriorityOffer.WorkersNow(game) ?? "";
            if (ui.AskYesNo($"Also keep the game on {GamePriorityOffer.CpusOffer(cm.Title, cm.Cpus, cm.Workers, workersNow)}, which measured faster " +
                            $"({cm.Source}, {when})?", defaultYes: true))
            {
                mask = cm.MaskValue;
                workers = cm.Workers;
            }
        }
        else if (mask != 0 && ui.InMenu && !a.Has("yes"))
        {
            if (!ui.AskYesNo($"Keep the game on {CpuAffinity.Words(mask)}" + (current?.CpusWorkers is int cw ? $" with {cw} job workers" : "") + ", as now?",
                    defaultYes: true))
            {
                mask = 0;
                workers = null;
            }
        }

        // Keep boot.config: --keep-boot-config / --no-keep-boot-config, else asked in the menu when there is something to keep.
        bool keepOn = current?.KeepsBootConfig ?? false;
        bool keep = keepOn;
        if (a.Has("no-keep-boot-config")) keep = false;
        else if (a.Has("keep-boot-config") || a.Has("keep-boot-config-only")) keep = true;
        else if (ui.InMenu && !a.Has("yes") && (keepOn || GamePriorityService.TunedBootLines(game) != null))
        {
            GamePriorityOffer.KeepText(ui);
            keep = ui.AskYesNo(GamePriorityOffer.KeepQuestion, defaultYes: true);
        }

        if (!high && mask == 0 && !keep)
        {
            if (state.On)
            {
                ui.Info("  Nothing left to set: turning Game priority off.");
                return Off(app, game);
            }
            ui.Info("  Nothing to set: Game priority stays off.");
            return 0;
        }
        // The same few cores, but boot.config lost their job worker count (a result applied since): set again.
        bool reapply = mask != 0 && mask == current?.CpuMask && current.CpusWorkers is int cw2 &&
                       GamePriorityOffer.WorkersNow(game) != cw2.ToString(System.Globalization.CultureInfo.InvariantCulture);
        GamePrioritySettings? wanted;
        try
        {
            wanted = GamePriorityOffer.Commit(app, game, current,
                new GamePriorityOffer.Plan(high, mask, workers, keep, a.Has("insist") || (current?.Insist ?? false))
                    { ReapplyWorkers = reapply, WorkersReplaced = reapply });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ui.Error(ex.Message);
            return 1;
        }
        app.JsonResult = new { on = wanted != null, settings = wanted };
        return 0;
    }

    private static int Off(App app, GameInstall game)
    {
        var ui = app.Ui;
        // The job workers of a set of only a few cores go back with it.
        if (GamePriorityService.Read(checkTask: false).Settings is { CpusWorkers: not null } was)
        {
            try
            {
                if (CpuWorkers.Restore(game, was) is string back) ui.Ok(back + " (the job workers from before the CPUs)");
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                ui.Warn("The job workers from before the CPUs could not be put back: " + ex.Message);
            }
        }
        var removed = GamePriorityService.Remove();
        var ifeo = GamePriorityConflicts.RestoreIfeo(app.Tool);
        if (removed.Count == 0 && ifeo.Count == 0)
        {
            ui.Ok("Game priority is off (nothing was installed).");
            return 0;
        }
        foreach (var r in removed.Concat(ifeo)) ui.Ok(r);
        ui.Ok("Game priority is off: the game starts at Windows' default priorities again (a game running now keeps its priority until it closes).");
        app.JsonResult = new { on = false, removed = removed.Concat(ifeo) };
        return 0;
    }

    private static void ShowStatus(App app, GameInstall game, GamePriorityService.State state)
    {
        var ui = app.Ui;
        StatusCard(ui, state, game.ExePath, app.Tool.LastPriorityMeasurement, app.Tool.LastCpuMeasurement);

        // Conflicts with what is (or would be) set: shown here, asked about when turning it on.
        var check = state.Settings ?? new GamePrioritySettings { GameExe = game.ExePath, HighPriority = true };
        Conflicts(ui, GamePriorityConflicts.Find(game, check));
    }

    /// <summary>The conflicting settings, as a list (nothing when there are none).</summary>
    public static void Conflicts(ConsoleUi ui, IReadOnlyList<GamePriorityConflicts.Conflict> conflicts)
    {
        if (conflicts.Count == 0) return;
        ui.Heading("Settings that conflict with Game priority");
        foreach (var c in conflicts)
            Conflict(ui, c, c.Override.Length > 0 ? $"Asks whether to {c.Override}." : null);
    }

    /// <summary>One conflict: where it comes from, then what it sets, why it clashes and what to do, one per line.</summary>
    public static void Conflict(ConsoleUi ui, GamePriorityConflicts.Conflict c, string? whenOn)
    {
        ui.Line(S("    " + ui.G.Bullet + " ", Dim), S(Cap(c.Source), Strong));
        ui.Term("Sets", c.Sets, null, 12, 6);
        if (c.Why.Length > 0) ui.Term("Conflict", c.Why, null, 12, 6);
        if (whenOn != null) ui.Term("Turning on", whenOn, Dim, 12, 6);
        if (c.Better.Length > 0) ui.Term("Better", c.Better, null, 12, 6);
    }

    /// <summary>Game priority's card: on or off, what it sets, the last game start, the latest measurements.</summary>
    public static void StatusCard(ConsoleUi ui, GamePriorityService.State state, string gameExe, PriorityMeasurement? measured, CpuMeasurement? cpus)
    {
        var rows = new List<Span[]>();
        var s = state.Settings;
        if (state.On && s != null)
        {
            rows.Add(new[] { S("State     ", Dim), S("on", Good), S(state.AgentRunning ? "  (its background task runs)" : state.TaskExists
                ? "  (its background task is not running now; it starts with Windows)" : "  (its scheduled task is missing: turn it on again)", Dim) });
            rows.Add(new[] { S("Sets      ", Dim), S(s.Words + (s.Insist ? "; set again whenever another program changes them" : ""), Strong) });
            if (s.KeepsBootConfig)
            {
                var st = state.Status;
                if (st?.BootConfigNote is string note)
                    rows.Add(new[] { S("Kept      ", Dim), S("Your boot.config " + note + (st.BootConfigNoteUtc is DateTime nu ? $" ({Day(nu)})" : ""), Neutral) });
                else if (st?.BootConfigSetUtc is DateTime set)
                    rows.Add(new[] { S("Kept      ", Dim), S($"Your tuned boot.config lines, set again {Day(set)} ({st.BootConfigChanges?.Count ?? 0} line" +
                                                                (st.BootConfigChanges?.Count == 1 ? "" : "s") + ")" +
                                                                (st.BootConfigAfterStart ? ", after the game had started: they counted from its next start" : ""), Text) });
                else
                    rows.Add(new[] { S("Kept      ", Dim), S("Your tuned boot.config: no game update has reset it since", Dim) });
            }
            if (!GamePrioritySettings.SamePath(s.GameExe, gameExe))
                rows.Add(new[] { S("Game      ", Dim), S($"set up for {s.GameExe}, but the game is now in {gameExe}: turn it on again", Bad) });
            if (!s.HighPriority && s.CpuMask == 0)
            {
                // Keep boot.config alone: nothing is set on the game itself.
            }
            else if (state.Status?.LastGame is { } g)
            {
                string when = g.StartedUtc.ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                rows.Add(new[] { S("Last game ", Dim), S($"{when}{(g.StartedBy.Length > 0 ? ", started by " + g.StartedBy : "")}: set {string.Join(", ", g.Set)}", Text) });
                if (g.Problems.Count > 0) rows.Add(new[] { S("          ", Dim), S("could not set " + string.Join("; ", g.Problems), Neutral) });
                foreach (var c in g.Changes.TakeLast(3)) rows.Add(new[] { S("          ", Dim), S(c, Neutral) });
            }
            else
            {
                rows.Add(new[] { S("Last game ", Dim), S("the game has not started since Game priority was turned on", Dim) });
            }
        }
        else
        {
            rows.Add(new[] { S("State     ", Dim), S("off", Strong), S("  (the game starts at Windows' default priorities)", Dim) });
        }
        if (state.Problem != null) rows.Add(new[] { S("Problem   ", Dim), S(state.Problem, Bad) });
        if (state.Status?.Problem is string ap) rows.Add(new[] { S("Problem   ", Dim), S(ap, Bad) });
        rows.Add(new[] { S("Measured  ", Dim), S(measured is { } m ? "high priority " + m.Words()
            : "high priority not measured yet (every tune checks it; menu 5 measures it with more rounds)", Text) });
        if (cpus is { } cm)
            rows.Add(new[] { S("          ", Dim), S(cm.Faster ? $"CPUs: the game was faster kept on {cm.Title} (CPUs {cm.Cpus}) ({cm.Source})"
                : $"CPUs: no set of CPUs was clearly faster ({cm.Source})", Text) });
        ui.Card("Game priority", state.On ? Tone.Good : Tone.Info, rows);
        HowItWorks(ui);
    }

    /// <summary>What Game priority does, one labelled line each: what high priority is, when it is set, what it leaves alone.</summary>
    public static void HowItWorks(ConsoleUi ui)
    {
        ui.Heading("How it works");
        ui.Term("High priority", GamePriority.Words + ".");
        ui.Term("What it does", GamePriority.Why + ".");
        ui.Term("When", $"Each time the game starts, a scheduled task ({Core.Util.GamePriorityTask.Name}) sets it, and the CPUs if you chose them.");
        ui.Term("Left alone", "The dedicated server and SCPSL Auto-Tune's own benchmark runs.");
        ui.Term("Keep boot.config", "Sets your tuned boot.config lines again when a game update puts the game's own file back.");
    }

    private static string Day(DateTime utc) => utc.ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
