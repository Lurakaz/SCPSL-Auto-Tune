using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;

using SLAutoTune.UI;

namespace SLAutoTune.Commands;

public static class SessionFiles
{
    public static string StatePath(string sessionDir) => Path.Combine(sessionDir, "session.json");

    public static string? Resolve(App app, string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg) || arg == "last")
        {
            if (app.Tool.LastSessionDir.Length > 0 && File.Exists(StatePath(app.Tool.LastSessionDir))) return app.Tool.LastSessionDir;
            if (!Directory.Exists(AppPaths.ResultsRoot)) return null;
            return Directory.GetDirectories(AppPaths.ResultsRoot)
                .Where(d => File.Exists(StatePath(d)))
                .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d))
                .FirstOrDefault();
        }
        var full = Path.GetFullPath(arg);
        if (File.Exists(full) && Path.GetFileName(full) == "session.json") return Path.GetDirectoryName(full);
        if (Directory.Exists(full)) return full;
        var underResults = Path.Combine(AppPaths.ResultsRoot, arg);
        return Directory.Exists(underResults) ? underResults : null;
    }

    public static TuneState? Load(string dir)
    {
        var p = StatePath(dir);
        return File.Exists(p) ? Json.Deserialize<TuneState>(File.ReadAllText(p)) : null;
    }

    /// <summary>The page of the last report written with a measured run in it, for "open the report" when a command ends.</summary>
    public static string? LastPage { get; set; }

    public static void WriteReports(TuneState s, string dir, bool html)
    {
        File.WriteAllText(Path.Combine(dir, "report.txt"), PersonalData.Clean(ReportBuilder.Text(s)));
        Json.WriteFileAtomic(Path.Combine(dir, "report.json"), PersonalData.Clean(Json.Serialize(s)));
        if (!html) return;
        string page = Path.Combine(dir, "report.html");
        File.WriteAllText(page, PersonalData.Clean(ReportBuilder.Html(s)));
        if (s.Runs.Any(r => r.Counted)) LastPage = page;
    }
}

