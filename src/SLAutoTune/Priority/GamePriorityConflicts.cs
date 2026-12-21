using System.Diagnostics;
using Microsoft.Win32;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.WindowsModule;

namespace SLAutoTune.Priority;

/// <summary>
/// Other settings that change the game's priority or CPUs, which Game priority would conflict with: Windows' Image File
/// Execution Options for SCPSL.exe, Process Lasso's rules, a Steam launch option with Windows' start command, and other
/// programs known to change programs' priorities while they run. Each one is shown, and the user is asked before
/// Game priority overrides it.
/// </summary>
public static class GamePriorityConflicts
{
    public enum Kind
    {
        /// <summary>Image File Execution Options PerfOptions values: removed (and kept for Restore) to override.</summary>
        Ifeo,
        /// <summary>Process Lasso rules: overridden by setting the priority again whenever it changes back.</summary>
        ProcessLasso,
        /// <summary>A Steam launch option's start /affinity: overridden by setting the CPUs a second after the game starts.</summary>
        LaunchOptionCpus,
        /// <summary>A Steam launch option's start /low, /high...: overridden by setting high priority a second after the game starts.</summary>
        LaunchOptionPriority,
        /// <summary>A program that can change priorities while it runs, whose rules cannot be read: a warning only.</summary>
        OtherProgram,
    }

    /// <summary>
    /// One conflict: where it comes from (<see cref="Source"/>), what it sets (<see cref="Sets"/>), why that clashes
    /// with Game priority (<see cref="Why"/>), what overriding it does, as a verb phrase ("remove these values";
    /// <see cref="Override"/>, empty when there is nothing to choose), and the better fix, if any (<see cref="Better"/>).
    /// </summary>
    public sealed record Conflict(Kind Kind, string Source, string Sets, string Why, string Override, string Better = "",
                                  List<SavedValue>? IfeoValues = null);

    private const string IfeoKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\SCPSL.exe";

    /// <summary>The conflicts with <paramref name="wanted"/> on this PC.</summary>
    public static List<Conflict> Find(GameInstall game, GamePrioritySettings wanted)
    {
        var list = new List<Conflict>();
        if (wanted.HighPriority)
        {
            var ifeo = IfeoValues(game.ExePath);
            var against = ForeignPriorityRules.IfeoAgainstHigh(Value(ifeo, "CpuPriorityClass"), Value(ifeo, "IoPriority"), Value(ifeo, "PagePriority"));
            // The values that lower a priority (a CpuPriorityClass of High stays).
            var lowering = ifeo.Where(v => int.TryParse(v.Data, out int i) && v.Name switch
            {
                "CpuPriorityClass" => i != 3,
                "IoPriority" => i < GamePriority.IoNormal,
                "PagePriority" => i < 5,
                _ => false,
            }).ToList();
            if (against.Count > 0 && lowering.Count > 0)
                list.Add(new Conflict(Kind.Ifeo, "Windows' Image File Execution Options for SCPSL.exe",
                    $"{AndList(against)} for SCPSL.exe as it starts (the game, and the dedicated server, also SCPSL.exe).",
                    "Set by you, or by a tool such as Process Lasso's 'enforce by registry'. Windows applies them before Game priority can.",
                    "remove these values (SCPSL Auto-Tune keeps them, and Restore puts them back)", IfeoValues: lowering));
        }

        var lasso = ProcessLassoRules().Where(r => ((r.Priority && wanted.HighPriority) || (r.Cpus && wanted.CpuMask != 0)) &&
                                                  ForeignPriorityRules.Differs(r, wanted.HighPriority, wanted.CpuMask)).ToList();
        if (lasso.Count > 0)
        {
            list.Add(LassoConflict(lasso, Running("ProcessLasso", "ProcessGovernor")));
        }

        foreach (var (who, option) in SteamLaunchOptions())
        {
            var start = ForeignPriorityRules.LaunchOption(option);
            if (start.AffinityMask is ulong m && wanted.CpuMask != 0 && m != wanted.CpuMask)
                list.Add(LaunchCpusConflict(who, m, wanted.CpuMask));
            if (start.Priority is string pr && pr != "high" && wanted.HighPriority)
                list.Add(new Conflict(Kind.LaunchOptionPriority, $"your Steam launch options{who}",
                    $"CPU priority {ForeignPriorityRules.StartPriorityName(pr)} for the game as it starts (start /{pr}).",
                    "Game priority would run it at high priority.",
                    "set high priority a second after the game starts",
                    $"Remove '/{pr}' from the launch option."));
        }

        foreach (var (process, program) in PriorityPrograms)
            if (Running(process))
                list.Add(new Conflict(Kind.OtherProgram, program + " (running now)",
                    "Programs' priorities and CPUs, by rules SCPSL Auto-Tune cannot read.",
                    "If it changes the game's after Game priority set them, Game priority's status (menu 8) shows it.", ""));
        return list;
    }

