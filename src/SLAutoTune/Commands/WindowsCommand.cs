using System.Diagnostics;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.UI;
using SLAutoTune.WindowsModule;

namespace SLAutoTune.Commands;

/// <summary>
/// windows scan | apply [ids] | undo [ids|all] | resume. Every fix is detect -> explain -> ask -> apply -> verify,
/// with an undo record. Fixes that need a reboot are queued and verified after logon by a one-shot task.
/// </summary>
public static class WindowsCommand
{
    private const string TaskName = "SCPSLAutoTune-Resume";
    /// <summary>The same task's name before 1.6 (SL Auto-Tune): deleted with it.</summary>
    private const string LegacyTaskName = "SLAutoTune-Resume";
    private static string JournalPath => Path.Combine(AppPaths.WindowsModule, "undo.json");
    private static string QueuePath => Path.Combine(AppPaths.WindowsModule, "reboot-queue.json");

    private static List<UndoRecord> LoadJournal()
    {
        try { return File.Exists(JournalPath) ? Json.Deserialize<List<UndoRecord>>(File.ReadAllText(JournalPath)) ?? new() : new(); }
        catch { return new(); }
    }

    private static void SaveJournal(List<UndoRecord> j)
    {
        Directory.CreateDirectory(AppPaths.WindowsModule);
        Json.WriteFileAtomic(JournalPath, Json.Serialize(j));
    }

    private static List<string> LoadQueue()
    {
        try { return File.Exists(QueuePath) ? Json.Deserialize<List<string>>(File.ReadAllText(QueuePath)) ?? new() : new(); }
        catch { return new(); }
    }

    private static void SaveQueue(List<string> q)
    {
        Directory.CreateDirectory(AppPaths.WindowsModule);
        Json.WriteFileAtomic(QueuePath, Json.Serialize(q));
    }

    public static Task<int> RunAsync(App app, CancellationToken ct)
    {
        string sub = app.Args.Positionals.FirstOrDefault()?.ToLowerInvariant() ?? "scan";
        var ids = app.Args.Positionals.Skip(1).Select(s => s.ToLowerInvariant()).ToList();
        var game = app.LocateGame();
        // The game part too: which GPU the game last ran on (the GPU fix).
        var profile = Detector.Detect(game, app.Tool, includeGame: game != null);
        string pipelineKey = "";
        try
        {
            if (game != null)
                pipelineKey = Core.Config.ExtraKeys.PipelineKey(Core.Config.BootConfigDocument.Parse(new Game.GameFiles(game).ReadBoot()));
        }
        catch { }
        var fixes = FixCatalog.All(app.Tool, game?.BuildId ?? "", pipelineKey, game?.ExePath);
        int rc = sub switch
        {
            "scan" => Scan(app, profile, fixes),
            "apply" => Apply(app, profile, fixes, ids),
            "undo" => Undo(app, fixes, ids),
            "resume" => Resume(app, profile, fixes),
            _ => Bad(app, sub),
        };
        return Task.FromResult(rc);
    }

    private static int Bad(App app, string sub)
    {
        app.Ui.Error($"Unknown 'windows {sub}'. Use scan, apply [ids], undo [ids|all] or resume.");
        return 1;
    }

