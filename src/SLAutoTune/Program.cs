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
    private static readonly string[] AdminFree = { "help", "version", "report", "reports", "params", "ui-demo", "crashes", "gamedir" };
    private static bool _relaunched;
    /// <summary>The user left the menu with Exit: no "Press any key to close" after that.</summary>
    private static bool _menuExited;
    private static ConsoleUi? _ui;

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
            Browser.Offer(_ui ?? new ConsoleUi(), SessionFiles.LastPage, "Close this window", "close");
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
        _ui = app.Ui;
        using var mutex = new Mutex(false, AppPaths.InstanceMutex);
        bool owned = false;
        try { owned = mutex.WaitOne(0); } catch (AbandonedMutexException) { owned = true; }
        if (!owned && cmd is not ("detect" or "report" or "reports" or "params" or "ui-demo" or "crashes" or "gamedir"))
        {
            app.Ui.Error("Another SCPSL Auto-Tune instance is running.");
            return 1;
        }
        try
        {
            InstallSignalHandlers(app);
            if (cmd is not ("detect" or "report" or "reports" or "params" or "ui-demo" or "crashes" or "gamedir"))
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
            "settingstest" => SettingsTestCommand.Title,
            "windows" => "Windows fixes",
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
            "settingstest" => await SettingsTestCommand.RunAsync(app, ct),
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
            "gamedir" => GameFolderCommand.Run(app),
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
        ("1", "tune", new[] { "--quick" }, "Quick tune", QuickTime, "start here: tunes the graphics API you choose", "TUNE"),
        ("2", "tune", new[] { "--full" }, "Full tune", FullTime, "also compares Vulkan, DX12 and DX11", "TUNE"),
        ("3", "apitest", Array.Empty<string>(), "Graphics API test", "~12-30 min", "which graphics API is fastest on your PC", "TEST"),
        ("4", "settingstest", Array.Empty<string>(), "Game settings test", "~12-17 min", "what an in-game setting costs in FPS", "TEST"),
        ("5", "affinity", Array.Empty<string>(), "CPU affinity & priority", "~45-75 min", "which CPU cores and priority are fastest", "TEST"),
        ("6", "warmup", Array.Empty<string>(), "Shader warm-up", "~8 min", "removes Vulkan stutter after updates", "TEST"),
        ("7", "record", Array.Empty<string>(), "Match recording", "", "your FPS in a real match on any server", "TEST"),
        ("8", "priority", Array.Empty<string>(), "Game priority", "", "high priority (and faster cores) when you play", "PLAY"),
        ("9", "windows", Array.Empty<string>(), "Windows fixes", "", "the fast GPU, power plan, Game DVR and more", "PLAY"),
        ("10", "detect", Array.Empty<string>(), "Detect my PC", "", "hardware, game files and the starting settings", "INFO"),
        ("11", "reports", Array.Empty<string>(), "Reports", "", "every tune, test and recording so far", "INFO"),
        ("12", "params", Array.Empty<string>(), "What gets tested", "", "the settings a tune changes, and how", "INFO"),
        ("13", "restore", Array.Empty<string>(), "Restore original files", "", "undoes everything the tool changed", "MORE"),
        ("14", "buildname", Array.Empty<string>(), "Build name", "", "your name in colour on the game's debug panel", "MORE"),
        ("15", "crashes", Array.Empty<string>(), "Game crashes", "", "when SCP:SL crashed, and in which file", "MORE"),
        ("G", "gamedir", Array.Empty<string>(), "Game folder", "", "", "MORE"),
    };

    /// <summary>How long a quick and a full tune take (see TuneCommand.TimeQuick and TimeFull).</summary>
    private const string QuickTime = "~20-50 min", FullTime = "~40-90 min";

    /// <summary>The width of the menu's time column ("~40-90 min" and a gap).</summary>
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
            var game = app.LocateGame();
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
            var game = app.LocateGame();
            if (game == null)
            {
                ui.Line(S("   GAME   ", Dim), S("SCP: Secret Laboratory not found: press G to choose its folder", Neutral));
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
                // The 15.0 public beta: the tests refuse it, so say so up front.
                string lineText = game.Line == SLAutoTune.Core.Util.GameLine.L15 ? $"SCP:SL 15.0 beta, not supported yet  {ui.G.Dot}  " : "";
                bootText = Fit(bootText, ui.Width - 10 - lineText.Length - apiText.Length - 17 - mark.Length);
                ui.Line(S("   GAME   ", Dim), S(lineText, Neutral), S(apiText, Strong), S($"  {ui.G.Dot}  boot.config: ", Dim), S(bootText, Text), S(mark, Dim));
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
                string head = $"{SLAutoTune.Core.Util.UiText.Cap(TuneSummary.Title(s))}, {Day(s.CreatedUtc)}: ";
                string mark = s.Applied ? "  (applied)" : "";
                ui.Line(S("   LAST   ", Dim), S(head, Text), S(Fit(text, ui.Width - 10 - head.Length - mark.Length), ToneColor(tone)), S(mark, Dim));
            }
        }
        catch (Exception) { }
        if (ScreenModeStep.Last(app) is { } m)
        {
            string result = m.Recommended is { } r ? $"{r.DisplayName()} fastest" : "No API clearly faster";
            // Another API than DirectX 11 only wins against a DirectX 11 that exclusive full screen holds back: say how it ran.
            string how = m.HoldsFor(dx11Borderless: true) ? "" : "; DirectX 11 ran in exclusive full screen";
            ui.Line(S("   APIS   ", Dim), S(result, Strong), S($"  (your {m.Source}, {m.When}{how})", Dim));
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
                    S($"  ({string.Join(", ", parts)}{(gp.AgentRunning ? "" : "; its task is not running now")}, menu 8)", Dim));
                // Keep boot.config stopped (the game's engine changed, the file is a link...): worth seeing at a glance.
                if (settings.KeepsBootConfig && gp.Status?.BootConfigNote is string note)
                    ui.Line(S("          ", Dim), S(Fit("Keep boot.config: " + note, ui.Width - 10), Neutral));
            }
        }
        catch (Exception) { }
    }

    /// <summary>The menu's screen: the banner, the status lines and the options (and R when a tune can be resumed).</summary>
    internal static void DrawMenu(App app, TuneState? unfinished)
    {
        var ui = app.Ui;
        ui.Banner($"Finds the fastest settings for SCP: Secret Laboratory on your PC {ui.G.Dot} v{App.Version}", "Credits", App.Credits,
            SLAutoTune.Core.Config.PriorRules.Evidence.Slogan);
        ui.WindowIdle();
        ui.Rule();
        MenuStatus(app);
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
            MenuRow(ui, m.Key, m.Title, m.Time, m.Cmd == "gamedir" ? FolderNote(app) : S(m.Note, Dim), tint);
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
            var unfinished = UnfinishedTune(app);
            DrawMenu(app, unfinished);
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
                var item = MenuItems.FirstOrDefault(m => m.Key.Equals(choice, StringComparison.OrdinalIgnoreCase));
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
            SessionFiles.LastPage = null;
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
            ui.Line();
            _atMenuPrompt = true;
            Browser.Offer(ui, SessionFiles.LastPage, "Back to the menu", "return to the menu");
            _atMenuPrompt = false;
        }
    }

    /// <summary>The Game folder row's note: the folder the tool works on, and whether Steam's or chosen.</summary>
    private static Span FolderNote(App app)
    {
        try
        {
            var game = app.LocateGame();
            int room = Math.Max(20, app.Ui.Width - (5 + 4 + 2 + 25 + MenuTimeWidth) - 10);
            if (game == null)
                return S(app.GameDirOverride is { } dir ? "not found in " + ShortPath(dir, room - 13) : "not found: choose it here", Neutral);
            return S(ShortPath(game.Dir, room) + (app.GameDirOverride != null ? "  (chosen)" : "  (Steam)"), Dim);
        }
        catch (Exception) { return S("", Dim); }
    }

    /// <summary>"D:\SteamLibrary\...\SCP Secret Laboratory": a path cut at a folder to fit, keeping its start and its last folder.</summary>
    internal static string ShortPath(string path, int max)
    {
        if (path.Length <= max) return path;
        int cut = path.LastIndexOfAny(new[] { '\\', '/' });
        string tail = cut > 0 ? path[cut..] : path;
        int head = max - tail.Length - 4;
        char sep = cut > 0 ? path[cut] : '\\';
        if (head < 2) return "..." + path[^Math.Max(1, max - 3)..];
        // Cut at a folder boundary ("C:\...", not "C:\Program File...").
        int at = path.LastIndexOfAny(new[] { '\\', '/' }, Math.Min(head, cut));
        return (at > 0 ? path[..at] : path[..head]) + sep + "..." + tail;
    }

    /// <summary>A menu row: the key as a chip, the title, how long it takes (a column of its own), and the note.</summary>
    private static void MenuRow(ConsoleUi ui, string key, string title, string time, Span note, Rgb tint)
        => ui.Line(S("     "), Chip($" {key,2} ", tint), S("  " + title.PadRight(25), Strong), S(time.PadRight(MenuTimeWidth), Text),
            note with { Text = Fit(SLAutoTune.Core.Util.UiText.Cap(note.Text), ui.Width - (5 + 4 + 2 + 25 + MenuTimeWidth)) });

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