    /// <summary>Process Lasso's <paramref name="rules"/> for the game, which differ from Game priority's.</summary>
    public static Conflict LassoConflict(IEnumerable<ForeignPriorityRules.Rule> rules, bool running) =>
        new(Kind.ProcessLasso, "Process Lasso" + (running ? " (running now)" : " (not running now, but its rules apply whenever it runs)"),
            AndList(rules.Select(ForeignPriorityRules.Words).ToList()) + " for SCPSL.exe, each time the game starts.",
            "Both programs would set the game's priority, and the last one wins.",
            "set Game priority's settings again each time Process Lasso changes them back",
            "Remove the SCPSL.exe rules in Process Lasso.");

    /// <summary>A Steam launch option (<paramref name="who"/>: whose, or empty) that starts the game on other CPUs.</summary>
    public static Conflict LaunchCpusConflict(string who, ulong launchMask, ulong wantedMask) =>
        new(Kind.LaunchOptionCpus, $"your Steam launch options{who}",
            $"{CpuAffinity.Words(launchMask)} for the game as it starts (start /affinity {CpuAffinity.Hex(launchMask)}).",
            $"Game priority would keep it on {CpuAffinity.Words(wantedMask)}.",
            $"move the game to {CpuAffinity.Words(wantedMask)} a second after it starts",
            $"Remove '/affinity {CpuAffinity.Hex(launchMask)}' from the launch option.");

    /// <summary>"a", "a and b", "a, b and c".</summary>
    private static string AndList(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Join("", items) : string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1];

    /// <summary>Programs that change programs' priorities or CPUs while they run (process name, display name).</summary>
    private static readonly (string Process, string Program)[] PriorityPrograms =
    {
        ("CPUCores", "CPUCores"),
        ("RazerCortex", "Razer Cortex"),
        ("SystemInformer", "System Informer"),
        ("ProcessHacker", "Process Hacker"),
        ("WiseGameBooster", "Wise Game Booster"),
    };

