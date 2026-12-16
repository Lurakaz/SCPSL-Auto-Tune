using System.Globalization;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.UI;
using static SLAutoTune.UI.ConsoleUi;

namespace SLAutoTune.Commands;

/// <summary>
/// Puts a name in Unity rich-text colours where SCP:SL shows its build GUID: boot.config's build-guid line, which the
/// game shows as the "Build:" line of its debug info panel and in the console's buildinfo output. Only that line
/// changes. The value the name replaced is remembered, so restore (here or 'scpsl-auto-tune restore') puts it back.
/// </summary>
public static class BuildNameCommand
{
    private const string Key = "build-guid";

    public static int Run(App app)
    {
        var ui = app.Ui;
        var game = BenchSession.LocateGameOrFail(app);
        if (game == null) return 1;
        ui.Title("build name", "SCPSL Auto-Tune " + App.Version);
        var files = new GameFiles(game);
        var boot = files.ReadBoot();
        string current = UnityBootReader.Get(boot, Key) ?? "";
        var rec = app.Tool.BuildName;
        bool ours = rec != null && current == rec.Value;

        ui.Wrapped("  ", "SCP:SL shows boot.config's build-guid as the \"Build:\" line of its debug info panel and in the " +
                         "console's buildinfo command. You can put a name there instead, in Unity rich-text colours. Only that " +
                         "line of boot.config changes, and restore puts the game's own value back.", Text);
        ui.Line();
        ShowValue(ui, "Now", current, ours ? "your build name"
            : UnityRichText.LooksLikeGuid(current) ? "the game's own build GUID"
            : current.Length == 0 ? "no build-guid line" : "a custom value (not set by SCPSL Auto-Tune)");
        if (ours && rec!.OriginalGuid.Length > 0)
            ui.Line(S("    " + "Replaces".PadRight(13), Dim), S(rec.OriginalGuid, Text), S("  (the game's own GUID, put back by restore)", Dim));

        if (app.Args.Has("reset")) return Reset(app, game);
        if (app.Args.Get("name") is string cliName)
        {
            var d = FromArgs(app, cliName);
            return d == null ? 1 : Apply(app, game, d);
        }
        if (app.Args.Get("color") != null || app.Args.Get("color2") != null || app.Args.Get("style") != null || app.Args.Has("bold") || app.Args.Has("italic"))
        {
            ui.Error("--color, --color2, --style, --bold and --italic need --name \"<text>\".");
            return 1;
        }
        if (Console.IsInputRedirected || ui.AssumeYes)
        {
            ui.Line();
            ui.Info("Set one with: scpsl-auto-tune buildname --name \"<text>\" [--color red|#ff8800] [--color2 <colour>] [--style solid|gradient|rainbow|plain] [--bold] [--italic]");
            ui.Info("Put the game's own value back with: scpsl-auto-tune buildname --reset   (or scpsl-auto-tune restore)");
            return 0;
        }

        var options = new List<(string Label, string Note)> { ("New name", "type a name and pick its colours") };
        bool canReapply = rec != null && !ours && rec.Design.Name.Length > 0;
        if (canReapply) options.Add(($"Apply \"{rec!.Design.Name}\" again", "a game update or Steam's file check replaced it"));
        bool canReset = ours || (!UnityRichText.LooksLikeGuid(current) && current.Length > 0);
        if (canReset) options.Add(("Restore the build GUID", "put the game's own value back"));
        int pick = options.Count == 1 ? 0 : ui.Choose("What do you want to do?", options, 0, allowBack: true);
        if (options[pick].Label.StartsWith("Restore", StringComparison.Ordinal)) return Reset(app, game);
        var design = options[pick].Label.StartsWith("Apply", StringComparison.Ordinal) ? rec!.Design : Design(ui);
        if (design == null) return 2;

        string value = UnityRichText.Compose(design);
        ui.Heading("Preview");
        ShowValue(ui, "In game", value, null, withPrefix: true);
        RawLine(ui, "boot.config", $"{Key}={value}");
        if (value == current)
        {
            ui.Line();
            ui.Ok("boot.config already has this build name.");
            return 0;
        }
        if (!ui.AskYesNo("Write it to boot.config now?", defaultYes: true, allowBack: true))
            throw new BackToMenuException();
        return Apply(app, game, design);
    }

