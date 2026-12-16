using System.Runtime.InteropServices;
using System.Text;
using SLAutoTune;
using SLAutoTune.Commands;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

// Exit codes: 0 success, 1 error, 2 aborted by the user.
return await Entry.MainAsync(args);

internal static class Entry
{
    private static readonly string[] AdminFree = { "help", "version", "report", "reports", "params", "ui-demo", "crashes" };
    private static bool _relaunched;
    /// <summary>The user left the menu with Exit: no "Press any key to close" after that.</summary>
    private static bool _menuExited;

    public static async Task<int> MainAsync(string[] argv)
    {
        // Game priority's background task (run by its scheduled task as SYSTEM, without a console window to talk to).
        if (argv.Length == 1 && argv[0] == SLAutoTune.Core.Util.GamePriorityTask.Argument)
            return SLAutoTune.Priority.GamePriorityAgent.Run();
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }
        var args = Args.Parse(argv);
        bool ownConsole = Native.ConsoleProcessCount() <= 1 && !Console.IsInputRedirected;
        bool pause = (ownConsole || argv.Length == 0) && !args.Has("no-pause") && !args.Has("json");

        int rc;
        try
        {
            rc = await RunAsync(args);
        }
        catch (OperationCanceledException)
        {
            rc = 2;
        }
        if (pause && !_relaunched && !_menuExited)
        {
            Console.WriteLine();
            Console.Write("Press any key to close...");
            try { Console.ReadKey(intercept: true); } catch { }
        }
        return rc;
    }

    private static async Task<int> RunAsync(Args args)
    {
        if (args.Errors.Count > 0)
        {
            foreach (var e in args.Errors) Console.Error.WriteLine("error: " + e);
            Console.Error.WriteLine("Run 'scpsl-auto-tune help' for usage.");
            return 1;
        }
        if (args.Has("version") || args.Command == "version")
        {
            Console.WriteLine($"SCPSL Auto-Tune {App.Version}");
            if (args.Has("verbose"))
            {
                var plugin = SLAutoTune.Server.ServerManager.EmbeddedPlugin();
                Console.WriteLine(plugin == null
                    ? "embedded plugin: missing"
                    : $"embedded plugin: SLAutoTuneBench.dll {plugin.Length} bytes sha256 {GameFiles.Sha256(plugin)}");
                Console.WriteLine($".NET {Environment.Version}, {RuntimeInformation.OSDescription}");
            }
            return 0;
        }
        if (args.Has("help") || args.Command == "help")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string cmd = args.Command ?? "menu";
        if (!AdminFree.Contains(cmd) && !Elevation.IsElevated())
        {
            Console.WriteLine("SCPSL Auto-Tune needs administrator rights (ETW frame capture, writing boot.config under Program Files).");
            Console.WriteLine("Relaunching elevated - confirm the Windows prompt...");
            _relaunched = true;
            var code = Elevation.RelaunchElevated(args.Raw);
            if (code == null)
            {
                Console.Error.WriteLine("Elevation was declined.");
                return 2;
            }
            return code.Value;
        }

        AppPaths.EnsureBase();
        var app = new App(args);
        using var mutex = new Mutex(false, AppPaths.InstanceMutex);
        bool owned = false;
        try { owned = mutex.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
        if (!owned && cmd is not ("detect" or "report" or "reports" or "params" or "ui-demo" or "crashes"))
        {
            app.Ui.Error("Another SCPSL Auto-Tune instance is running.");
            return 1;
        }
        try
        {
            InstallSignalHandlers(app);
            if (cmd is not ("detect" or "report" or "reports" or "params" or "ui-demo" or "crashes"))
            {
                RestoreGuard.RecoverIfNeeded(app.Ui);
                SLAutoTune.Priority.GamePriorityService.UpdateIfOutdated(app.Ui);
            }

            OwnsInstance = owned;
            int rc = cmd == "menu" ? await MenuAsync(app) : await DispatchAsync(app, cmd);
            if (args.Has("json") && app.JsonResult != null)
                Console.Out.WriteLine(Json.Serialize(app.JsonResult));
            return rc;
        }
        catch (OperationCanceledException)
        {
            app.Ui.Warn("Aborted.");
            return 2;
        }
        catch (BackToMenuException)
        {
            return 2;
        }
        catch (Exception ex)
        {
            app.Ui.Error(ex.Message);
            if (args.Has("verbose")) app.Ui.Plain(ex.ToString());
            return 1;
        }
        finally
        {
            if (owned) { try { mutex.ReleaseMutex(); } catch { } }
        }
    }

    /// <summary>This process is the one SCPSL Auto-Tune instance (no session runs in another).</summary>
    private static bool OwnsInstance;

    public static async Task<int> DispatchAsync(App app, string cmd)
    {
        app.Ui.TaskTitle = cmd switch
        {
            "tune" => app.Args.Has("full") ? "Full tune" : app.Args.Has("resume") ? "Tune" : "Quick tune",
            "apitest" => "Graphics API test",
            "affinity" => "CPU affinity & priority test",
            "warmup" => "Shader warm-up",
            "bench" => "A/B test",
            _ => null,
        };
        try
        {
            return await DispatchCoreAsync(app, cmd);
        }
        finally
        {
            app.Ui.TaskTitle = null;
            app.Ui.WindowIdle();
            // Nothing personal is written since 1.6; folders of older versions (here, and in their own folders next to this
            // one) are checked once (IP addresses, SteamIDs, names hidden, their ".private" file deleted) after a command.
            if (OwnsInstance) ResultsPrivacy.Sweep(ReportsCommand.ResultRoots(app));
        }
    }

    private static async Task<int> DispatchCoreAsync(App app, string cmd)
    {
        var ct = app.Cts.Token;
        return cmd switch
        {
            "detect" => DetectCommand.Run(app),
            "tune" => await TuneCommand.RunAsync(app, ct),
            "apply" => ApplyCommand.Run(app),
            "restore" => RestoreCommand.Run(app),
            "bench" => await BenchCommand.RunAsync(app, ct),
            "apitest" => await ApiTestCommand.RunAsync(app, ct),
            "affinity" => await AffinityCommand.RunAsync(app, ct),
            "priority" => PriorityCommand.Run(app),
            "warmup" => await WarmupCommand.RunAsync(app, ct),
            "report" => ReportCommand.Run(app),
            "reports" => ReportsCommand.Run(app),
            "record" => await RecordCommand.RunAsync(app, ct),
            "windows" => await WindowsCommand.RunAsync(app, ct),
            "settings" => SettingsCommand.Run(app),
            "params" => ParamsCommand.Run(app),
            "buildname" => BuildNameCommand.Run(app),
            "crashes" => CrashesCommand.Run(app),
            "ui-demo" => await SLAutoTune.UI.UiDemo.RunAsync(app, ct),
            _ => Unknown(app, cmd),
        };
    }

    private static int Unknown(App app, string cmd)
    {
        app.Ui.Error($"Unknown command '{cmd}'. Run 'scpsl-auto-tune help'.");
        return 1;
    }

    /// <summary>The interactive menu: (key, command, extra args, title, time it takes, note, group).</summary>
    private static readonly (string Key, string Cmd, string[] Extra, string Title, string Time, string Note, string Group)[] MenuItems =
    {
        ("1", "tune", new[] { "--quick" }, "Quick tune", "~45-105 min", "tunes the graphics API you choose", "TUNE"),
        ("2", "tune", new[] { "--full" }, "Full tune", "~1.5-2.5 h", "Vulkan vs DX12 vs DX11, finer steps", "TUNE"),
        ("3", "apitest", Array.Empty<string>(), "Graphics API test", "~15-40 min", "which API is fastest on your PC", "TEST"),
        ("4", "affinity", Array.Empty<string>(), "CPU affinity & priority", "~1-1.5 h", "sets of CPU cores, then high priority", "TEST"),
        ("5", "warmup", Array.Empty<string>(), "Shader warm-up", "~8 min", "after GPU driver or game updates", "TEST"),
        ("6", "record", Array.Empty<string>(), "Match recording", "", "FPS of a real match on a server you join", "TEST"),
        ("7", "priority", Array.Empty<string>(), "Game priority", "", "high priority, CPUs, boot.config kept after updates", "PLAY"),
        ("8", "detect", Array.Empty<string>(), "Detect my PC", "", "hardware, game files and the starting config", "INFO"),
        ("9", "reports", Array.Empty<string>(), "Reports", "", "every tune, test and match recording so far", "INFO"),
        ("10", "params", Array.Empty<string>(), "What gets tested", "", "every tuned setting and why", "INFO"),
        ("11", "restore", Array.Empty<string>(), "Restore original files", "", "undo everything the tool changed", "MORE"),
        ("12", "buildname", Array.Empty<string>(), "Build name", "", "your name in colour on the game's debug info panel", "MORE"),
        ("13", "crashes", Array.Empty<string>(), "Game crashes", "", "what Windows recorded each time SCP:SL crashed", "MORE"),
    };

    /// <summary>The width of the menu's time column ("~45-105 min" and a gap).</summary>
    private const int MenuTimeWidth = 13;

    /// <summary>
    /// The unfinished tune the menu offers to resume, or null. The game build is checked here; the GPU driver only when
    /// the tune starts (its detection takes a moment).
    /// </summary>
    private static TuneState? UnfinishedTune(App app)
    {
        try
        {
            if (!File.Exists(AppPaths.ActiveSessionFile)) return null;
            var dir = File.ReadAllText(AppPaths.ActiveSessionFile).Trim();
            var s = Directory.Exists(dir) ? SessionFiles.Load(dir) : null;
            var game = GameInstall.Locate(app.Args.Get("game-dir"));
            var now = game == null ? null : new SLAutoTune.Core.Model.SystemProfile { Game = new SLAutoTune.Core.Model.GameInfo { BuildId = game.BuildId } };
            return s is { Finished: false } && s.Runs.Any(r => r.Counted) && ResumeRules.Check(s, App.Version, now) == ResumeRules.Block.None ? s : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>"4 job workers, threading mode 6, late-update sync" from the keys the tool tunes.</summary>
    internal static string BootSummary(BootConfigDocument doc)
    {
        var parts = new List<string>
        {
            doc.Get(ManagedKeys.JobWorkerCount) is string w ? $"{w} job workers" : "automatic job workers",
            doc.Get(ManagedKeys.GfxThreadingMode) is string m ? $"threading mode {m}" : "default threading mode",
        };
        if (doc.Get(ManagedKeys.GfxEnableGfxJobs)?.Trim() == "0") parts.Add("graphics jobs off");
        if (doc.Get(ManagedKeys.GfxJobsSync) is string sync) parts.Add(sync == ManagedKeys.LateUpdateSync ? "late-update sync" : "sync " + sync);
        if (doc.Get(ManagedKeys.JobBatching)?.Trim() == "0") parts.Add("job batching off");
        if (ExtraKeys.PresentState(k => doc.Get(k)) == "flip") parts.Add("DX11 flip model");
        return string.Join(", ", parts);
    }

    /// <summary>Cuts <paramref name="s"/> to one status line, at a word boundary when there is one.</summary>
    private static string Fit(string s, int max)
    {
        max = Math.Max(max, 20);
        if (s.Length <= max) return s;
        int cut = max - 3;
        int space = s.LastIndexOf(' ', cut);
        if (space > max / 2) cut = space;
        return s[..cut].TrimEnd(' ', ',', ';', ':') + "...";
    }

    private static string Day(DateTime utc) => utc.ToLocalTime().ToString("MMM d, HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Two or three status lines under the banner: the game, the last result, the measured API.</summary>
    private static void MenuStatus(App app)
    {
        var ui = app.Ui;
        try
        {
            var game = GameInstall.Locate(app.Args.Get("game-dir"));
            if (game == null)
            {
                ui.Line(S("   GAME   ", Dim), S("SCP: Secret Laboratory not found; pass --game-dir <folder>", Neutral));
            }
            else
            {
                var files = new GameFiles(game);
                var api = files.CurrentApi();
                var boot = files.ReadBoot();
                var doc = BootConfigDocument.Parse(boot);
                var cfg = TuneConfig.FromFile(doc, api ?? GraphicsApi.DX11);
                string orig = Path.Combine(AppPaths.OriginalBackup, "boot.config");
                bool changed = File.Exists(orig) && !File.ReadAllBytes(orig).AsSpan().SequenceEqual(boot);
                string bootText = cfg.IsStock ? "Northwood's stock settings" : BootSummary(doc);
                string apiText = (api ?? GraphicsApi.DX11).DisplayName() + (api == null ? " (default)" : "");
                string mark = changed ? "  (changed by the tool)" : "";
                bootText = Fit(bootText, ui.Width - 10 - apiText.Length - 17 - mark.Length);
                ui.Line(S("   GAME   ", Dim), S(apiText, Strong), S($"  {ui.G.Dot}  boot.config: ", Dim), S(bootText, Text), S(mark, Dim));
                // A build name (build-guid that isn't a GUID), drawn the way the game draws it.
                string guid = UnityBootReader.Get(boot, "build-guid") ?? "";
                if (guid.Length > 0 && !UnityRichText.LooksLikeGuid(guid))
                {
                    var name = new List<Span> { S("   NAME   ", Dim) };
                    var segs = UnityRichText.Parse(guid);
                    int room = ui.Width - 12, used = 0;
                    foreach (var sp in BuildNameCommand.Preview(segs))
                    {
                        if (used >= room) break;
                        var t = sp.Text.Length > room - used ? sp.Text[..(room - used)] : sp.Text;
                        name.Add(sp with { Text = t });
                        used += t.Length;
                    }
                    bool ours = app.Tool.BuildName?.Value == guid;
                    name.Add(S(ours ? "  (build name)" : "  (custom build-guid, not set by the tool)", Dim));
                    ui.Line(name.ToArray());
                }
            }
        }
        catch (Exception) { }
        try
        {
            string last = app.Tool.LastSessionDir;
            var s = last.Length > 0 && File.Exists(SessionFiles.StatePath(last)) ? SessionFiles.Load(last) : null;
            // A session that failed before measuring anything (setup) is not a result.
            if (s != null && (s.Finished || (s.Aborted && s.Runs.Any(r => r.Counted))))
            {
                var (text, tone) = TuneSummary.Headline(s);
                string head = $"{TuneSummary.Title(s)}, {Day(s.CreatedUtc)}: ";
                string mark = s.Applied ? "  (applied)" : "";
                ui.Line(S("   LAST   ", Dim), S(head, Text), S(Fit(text, ui.Width - 10 - head.Length - mark.Length), ToneColor(tone)), S(mark, Dim));
            }
        }
        catch (Exception) { }
        if (app.Tool.LastApiMeasurement is { } m)
        {
            string result = m.Recommended is { } r ? $"{r.DisplayName()} fastest" : "no API clearly faster";
            ui.Line(S("   APIS   ", Dim), S(result, Strong), S($"  (your {m.Source}, {m.When})", Dim));
        }
        try
        {
            var gp = SLAutoTune.Priority.GamePriorityService.Read(checkTask: false);
            if (gp.On && gp.Settings is { } settings)
            {
                var parts = new List<string>();
                if (settings.HighPriority) parts.Add("high priority");
                if (settings.CpuMask != 0) parts.Add(CpuAffinity.Words(settings.CpuMask));
                if (settings.KeepsBootConfig) parts.Add("boot.config kept");
                ui.Line(S("   PRIO   ", Dim), S("Game priority on", Good),
                    S($"  ({string.Join(", ", parts)}{(gp.AgentRunning ? "" : "; its task is not running now")}, menu 7)", Dim));
                // Keep boot.config stopped (the game's engine changed, the file is a link...): worth seeing at a glance.
                if (settings.KeepsBootConfig && gp.Status?.BootConfigNote is string note)
                    ui.Line(S("          ", Dim), S(Fit("Keep boot.config: " + note, ui.Width - 10), Neutral));
            }
        }
        catch (Exception) { }
    }

    private static async Task<int> MenuAsync(App app)
    {
        var original = app.Args;
        var ui = app.Ui;
        bool first = true;
        while (true)
        {
            app.ResetCancellation();
            Interlocked.Exchange(ref _ctrlC, 0);
            if (!first) ui.ClearScreen();
            first = false;
            ui.Banner($"finds the fastest settings for SCP: Secret Laboratory on your PC {ui.G.Dot} v{App.Version}", "credits", App.Credits);
            ui.WindowIdle();
            ui.Rule();
            MenuStatus(app);
            var unfinished = UnfinishedTune(app);
            string? group = null;
            for (int i = 0; i < MenuItems.Length; i++)
            {
                var m = MenuItems[i];
                // Each key a chip, its colour a step along the brand gradient down the menu.
                var tint = Theme.BrandAt(MenuItems.Length <= 1 ? 0 : (double)i / (MenuItems.Length - 1));
                if (m.Group != group)
                {
                    ui.Line();
                    ui.Line(S("   "), C(ui.G.Block, tint, AccentDim), C(" " + m.Group, Theme.Shade(tint, 0.85), AccentDim, bold: true));
                    group = m.Group;
                }
                MenuRow(ui, m.Key, m.Title, m.Time, S(m.Note, Dim), tint);
                if (m.Key == "2" && unfinished != null)
                {
                    int runs = unfinished.Runs.Count(r => r.Counted);
                    MenuRow(ui, "R", "Resume unfinished tune", "",
                        S($"{unfinished.Mode.ToString().ToLowerInvariant()} tune from {Day(unfinished.CreatedUtc)}, {runs} runs done", Neutral), Theme.Of(Neutral));
                }
            }
            ui.Line();
            MenuRow(ui, "0", "Exit", "", S(""), Theme.Shade(Theme.Of(Dim), 0.9));
            ui.Line();
            _atMenuPrompt = true;
            string? choice = ui.AskLine($"   {ui.G.Arrow} Choice: ")?.Trim();
            _atMenuPrompt = false;
            if (choice == null || choice == "0" || choice.Equals("q", StringComparison.OrdinalIgnoreCase))
            {
                _menuExited = true;
                return 0;
            }

            string cmd;
            string[] extra;
            if (choice.Equals("r", StringComparison.OrdinalIgnoreCase) && unfinished != null)
            {
                (cmd, extra) = ("tune", new[] { "--resume" });
            }
            else
            {
                var item = MenuItems.FirstOrDefault(m => m.Key == choice);
                if (item.Cmd == null) continue;
                (cmd, extra) = (item.Cmd, item.Extra);
                if (cmd == "tune" && unfinished != null)
                {
                    // Starting a new tune replaces the unfinished one; resuming is [R].
                    if (!ui.AskYesNo($"An unfinished {unfinished.Mode.ToString().ToLowerInvariant()} tune from {Day(unfinished.CreatedUtc)} can still be resumed ([R]). " +
                                     $"Start a new {item.Title.ToLowerInvariant()} instead? The unfinished one can't be resumed afterwards.", defaultYes: false))
                        continue;
                    extra = extra.Append("--fresh").ToArray();
                }
            }
            app.Args = original.WithCommand(cmd, extra);
            ui.ResetSteps();
            ui.ClearScreen();
            int rc;
            ui.InMenu = true;
            try
            {
                rc = await DispatchAsync(app, cmd);
            }
            catch (BackToMenuException)
            {
                // Chosen at a question before anything changed: straight back to the menu.
                continue;
            }
            catch (OperationCanceledException)
            {
                rc = 2;
            }
            catch (Exception ex)
            {
                rc = 1;
                ui.Error(ex.Message);
            }
            finally
            {
                ui.InMenu = false;
            }
            ui.Line();
            if (rc == 0) ui.Ok("Done.");
            else if (rc == 2) ui.Warn("Stopped.");
            else ui.Error("Finished with errors (see above).");
            ui.Line(S("   Press any key to return to the menu...", Dim));
            _atMenuPrompt = true;
            try { Console.ReadKey(intercept: true); } catch { }
            _atMenuPrompt = false;
        }
    }

    /// <summary>One menu line: the key as a coloured chip, the title, the note.</summary>
    /// <summary>A menu row: the key as a chip, the title, how long it takes (a column of its own), and the note.</summary>
    private static void MenuRow(ConsoleUi ui, string key, string title, string time, Span note, Rgb tint)
        => ui.Line(S("     "), Chip($" {key,2} ", tint), S("  " + title.PadRight(25), Strong), S(time.PadRight(MenuTimeWidth), Text),
            note with { Text = Fit(note.Text, ui.Width - (5 + 4 + 2 + 25 + MenuTimeWidth)) });

    /// <summary>True while the menu waits for a key: nothing runs, so Ctrl+C closes the tool.</summary>
    private static volatile bool _atMenuPrompt;

    private static PosixSignalRegistration? _hup, _term;
    private static int _ctrlC;

    private static void InstallSignalHandlers(App app)
    {
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (_atMenuPrompt)
            {
                Console.WriteLine();
                Environment.Exit(0);
            }
            if (Interlocked.Increment(ref _ctrlC) == 1)
            {
                app.Ui.Warn("Ctrl+C: stopping and restoring your files. Press it again to force.");
                app.Cts.Cancel();
            }
            else
            {
                app.EmergencyCleanup?.Invoke();
                Environment.Exit(2);
            }
        };
        // Console window closed / logoff / shutdown: Windows gives us a few seconds. Restore synchronously.
        Action<PosixSignalContext> emergency = ctx =>
        {
            ctx.Cancel = false;
            try { app.EmergencyCleanup?.Invoke(); } catch { }
        };
        try
        {
            _hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, emergency);
            _term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, emergency);
        }
        catch (PlatformNotSupportedException) { }
    }

    public const string Usage = """
SCPSL Auto-Tune - finds and applies the fastest boot.config for SCP: Secret Laboratory.

Usage: scpsl-auto-tune [command] [options]        (no command: interactive menu)

Commands
  detect                       Print the system profile and the rule-based starting config.
  tune [--quick|--full]        Measure on the in-game benchmark, then apply the winner.
                               Quick: asks which graphics API to tune (or --api; auto = the fastest in your
                               last API test, else the API the game uses, measured against DX11 first when it
                               is DX12 or Vulkan). Full: measures Vulkan, DX12 and DX11 first and steps finer.
                               Both tune job workers and threading mode (Vulkan, DX12), then check job
                               batching and graphics-jobs sync, a quick round each (--extras all: also the
                               DX11 flip model, background workers and the spin wait; --extras none). The
                               result replaces settings of your own only when it is clearly faster.
                               Then, for information only, the result on every CPU vs the game kept on all
                               its best cores (the P-cores, the whole V-Cache CCD, AMD's full-size cores; CPUs
                               with two kinds of cores, other CPUs with --affinity-check, never with --no-
                               affinity-check), and at normal vs high priority (not with --no-priority-check).
                               At the end it offers Game priority and Keep boot.config (--game-priority and
                               --keep-boot-config answer yes, --no-game-priority skips both).
                               A stopped tune continues with --resume (menu R); --fresh starts over.
       [--api auto|vulkan|dx11|dx12] [--extras none|default|all] [--resume|--fresh] [--no-apply]
       [--game-settings|--no-game-settings] [--strict-spec-rule] [--skip-shader-warmup]
       [--remove-harmful|--keep-harmful] [--affinity-check|--no-affinity-check]
       [--no-priority-check] [--game-priority] [--keep-boot-config|--no-keep-boot-config]
  apitest                      Vulkan shader warm-up (if needed), then Vulkan, DX12 and DX11 compared, each
       [--rounds N] [--no-apply]  with the settings that suit it; offers to switch to the winner.
  affinity [cpus ...]          CPU affinity and priority test (menu 4): your settings on every CPU vs the game
       [--rounds N]            kept on several sets of CPUs (the whole V-Cache CCD or the P-cores or AMD's
       [--no-priority]         full-size cores, every core but the first, one thread of each core, only 4
       [--priority-only]       and only 3 cores with job workers sized to them, beside those
                               workers on every CPU), a quick round first, then 3 rounds; a set that wins is
                               measured again. Then normal vs high priority (CPU, GPU and I/O priority High,
                               priority boost on). Or name the sets: "affinity 2-15 4-15" (CPU numbers as Task
                               Manager shows them; "2-7+10-15" joins ranges). Changes nothing by itself;
                               offers Game priority.
  priority [status|on|off]     Game priority (menu 7): a background task (a scheduled task that runs as SYSTEM
       [--cpus <set>]          from a copy of the tool in Program Files) sets the game's CPU, GPU and I/O
       [--every-cpu]           priority High and priority boost on (not with --cpus-only), and keeps it on the
       [--cpus-only]           CPUs a test found faster or --cpus, each time the game starts. It asks before
       [--insist]              it overrides another program's setting (Process Lasso, a launch option, Image
       [--keep-boot-config]    File Execution Options); --insist sets them again whenever one changes them
       [--no-keep-boot-config] back. Keep boot.config sets your tuned boot.config lines again when a game
       [--keep-boot-config-only]  update (or Steam's file check) puts the game's own file back. 'off' (or
                               restore) removes it.
  bench <configA> <configB>    Manual interleaved A/B (A B A B A). Config: "vulkan,w4,m6", "dx11,w2,m3,late",
        [--rounds N]           "stock,vulkan", "current", "current,nobatch", "dx11 w2 m3 late flip",
                               any key=value or -key boot.config reads, or a path to a boot.config file;
                               "cpus=2-11" (or "aff=FFC") keeps the game on those CPUs, "prio=high" runs it
                               at high priority.
  apply --from <session|last>  Apply the winner of a finished tune.
  restore [--exact]            Put back the original boot.config and the tool's registry.txt changes, and
                               turn Game priority off.
  warmup [--backup-cache|--restore-cache]   Shader warm-up run (~8 min) / NVIDIA GLCache backup.
  reports                      Every saved report, grouped and newest first; pick one to see it (menu 9).
  report [--session <dir>]     Show the last (or given) result again and rewrite report.txt/.html/.json.
       [--full-text]           Print every comparison and run as well.
  params [--all]               What the tuner tests and why (--all: every boot.config key the game reads).
  record                       Measure the FPS of a real match on a server you join (menu 6). Loading screens
       [--start join|restart]  and menus (from the game's log) and unfocused time are left out. Starts when
       [--stop round|manual]   you join a server or at the next round restart; stops at the end of the round
       [--minutes N]           or when you press Enter (or the game closes, or after N minutes).
  settings [--game-settings]   Show (or apply, with consent) the measured game-settings gains.
  buildname                    Put your name, in Unity rich-text colours, where the game shows its build GUID
       [--name <text> [--color <c>] [--color2 <c>] [--style solid|gradient|rainbow|plain] [--bold] [--italic]]
       [--reset]               (boot.config build-guid; colours: a Unity name like red or #rrggbb). --reset puts
                               the game's own GUID back (restore does too).
  windows scan|apply|undo|resume [ids]   Windows optimization module (reversible fixes).
  crashes [--days N]           The game's crashes Windows recorded (last 14 days): when, the module and the
                               exception (menu 13). Works without administrator rights.

Options
  --yes                Answer yes to consent prompts.     --json       Print the final summary as JSON.
  --game-dir <dir>     SCP:SL client folder.              --server-dir <dir>   Dedicated server folder.
  --port <n>           Benchmark server port (7790).      --results <dir>      Results folder.
  --rounds <n>         Rounds per comparison (2).         --verbose    More detail.
  --no-color           Plain text (also NO_COLOR=1).      --ascii      ASCII drawing characters only.
  --basic-color        Only the 16 console colours (no 24-bit colour).
  --other-account      Go on when the tool runs as another Windows user than the one signed in (it asks).

Exit codes: 0 success, 1 error, 2 aborted.  Undo everything: scpsl-auto-tune restore  (or Steam > Verify integrity).
""";
}