    private static int Scan(App app, SystemProfile p, List<Fix> fixes)
    {
        var ui = app.Ui;
        ui.Title("Windows fixes", "SCPSL Auto-Tune " + App.Version);
        ui.Info("Nothing is changed without asking, and every change can be undone.");
        var journal = LoadJournal();
        var json = new List<object>();
        int titleWidth = Math.Clamp(fixes.Max(f => f.Title.Length) + 2, 20, Math.Max(20, ui.Width - 6 - 30 - 20));
        foreach (var f in fixes)
        {
            FixStatus st;
            try { st = f.Detect(p); } catch (Exception ex) { st = new FixStatus(false, "unknown: " + ex.Message); }
            bool applied = journal.Any(r => r.FixId == f.Id && !r.Undone);
            string status;
            ConsoleColor color;
            string mark;
            if (!st.Applicable && st.State.StartsWith("unknown", StringComparison.OrdinalIgnoreCase))
            {
                (status, color, mark) = ("Could not check", ConsoleUi.Dim, "?");
            }
            else if (!st.Applicable)
            {
                (status, color, mark) = (applied ? "Applied" : "OK", ConsoleUi.Good, ui.G.Ok);
            }
            else if (f.Kind == FixKind.Guidance)
            {
                (status, color, mark) = (f.Id == "shader-warmup" ? "Menu 6 does it" : "Do it yourself", ConsoleUi.Neutral, "!");
            }
            else
            {
                (status, color, mark) = (f.SecurityTradeoff ? "Available, security trade-off" : "Available", ConsoleUi.Accent, ui.G.Arrow);
            }
            ui.Line();
            string title = f.Title.Length < titleWidth ? f.Title.PadRight(titleWidth) : f.Title + "  ";
            // The fix's id (for 'windows apply <id>') at the end of the line when it fits, else on a line of its own.
            bool idFits = 6 + title.Length + status.Length + 3 + f.Id.Length <= ui.Width;
            ui.Line(ConsoleUi.S("    " + mark + " ", color), ConsoleUi.S(title, ConsoleUi.Strong), ConsoleUi.S(status, color),
                ConsoleUi.S(idFits ? $"   {f.Id}" : "", ConsoleUi.Dim));
            if (!idFits) ui.Wrapped("      Id       ", f.Id, ConsoleUi.Dim);
            ui.Wrapped("      Now      ", UiText.Cap(st.State.Length > 0 ? st.State : "unknown") + (st.Detail.Length > 0 ? $" ({st.Detail})" : ""), ConsoleUi.Text);
            // A number is a measurement, made on one PC; other effects say what the fix does.
            bool measured = f.Effect.Length > 0 && (f.Effect[0] is '+' or '-' || char.IsDigit(f.Effect[0]));
            ui.Wrapped("      Effect   ", UiText.Cap(f.Effect) + (measured ? " (measured on one PC, not in users' tunes)" : ""), ConsoleUi.Dim);
            if (f.Kind == FixKind.Guidance && st.Applicable)
                ui.Wrapped("      How      ", f.Explain, ConsoleUi.Dim);
            json.Add(new { id = f.Id, title = f.Title, state = st.State, detail = st.Detail, effect = f.Effect, applicable = st.Applicable, kind = f.Kind.ToString(), applied });
        }
        app.JsonResult = json;
        // From the menu: go through the fixes that can be applied now (each asks first). One with a security trade-off
        // (memory integrity) is only applied when named on the command line.
        var offer = fixes.Where(f => f.Kind != FixKind.Guidance && !f.SecurityTradeoff && SafeDetect(f, p) is { Applicable: true }).ToList();
        if (ui.InMenu && offer.Count > 0)
        {
            ui.Line();
            if (ui.AskYesNo($"Go through the {(offer.Count == 1 ? "fix" : offer.Count + " fixes")} available now ({string.Join(", ", offer.Select(f => f.Id))})? " +
                            "Each one asks before it changes anything, and each can be undone.", defaultYes: true))
                return Apply(app, p, fixes, offer.Select(f => f.Id).ToList());
        }
        ui.Heading("Next");
        ui.Bullet("Apply: scpsl-auto-tune windows apply [id ...] (asks before each fix)");
        ui.Bullet("Undo: scpsl-auto-tune windows undo <id|all>");
        ui.Bullet("BIOS settings are never written by this tool.");
        return 0;
    }

    private static FixStatus? SafeDetect(Fix f, SystemProfile p)
    {
        try { return f.Detect(p); }
        catch (Exception) { return null; }
    }

