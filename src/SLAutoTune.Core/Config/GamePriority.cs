namespace SLAutoTune.Core.Config;

/// <summary>
/// The game's priority. High is what Process Lasso calls CPU priority High, I/O priority High, GPU priority High and
/// thread (priority) boost on: Windows then runs the game's threads before those of programs at normal priority, its
/// disk reads go first, and its graphics work goes before other programs' on a busy GPU. Not a boot.config setting:
/// the tool sets it when it starts the game for a run (<see cref="TuneConfig.HighPriority"/>), and Game priority (a
/// background task, menu 8) sets it each time the game starts when you play.
/// </summary>
public static class GamePriority
{
    /// <summary>The config token (bench specs, short names): "prio=high".</summary>
    public const string Token = "prio=high";

    public const string Title = "high priority";

    /// <summary>The kind of the record a high priority check fills (see <c>AffinityResult.Kind</c>).</summary>
    public const string KindPriority = "priority";

    /// <summary>What high priority sets, in words.</summary>
    public const string Words = "CPU, GPU and I/O priority High, priority boost on";

    /// <summary>Why it can help, in one sentence.</summary>
    public const string Why =
        "Windows runs the game's threads before those of programs at normal priority, its disk reads go first and its " +
        "graphics work goes before other programs' on a busy GPU";

    // Priority classes as GetPriorityClass reports them.
    public const uint IdleClass = 0x40;
    public const uint BelowNormalClass = 0x4000;
    public const uint NormalClass = 0x20;
    public const uint AboveNormalClass = 0x8000;
    public const uint HighClass = 0x80;
    public const uint RealtimeClass = 0x100;

    // I/O priority hints (IO_PRIORITY_HINT): very low 0, low 1, normal 2, high 3, critical 4.
    public const int IoNormal = 2;
    public const int IoHigh = 3;

    // GPU scheduling priority classes (D3DKMT_SCHEDULINGPRIORITYCLASS): idle 0 ... realtime 5.
    public const int GpuNormal = 2;
    public const int GpuHigh = 4;

    public static string ClassName(uint cls) => cls switch
    {
        IdleClass => "Low",
        BelowNormalClass => "Below normal",
        NormalClass => "Normal",
        AboveNormalClass => "Above normal",
        HighClass => "High",
        RealtimeClass => "Realtime",
        _ => "0x" + cls.ToString("X", System.Globalization.CultureInfo.InvariantCulture),
    };

    public static string IoName(int io) => io switch
    {
        0 => "Very low",
        1 => "Low",
        2 => "Normal",
        3 => "High",
        4 => "Critical",
        _ => io.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public static string GpuName(int gpu) => gpu switch
    {
        0 => "Idle",
        1 => "Below normal",
        2 => "Normal",
        3 => "Above normal",
        4 => "High",
        5 => "Realtime",
        _ => gpu.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>A process's priorities as read; a part that could not be read is null.</summary>
    public sealed record Snapshot(uint? CpuClass, bool? BoostDisabled, int? Io, int? Gpu)
    {
        /// <summary>"CPU High, I/O High, GPU High, boost on" (the parts that could be read).</summary>
        public string Text
        {
            get
            {
                var parts = new List<string>();
                if (CpuClass is uint c) parts.Add("CPU " + ClassName(c));
                if (Io is int io) parts.Add("I/O " + IoName(io));
                if (Gpu is int g) parts.Add("GPU " + GpuName(g));
                if (BoostDisabled is bool b) parts.Add(b ? "boost off" : "boost on");
                return string.Join(", ", parts);
            }
        }
    }

    /// <summary>
    /// A command line SCPSL Auto-Tune starts the game with for a benchmark run: it joins the local benchmark server
    /// ("+connect 127.0.0.1:port") and writes its log into the run's folder ("-logFile"). Game priority's task leaves
    /// such a game alone even when it cannot tell who started it.
    /// </summary>
    public static bool IsBenchmarkLaunch(string? commandLine)
        => commandLine != null &&
           commandLine.Contains("+connect", StringComparison.OrdinalIgnoreCase) &&
           commandLine.Contains("127.0.0.1:", StringComparison.Ordinal) &&
           commandLine.Contains("-logFile", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What differs in <paramref name="s"/> from high priority (<paramref name="high"/>) or from Windows' defaults
    /// (normal priority): "CPU priority Normal", "I/O priority Normal", "GPU priority Normal", "priority boost off".
    /// Parts that could not be read are not compared.
    /// </summary>
    public static List<string> Differences(Snapshot s, bool high)
    {
        var list = new List<string>();
        if (s.CpuClass is uint c && c != (high ? HighClass : NormalClass)) list.Add("CPU priority " + ClassName(c));
        if (s.Io is int io && io != (high ? IoHigh : IoNormal)) list.Add("I/O priority " + IoName(io));
        if (s.Gpu is int g && g != (high ? GpuHigh : GpuNormal)) list.Add("GPU priority " + GpuName(g));
        if (s.BoostDisabled == true) list.Add("priority boost off");
        return list;
    }
}
