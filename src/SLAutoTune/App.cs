using System.Globalization;
using SLAutoTune.UI;

namespace SLAutoTune;

/// <summary>Parsed command line: a command, positional arguments and --options.</summary>
public sealed class Args
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "game-dir", "server-dir", "port", "from", "api", "rounds", "minutes", "session", "measure",
        "warmup-seconds", "join-timeout", "start", "stop", "results", "fix", "name", "color", "color2", "style", "days", "cpus", "extras", "current",
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "yes", "y", "json", "quick", "full", "verbose", "v", "resume", "fresh", "no-apply", "strict-spec-rule",
        "skip-shader-warmup", "gc-log", "no-gc-log", "backup-cache", "restore-cache", "game-settings", "no-game-settings",
        "keep-harmful", "remove-harmful", "exact", "no-pause", "help", "h", "version", "i-understand",
        "all", "no-color", "ascii", "full-text", "basic-color", "bold", "italic", "reset",
        "affinity-check", "no-affinity-check", "priority-check", "no-priority-check", "priority-only", "no-priority", "game-priority",
        "no-game-priority", "every-cpu", "cpus-only", "insist", "keep-boot-config", "no-keep-boot-config", "keep-boot-config-only",
        "other-account", "ignore-cap", "keep-a", "keep-b", "borderless", "no-borderless",
    };

    public string? Command { get; private set; }
    public List<string> Positionals { get; } = new();
    private readonly Dictionary<string, string?> _opts = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Errors { get; } = new();
    public string[] Raw { get; private set; } = Array.Empty<string>();

    public static Args Parse(string[] argv)
    {
        var a = new Args { Raw = argv };
        for (int i = 0; i < argv.Length; i++)
        {
            string t = argv[i];
            if (t.StartsWith("--", StringComparison.Ordinal) || (t.StartsWith('-') && t.Length == 2 && !char.IsDigit(t[1])))
            {
                string name = t.TrimStart('-');
                string? value = null;
                int eq = name.IndexOf('=');
                if (eq > 0) { value = name[(eq + 1)..]; name = name[..eq]; }
                if (ValueOptions.Contains(name))
                {
                    if (value == null)
                    {
                        if (i + 1 >= argv.Length) { a.Errors.Add($"--{name} needs a value"); continue; }
                        value = argv[++i];
                    }
                    a._opts[name] = value;
                }
                else if (FlagOptions.Contains(name))
                {
                    a._opts[name] = value ?? "true";
                }
                else
                {
                    a.Errors.Add($"unknown option {t}");
                }
            }
            else if (a.Command == null)
            {
                a.Command = t.ToLowerInvariant();
            }
            else
            {
                a.Positionals.Add(t);
            }
        }
        if (a.Has("y")) a._opts["yes"] = "true";
        if (a.Has("v")) a._opts["verbose"] = "true";
        if (a.Has("h")) a._opts["help"] = "true";
        return a;
    }

    public bool Has(string name) => _opts.TryGetValue(name, out var v) && v != null && !v.Equals("false", StringComparison.OrdinalIgnoreCase);
    public string? Get(string name) => _opts.TryGetValue(name, out var v) ? v : null;

    public int GetInt(string name, int dflt)
        => int.TryParse(Get(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : dflt;

    /// <summary>A new command line for <paramref name="command"/> that keeps this one's options (used by the menu).</summary>
    public Args WithCommand(string command, params string[] extra)
    {
        var copy = Parse(new[] { command }.Concat(extra).ToArray());
        foreach (var (k, v) in _opts)
            if (!copy._opts.ContainsKey(k)) copy._opts[k] = v;
        return copy;
    }
}

/// <summary>Shared state of one tool invocation.</summary>
public sealed class App
{
    public App(Args args)
    {
        Args = args;
        Ui = new ConsoleUi
        {
            AssumeYes = args.Has("yes"),
            JsonMode = args.Has("json"),
            Verbose = args.Has("verbose"),
            NoColor = args.Has("no-color") || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")),
            Ascii = args.Has("ascii"),
            BasicColor = args.Has("basic-color"),
        };
        Ui.Cancellation = Cts.Token;
        if (args.Get("results") is string r) AppPaths.ResultsRoot = Path.GetFullPath(r);
    }

    public Args Args { get; set; }
    public ConsoleUi Ui { get; }
    /// <summary>Programs that hook into the game, closed for the session that starts (named again when it ends).</summary>
    public List<string> ClosedForSession { get; set; } = new();
    /// <summary>Programs that hook into the game, running when the session started and kept (the user said no).</summary>
    public List<string> KeptForSession { get; set; } = new();
    /// <summary>NVIDIA's frame-rate limit the user turned off for the session (named again when it ends), or null.</summary>
    public string? DriverLimitOff { get; set; }
    /// <summary>The session already asked to close hook programs after a failed run (asked once).</summary>
    public bool HooksAskedAfterFailure { get; set; }
    public ToolState Tool { get; } = ToolState.Load();
    public CancellationTokenSource Cts { get; private set; } = new();

    /// <summary>The game folder to use instead of Steam's: --game-dir, else the one set in the menu (G); null: Steam's.</summary>
    public string? GameDirOverride => Args.Get("game-dir") is { Length: > 0 } dir ? dir : Tool.GameDir.Length > 0 ? Tool.GameDir : null;

    /// <summary>The SCP:SL install the tool works on (see <see cref="GameDirOverride"/>), or null when it was not found.</summary>
    public Game.GameInstall? LocateGame() => Game.GameInstall.Locate(GameDirOverride);

    /// <summary>A fresh cancellation source after Ctrl+C stopped a command, so the menu can go on.</summary>
    public void ResetCancellation()
    {
        if (Cts.IsCancellationRequested)
        {
            Cts.Dispose();
            Cts = new CancellationTokenSource();
        }
        Ui.Cancellation = Cts.Token;
    }
    /// <summary>Synchronous cleanup for console close / second Ctrl+C (set while a session runs).</summary>
    public volatile Action? EmergencyCleanup;
    /// <summary>Object printed as JSON on stdout when --json is given.</summary>
    public object? JsonResult { get; set; }

    public static string Version => typeof(App).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    /// <summary>The program's name, as the window title and the reports show it.</summary>
    public const string Name = "SCPSL Auto-Tune";

    /// <summary>Shown beside the logo in the menu.</summary>
    public static readonly string[] Credits = { "Lunar", "sudarik007" };
}
