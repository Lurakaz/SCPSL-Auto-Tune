using SLAutoTune.Core.Config;
using SLAutoTune.Core.Report;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Util;

namespace SLAutoTune.Tests;

/// <summary>
/// Where the game crashed: Windows' "Application Error" record (also written when the game's own crash handler never
/// runs, like the 8 silent closes of the Dec 8 tune), Unity's crash report and the stack trace in Player.log.
/// </summary>
public static class CrashTests
{
    /// <summary>An "Application Error" event as Windows 11 renders it (named data).</summary>
    private const string Win11Event =
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error' " +
        "Guid='{a0e9b465-b939-57d7-b27d-95d8e925ff57}'/><EventID>1000</EventID><Version>0</Version><Level>2</Level><Task>100</Task>" +
        "<Opcode>0</Opcode><Keywords>0x8000000000000000</Keywords><TimeCreated SystemTime='2026-12-08T18:40:50.6731234Z'/>" +
        "<EventRecordID>48123</EventRecordID><Correlation/><Execution ProcessID='9876' ThreadID='5432'/><Channel>Application</Channel>" +
        "<Computer>DESKTOP</Computer><Security UserID='S-1-5-21-1-2-3-1001'/></System><EventData>" +
        "<Data Name='AppName'>SCPSL.exe</Data><Data Name='AppVersion'>2022.3.0.0</Data><Data Name='AppTimeStamp'>67c8d1f2</Data>" +
        "<Data Name='ModuleName'>ucrtbase.dll</Data><Data Name='ModuleVersion'>10.0.26100.1882</Data><Data Name='ModuleTimeStamp'>2bd748bf</Data>" +
        "<Data Name='ExceptionCode'>c0000409</Data><Data Name='FaultingOffset'>00000000000a2a6e</Data><Data Name='ProcessId'>0x2f1c</Data>" +
        "<Data Name='ProcessCreationTime'>0x1db6870cdd5c4a2</Data><Data Name='AppPath'>D:\\Steam\\steamapps\\common\\SCP Secret Laboratory\\SCPSL.exe</Data>" +
        "<Data Name='ModulePath'>C:\\WINDOWS\\System32\\ucrtbase.dll</Data><Data Name='IntegratorReportId'>0f9b2c2e-1d4a-4b6e-9c51-2e7a3c1b0d11</Data>" +
        "<Data Name='PackageFullName'></Data><Data Name='PackageRelativeAppId'></Data></EventData></Event>";

    /// <summary>The same event as older Windows 10 builds render it (data in a fixed order, unnamed).</summary>
    private const string Win10Event =
        "<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Application Error'/>" +
        "<EventID Qualifiers='0'>1000</EventID><TimeCreated SystemTime='2026-12-08T18:40:50.6731234Z'/><Channel>Application</Channel></System>" +
        "<EventData><Data>SCPSL.exe</Data><Data>2022.3.0.0</Data><Data>67c8d1f2</Data><Data>nvwgf2umx.dll</Data><Data>32.0.15.6094</Data>" +
        "<Data>66f2b1a3</Data><Data>c0000005</Data><Data>0000000000f1e2d3</Data><Data>0x3a98</Data><Data>01db6870cdd5c4a2</Data>" +
        "<Data>D:\\Steam\\steamapps\\common\\SCP Secret Laboratory\\SCPSL.exe</Data><Data>C:\\WINDOWS\\System32\\DriverStore\\nvwgf2umx.dll</Data>" +
        "<Data>id</Data></EventData></Event>";

    private const string UnityErrorLog =
        "SCPSL.exe caused an Access Violation (0xc0000005)\r\n  in module UnityPlayer.dll at 0033:1a586857.\r\n\r\n" +
        "Error occurred at 2026-12-01_093012.\r\nD:\\Steam\\steamapps\\common\\SCP Secret Laboratory\\SCPSL.exe, run by Administrator.\r\n";

    /// <summary>The end of a real Player.log after Unity's crash handler caught a crash (Dec 1, run 19).</summary>
    private static readonly string[] UnityCrashLog =
    {
        "Started Steam Client (someone - 76561190000000002)",
        "Crash!!!",
        "SymInit: Symbol-SearchPath: '.;d:\\steam\\steamapps\\common\\SCP Secret Laboratory', symOptions: 534, UserName: 'Administrator'",
        "========== OUTPUTTING STACK TRACE ==================",
        "",
        "0x00007FFA1A586857 (UnityPlayer) UnityMain",
        "SymInit: Symbol-SearchPath: '.;d:\\steam'",
        "0x00007FFA1945EBE4 (UnityPlayer) (function-name not available)",
        "0x00007FFA7824E957 (KERNEL32) BaseThreadInitThunk",
        "",
        "========== END OF STACKTRACE ===========",
        "",
        "A crash has been intercepted by the crash handler. For call stack and other details, see the latest crash report generated in:",
        " * C:/Users/ADMINI~1/AppData/Local/Temp/Northwood/SCPSL/Crashes",
    };