public static class ApplyCommand
{
    public static int Run(App app)
    {
        string? arg = app.Args.Get("from") ?? app.Args.Positionals.FirstOrDefault();
        var dir = SessionFiles.Resolve(app, arg);
        if (dir == null) { app.Ui.Error("No session found. Use --from <session folder>."); return 1; }
        var s = SessionFiles.Load(dir);
        // "last" is the last tune: a test since then (graphics API, CPU affinity, A/B) has no boot.config result.
        if (s != null && TuneSummary.KindOf(s) != "tune" && (string.IsNullOrWhiteSpace(arg) || arg == "last") && LastTune(app) is { } last)
            (dir, s) = (last.Dir, last.State);
        if (s != null && TuneSummary.KindOf(s) != "tune")
        {
            app.Ui.Error($"Session {dir} is a {TuneSummary.Title(s)}, not a tune: it has no boot.config result to apply.");
            return 1;
        }
        if (s?.Final == null) { app.Ui.Error($"Session {dir} has no finished result."); return 1; }
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game)) return 1;
        if (BenchSession.RefuseIfOtherAccount(app)) return 1;
        var keys = UnityKeyScanner.Scan(game, app.Tool);
        app.Ui.Title("apply a tune result", "SCPSL Auto-Tune " + App.Version);
        app.Ui.Wrapped("  ", $"{ConfigText.Describe(s.Final)} (from {dir})", ConsoleUi.Text);
        if (s.Final.Api == Core.Config.GraphicsApi.DX12) app.Ui.Warn(ConfigText.Dx12Caveat);
        var layers = new List<string>();
        if (!VulkanLayersStep.BeforeApply(app, s.Final.Api, new GameFiles(game).CurrentApi(), layers))
        {
            app.Ui.Info("Not applied.");
            return 2;
        }
        var res = ApplyService.Apply(game, s.Final, app.Ui, keys, removeHarmful: app.Args.Has("remove-harmful"), app.Tool);
        res.Changes.AddRange(layers);
        if (s.Affinity is { Outcome: Core.Search.AffinityOutcome.Faster } faster)
            ResultView.LaunchOption(app.Ui, "Optional: " + ReportBuilder.AffinityFinding(faster) + " boot.config cannot set this.", faster.LaunchOption);
        // A set of only a few cores with a job worker count of its own: this result (measured on every CPU) replaced the count.
        if (Priority.GamePriorityService.Read(checkTask: false).Settings is { CpusWorkers: int cw, CpuMask: not 0 } gp &&
            Priority.GamePriorityOffer.WorkersNow(game) != cw.ToString(System.Globalization.CultureInfo.InvariantCulture))
            app.Ui.Warn($"Game priority keeps the game on {Core.Config.CpuAffinity.Words(gp.CpuMask)} with {cw} job workers, as they were measured; this " +
                        "result sets its own count, measured on every CPU. Game priority (menu 8): keep those CPUs (it sets their count again) or " +
                        "leave the CPUs to Windows.");
        app.JsonResult = new { applied = s.Final, changes = res.Changes, backup = res.BackupDir, undo = ReportBuilder.UndoCommand };
        return 0;
    }

    /// <summary>The newest finished tune among the sessions this tool remembers, or null.</summary>
    private static (string Dir, TuneState State)? LastTune(App app)
    {
        foreach (var d in Enumerable.Reverse(app.Tool.SessionHistory))
        {
            try
            {
                if (SessionFiles.Load(d) is { Final: not null } t && TuneSummary.KindOf(t) == "tune") return (d, t);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
        return null;
    }
}

public static class RestoreCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        if (BenchSession.RefuseIfClientRunning(app, game)) return 1;
        var files = new GameFiles(game);
        string orig = AppPaths.OriginalBackup;
        var meta = GameFiles.ReadMeta(orig);
        ui.Title("restore original files", "SCPSL Auto-Tune " + App.Version);
        bool haveFiles = meta != null && File.Exists(Path.Combine(orig, "boot.config"));
        // Game priority (its background task, and Image File Execution Options values it removed) is undone too.
        var priority = new List<string>();
        var gp = Priority.GamePriorityService.Read(checkTask: false);
        if (gp.Installed || Priority.GamePriorityService.TaskExists())
            priority.Add("Game priority" + (gp.Settings is { KeepsBootConfig: true } ? " (with Keep boot.config)" : "") +
                         ": turned off first (its scheduled task and its folder in Program Files removed)");
        if (app.Tool.IfeoRemoved.Count > 0)
            priority.Add("Image File Execution Options for SCPSL.exe: the values Game priority removed put back");
        var layers = VulkanLayersStep.Ours(app.Tool);
        if (layers.Count > 0) priority.Add($"Windows account: Vulkan capture layers on again ({string.Join(", ", layers)} removed)");
        if (!haveFiles && priority.Count == 0)
        {
            ui.Ok("Nothing to restore: the tool has not changed this game yet.");
            return 0;
        }

        // From the menu, say what would change and ask first (a dry run changes nothing).
        if (ui.InMenu)
        {
            var planned = haveFiles ? Restore(app, files, orig, write: false) : new List<string>();
            if (planned.Count == 0 && priority.Count == 0)
            {
                ui.Ok("Nothing to restore: the files already match the original.");
                return 0;
            }
            ui.Wrapped("  ", "This puts back what SCPSL Auto-Tune changed, as it was before the tool first changed it:", ConsoleUi.Text);
            foreach (var ch in planned.Select(Planned).Concat(priority))
                ui.Line(ConsoleUi.S($"    {ui.G.Bullet} ", ConsoleUi.Dim), ConsoleUi.S(ch, ConsoleUi.Text));
            if (!ui.AskYesNo("Restore now?", defaultYes: false, allowBack: true))
                throw new BackToMenuException();
        }

        // Game priority first: with Keep boot.config on, its task would otherwise set the tuned lines again.
        var changes = new List<string>();
        if (priority.Count > 0)
        {
            changes.AddRange(Priority.GamePriorityService.Remove());
            changes.AddRange(Priority.GamePriorityConflicts.RestoreIfeo(app.Tool));
            changes.AddRange(VulkanLayersStep.Undo(app.Tool));
        }
        if (haveFiles) changes.InsertRange(0, Restore(app, files, orig, write: true));
        if (changes.Count == 0) ui.Ok("Nothing to restore: the files already match the original.");
        foreach (var ch in changes) ui.Ok(ch);
        if (haveFiles) ui.Info($"Original backup: {orig}");
        app.JsonResult = new { restored = changes };
        return 0;
    }

    /// <summary>
    /// Restores (or, with <paramref name="write"/> false, only lists) the changes back to the original backup:
    /// boot.config byte-for-byte (only the tool's keys after a game update) and the registry.txt keys the tool sets.
    /// </summary>
    private static List<string> Restore(App app, GameFiles files, string orig, bool write)
    {
        var ui = app.Ui;
        var changes = new List<string>();
        if (write) files.CreateBackup("before-restore");

        // boot.config: byte-for-byte original, unless the game was updated since (a different build-guid; a build name
        // the tool wrote counts as the GUID it replaced).
        var origBoot = File.ReadAllBytes(Path.Combine(orig, "boot.config"));
        var curBoot = files.ReadBoot();
        var origGuid = BootConfigDocument.Parse(origBoot).BuildGuid;
        var curDoc = BootConfigDocument.Parse(curBoot);
        var name = app.Tool.BuildName;
        bool nameApplied = name != null && curDoc.BuildGuid == name.Value;
        const string NameRemoved = "boot.config build-guid: your build name removed, the game's own GUID back";
        if (origGuid == app.Tool.RealBuildGuid(curDoc.BuildGuid))
        {
            if (!origBoot.AsSpan().SequenceEqual(curBoot))
            {
                if (write) files.WriteBoot(origBoot);
                changes.Add("boot.config: original restored byte-for-byte");
                if (nameApplied) changes.Add(NameRemoved);
            }
            if (write)
            {
                app.Tool.ExtraKeys.Clear();
                app.Tool.BuildName = null;
            }
        }
        else
        {
            if (write) ui.Warn("The game was updated since the original backup (build-guid changed). Restoring only the managed keys to their original values, keeping the new build-guid.");
            var origDoc = BootConfigDocument.Parse(origBoot);
            foreach (var key in ManagedKeys.All.Concat(ManagedKeys.InertRemoved.Select(x => x.Key)))
            {
                var ov = origDoc.Get(key);
                if (ov == null) { if (curDoc.Remove(key)) changes.Add($"boot.config {key}: removed"); }
                else if (curDoc.Set(key, ov)) changes.Add($"boot.config {key}: back to {ov}");
            }
            // Extra-parameter keys the tool wrote (and nobody changed since) go back to their earlier value.
            foreach (var (key, before) in ExtraLedger.RevertMap(curDoc, app.Tool.ExtraKeys))
            {
                if (before == null) { if (curDoc.Remove(key)) changes.Add($"boot.config {key}: removed"); }
                else if (curDoc.Set(key, before)) changes.Add($"boot.config {key}: back to {before}");
            }
            if (nameApplied && curDoc.Set("build-guid", name!.OriginalGuid)) changes.Add(NameRemoved);
            if (write)
            {
                files.WriteBoot(curDoc.ToBytes());
                app.Tool.ExtraKeys.Clear();
                app.Tool.BuildName = null;
            }
        }
        if (write) app.Tool.Save();

        // registry.txt: by default only the keys the tool changes (API, game settings), so later setting changes survive.
        var origReg = File.Exists(Path.Combine(orig, "registry.txt")) ? File.ReadAllBytes(Path.Combine(orig, "registry.txt")) : null;
        var curReg = files.ReadRegistry();
        if (app.Args.Has("exact"))
        {
            if (origReg != null && (curReg == null || !origReg.AsSpan().SequenceEqual(curReg)))
            {
                if (write) files.WriteRegistry(origReg);
                changes.Add("registry.txt: original restored byte-for-byte (--exact)");
            }
        }
        else if (origReg != null && curReg != null)
        {
            var o = RegistryTxtDocument.Parse(origReg);
            var c = RegistryTxtDocument.Parse(curReg);
            bool regChanged = false;
            // The display mode only while it is still what the tool set: one chosen in the game since then stays.
            if (app.Tool.ScreenModeBefore is { } mode && c.Get(ScreenModes.Key)?.Trim() == "1")
            {
                if (mode.Length == 0) c.Remove(ScreenModes.Key); else c.Set(ScreenModes.Key, mode);
                changes.Add($"registry.txt: display mode back to {ScreenModes.Words(ScreenModes.Of(mode))}");
                regChanged = true;
            }
            // Animation quality and the hotkey icons: the same.
            if (GameTweaks.Restore(c, o) is { Count: > 0 } tweaks)
            {
                changes.AddRange(tweaks);
                regChanged = true;
            }
            foreach (var key in new[] { GameSettingsKeys.GraphicsApiLegacy, GameSettingsKeys.GraphicsApi })
            {
                var ov = o.Get(key);
                var cv = c.Get(key);
                if (ov == cv) continue;
                if (ov == null) c.Remove(key); else c.Set(key, ov);
                changes.Add("registry.txt: graphics API setting restored");
                regChanged = true;
            }
            if (regChanged && write) files.WriteRegistry(c.ToBytes());
        }
        if (write && app.Tool.ScreenModeBefore != null)
        {
            app.Tool.ScreenModeBefore = null;
            app.Tool.Save();
        }
        return changes.Distinct().ToList();
    }

    /// <summary>A change line of the dry run, worded as what will happen.</summary>
    private static string Planned(string change) => change
        .Replace(": original restored byte-for-byte", ": the original file, byte-for-byte", StringComparison.Ordinal)
        .Replace(" restored", "", StringComparison.Ordinal)
        .Replace(": removed", ": removed (not in the original)", StringComparison.Ordinal);
}

