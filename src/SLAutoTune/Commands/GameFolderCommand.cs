using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// gamedir (menu G, "Game folder"): which SCP:SL folder the tool works on, and a way to pick another one (type or paste
/// it, or drag SCPSL.exe into the window) or go back to the one Steam has. 'gamedir &lt;folder&gt;' and 'gamedir auto' set
/// it without asking. The choice is kept for every later start (<see cref="ToolState.GameDir"/>); --game-dir still wins
/// for the one run it is given to.
/// </summary>
public static class GameFolderCommand
{
    public static int Run(App app)
    {
        var ui = app.Ui;
        ui.Title("game folder", "SCPSL Auto-Tune " + App.Version);
        // A folder given with 'gamedir <folder>' (not another command's arguments, when it asks for the folder on the way).
        string? given = app.Args.Command == "gamedir" && app.Args.Positionals.Count > 0 ? string.Join(" ", app.Args.Positionals) : null;
        Show(app);
        if (given != null) return Set(app, given) ? 0 : 1;
        if (Console.IsInputRedirected && !ui.InMenu) return 0;

        ui.Line();
        ui.Wrapped("  ", "Type or paste the folder that has SCPSL.exe in it, or drag SCPSL.exe into this window, then press Enter.", Text);
        ui.Wrapped("  ", "Enter alone keeps it" + (app.Tool.GameDir.Length > 0 ? "; A goes back to the folder Steam has the game in." : "."), Dim);
        for (int tries = 0; tries < 3; tries++)
        {
            string? line = ui.AskLine($"   {ui.G.Arrow} Folder: ");
            if (string.IsNullOrWhiteSpace(line) || line.Trim() == "0")
            {
                ui.Info("  Kept as it is.");
                return 0;
            }
            if (Set(app, line)) return 0;
        }
        return 1;
    }

    /// <summary>The folder in use now, and where it came from; Steam's folder too when a chosen one is in use.</summary>
    private static void Show(App app)
    {
        var ui = app.Ui;
        string? steam = GameInstall.SteamDir();
        bool cmdLine = app.Args.Get("game-dir") is { Length: > 0 };
        bool chosen = !cmdLine && app.Tool.GameDir.Length > 0;
        var game = app.LocateGame();
        string shown = game?.Dir ?? app.GameDirOverride ?? steam ?? "";
        string from = cmdLine ? "given with --game-dir for this run" : chosen ? "chosen by you" : "where Steam has it";
        ui.Line();
        if (shown.Length == 0)
        {
            ui.Line(S("    Now     ", Dim), S("not found: Steam has no SCP: Secret Laboratory install this tool can see", Neutral));
            return;
        }
        ui.Line(S("    Now     ", Dim), S(shown, Strong), S($"   ({from})", Dim));
        if (game == null)
            ui.Line(S("            ", Dim), S("not usable: " + (GameInstall.Problem(shown) ?? "the game was not found there"), Neutral));
        else if (game.BuildId.Length > 0)
            ui.Line(S("            ", Dim), S($"Steam build {game.BuildId}", Dim));
        if ((chosen || cmdLine) && steam != null && !GamePrioritySettings.SamePath(steam, shown))
            ui.Line(S("    Steam's ", Dim), S(steam, Text));
    }

    /// <summary>Sets the folder <paramref name="input"/> names (or "auto"): true when it was set, after saying so.</summary>
    public static bool Set(App app, string input)
    {
        var ui = app.Ui;
        if (GamePaths.MeansAuto(input))
        {
            app.Tool.GameDir = "";
            app.Tool.Save();
            string? steam = GameInstall.SteamDir();
            if (steam != null) ui.Ok($"Back to the folder Steam has the game in: {steam}");
            else ui.Warn("Back to the folder Steam has the game in, but Steam has no SCP: Secret Laboratory install this tool can see.");
            NoteGamePriority(app);
            return true;
        }
        string? dir = GameInstall.FullDir(input);
        string? problem = dir == null ? "that is not a folder" : GameInstall.Problem(dir);
        if (problem != null)
        {
            ui.Warn($"{GamePaths.Clean(input) ?? input.Trim()}: {problem}.");
            return false;
        }
        // The same folder Steam has: nothing to keep (a later move in Steam is then followed).
        string? steamDir = GameInstall.SteamDir();
        app.Tool.GameDir = steamDir != null && GamePrioritySettings.SamePath(steamDir, dir!) ? "" : dir!;
        app.Tool.Save();
        var game = GameInstall.Locate(dir);
        ui.Ok($"Game folder: {dir}" + (app.Tool.GameDir.Length == 0 ? " (where Steam has it)" : ""));
        if (game != null)
        {
            var files = new GameFiles(game);
            string api = (files.CurrentApi() ?? GraphicsApi.DX11).DisplayName();
            ui.Info($"  The game there uses {api}" + (game.BuildId.Length > 0 ? $" (Steam build {game.BuildId})" : "") + ". Every tune and test now uses this folder.");
        }
        NoteGamePriority(app);
        return true;
    }

    /// <summary>Game priority keeps working on the game it was set up for: says so when that is another folder now.</summary>
    private static void NoteGamePriority(App app)
    {
        try
        {
            var gp = Priority.GamePriorityService.Read(checkTask: false);
            var game = app.LocateGame();
            if (gp.Installed && gp.Settings is { GameExe.Length: > 0 } s && game != null && !GamePrioritySettings.SamePath(s.GameExe, game.ExePath))
                app.Ui.Warn($"Game priority (menu 7) still works on {s.GameExe}. Turn it on again there to move it to this folder.");
        }
        catch (Exception) { }
    }
}