    public static void All()
    {
        T.Section("Crash reasons");

        T.Run("Windows' crash record (Windows 11, named data): module and exception code of the right process", () =>
        {
            var c = CrashParsing.FromApplicationErrorEvent(Win11Event, 0x2f1c, "SCPSL.exe");
            T.True(c != null, "found");
            T.Eq("ucrtbase.dll", c!.Module, "module");
            T.Eq(unchecked((int)0xC0000409), c.Code ?? 0, "exception code");
            T.Eq("Windows", c.Source, "source");
            T.True(CrashParsing.FromApplicationErrorEvent(Win11Event, 0x2f1d, "SCPSL.exe") == null, "another process: not ours");
            T.True(CrashParsing.FromApplicationErrorEvent(Win11Event, 0x2f1c, "LocalAdmin.exe") == null, "another program: not ours");
            T.True(CrashParsing.FromApplicationErrorEvent("<not xml", 1, "SCPSL.exe") == null, "unreadable: nothing");
        });

        T.Run("Windows' crash record (older Windows 10, data by position)", () =>
        {
            var c = CrashParsing.FromApplicationErrorEvent(Win10Event, 0x3a98, "scpsl.exe");
            T.True(c != null, "found (the name compared without case)");
            T.Eq("nvwgf2umx.dll", c!.Module, "module");
            T.Eq(unchecked((int)0xC0000005), c.Code ?? 0, "exception code");
        });

        T.Run("a crash record names the program's path (a dedicated server is SCPSL.exe too)", () =>
        {
            const string game = "D:\\Steam\\steamapps\\common\\SCP Secret Laboratory\\SCPSL.exe";
            T.Eq(game, CrashParsing.ParseApplicationError(Win11Event)!.AppPath, "named data");
            T.Eq(game, CrashParsing.ParseApplicationError(Win10Event)!.AppPath, "data by position");
            T.Eq(0x3a98L, CrashParsing.ParseApplicationError(Win10Event)!.ProcessId, "process id");
        });

        T.Run("the event log query asks for crash records since the run started", () =>
        {
            var q = CrashParsing.ApplicationErrorQuery(new DateTime(2026, 12, 8, 18, 40, 20, 931, DateTimeKind.Utc));
            T.Eq("*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[@SystemTime>='2026-12-08T18:40:20.931Z']]]", q, "query");
        });

        T.Run("Unity's crash report and the stack trace in Player.log", () =>
        {
            var c = CrashParsing.FromUnityErrorLog(UnityErrorLog);
            T.True(c != null, "error.log read");
            T.Eq("UnityPlayer.dll", c!.Module, "module");
            T.Eq(unchecked((int)0xC0000005), c.Code ?? 0, "code");
            T.True(CrashParsing.FromUnityErrorLog("nothing here") == null, "no crash in it");
            T.Eq("C:/Users/ADMINI~1/AppData/Local/Temp/Northwood/SCPSL/Crashes", CrashParsing.UnityCrashFolder(UnityCrashLog) ?? "", "crash folder");
            var s = CrashParsing.FromPlayerLogStack(UnityCrashLog);
            T.Eq("UnityPlayer", s?.Module ?? "", "first frame of the stack trace");
            T.True(CrashParsing.FromPlayerLogStack(new[] { "no crash" }) == null, "no stack trace: nothing");
        });

        T.Run("the failure reason in words: exit code first, then where it crashed (the code once when they agree)", () =>
        {
            var fastfail = unchecked((int)0xC0000409);
            T.Eq("exit code 0xC0000409, a fail-fast (the game or a driver stopped itself after an error); Windows recorded it in ucrtbase.dll " +
                 "(the C runtime)",
                CrashParsing.Details(fastfail, new CrashInfo("Windows", "ucrtbase.dll", fastfail)), "fail-fast");
            T.Eq("exit code 0xC0000005, an access violation; Unity's crash report: in nvwgf2umx.dll (NVIDIA's DirectX 11 driver)",
                CrashParsing.Details(unchecked((int)0xC0000005), new CrashInfo("Unity", "nvwgf2umx.dll", unchecked((int)0xC0000005))), "driver crash");
            T.Eq("Windows recorded it in SomeMod.dll, exception 0xC0000005, an access violation",
                CrashParsing.Details(null, new CrashInfo("Windows", "SomeMod.dll", unchecked((int)0xC0000005))), "no exit code");
            T.Eq("", CrashParsing.Details(null, null), "nothing known");
        });

        T.Run("a report opens in the default browser, whatever .html files open with", () =>
        {
            const string page = @"C:\My results\2026-12-24 #1\report.html", address = "file:///C:/My%20results/2026-12-24%20%231/report.html";
            string? Line(string? template) => BrowserCommand.For(template, page)?.CommandLine;
            T.Eq($"\"C:\\Apps\\Helium\\helium.exe\" --single-argument {address}", Line("\"C:\\Apps\\Helium\\helium.exe\" --single-argument %1"), "Chromium");
            T.Eq($"\"C:\\Firefox\\firefox.exe\" -osint -url \"{address}\"", Line("\"C:\\Firefox\\firefox.exe\" -osint -url \"%1\""), "Firefox");
            T.Eq($"\"C:\\Program Files\\b.exe\" {address}", Line("C:\\Program Files\\b.exe"), "no quotes, no %1");
            T.True(Line(null) == null && Line("") == null && Line("\"C:\\broken") == null && Line("ms-settings:") == null, "no program: null");
            T.Eq("file://pc/share/report.html", BrowserCommand.AddressOf(@"\\pc\share\report.html"), "a network folder");
        });

        T.Run("the report sums up the crashes by cause, most frequent first", () =>
        {
            var state = new TuneState { SessionId = "s", Profile = ProfileTests.Ryzen7600X() };
            var cfg = new TuneConfig { Api = GraphicsApi.DX11, Workers = 3 };
            int ff = unchecked((int)0xC0000409);
            void Add(int index, int? exit, string? module, int? code, string? source) => state.Runs.Add(new RunRecord
            {
                Index = index, Config = cfg, ConfigHash = cfg.Hash, Role = "baseline", Valid = false,
                FailReason = "the game closed while loading the map without an error message", StartupFailure = true,
                ExitCode = exit, CrashModule = module, CrashCode = code, CrashSource = source,
            });
            Add(3, ff, "ucrtbase.dll", ff, "Windows");
            Add(7, -1, null, null, null);
            Add(9, ff, "ucrtbase.dll", ff, "Windows");
            var lines = TuneSummary.Crashes(state);
            T.Eq(2, lines.Count, "two causes");
            T.True(lines[0].StartsWith("2 launches (run 3, 9): exit code 0xC0000409", StringComparison.Ordinal), lines[0]);
            T.True(lines[1].StartsWith("1 launch (run 7): exit code 0xFFFFFFFF, the game ended itself after an error; no crash record", StringComparison.Ordinal), lines[1]);
            T.True(ReportBuilder.Text(state).Contains("Crashes  2 launches (run 3, 9)", StringComparison.Ordinal), "text report");
            T.True(ReportBuilder.Html(state).Contains("<div>Crashes</div><div>2 launches", StringComparison.Ordinal), "html report");
            var back = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            T.Eq(lines.Count, TuneSummary.Crashes(back).Count, "kept in session.json");
            // The driver is only where a capture layer's call ended: the row names the layers too.
            int av = unchecked((int)0xC0000005);
            Add(12, av, "nvoglv64.dll", av, "Windows");
            state.Runs[^1].CrashHooks = new() { "OBS Studio (game capture)", "Overwolf (game capture)" };
            string layers = TuneSummary.Crashes(state).Single(l => l.Contains("run 12", StringComparison.Ordinal));
            T.True(layers.Contains("nvoglv64.dll", StringComparison.Ordinal) && layers.EndsWith("; the crash went through OBS Studio's game capture and Overwolf's game capture", StringComparison.Ordinal), layers);
        });

        T.Run("a crash without a record says why when Windows Error Reporting is off", () =>
        {
            var state = new TuneState { SessionId = "s", Profile = ProfileTests.Ryzen7600X() };
            var cfg = new TuneConfig { Api = GraphicsApi.DX11, Workers = 5 };
            int ff = unchecked((int)0xC0000409);
            const string off = "Windows Error Reporting is turned off on this PC, which can keep Windows from recording crashes";
            state.Runs.Add(new RunRecord
            {
                Index = 70, Config = cfg, ConfigHash = cfg.Hash, Role = "candidate", Valid = false, StartupFailure = true,
                FailReason = "the game closed while loading the map without an error message", ExitCode = ff, CrashNote = off,
            });
            state.Runs.Add(new RunRecord
            {
                Index = 79, Config = cfg, ConfigHash = cfg.Hash, Role = "candidate", Valid = false, StartupFailure = true,
                FailReason = "the game closed while loading the map without an error message", ExitCode = ff,
            });
            var lines = TuneSummary.Crashes(state);
            T.Eq(2, lines.Count, "with and without the note: two lines");
            T.True(lines.Any(l => l.StartsWith("1 launch (run 70): exit code 0xC0000409", StringComparison.Ordinal) && l.EndsWith("; " + off, StringComparison.Ordinal)), "the note instead of 'no record'");
            T.True(lines.Any(l => l.StartsWith("1 launch (run 79)", StringComparison.Ordinal) && l.EndsWith("; no crash record from Windows or Unity", StringComparison.Ordinal)), "no note: as before");
            var back = Json.Deserialize<TuneState>(Json.Serialize(state))!;
            T.Eq(off, back.Runs[0].CrashNote, "kept in session.json");
        });
    }
}