    /// <summary>
    /// What may have set the priority of the game with id <paramref name="pid"/> (a benchmark run) when the run did
    /// not: Game priority's own task (sure when its status names this game), Process Lasso or another such program
    /// running, or Image File Execution Options for SCPSL.exe; null when none of these is found.
    /// </summary>
    public static string? WhoSets(string gameExe, int pid)
    {
        var who = new List<string>();
        try
        {
            var gp = GamePriorityService.Read(checkTask: false);
            if (gp.Status?.LastGame?.Pid == pid)
                who.Add("Game priority's background task (menu 8), which should leave benchmark runs alone: please report this");
            else if (gp.On && gp.AgentRunning)
                who.Add("perhaps Game priority's background task (menu 8, on now)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        if (Running("ProcessGovernor", "ProcessLasso")) who.Add("Process Lasso (running)");
        foreach (var (proc, name) in PriorityPrograms)
            if (Running(proc)) who.Add($"{name} (running)");
        var ifeo = IfeoValues(gameExe);
        if (ifeo.Count > 0)
            who.Add("Windows' Image File Execution Options for SCPSL.exe (" + string.Join(", ", ifeo.Select(v => $"{v.Name}={v.Data}").Distinct()) + ")");
        return who.Count > 0 ? string.Join("; ", who) : null;
    }

    private static bool Running(params string[] names)
    {
        foreach (var n in names)
        {
            var procs = Process.GetProcessesByName(n);
            bool any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            if (any) return true;
        }
        return false;
    }

    // ---- Image File Execution Options ----------------------------------------------------------------

    /// <summary>
    /// The PerfOptions values Windows applies when SCPSL.exe starts: in the key for every SCPSL.exe, and in a filter
    /// subkey for exactly this exe (UseFilter with FilterFullPath, Windows 10 and later).
    /// </summary>
    public static List<SavedValue> IfeoValues(string gameExe)
    {
        var list = new List<SavedValue>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(IfeoKey);
            if (key == null) return list;
            var keys = new List<string> { IfeoKey + @"\PerfOptions" };
            if (key.GetValue("UseFilter") is int filter && filter != 0)
            {
                foreach (var sub in key.GetSubKeyNames())
                {
                    if (sub.Equals("PerfOptions", StringComparison.OrdinalIgnoreCase)) continue;
                    using var sk = key.OpenSubKey(sub);
                    if (sk?.GetValue("FilterFullPath") is string full && GamePrioritySettings.SamePath(full, gameExe))
                        keys.Add($@"{IfeoKey}\{sub}\PerfOptions");
                }
            }
            foreach (var k in keys)
                foreach (var name in new[] { "CpuPriorityClass", "IoPriority", "PagePriority" })
                {
                    var v = SavedValue.Read("HKLM", k, name);
                    if (v.Existed) list.Add(v);
                }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return list;
    }

    /// <summary>The value of <paramref name="name"/> (the filter subkey's when there is one, as Windows uses it).</summary>
    private static int? Value(List<SavedValue> values, string name)
    {
        var v = values.Where(x => x.Name == name && x.Kind == nameof(RegistryValueKind.DWord))
                      .OrderByDescending(x => x.Key.Count(c => c == '\\')).FirstOrDefault();
        return v != null && int.TryParse(v.Data, out int i) ? i : null;
    }

    /// <summary>Removes <paramref name="values"/> and keeps them in the tool's state for Restore.</summary>
    public static void RemoveIfeo(IEnumerable<SavedValue> values, ToolState tool)
    {
        foreach (var v in values)
        {
            using var k = Registry.LocalMachine.OpenSubKey(v.Key, writable: true);
            if (k == null) continue;
            if (!tool.IfeoRemoved.Any(x => x.Key == v.Key && x.Name == v.Name)) tool.IfeoRemoved.Add(v);
            k.DeleteValue(v.Name, throwOnMissingValue: false);
        }
        tool.Save();
    }

    /// <summary>Puts back the values Game priority removed; returns what it restored.</summary>
    public static List<string> RestoreIfeo(ToolState tool)
    {
        var done = new List<string>();
        foreach (var v in tool.IfeoRemoved.ToList())
        {
            try
            {
                v.Restore();
                done.Add($"Image File Execution Options {v.Name} for SCPSL.exe back to {v.Data}");
                tool.IfeoRemoved.Remove(v);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException or FormatException) { }
        }
        tool.Save();
        return done;
    }

    // ---- Process Lasso ----------------------------------------------------------------------------------

    /// <summary>Process Lasso's rules for SCPSL.exe, from its per-user and its global configuration file.</summary>
    public static List<ForeignPriorityRules.Rule> ProcessLassoRules()
    {
        var rules = new List<ForeignPriorityRules.Rule>();
        foreach (var root in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData })
        {
            try
            {
                string ini = Path.Combine(Environment.GetFolderPath(root), "ProcessLasso", "config", "prolasso.ini");
                if (!File.Exists(ini)) continue;
                foreach (var r in ForeignPriorityRules.ProcessLasso(File.ReadAllText(ini)))
                    if (!rules.Contains(r)) rules.Add(r);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return rules;
    }

    // ---- Steam launch options ----------------------------------------------------------------------------

    /// <summary>
    /// SCP:SL's launch options in each Steam account's localconfig.vdf (who: " (Steam account 123)" when there are
    /// several), skipping empty ones.
    /// </summary>
    public static List<(string Who, string Option)> SteamLaunchOptions()
    {
        var found = new List<(string, string)>();
        var steam = GameInstall.SteamPath();
        if (steam == null) return found;
        string userdata = Path.Combine(steam, "userdata");
        if (!Directory.Exists(userdata)) return found;
        try
        {
            var accounts = Directory.GetDirectories(userdata);
            foreach (var account in accounts)
            {
                string vdf = Path.Combine(account, "config", "localconfig.vdf");
                if (!File.Exists(vdf)) continue;
                try
                {
                    var root = Vdf.Parse(File.ReadAllText(vdf));
                    string? option = root.Get("UserLocalConfigStore", "Software", "Valve", "Steam", "apps", GameInstall.AppId.ToString(System.Globalization.CultureInfo.InvariantCulture), "LaunchOptions");
                    if (!string.IsNullOrWhiteSpace(option))
                        found.Add((accounts.Length > 1 ? $" (Steam account {Path.GetFileName(account)})" : "", option));
                }
                catch (Exception)
                {
                    // An unreadable or odd localconfig.vdf: no launch options known for this account.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found;
    }
}