    private static int Apply(App app, SystemProfile p, List<Fix> fixes, List<string> ids)
    {
        var ui = app.Ui;
        var journal = LoadJournal();
        var queue = LoadQueue();
        var selected = ids.Count == 0 ? fixes.Where(f => !f.SecurityTradeoff).ToList() : fixes.Where(f => ids.Contains(f.Id)).ToList();
        foreach (var id in ids.Where(id => fixes.All(f => f.Id != id))) ui.Warn($"unknown fix id '{id}'");
        bool rebootNeeded = false;
        ui.Title("Windows fixes", "SCPSL Auto-Tune " + App.Version);
        ui.Info("Every change asks first. Undo: scpsl-auto-tune windows undo <id|all>");
        foreach (var f in selected)
        {
            var st = f.Detect(p);
            bool measured = f.Effect.Length > 0 && (f.Effect[0] is '+' or '-' || char.IsDigit(f.Effect[0]));
            ui.Phase(f.Title, $"Now: {st.State}{(st.Detail.Length > 0 ? " (" + st.Detail + ")" : "")}. Effect: {UiText.Cap(f.Effect)}" +
                              (measured ? " (measured on one PC, not in users' tunes)" : ""));
            if (!st.Applicable) { ui.Ok("nothing to do"); continue; }
            ui.Wrapped("    ", f.Explain, ConsoleUi.Text);
            if (f.Kind == FixKind.Guidance) continue;
            bool consent;
            if (f.SecurityTradeoff)
            {
                // Explicit consent: must be named on the command line, and confirmed here (--yes does not count) or --i-understand.
                if (!ids.Contains(f.Id)) { ui.Info($"skipped: name it explicitly to apply it (scpsl-auto-tune windows apply {f.Id})"); continue; }
                consent = app.Args.Has("i-understand") ||
                          ui.AskYesNo($"Turn {f.Title} despite the security trade-off described above?", defaultYes: false, ignoreAssumeYes: true);
            }
            else
            {
                consent = ui.AskYesNo($"Apply '{f.Title}'?", defaultYes: false);
            }
            if (!consent) { ui.Info("skipped"); continue; }
            try
            {
                var rec = f.Apply(p);
                journal.Add(rec);
                SaveJournal(journal);
                foreach (var w in rec.Extra.Where(e => e.Key == "warning")) ui.Warn(w.Value);
                if (f.NeedsReboot)
                {
                    rebootNeeded = true;
                    if (!queue.Contains(f.Id)) queue.Add(f.Id);
                    SaveQueue(queue);
                    ui.Ok("applied; takes effect after a reboot (verified automatically at the next logon)");
                }
                else
                {
                    ui.Ok(f.Verify(p) ? "applied and verified" : "applied (verification inconclusive)");
                }
            }
            catch (Exception ex)
            {
                ui.Error($"failed: {ex.Message}");
            }
        }
        if (rebootNeeded)
        {
            CreateResumeTask(ui);
            ui.Warn("Reboot to finish. After logon SCPSL Auto-Tune verifies the queued fixes once.");
        }
        return 0;
    }

    private static int Undo(App app, List<Fix> fixes, List<string> ids)
    {
        var ui = app.Ui;
        var journal = LoadJournal();
        var targets = journal.Where(r => !r.Undone && (ids.Count == 0 || ids.Contains("all") || ids.Contains(r.FixId)))
                             .GroupBy(r => r.FixId).Select(g => g.OrderBy(r => r.AppliedUtc).First()).ToList();
        if (targets.Count == 0) { ui.Info("Nothing to undo."); return 0; }
        foreach (var r in targets)
        {
            var f = fixes.FirstOrDefault(x => x.Id == r.FixId);
            if (f == null) continue;
            try
            {
                f.Undo(r);
                foreach (var rr in journal.Where(x => x.FixId == r.FixId)) rr.Undone = true;
                ui.Ok($"undone: {f.Title}" + (f.NeedsReboot ? " (reboot to take effect)" : ""));
            }
            catch (Exception ex)
            {
                ui.Error($"undo of {f.Id} failed: {ex.Message}");
            }
        }
        SaveJournal(journal);
        return 0;
    }

    private static int Resume(App app, SystemProfile p, List<Fix> fixes)
    {
        var ui = app.Ui;
        var queue = LoadQueue();
        ui.Title("SCPSL Auto-Tune - verifying fixes after reboot");
        foreach (var id in queue)
        {
            var f = fixes.FirstOrDefault(x => x.Id == id);
            if (f == null) continue;
            bool ok = f.Verify(p);
            if (ok) ui.Ok($"{f.Title}: active"); else ui.Warn($"{f.Title}: not active (policy, firmware lock or another tool may have reverted it)");
        }
        SaveQueue(new List<string>());
        DeleteResumeTask();
        return 0;
    }

    private static void CreateResumeTask(UI.ConsoleUi ui)
    {
        var exe = Environment.ProcessPath;
        if (exe == null) return;
        var args = $"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\" windows resume\" /SC ONLOGON /RL HIGHEST /F";
        if (!RunSchtasks(args)) ui.Warn("Could not create the one-shot logon task; run 'scpsl-auto-tune windows resume' after the reboot.");
    }

    private static void DeleteResumeTask()
    {
        RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        RunSchtasks($"/Delete /TN \"{LegacyTaskName}\" /F");
    }

    private static bool RunSchtasks(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("schtasks.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            p.WaitForExit(15000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