    /// <summary>Asks for the name, style, colours, bold and italic. Null: the user went back.</summary>
    private static BuildNameDesign? Design(ConsoleUi ui)
    {
        ui.Line();
        ui.Line(S("  ? ", Prompt), S("Name", Strong), S($"  1-{UnityRichText.MaxNameLength} characters, no < or >" + (ui.InMenu ? ", 0 = back to the menu" : ""), Dim));
        string name;
        while (true)
        {
            string? line = ui.AskLine("    Name: ");
            if (line == null) return null;
            line = line.Trim();
            if (line == "0" && ui.InMenu) throw new BackToMenuException();
            if (UnityRichText.NameError(line) is string err) { ui.Warn(err); continue; }
            name = line;
            break;
        }
        if (name.Any(c => c > 0x7E))
            ui.Note("Letters outside A-Z show only if the game's font has them; boot.config stores them as UTF-8.");

        int style = ui.Choose("Colour style", new List<(string, string)>
        {
            ("One colour", "the whole name in one colour"),
            ("Gradient", "two colours, blended letter by letter"),
            ("Rainbow", "every letter a step through the colour wheel"),
            ("No colour", "the game's own text colour"),
        }, 0, allowBack: true);
        var kind = style switch { 1 => BuildNameStyle.Gradient, 2 => BuildNameStyle.Rainbow, 3 => BuildNameStyle.Plain, _ => BuildNameStyle.Solid };
        string c1 = "", c2 = "";
        if (kind is BuildNameStyle.Solid or BuildNameStyle.Gradient)
        {
            ShowPalette(ui);
            c1 = AskColor(ui, kind == BuildNameStyle.Gradient ? "First colour" : "Colour").Hex;
            if (kind == BuildNameStyle.Gradient) c2 = AskColor(ui, "Second colour").Hex;
        }
        bool bold = ui.AskYesNo("Bold?", defaultYes: false, allowBack: true);
        bool italic = ui.AskYesNo("Italic?", defaultYes: false, allowBack: true);
        return new BuildNameDesign { Name = name, Style = kind, Color1 = c1, Color2 = c2, Bold = bold, Italic = italic };
    }

    /// <summary>The Unity rich-text colours, numbered, with a sample of each.</summary>
    private static void ShowPalette(ConsoleUi ui)
    {
        ui.Heading("Unity rich-text colours");
        var list = UnityRichText.NamedColors;
        int cols = ui.Width >= 92 ? 3 : 2;
        int rows = (list.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            var spans = new List<Span> { S("  ") };
            for (int c = 0; c < cols; c++)
            {
                int i = c * rows + r;
                if (i >= list.Count) break;
                var (name, color) = list[i];
                spans.Add(S((i + 1).ToString(CultureInfo.InvariantCulture).PadLeft(4) + " ", Dim));
                spans.Add(Swatch(color));
                spans.Add(S(" " + name.PadRight(10), Strong));
                spans.Add(S(color.Hex.PadRight(10), Dim));
            }
            ui.Line(spans.ToArray());
        }
        ui.Line(S("       or any colour as #rrggbb (#rgb and #rrggbbaa work too)", Dim));
    }

