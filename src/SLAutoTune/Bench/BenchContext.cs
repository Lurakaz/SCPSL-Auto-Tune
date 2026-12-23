using SLAutoTune.Client;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.Server;
using SLAutoTune.UI;

namespace SLAutoTune.Bench;

/// <summary>Everything a benchmark session needs; also owns the emergency cleanup.</summary>
public sealed class BenchContext
{
    public required GameInstall Game { get; init; }
    public required GameFiles Files { get; init; }
    public required ServerManager Server { get; init; }
    public required ConsoleUi Ui { get; init; }
    public required ToolState Tool { get; init; }
    public required string SessionDir { get; init; }
    public required PendingRestore Guard { get; init; }
    public required HashSet<string> SupportedKeys { get; init; }
    public required SystemProfile Profile { get; init; }
    public ScenarioSettings Scenario { get; init; } = new();
    /// <summary>Keeps personal details out of the session's files (shared with the server's log, see <see cref="PersonalData"/>).</summary>
    public PersonalData Privacy { get; init; } = new(Environment.UserName, Environment.MachineName);
    public bool RemoveHarmfulKeys { get; set; }
    /// <summary>The game was seen on another GPU than the PC's fastest (said once a session).</summary>
    public bool OtherGpuNoted { get; set; }
    /// <summary>Extra keys an earlier apply left in the snapshot, mapped to the user's own value (see ExtraLedger).</summary>
    public IReadOnlyDictionary<string, string?> ExtrasRevert { get; init; } = new Dictionary<string, string?>();
    /// <summary>
    /// Write the game's garbage-collector log (GC_PRINT_STATS) to each run's folder. Off unless --gc-log: nothing reads
    /// it, and it makes the collector write a file from inside the measured game (which ends the process if a write fails).
    /// </summary>
    public bool GcLog { get; init; }
    /// <summary>--ignore-cap: a run held at a frame-rate limit outside the game counts (with a note) instead of stopping the session.</summary>
    public bool IgnoreCap { get; init; }
    /// <summary>With <see cref="IgnoreCap"/>: the limit was mentioned (said once a session).</summary>
    public bool CapNoted { get; set; }
    public double MinFocusPct { get; init; } = 98;
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan WindowTimeout { get; init; } = TimeSpan.FromSeconds(150);
    /// <summary>Mains or battery power when the session started (null: not reported).</summary>
    public PowerState? Power { get; init; }
    /// <summary>The HCZ room of the session's first benchmark scene; every later run must use the same.</summary>
    public string? SceneHcz { get; set; }
    /// <summary>The scene fingerprint of the session's first run (or of the resumed tune); every later run must match.</summary>
    public string? SceneFingerprint { get; set; }
    /// <summary>Called once when the first run sets <see cref="SceneFingerprint"/> (the tune stores it).</summary>
    public Action<string>? SceneFingerprintSet { get; set; }

    public volatile ClientSession? CurrentClient;

    /// <summary>
    /// After a run crashed or froze with overlay or capture hooks in the game (texts as "OBS Studio (game capture)"):
    /// closes the programs behind them that are running, asking the user (see HookCheck.AfterFailure). True when one was
    /// closed, so the next try runs without it. Null: never closes anything.
    /// </summary>
    public Func<IReadOnlyList<string>, bool>? CloseHooks { get; set; }

    /// <summary>
    /// What another program kept setting of the game's priority ("CPU priority High, I/O priority High"), once a run saw
    /// it do that again and again (see BenchRunner.ForeignPriorityChanges): from then on the session's runs at normal
    /// priority leave the priority as that program sets it, so they measure one state instead of a mix. Null until then.
    /// </summary>
    public string? PriorityLeftToOther { get; set; }
    /// <summary>What may have set it (<see cref="PriorityLeftToOther"/>): "Process Lasso (running)" and the like, or "".</summary>
    public string PriorityLeftBy { get; set; } = "";
    /// <summary>The console has said that Vulkan runs without capture layers (once a session; see BenchRunner.WithoutLayers).</summary>
    public bool LayersKeptOutSaid { get; set; }

    private StatusLogTail? _serverTail;
    private string _serverState = "";

    /// <summary>Waits until the plugin reports 'waiting' (round restarted after the previous client left).</summary>
    public async Task WaitServerIdleAsync(CancellationToken ct)
    {
        _serverTail ??= new StatusLogTail(Server.StatusLogPath, fromStart: true);
        Update();
        if (_serverState == "waiting") return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(150))
        {
            ct.ThrowIfCancellationRequested();
            Update();
            if (_serverState == "waiting") return;
            if (!Server.IsRunning) throw new InvalidOperationException("The benchmark server stopped.");
            await Task.Delay(200, ct);
        }
        Ui.Warn("Server did not report 'waiting' after the last run; continuing anyway.");
    }

    private void Update()
    {
        foreach (var l in _serverTail!.ReadNew())
            if (l.Event is "waiting" or "joined" or "ready" or "left" or "restart" or "measure-start" or "measure-end")
                _serverState = l.Event;
    }

    /// <summary>
    /// Console closing / second Ctrl+C: kill the client and server, put the files back. Must be fast and synchronous.
    /// </summary>
    public void EmergencyCleanup()
    {
        try { CurrentClient?.Kill(); } catch { }
        try { Server.Kill(); } catch { }
        try
        {
            RestoreGuard.KillServers(Guard);
            if (RestoreGuard.RestoreFiles(Guard, null)) RestoreGuard.Complete();
        }
        catch { }
    }

    public string WriteSessionJson(string name, object value)
    {
        var p = Path.Combine(SessionDir, name);
        Json.WriteFileAtomic(p, PersonalData.Clean(Json.Serialize(value)));
        return p;
    }
}