Usage: scpsl-auto-tune [command] [options]        (no command: the menu)

Tuning
  tune [--quick|--full]        Quick: tunes the graphics API you play on (asks, or --api auto|vulkan|dx11|dx12;
                               on Vulkan or DX12 it can measure it against DX11 first). Full: Vulkan, DX12 and
                               DX11 compared first, and two more and two fewer job workers in a quick round.
                               Both: borderless full screen (if your game runs in exclusive and you say yes),
                               hotkey icons and animation quality (if you say yes), job workers, threading
                               mode (Vulkan, DX12), a final check against stock and your own settings, then
                               high priority (and CPU cores on CPUs with two kinds).
       [--extras all]          also job batching, graphics-jobs sync, the DX11 flip model, background workers
                               and the spin wait (never faster in the tunes users sent in)
       [--borderless|--no-borderless]   answers that question: measure borderless full screen, or don't
       [--game-settings|--no-game-settings]   the same for hotkey icons and animation quality
       [--resume|--fresh] [--no-apply] [--no-priority-check] [--affinity-check|--no-affinity-check]
       [--game-priority|--no-game-priority] [--keep-boot-config] [--skip-shader-warmup] [--rounds N]
  apitest [--rounds N]         Vulkan, DX12 and DX11 compared, each with the settings that suit it (menu 3).
       [--borderless|--no-borderless]
  affinity [cpus ...]          Which CPU cores and priority are fastest (menu 5), or the sets you name:
       [--no-priority]         "affinity 2-15 4-15" (CPU numbers as Task Manager shows them). Changes nothing
       [--priority-only]       by itself; offers Game priority.
  bench <configA> <configB>    A/B test (A B A B A). Configs like "vulkan,w4,m6", "dx11,w2,m3", "stock,vulkan",
                               "current", "current,nobatch", key=value pairs, "cpus=2-11", "prio=high",
                               "borderless" (for a game set to exclusive full screen), "noicons" (hotkey icons
                               hidden), "anim0" (animation quality Very low).
  settingstest [--rounds N]    What in-game video settings cost in FPS (menu 4): the game starts, you change
       [--keep-a|--keep-b]     settings in it and quit, then your old (A) and new (B) settings are measured in
                               turns. Afterwards you choose which to keep.