    private static Rgb AskColor(ConsoleUi ui, string label)
    {
        while (true)
        {
            string? line = ui.AskLine($"    {label} (number, name or #rrggbb): ")?.Trim();
            if (line == null) throw new BackToMenuException();
            if (line == "0" && ui.InMenu) throw new BackToMenuException();
            if (int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out int k) && k >= 1 && k <= UnityRichText.NamedColors.Count)
                return UnityRichText.NamedColors[k - 1].Color;
            if (UnityRichText.TryColor(line, out var c)) return c;
            ui.Warn("Not a colour: type a number from the list, a name like red, or a hex value like #ff8800.");
        }
    }

    /// <summary>A design from --name, --style, --color, --color2, --bold, --italic (null after an error).</summary>
    private static BuildNameDesign? FromArgs(App app, string name)
    {
        var ui = app.Ui;
        name = name.Trim();
        if (UnityRichText.NameError(name) is string err) { ui.Error("--name: " + err); return null; }
        string? a = app.Args.Get("color"), b = app.Args.Get("color2"), st = app.Args.Get("style")?.Trim().ToLowerInvariant();
        Rgb c1 = default, c2 = default;
        if (a != null && !UnityRichText.TryColor(a, out c1)) { ui.Error($"--color {a}: not a Unity colour name or #rrggbb."); return null; }
        if (b != null && !UnityRichText.TryColor(b, out c2)) { ui.Error($"--color2 {b}: not a Unity colour name or #rrggbb."); return null; }
        var kind = st switch
        {
            null => b != null ? BuildNameStyle.Gradient : a != null ? BuildNameStyle.Solid : BuildNameStyle.Plain,
            "solid" or "one" => BuildNameStyle.Solid,
            "gradient" => BuildNameStyle.Gradient,
            "rainbow" => BuildNameStyle.Rainbow,
            "plain" or "none" => BuildNameStyle.Plain,
            _ => (BuildNameStyle)(-1),
        };
        if ((int)kind < 0) { ui.Error($"--style {st}: use solid, gradient, rainbow or plain."); return null; }
        if (kind == BuildNameStyle.Solid && a == null) { ui.Error("--style solid needs --color."); return null; }
        if (kind == BuildNameStyle.Gradient && (a == null || b == null)) { ui.Error("--style gradient needs --color and --color2."); return null; }
        return new BuildNameDesign
        {
            Name = name,
            Style = kind,
            Color1 = kind is BuildNameStyle.Solid or BuildNameStyle.Gradient ? c1.Hex : "",
            Color2 = kind == BuildNameStyle.Gradient ? c2.Hex : "",
            Bold = app.Args.Has("bold"),
            Italic = app.Args.Has("italic"),
        };
    }

    /// <summary>Writes the build name into boot.config (in place, only the build-guid line) and remembers what it replaced.</summary>
    private static int Apply(App app, GameInstall game, BuildNameDesign design)
    {
        var ui = app.Ui;
        if (BenchSession.RefuseIfClientRunning(app, game)) return 1;
        var files = new GameFiles(game);
        files.EnsureOriginalBackup();
        var before = files.ReadBoot();
        string current = UnityBootReader.Get(before, Key) ?? "";
        var rec = app.Tool.BuildName;
        string original = rec != null && current == rec.Value ? rec.OriginalGuid : current;
        string value = UnityRichText.Compose(design);
        if (value == current)
        {
            ui.Ok("boot.config already has this build name.");
            return 0;
        }
        var doc = BootConfigDocument.Parse(before);
        doc.Set(Key, value);
        var after = doc.ToBytesForGame();
        if (!GameReads(ui, after, value)) return 1;
        string backup = files.CreateBackup("build-name");
        files.WriteBoot(after);
        app.Tool.BuildName = new ToolState.BuildNameRecord { OriginalGuid = original, Value = value, Design = design, AppliedUtc = DateTime.UtcNow };
        app.Tool.Save();

        ui.Line();
        var done = new List<Span> { S("  " + ui.G.Ok + " ", Good), S("Build name set: ", Good) };
        done.AddRange(Preview(UnityRichText.Parse(value)));
        ui.Line(done.ToArray());
        RawLine(ui, "boot.config", $"{Key}={value}");
        ui.Note($"Replaced {Short(original)}, which restore puts back.");
        ui.Note("It shows the next time SCP:SL starts. Nothing else in boot.config changed; the tune results don't depend on it.");
        ui.Note("SCP:SL's own code only displays this value. Unity also puts it in crash reports. The anti-cheat can't be inspected: if anything odd happens online, restore the GUID.");
        ui.Note($"Backup of the previous file: {backup}");
        ui.Note("Undo: Build name (menu 12), Restore the build GUID; or 'scpsl-auto-tune restore'; or Steam's Verify integrity of game files.");
        app.JsonResult = new { buildGuid = value, replaced = original, backup };
        return 0;
    }

    /// <summary>Puts the game's own build-guid back.</summary>
    private static int Reset(App app, GameInstall game)
    {
        var ui = app.Ui;
        if (BenchSession.RefuseIfClientRunning(app, game)) return 1;
        var files = new GameFiles(game);
        var before = files.ReadBoot();
        string current = UnityBootReader.Get(before, Key) ?? "";
        var rec = app.Tool.BuildName;
        string? original;
        if (rec != null && current == rec.Value) original = rec.OriginalGuid;
        else if (UnityRichText.LooksLikeGuid(current))
        {
            ui.Ok("boot.config already has the game's own build GUID.");
            if (rec != null) { app.Tool.BuildName = null; app.Tool.Save(); }
            return 0;
        }
        else original = OriginalFromBackup(game);
        if (original == null)
        {
            ui.Warn("The build-guid was not set by SCPSL Auto-Tune, and its original value is not known for this game version. " +
                    "Steam puts it back: Library, SCP: Secret Laboratory, Properties, Installed Files, Verify integrity of game files.");
            return 1;
        }
        var doc = BootConfigDocument.Parse(before);
        if (original.Length == 0) doc.Remove(Key);
        else doc.Set(Key, original);
        var after = doc.ToBytesForGame();
        if (original.Length > 0 && !GameReads(ui, after, original)) return 1;
        string backup = files.CreateBackup("build-name-restore");
        files.WriteBoot(after);
        app.Tool.BuildName = null;
        app.Tool.Save();
        ui.Ok(original.Length > 0 ? $"The game's own build GUID is back: {original}" : "The build-guid line is gone again, as in the original file.");
        ui.Note($"Backup of the previous file: {backup}");
        app.JsonResult = new { buildGuid = original, backup };
        return 0;
    }

    /// <summary>True if the game will read <paramref name="value"/> as build-guid from <paramref name="boot"/>; else says why not.</summary>
    private static bool GameReads(ConsoleUi ui, byte[] boot, string value)
    {
        if (UnityBootReader.Get(boot, Key) == value) return true;
        var hidden = UnityBootReader.Swallowing(boot).FirstOrDefault(sw => sw.Hidden.TrimStart().StartsWith(Key, StringComparison.OrdinalIgnoreCase));
        ui.Error(hidden != null
            ? $"boot.config line {hidden.Line} (\"{hidden.Text}\") has no '=', so the game reads the build-guid line below it as that line's value. Delete line {hidden.Line} (or let Steam verify the game files), then try again. Nothing was changed."
            : "The game would not read the new build-guid value from boot.config. Nothing was changed.");
        return false;
    }

    /// <summary>The build-guid of the original backup, if it was taken from this game version and is a real GUID.</summary>
    private static string? OriginalFromBackup(GameInstall game)
    {
        try
        {
            string dir = AppPaths.OriginalBackup;
            var meta = GameFiles.ReadMeta(dir);
            string path = Path.Combine(dir, "boot.config");
            if (meta == null || !File.Exists(path)) return null;
            if (meta.BuildId.Length > 0 && game.BuildId.Length > 0 && meta.BuildId != game.BuildId) return null;
            string? guid = UnityBootReader.Get(File.ReadAllBytes(path), Key);
            return UnityRichText.LooksLikeGuid(guid) ? guid : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>"    Now      ac0f95fd…  (note)", the value drawn as the game draws it.</summary>
    private static void ShowValue(ConsoleUi ui, string label, string value, string? note, bool withPrefix = false)
    {
        var spans = new List<Span> { S("    " + label.PadRight(13), Dim) };
        if (withPrefix) spans.Add(S("Build: ", Text));
        spans.AddRange(value.Length == 0 ? new[] { S("(empty)", Dim) } : Preview(UnityRichText.Parse(value)));
        if (note != null) spans.Add(S("  (" + note + ")", Dim));
        ui.Line(spans.ToArray());
    }

    /// <summary>Spans that draw rich-text segments in their colours (uncoloured text in the game's white).</summary>
    public static IEnumerable<Span> Preview(IEnumerable<UnityRichText.Segment> segments)
        => segments.Select(s => s.Color is Rgb c ? C(s.Text, c, null, s.Bold, s.Italic) : new Span(s.Text, Strong, null, null, s.Bold, s.Italic));

    /// <summary>A boot.config line as written, cut into pieces that fit the console (rich text has no spaces to wrap at).</summary>
    private static void RawLine(ConsoleUi ui, string label, string line)
    {
        string head = "    " + label.PadRight(13);
        int room = Math.Max(20, ui.Width - head.Length);
        for (int i = 0; i < line.Length; i += room)
            ui.Line(S(i == 0 ? head : new string(' ', head.Length), Dim), S(line.Substring(i, Math.Min(room, line.Length - i)), Text));
    }

    private static string Short(string v) => v.Length == 0 ? "(none)" : v.Length <= 40 ? v : v[..37] + "...";
}