public static class ReportCommand
{
    public static int Run(App app)
    {
        var dir = SessionFiles.Resolve(app, app.Args.Get("session") ?? app.Args.Positionals.FirstOrDefault());
        if (dir == null) { app.Ui.Error("No session found in " + AppPaths.ResultsRoot); return 1; }
        var s = SessionFiles.Load(dir);
        if (s == null) { app.Ui.Error($"{dir} has no session.json"); return 1; }
        SessionFiles.WriteReports(s, dir, html: true);
        if (app.Args.Has("full-text"))
        {
            app.Ui.Plain(ReportBuilder.Text(s));
        }
        else
        {
            app.Ui.Title($"{TuneSummary.Title(s)} {app.Ui.G.Dot} {s.SessionId}", s.ToolVersion.Length > 0 ? "version " + s.ToolVersion : null);
            ResultView.Show(app.Ui, s, dir);
        }
        app.Ui.Line();
        app.Ui.Ok($"report.txt, report.html and report.json are in {dir}" + (app.Args.Has("full-text") ? "" : " ('--full-text' prints every comparison and run here)"));
        app.JsonResult = s;
        return 0;
    }
}

public static class SettingsCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        ui.Title("game settings the tool can set", "SCPSL Auto-Tune " + App.Version);
        var game = app.LocateGame();
        var now = game == null ? null : ApplyService.ReadTweaks(game);
        bool animDone = now is { AnimationQuality: GameTweaks.AnimationVeryLow };
        bool iconsDone = now is { Hotkeys: > 0, IconsShown: 0 };

        ui.Heading("Set by this tool (it asks first)");
        Row(ui, "Hotkey icons", now == null ? "unknown" : now.Hotkeys == 0 ? "no hotkeys set up" : iconsDone ? "hidden" : $"{now.IconsShown} of {now.Hotkeys} shown", "hidden", iconsDone,
            now is { Hotkeys: 0 } ? "nothing to hide" : GameSettingsKeys.HotkeyIconsGain + "; the hotkeys keep working");
        Row(ui, "Animation quality", now == null ? "unknown" : GameTweaks.LevelName(now.AnimationQuality), GameTweaks.LevelName(GameTweaks.AnimationVeryLow), animDone,
            GameSettingsKeys.AnimationQualityGain);
        ui.Heading("Set these yourself in the game's settings");
        ui.Line(ConsoleUi.S("    " + "VSync and FPS limiter".PadRight(26), ConsoleUi.Strong), ConsoleUi.S("Off", ConsoleUi.Text),
            ConsoleUi.S("   For more FPS than your monitor shows; tunes switch them off by themselves", ConsoleUi.Dim));
        if (now != null && ScreenModes.Read(new GameFiles(game!).ReadRegistry()) == ScreenMode.Exclusive)
            ui.Line(ConsoleUi.S("    " + "Display mode".PadRight(26), ConsoleUi.Strong), ConsoleUi.S("Borderless", ConsoleUi.Text),
                ConsoleUi.S("   Exclusive full screen slows DirectX 11 down; a tune measures both and sets the faster", ConsoleUi.Dim));
        ui.Line(ConsoleUi.S("    " + "Shadows, AO, bloom, AA".PadRight(26), ConsoleUi.Strong), ConsoleUi.S("Your choice", ConsoleUi.Text),
            ConsoleUi.S("   The Game settings test (menu 4) measures what each costs on your PC", ConsoleUi.Dim));
        ui.Line();
        ui.Wrapped("    ", "A tune (menu 1 or 2) measures the first two on your PC, if you say yes, and keeps them only if they are faster. They change what you see " +
                           "in game. 'scpsl-auto-tune restore' undoes what the tool set.", ConsoleUi.Dim);

        if (now == null)
        {
            ui.Line();
            ui.Info(game == null ? "  SCP:SL was not found (menu G sets its folder)." : "  registry.txt was not found: start the game once first.");
            return game == null ? 1 : 0;
        }
        ui.Line();
        if (now.Open == GameTweak.None)
        {
            ui.Ok(now.Hotkeys == 0
                ? "Animation quality is already Very low. You have no hotkeys set up, so there are no icons to hide."
                : "Both settings the tool can set are already set.");
            return 0;
        }
        if (!app.Args.Has("game-settings"))
        {
            ui.Wrapped("  ", $"Run 'scpsl-auto-tune settings --game-settings' to set {GameTweaks.Words(now.Open)} without a tune (it asks first).", ConsoleUi.Text);
            return 0;
        }
        if (BenchSession.RefuseIfClientRunning(app, game!)) return 1;
        if (!ui.AskYesNo($"Set {GameTweaks.Words(now.Open)}? This changes what you see in game.", defaultYes: false)) return 2;
        var changes = ApplyService.ApplyTweaks(game!, now.Open, ui);
        if (changes.Count == 0) ui.Info("Already set.");
        ui.Info("Undo: scpsl-auto-tune restore");
        app.JsonResult = new { changes };
        return 0;
    }

    private static void Row(ConsoleUi ui, string name, string now, string best, bool done, string gain)
        => ui.Line(ConsoleUi.S("    " + name.PadRight(26), ConsoleUi.Strong),
            ConsoleUi.S("Now ", ConsoleUi.Dim), ConsoleUi.S(UiText.Cap(now).PadRight(20), done ? ConsoleUi.Good : ConsoleUi.Text),
            ConsoleUi.S("Best ", ConsoleUi.Dim), ConsoleUi.S(UiText.Cap(best).PadRight(9), ConsoleUi.Text),
            ConsoleUi.S(done ? "Set" : UiText.Cap(gain), done ? ConsoleUi.Good : ConsoleUi.Dim));
}