Playing
  priority [status|on|off]     Game priority (menu 8): high CPU, GPU and I/O priority and the faster CPU cores
       [--cpus <set>]          each time the game starts, from a scheduled task. --keep-boot-config also sets
       [--keep-boot-config]    your tuned boot.config lines again after a game update.
  warmup                       Vulkan shader warm-up (~8 min, menu 6).
  record [--minutes N]         Your FPS in a real match on any server (menu 7).
  apply --from <session|last>  Apply the result of a finished tune.
  restore [--exact]            Undo everything the tool changed, Game priority included (menu 13).

Information
  detect                       Your hardware, game files and the starting settings (menu 10).
  reports                      Every saved report (menu 11), to read here or in your browser; 'report' shows
                               the last one again.
  params [--all]               What a tune tests (menu 12); --all: every boot.config key the game reads.
  crashes [--days N]           When the game crashed, and in which file (menu 15). No admin rights needed.
  gamedir [<folder>|auto]      The game folder the tool uses (menu G); 'auto' goes back to Steam's.
  buildname [--name <text>]    Your name in colour on the game's debug panel (menu 14); --reset undoes it.
  windows scan|apply|undo      Optional Windows fixes (menu 9, reversible): SCP:SL on the fast GPU of a PC with
                               two, the power plan, Game DVR, NVIDIA's shader cache and more.

Options
  --yes              answer yes to questions        --json            print the result as JSON
  --game-dir <dir>   the game folder for this run   --results <dir>   where results are saved
  --no-color, --ascii, --basic-color                plainer console output (also NO_COLOR=1)
  --other-account    go on when the tool runs as another Windows user than the one signed in

More options
  tune       --extras none|<check ids>  --remove-harmful|--keep-harmful
             --no-keep-boot-config  --strict-spec-rule (the win rule without its confirming round)
  priority   --every-cpu  --cpus-only  --insist  --no-keep-boot-config  --keep-boot-config-only
  record     --start join|restart  --stop round|manual
  warmup     --backup-cache|--restore-cache (NVIDIA's shader cache)
  report     --session <dir>  --full-text
  buildname  --color <c>  --color2 <c>  --style solid|gradient|rainbow|plain  --bold  --italic
  settings   the game settings the tool can set (hotkey icons, animation quality); --game-settings sets them
  windows    resume [ids]
  every one  --server-dir <dir>  --port <n> (7790)  --rounds <n> (2)  --verbose
             --ignore-cap (go on when a frame-rate limit outside the game holds the runs)

Exit codes: 0 success, 1 error, 2 stopped.  Undo everything: scpsl-auto-tune restore, or Steam's Verify integrity.
""";
}
