using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.UI;

namespace SLAutoTune.Commands;

public static class DetectCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        var game = app.LocateGame();
        var p = Detector.Detect(game, app.Tool);
        Print(ui, p, game);
        // The API: the fastest one measured on this PC (graphics API test or full tune), else the one the game uses.
        var measured = ScreenModeStep.Usable(app, p);
        var current = p.Game?.RegistryApi;
        var api = measured?.Recommended ?? current ?? GraphicsApi.DX11;
        string apiReason = measured?.Recommended != null
            ? $"fastest in your {measured.Source} on {measured.When}" + (measured.IsOutdated(p) ? " (before the last GPU driver or game update)" : "")
            : (current != null ? "the API the game uses now" : "the game's default") +
              (ScreenModeStep.NotUsed(app, p) is string old ? "; " + char.ToLowerInvariant(old[0]) + old[1..].TrimEnd('.')
               : measured == null ? "; the APIs have not been compared on this PC yet (graphics API test: menu 3)" : $"; your {measured.Source} on {measured.When} found no clearly faster API");
        var keys = p.Game?.SupportedManagedKeys is { Count: > 0 } k ? new HashSet<string>(k) : null;
        var prior = PriorRules.For(api, p, keys);
        var dx = PriorRules.For(GraphicsApi.DX11, p, keys);
        ui.Heading("Rule-based starting config");
        ui.Line(ConsoleUi.S("    " + ui.G.Arrow + " ", ConsoleUi.Accent), ConsoleUi.S(Core.Report.ConfigText.Describe(prior.Config), ConsoleUi.Strong));
        ui.Line(ConsoleUi.S($"      API: {apiReason}", ConsoleUi.Dim));
        int kw = prior.Config.ManagedValues().Max(x => x.Key.Length) + 6;
        foreach (var (key, value) in prior.Config.ManagedValues())
            ui.KeyValue("  " + key, value ?? "(absent)", width: kw);
        ui.KeyValue("  registry.txt API", $"{(int)prior.Config.Api} ({prior.Config.Api.DisplayName()})", width: kw);
        foreach (var r in prior.Reasons) ui.Wrapped("    " + ui.G.Bullet + " ", UiText.Cap(r), ConsoleUi.Text);
        if (api != GraphicsApi.DX11)
            ui.Wrapped("    " + ui.G.Bullet + " ", $"DX11 alternative: {dx.Config.ShortName}", ConsoleUi.Text);
        ui.Line();
        ui.Info($"  Detected in {p.DetectSeconds:0.00} s. Next: a quick tune (menu 1) measures these on your PC.");
        app.JsonResult = new { profile = p, prior = prior.Config, priorReasons = prior.Reasons, dx11Prior = dx.Config };
        return 0;
    }

    public static void Print(ConsoleUi ui, SystemProfile p, GameInstall? game)
    {
        ui.Title("Detect my PC", "SCPSL Auto-Tune " + App.Version);
        ui.Heading("Processor and memory");
        var c = p.Cpu;
        ui.KeyValue("CPU", $"{c.Name} ({c.Vendor})");
        ui.KeyValue("cores / threads", $"{c.PhysicalCores} / {c.Threads}" + (c.IsHybrid ? $"  hybrid: {c.PerformanceCores} P-cores ({c.HybridSource})" : ""));
        if (c.L3Domains.Count > 0)
            ui.KeyValue("L3 domains", string.Join(", ", c.L3Domains.Select(d => $"#{d.Index} {d.SizeBytes / (1024 * 1024)} MB / {d.Cores}C{(d.IsX3D ? " X3D" : "")}")));
        ui.KeyValue("worker sizing", $"{c.SizingCores} cores" + (c.IsMultiCcd ? $" (one {c.CcdWord})" : c.IsHybrid ? " (P-cores)" : ""));
        // What a tune ends with, and what the CPU affinity test would measure.
        var plan = CpuAffinity.Plan(c, closer: false, out string skip);
        int sets = CpuAffinity.TestOptions(c, out _).Count;
        ui.KeyValue("CPU affinity", (plan != null ? $"tunes measure the game kept on {plan.Label}" : "not measured by tunes: " + skip) +
                                    (sets > 0 ? $"; the CPU affinity and priority test (menu 5) measures {sets} set{(sets == 1 ? "" : "s")} of CPUs" : ""));
        ui.KeyValue("core types", CpuAffinity.CoreTypesWords(c));
        var r = p.Ram;
        if (r.Modules.Count > 0)
        {
            ui.KeyValue("RAM", $"{r.TotalMB / 1024} GB {r.Type}, configured {r.ConfiguredSpeed} MT/s" + (r.PartNumberSpeed > 0 ? $", part number suggests {r.PartNumberSpeed}" : ""),
                r.BelowRated != null ? ConsoleColor.Yellow : null);
            foreach (var m in r.Modules)
                ui.KeyValue("", $"{m.Locator}: {m.SizeMB / 1024} GB {m.Manufacturer} {m.PartNumber} (rated {m.RatedSpeed}, running {m.ConfiguredSpeed})");
        }
        else ui.KeyValue("RAM", "unknown");
        ui.Heading("Graphics and Windows");
        ui.KeyValue("GPU", $"{p.Gpu.Name} ({p.Gpu.Vendor})" + (p.Gpu.DriverDisplay.Length > 0 ? $", driver {p.Gpu.DriverDisplay}" : "") + (p.Gpu.VramMB > 0 ? $", {p.Gpu.VramMB / 1024} GB" : ""));
        if (p.Gpus.Count > 1) ui.KeyValue("other GPUs", string.Join(", ", p.Gpus.Skip(1).Select(x => x.Name)));
        if (p.Monitor is { } mon)
            ui.KeyValue("monitor", $"{mon.Width} x {mon.Height} at {mon.Hz} Hz" + (mon.BelowMax ? $", it can do {mon.MaxHz} Hz ({MonitorInfo.Where})" : ""),
                mon.BelowMax ? ConsoleColor.Yellow : null);
        var o = p.Os;
        ui.KeyValue("Windows", $"{o.Name}{(o.DisplayVersion.Length > 0 ? " " + o.DisplayVersion : "")} build {o.Build}.{o.Ubr}");
        ui.KeyValue("Memory Integrity", o.HvciRunning switch { true => "ON (running)", false => "off", _ => "unknown" } + (o.HvciConfigured is bool hc ? $", configured {(hc ? "on" : "off")}" : ""),
            o.HvciRunning == true ? ConsoleColor.Yellow : null);
        ui.KeyValue("VBS", o.VbsRunning switch { true => "running", false => "not running", _ => "unknown" });
        ui.KeyValue("HAGS", o.HagsMode switch { 2 => "on", 1 => "off", null => "default", int x => x.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        ui.KeyValue("power plan", o.PowerPlanGuid.Length > 0 ? $"{(o.PowerPlanName.Length > 0 ? o.PowerPlanName : "(unnamed)")} {{{o.PowerPlanGuid}}}" : "unknown");
        ui.KeyValue("Game DVR", (o.GameDvrEnabled switch { true => "on", false => "off", _ => "default" }) + (o.BackgroundRecording == true ? ", background recording ON" : ""));
        if (OperatingSystem.IsWindows() && Platform.ErrorReporting.OffReason() is string werOff)
            ui.KeyValue("crash records", werOff, ConsoleColor.Yellow);
        if (p.Gpu.Vendor == GpuVendor.Nvidia) ui.KeyValue("NV shader cache size", o.NvShaderCacheText);
        if (o.Win32PrioritySeparation is int w) ui.KeyValue("Win32PrioritySeparation", $"0x{w:X2}");
        if (OperatingSystem.IsWindows())
        {
            var gp = Priority.GamePriorityService.Read(checkTask: false);
            ui.KeyValue("Game priority", gp.On && gp.Settings != null
                ? "on: " + gp.Settings.Words + (gp.AgentRunning ? "" : " (its background task is not running now)")
                : "off (menu 8)");
        }
        ui.Heading("Game");
        if (p.Game is { } g)
        {
            ui.KeyValue("Folder", g.Directory);
            string build = (g.BuildId.Length > 0 ? g.BuildId : "unknown") + (g.GameVersion.Length > 0 ? $" ({g.GameVersion})" : "") + (g.UnityVersion.Length > 0 ? $", Unity {g.UnityVersion}" : "");
            ui.KeyValue("Build", build);
            if (game != null)
            {
                // Which SCP:SL version (the benchmark supports 14.x), and the Steam branch the benchmark server comes from.
                string branch = game.Branch;
                ui.KeyValue("version", (game.Line is int line ? "SCP:SL " + GameLine.Name(line) : "unknown") +
                                       (branch.Length > 0 ? $" (Steam branch {branch})" : " (Steam's public branch)") +
                                       (game.Line == GameLine.L15 ? ": the benchmark does not support 15.0 yet" : ""),
                            game.Line == GameLine.L15 ? ConsoleColor.Yellow : null);
            }
            if (g.LastLogRenderer.Length > 0)
                ui.KeyValue("GPU (last Player.log)", g.LastLogRenderer, GpuChoice.OtherGpuUsed(p, g.LastLogRenderer) != null ? ConsoleColor.Yellow : null);
            ui.KeyValue("API (registry.txt)", g.RegistryApi?.DisplayName() ?? "not set") ;
            if (g.LastLogApi.Length > 0) ui.KeyValue("API (last Player.log)", g.LastLogApi);
            if (g.Screen is { } screen)
                ui.KeyValue("screen mode", ScreenModes.Words(screen) + (screen == ScreenMode.Exclusive ? ": it holds DirectX 11 back (a tune measures borderless full screen too)" : "") +
                                           (g.LastLogWidth is int lw && g.LastLogHeight is int lh ? $"; last drawn in {lw} x {lh}" : ""),
                    screen == ScreenMode.Exclusive && (g.RegistryApi ?? GraphicsApi.DX11) == GraphicsApi.DX11 ? ConsoleColor.Yellow : null);
            if (g.Tweaks is { } tweaks)
            {
                if (tweaks.Hotkeys > 0)
                    ui.KeyValue("hotkey icons", tweaks.IconsShown == 0 ? "hidden" : $"{tweaks.IconsShown} of {tweaks.Hotkeys} shown: they cost FPS (a tune measures the game without them)",
                        tweaks.IconsShown == 0 ? null : ConsoleColor.Yellow);
                ui.KeyValue("animation quality", GameTweaks.LevelName(tweaks.AnimationQuality) +
                                                 (tweaks.AnimationQuality == GameTweaks.AnimationVeryLow ? "" : ": it costs FPS (a tune measures Very low)"),
                    tweaks.AnimationQuality == GameTweaks.AnimationVeryLow ? null : ConsoleColor.Yellow);
            }
            if (g.Limits is { } limits)
                ui.KeyValue("frame limits", limits.Any ? $"{limits.Words} (the benchmark runs without {(limits is { VSync: true, Fps: not null } ? "them" : "it")})" : "none on in the game");
            if (g.DriverLimit is string driverLimit)
                ui.KeyValue("NVIDIA driver limit", driverLimit, ConsoleColor.Yellow);
            ui.KeyValue("Current boot.config", g.CurrentConfig?.IsStock == true ? "Northwood stock" : g.CurrentConfig?.ShortName ?? "?");
            if (g.HarmfulKeysPresent.Count > 0)
                ui.KeyValue("harmful keys present", string.Join(", ", g.HarmfulKeysPresent) + " (a tune offers to remove them)", ConsoleColor.Yellow);
            if (g.InertKeysPresent.Count > 0)
                ui.KeyValue("keys that do nothing", string.Join(", ", g.InertKeysPresent) + " (not read by this game build; removed when the tool writes boot.config)");
            try
            {
                var bootBytes = game != null ? new GameFiles(game).ReadBoot() : Array.Empty<byte>();
                if (UnityBootReader.Problem(bootBytes) is string problem)
                    ui.KeyValue("Problem in boot.config", problem, ConsoleColor.Yellow);
                if (UnityBootReader.HasBom(bootBytes))
                    ui.KeyValue("Problem in boot.config", "it starts with a byte order mark (Notepad adds one), so the game misses the first line's setting. The tool writes boot.config without it on every run and apply.", ConsoleColor.Yellow);
            }
            catch (IOException) { }
            var missing = ManagedKeys.All.Except(g.SupportedManagedKeys).ToList();
            if (missing.Count > 0) ui.KeyValue("not in UnityPlayer.dll", string.Join(", ", missing), ConsoleColor.Yellow);
        }
        else
        {
            ui.KeyValue("Folder", game == null ? "not found (menu G sets its folder)" : game.Dir, ConsoleColor.Yellow);
        }
        foreach (var w2 in p.Warnings) ui.Warn(w2);
    }
}
