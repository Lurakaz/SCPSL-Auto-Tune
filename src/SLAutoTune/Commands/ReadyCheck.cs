using SLAutoTune.Bench;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
using SLAutoTune.Detection;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// The check after a session's plan, before it starts: what could spoil its runs, a line each (see <see cref="ReadyRules"/>).
/// It changes nothing. A frame-rate limit in NVIDIA's driver is the one thing worth stopping for: the runs can't switch it
/// off themselves, so the user is asked to, and it is read again.
/// </summary>
public static class ReadyCheck
{
    private const int LabelWidth = 17;

    /// <param name="screenAsked">The command asked about borderless full screen itself: nothing more to say about it.</param>
    public static async Task RunAsync(App app, GameInstall game, SystemProfile profile, CancellationToken ct, bool screenAsked = false)
    {
        var ui = app.Ui;
        var before = BackgroundCpu.Take();
        var since = System.Diagnostics.Stopwatch.StartNew();
        ui.Heading("Ready check");
        Show(ui, ReadyRules.Limits(profile.Game?.Limits));
        Show(ui, ReadyRules.Driver(profile.Game?.DriverLimit));
        if (!screenAsked) Show(ui, ReadyRules.Screen(profile.Game?.Screen, profile.Game?.RegistryApi));
        var power = PowerState.Read();
        Show(ui, ReadyRules.Power(power?.OnBattery, power?.BatterySaver));
        Show(ui, ReadyRules.Monitor(profile.Monitor));
        // Other programs' CPU over a second and a half, the line that appears last.
        var wait = TimeSpan.FromSeconds(1.5) - since.Elapsed;
        if (before != null && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        var after = before == null ? null : BackgroundCpu.Take();
        var use = before == null || after == null ? null : BackgroundCpu.Between(before, after, BackgroundCpu.Benchmark(Environment.ProcessId));
        Show(ui, ReadyRules.Background(use?.Cores, use?.TopText ?? "", BenchRunner.QuietLimitCores));
        AskDriverLimit(app, game, profile);
    }

    /// <summary>One line of the check: "√ Power            Mains power", or "! ..." for something to do first.</summary>
    public static void Show(ConsoleUi ui, ReadyItem? item)
    {
        if (item == null) return;
        var lines = Core.Report.ReportBuilder.Wrap(item.Text, Math.Max(20, ui.Width - 6 - LabelWidth));
        for (int i = 0; i < lines.Count; i++)
            ui.Line(S(i == 0 ? "    " + (item.Ok ? ui.G.Ok : "!").PadRight(2) : "      ", item.Ok ? Good : Neutral),
                    S((i == 0 ? item.Label : "").PadRight(LabelWidth), Strong), S(lines[i], item.Ok ? Text : Neutral));
    }

    /// <summary>NVIDIA's driver limits the game: asks to turn that off and reads it again, until it is off or the user goes on with it.</summary>
    private static void AskDriverLimit(App app, GameInstall game, SystemProfile profile)
    {
        var ui = app.Ui;
        app.DriverLimitOff = null;
        if (profile.Game is not { DriverLimit: string first } info || app.Args.Has("ignore-cap")) return;
        if (ui.AssumeYes || Console.IsInputRedirected || app.Args.Has("json")) return;   // no one to ask: a run finds it if it matters
        while (info.DriverLimit != null)
        {
            int answer = ui.Choose("Turn the driver's limit off?", new[]
            {
                ("I turned it off", "check again"),
                ("Go on with it", "the session stops when a run is held at the limit"),
            }, 0, "NVIDIA app: Graphics, then SCP: Secret Laboratory or Global settings. NVIDIA Control Panel: Manage 3D settings.", allowBack: true);
            if (answer == 1) return;
            info.DriverLimit = Detector.NvidiaLimit(game);
            if (info.DriverLimit != null) ui.Warn($"It is still on: {info.DriverLimit}.");
        }
        app.DriverLimitOff = first;
        ui.Ok("The driver no longer limits the game.");
    }
}
