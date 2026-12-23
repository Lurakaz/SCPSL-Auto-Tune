using System.Diagnostics;
using System.Globalization;
using System.Text;
using SLAutoTune.Client;
using SLAutoTune.Core.Config;
using SLAutoTune.Core.Metrics;
using SLAutoTune.Core.Model;
using SLAutoTune.Core.Search;
using SLAutoTune.Core.Stats;
using SLAutoTune.Core.Util;
using SLAutoTune.Game;
using SLAutoTune.Platform;
using SLAutoTune.Server;

namespace SLAutoTune.Bench;

/// <summary>Runs one benchmark launch of the client (spec section 5).</summary>
public sealed class BenchRunner : IRunExecutor
{
    private readonly BenchContext _c;

    public BenchRunner(BenchContext context)
    {
        _c = context;
        // Measured once now (a 120 ms spin), not inside a run's teardown.
        _ = CycleClock.Hz;
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.ToLowerInvariant()) sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        return sb.ToString().Trim('-');
    }

    /// <summary>
    /// Writes the config's boot.config (in place), graphics API and, for one that sets them, display mode and game settings
    /// (registry.txt, with the game's own frame-rate limits off), starting from the session snapshot. Extra keys an
    /// earlier apply left behind are reverted unless the config sets them (see ExtraLedger).
    /// </summary>
    public byte[] ApplyForRun(TuneConfig cfg)
    {
        var doc = BootConfigDocument.Parse(RestoreGuard.SnapshotBoot(_c.Guard));
        if (_c.RemoveHarmfulKeys) doc.RemoveWhere(k => ManagedKeys.IsHarmful(k, out _));
        cfg.ApplyTo(doc, _c.SupportedKeys, _c.ExtrasRevert);
        // Written the way the game reads it: without a byte order mark, which would hide the first line's setting.
        var boot = doc.ToBytesForGame();
        // A run must measure what it says: refuse a file the game would read differently (a line without '=').
        if (UnityBootReader.Problem(boot) is string problem) throw new InvalidDataException(problem);
        _c.Files.WriteBoot(boot);
        var registry = RegistryTxtDocument.Parse(GameFiles.WithApi(RestoreGuard.SnapshotRegistry(_c.Guard), cfg.Api));
        // The game settings test: the run's video settings (values the game itself wrote) on top of the snapshot.
        if (!string.IsNullOrEmpty(cfg.GameSettings)) GameVideoSettings.ApplyTo(registry, cfg.GameSettings);
        if (cfg.Borderless) ScreenModes.SetBorderless(registry);
        GameTweaks.Apply(registry, cfg.Tweaks);
        _screen = ScreenModes.Read(registry);
        // Never under a frame-rate limit: the game's VSync and FPS limiter are off in every run, and yours come back with
        // the snapshot when the session ends.
        FrameLimits.SwitchOff(registry);
        _c.Files.WriteRegistry(registry.ToBytes());
        return boot;
    }

    /// <summary>The screen mode the current run's registry.txt asks for (its log is checked against it).</summary>
    private ScreenMode _screen;

    private void EnsureNoForeignClient()
    {
        var running = GameProcesses.Clients(_c.Game, new[] { _c.Server.ServerDir });
        foreach (var r in running)
        {
            if (_c.Guard.ClientPids.Contains(r.Pid))
            {
                GameProcesses.Kill(r.Pid, TimeSpan.FromSeconds(10));
                continue;
            }
            throw new InvalidOperationException("SCP:SL was started outside the tool during the session. Close it; the session will restore your files.");
        }
    }

    public async Task<RunOutcome> RunAsync(TuneConfig cfg, RunRequest req, CancellationToken ct)
    {
        var o = new RunOutcome { StartUtc = DateTime.UtcNow };
        string kind = req.Purpose == RunPurpose.Throwaway ? "-warmup" : "";
        string slug = Slug(cfg.ShortName);
        if (slug.Length > 80) slug = slug[..72] + "-" + cfg.Hash;
        string runDir = Path.Combine(_c.SessionDir, "runs", $"{req.Index:000}-{slug}{kind}{(req.Attempt > 1 ? "-retry" : "")}");
        Directory.CreateDirectory(runDir);
        // Relative to the session folder: the full path would name the Windows user.
        o.RunDir = Path.GetRelativePath(_c.SessionDir, runDir);
        // The game writes its log outside the results folder (it names your Steam account); the run's folder gets a
        // copy without personal details when the run ends (KeepLog).
        string playerLog = ClientLog(runDir);
        ClientSession? client = null;
        PresentCapture? capture = null;
        FocusSampler? focus = null;
        GpuBusySampler? gpu = null;
        CpuClockSampler? clock = null;
        var statusLines = new List<string>();
        bool sceneReady = false;
        try
        {
            EnsureNoForeignClient();
            var boot = ApplyForRun(cfg);
            File.WriteAllBytes(Path.Combine(runDir, "boot.config"), PersonalData.BootConfig(boot));
            var appliedDoc = BootConfigDocument.Parse(boot);

            await _c.WaitServerIdleAsync(ct);
            _c.Server.WriteControl(_c.Scenario with { Scenario = "intense", RunId = $"{req.Index}" });
            var tail = new StatusLogTail(_c.Server.StatusLogPath);

            capture = new PresentCapture();
            capture.Start();

            // A program that keeps setting the game's priority (seen earlier in the session) is left to it: see Abort().
            bool leave = !cfg.HighPriority && _c.PriorityLeftToOther != null;
            client = ClientSession.Start(_c.Game, playerLog, _c.Server.Port, cfg.Api, _c.GcLog ? Path.Combine(runDir, "gc.log") : null, cfg.AffinityMask,
                cfg.HighPriority, leave, WithoutLayers(cfg, o));
            _c.CurrentClient = client;
            if (leave) o.PriorityLeft = _c.PriorityLeftToOther;
            NoteOtherPriority(o, client, client.FoundAtStart);
            if (client.AffinityError is string affinityError)
                return Reject(o, $"the game could not be kept on {CpuAffinity.Words(cfg.AffinityMask)} ({affinityError})");
            capture.AddTargetPid(client.Pid);
            var localClient = client;
            // From the scene on, once a second: the run keeps the priority it measures (another program may change it).
            bool guardOn = false, measuring = false;
            long guardNext = 0;
            int changes = 0;
            o.PriorityResets = 0;
            // The measurement fails once the game window has been out of front longer than MinFocusPct allows: stop then.
            double focusAllowedSec = _c.Scenario.MeasureSec * (100 - _c.MinFocusPct) / 100.0;
            string? Abort()
            {
                if (localClient.HasExited) return "the game exited during the run";
                if (!_c.Server.IsRunning) return "the benchmark server stopped";
                if (measuring && focus != null && focus.UnfocusedSec > focusAllowedSec) return "focus";
                if (guardOn && Stopwatch.GetTimestamp() >= guardNext)
                {
                    guardNext = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    var drift = localClient.PriorityDrift();
                    if (drift.Count > 0)
                    {
                        NoteOtherPriority(o, localClient, drift);
                        if (localClient.LeavePriority)
                        {
                            localClient.ApplyPriority();   // only reads it: the new state is the one this run measures
                        }
                        else if (++changes >= ForeignPriorityChanges && !cfg.HighPriority && _c.PriorityLeftToOther == null)
                        {
                            // Another program keeps setting it: setting it back would make every run a mix of both.
                            _c.PriorityLeftToOther = o.PriorityOther ?? string.Join(", ", drift);
                            _c.PriorityLeftBy = o.PriorityBy ?? "";
                            localClient.LeavePriority = true;
                            localClient.ApplyPriority();
                            o.PriorityLeft = _c.PriorityLeftToOther;
                            _c.Ui.Warn(ForeignPriorityWarning(_c.PriorityLeftToOther, _c.PriorityLeftBy));
                            // Measuring already: this run saw both; it is measured again.
                            if (measuring) return "priority";
                        }
                        else
                        {
                            if (measuring) o.PriorityResets++;
                            localClient.ApplyPriority();
                        }
                    }
                }
                return null;
            }
            void OnLine(StatusLine l)
            {
                statusLines.Add(l.Raw);
                if (l.Event == "warn") o.Notes.Add("plugin: " + l.Args);
            }

            if (!await client.WaitForWindowAsync(_c.WindowTimeout, ct, pid => capture.AddTargetPid(pid)))
            {
                if (client.HasExited) return StartupFail(o, await ExitReasonAsync(cfg, playerLog, client, sceneReady, o));
                o.Hooks = GameModules.Union(o.Hooks, GameModules.Hooks(client.Pid));
                string noWindow = "the game window did not appear" + FailureText.Hooks(o, crashed: false);
                OfferToCloseHooks(o);
                return StartupFail(o, noWindow);
            }
            capture.AddTargetPid(client.Pid);
            _c.Ui.RunStage("Joining");
            // Overlay and capture programs put their DLLs into the game as it starts: read them now (a game that freezes
            // later can't be asked) and again when the measurement starts.
            o.Hooks = GameModules.Union(o.Hooks, GameModules.Hooks(client.Pid));
            // The game has started its graphics by now: Windows keeps a GPU priority from here on.
            NoteOtherPriority(o, client, client.ApplyPriority());
            client.BringToForeground();

            // The join: up to the join timeout, then longer (up to JoinGraceMax more) for a client that is still getting
            // somewhere: its log still grows (it is loading the map), or it is logging in (the server checks the login
            // with SCP:SL's central servers, which are slow at times). On one PC joins took 35-75 s and several failed
            // launches connected just after the 60-second limit. A client stuck at one point is not waited for.
            var joinClock = Stopwatch.StartNew();
            var logProgress = new LogProgress(playerLog);
            // How long the game window has been "Not Responding" without a break (sampled between the waits).
            var hung = new Stopwatch();
            StatusLine? joined = null;
            bool stalled = false;
            while (true)
            {
                var elapsed = joinClock.Elapsed;
                TimeSpan step = JoinStep;
                if (elapsed < _c.JoinTimeout)
                {
                    if (_c.JoinTimeout - elapsed < step) step = _c.JoinTimeout - elapsed;
                }
                else if (elapsed >= _c.JoinTimeout + JoinGraceMax)
                {
                    break;
                }
                else if (logProgress.QuietFor >= JoinStallLimit && PlayerLogParser.ParseFile(playerLog).Stage != JoinStage.LoggingIn)
                {
                    stalled = true;
                    break;
                }
                joined = await tail.WaitForAsync(l => l.Event == "joined", step, ct, OnLine, Abort);
                if (joined != null) break;
                logProgress.Check();
                if (client.Window != IntPtr.Zero && Native.IsHungAppWindow(client.Window))
                {
                    if (!hung.IsRunning) hung.Start();
                }
                else
                {
                    hung.Reset();
                }
            }
            if (joined == null)
            {
                var stage = PlayerLogParser.ParseFile(playerLog).Stage;
                bool reached = _c.Server.LastIncomingUtc is DateTime seen && seen >= o.StartUtc;
                o.Frozen = hung.Elapsed >= FrozenAfter && logProgress.QuietFor >= FrozenAfter;
                o.Hooks = GameModules.Union(o.Hooks, GameModules.Hooks(client.Pid));
                string reason = FailureText.Join(stage, reached, o.Frozen, stalled, logProgress.QuietFor, joinClock.Elapsed) + FailureText.Hooks(o, crashed: false);
                OfferToCloseHooks(o);
                return StartupFail(o, reason);
            }
            _c.Ui.RunStage("Warm-up");
            var ready = await tail.WaitForAsync(l => l.Event == "ready", TimeSpan.FromSeconds(60), ct, OnLine, Abort);
            if (ready == null) return StartupFail(o, "the scenario never reported 'ready' (see status.log)");
            sceneReady = true;
            // Every counted run measures the same scene: all dummies, the same rooms, the same layout.
            if (BenchScene.BuildProblem(ready, statusLines.Select(StatusLine.Parse)) is string build) return Fatal(o, build);
            if (BenchScene.ReadyProblem(ready, _c.Scenario.Bots, _c.SceneHcz, _c.SceneFingerprint) is string scene) return Fail(o, scene);
            _c.SceneHcz ??= ready.Arg("hcz");
            if (_c.SceneFingerprint == null && ready.Arg("scene") is string fp)
            {
                _c.SceneFingerprint = fp;
                _c.SceneFingerprintSet?.Invoke(fp);
            }
            // The device lines are at the top of Player.log: a config the game does not run as asked is rejected now
            // instead of after a full measurement.
            var startLog = PlayerLogParser.ParseFile(playerLog, completeLinesOnly: true);
            o.GameVersion = startLog.GameVersion;
            o.UnityVersion = startLog.UnityVersion;
            if (GpuChoice.OtherGpuUsed(_c.Profile, startLog.Renderer) is string otherGpu)
            {
                // Every run is on that GPU, so the comparison still holds; but the game is far slower than it can be.
                o.Notes.Add(otherGpu);
                if (!_c.OtherGpuNoted)
                {
                    _c.OtherGpuNoted = true;
                    _c.Ui.Warn(otherGpu + ". Windows chooses the GPU for each program: after this session, set SCPSL.exe to 'High performance' " +
                               "(Windows fixes, menu 9) and the game uses the faster one.");
                }
            }
            if (CheckRequested(cfg, appliedDoc, startLog, o) is string early)
                return Reject(o, early);
            if (CpusProblem(cfg, client, o, atStart: true) is string cpus)
                return Reject(o, cpus);
            NoteOtherPriority(o, client, client.ApplyPriority());
            ServerPriority(cfg.HighPriority, client.Pid);
            if (PriorityProblem(cfg, client, o, atStart: true) is string priority)
                return Reject(o, priority);
            guardOn = true;
            client.BringToForeground();
            focus = new FocusSampler(() => localClient.Pid);

            var ms = await tail.WaitForAsync(l => l.Event == "measure-start", TimeSpan.FromSeconds(_c.Scenario.WarmupSec + 40), ct, OnLine, Abort);
            if (ms == null) return Fail(o, "no 'measure-start' from the plugin");
            long msTool = Stopwatch.GetTimestamp();
            measuring = true;
            if (PowerProblem() is string powerAtStart) return Fail(o, powerAtStart);
            if (!client.IsForeground) client.BringToForeground();
            focus.Begin();
            var cpu = new ThreadCpuSampler(client.Pid);
            cpu.Begin(client.MainThreadId);
            gpu = new GpuBusySampler(client.Pid);
            gpu.Begin();
            clock = new CpuClockSampler();
            clock.Begin();
            var background = BackgroundCpu.Take();
            var live = capture;
            _c.Ui.RunStage("Measure", () => live.LiveFrames);
            if (capture.DxgiPresentsForTarget == 0)
            {
                if (capture.EnableKernelFallback())
                    o.Notes.Add("no DXGI presents seen during warm-up: recording DxgKrnl present events instead");
            }

            if (req.Purpose == RunPurpose.Throwaway)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                // 15 seconds of the game rendering the benchmark in front: a capture that read none of its frames would read
                // none in a measured run either, so it is found here instead of after three failed runs. (A game
                // window that was mostly not in front may not have drawn at all: then the measured runs decide.)
                double inFront = o.FocusPct = focus.End();
                o.GpuBusyPct = gpu.End();
                if (capture.PresentsSoFar == 0 && inFront >= 80)
                {
                    o.NoFrames = true;
                    return Fail(o, NoFramesText(cfg, capture, 0));
                }
                // The same for a frame-rate limit outside the game: found in the last 30 seconds of this launch, not after
                // a first measured run. (Windows holds a window that is not in front at a lower rate at times.)
                double until = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                _c.Ui.RunStage("Closing");
                await client.CloseAsync();
                _c.CurrentClient = null;
                capture.Stop();
                if (inFront >= _c.MinFocusPct &&
                    HeldAt(o, FrameMath.FrameTimesInWindow(capture.GetPresents().Seconds, until - 30, until)) is string heldNow)
                    return Fatal(o, heldNow);
                o.Ok = true;
                o.Notes.Add("unmeasured warm-up launch");
                return o;
            }

            var me = await tail.WaitForAsync(l => l.Event == "measure-end", TimeSpan.FromSeconds(_c.Scenario.MeasureSec + 40), ct, OnLine, Abort);
            if (me == null) return Fail(o, "no 'measure-end' from the plugin");
            long meTool = Stopwatch.GetTimestamp();
            _c.Ui.RunStage("Closing");
            measuring = false;
            guardOn = false;
            o.FocusPct = focus.End();
            var cpuRes = cpu.End();
            o.GpuBusyPct = gpu.End();
            o.CpuMhz = clock.End();
            if (background != null && BackgroundCpu.Take() is { } backgroundEnd)
            {
                if (BackgroundCpu.Between(background, backgroundEnd, Ours) is { } other)
                {
                    o.BackgroundCores = Math.Round(other.Cores, 2);
                    o.BackgroundTop = other.TopText;
                }
                if (BackgroundCpu.CoresOf(background, backgroundEnd, BackgroundCpu.Server(client.Pid)) is double server)
                    o.ServerCores = Math.Round(server, 2);
            }
            o.MainThreadCpuPct = cpuRes.MainThreadPct;
            o.ProcessCpuCores = cpuRes.ProcessCores;
            if (BenchScene.EndProblem(me, _c.Scenario.Bots) is string gone) return Fail(o, gone);
            if (PowerProblem() is string powerAtEnd) return Fail(o, powerAtEnd);
            if (CpusProblem(cfg, client, o, atStart: false) is string cpusAtEnd) return Reject(o, cpusAtEnd);
            if (PriorityProblem(cfg, client, o, atStart: false) is string priorityAtEnd) return Reject(o, priorityAtEnd);
            // After the measurement (it takes a few milliseconds): hooks that came in after the start.
            o.Hooks = GameModules.Union(o.Hooks, GameModules.Hooks(client.Pid));

            await client.CloseAsync();
            _c.CurrentClient = null;
            capture.Stop();

            // Measurement window on the QPC clock: the plugin's own QueryPerformanceCounter if it is consistent
            // with when we read the line, else the time we read it.
            double f = Stopwatch.Frequency;
            double start = Pick(ms.QpcSeconds, msTool / f);
            double end = Pick(me.QpcSeconds, meTool / f);
            var (presents, source) = capture.GetPresents();
            o.CaptureSource = source;
            var ft = FrameMath.FrameTimesInWindow(presents, start, end);
            var stats = FrameStats.Compute(ft);
            o.Stats = stats;
            o.FramesPerSecond = Disturbance.FramesPerSecond(presents, start, end);
            o.MeasureMidUtc = (ms.Utc ?? DateTime.UtcNow).AddSeconds((end - start) / 2);
            File.WriteAllText(Path.Combine(runDir, "frames.csv"), FrameMath.ToCsv(presents, start, end));

            // ---- validation ----
            if (CheckRequested(cfg, appliedDoc, PlayerLogParser.ParseFile(playerLog), o) is string mismatch)
                return Reject(o, mismatch);

            // Focus first: a game window that was not in front may have drawn nothing, which says nothing about the capture.
            if (o.FocusPct < _c.MinFocusPct)
                return FocusFail(o, focus, stoppedEarly: false);
            if (stats.Frames < 100)
            {
                o.NoFrames = true;
                return Fail(o, NoFramesText(cfg, capture, stats.Frames));
            }
            double window = end - start;
            if (window < _c.Scenario.MeasureSec * 0.8 || stats.DurationSec < window * 0.8)
                return Fail(o, string.Create(CultureInfo.InvariantCulture, $"measurement window incomplete ({stats.DurationSec:0.0} s of frames in {window:0.0} s)"));
            if (HeldAt(o, ft) is string held) return Fatal(o, held);

            o.Ok = true;
            return o;
        }
        catch (RunAbortedException ex) when (ex.Message == "focus" && focus != null)
        {
            return FocusFail(o, focus, stoppedEarly: true);
        }
        catch (RunAbortedException ex) when (ex.Message == "priority")
        {
            // Not the setting's doing: the tuner measures it again (Disturbed), now with the priority left as it is.
            o.Disturbed = true;
            return Fail(o, $"another program kept changing the game's priority during this run ({o.PriorityOther}); the runs from now on leave it as that program sets it");
        }
        catch (RunAbortedException ex)
        {
            o.StartupFailure = !sceneReady;
            return Fail(o, ex.Message.Contains("exited") ? await ExitReasonAsync(cfg, playerLog, client, sceneReady, o) : ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            return Fatal(o, ex.Message);
        }
        finally
        {
            focus?.Dispose();
            gpu?.Dispose();
            clock?.Dispose();
            if (client != null)
            {
                try { await client.CloseAsync(TimeSpan.FromSeconds(20)); } catch { }
                _c.CurrentClient = null;
            }
            capture?.Stop();
            o.EndUtc = DateTime.UtcNow;
            KeepLog(playerLog, runDir);
            try
            {
                File.WriteAllText(Path.Combine(runDir, "status.log"),
                    _c.Privacy.Log(string.Concat(statusLines.Select(l => l + Environment.NewLine))), new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(runDir, "summary.json"), PersonalData.Clean(Json.Serialize(new
                {
                    config = cfg,
                    request = req,
                    outcome = o,
                })), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // ---- Vulkan layers -----------------------------------------------------------------------------------

    /// <summary>
    /// On Vulkan: the variables that keep OBS Studio's, Overwolf's and other capture and overlay layers out of this launch of
    /// the game (see <see cref="VulkanLayer.KeptOut"/>), noted on the run and said once a session. Null when there are none, and
    /// for the other graphics APIs. Only the game this tool starts gets them: nothing on the PC changes.
    /// </summary>
    private IReadOnlyDictionary<string, string>? WithoutLayers(TuneConfig cfg, RunOutcome o)
    {
        if (cfg.Api != GraphicsApi.Vulkan) return null;
        // Not one that is off already (its variable is set, here or by the user): it stays out when you play, too.
        var layers = VulkanLayer.KeptOut(VulkanLayers.Implicit()).Where(l => Environment.GetEnvironmentVariable(l.Layer.DisableVar!) == null).ToList();
        if (layers.Count == 0) return null;
        o.LayersKeptOut = layers.Select(l => l.Program).Distinct().ToList();
        o.LayersKeptOutBy = layers.Select(l => l.Layer.Off!).ToList();
        if (!_c.LayersKeptOutSaid)
        {
            _c.LayersKeptOutSaid = true;
            _c.Ui.Note($"Vulkan runs without {PlayerLogParser.ProgramNames(o.LayersKeptOut)} in the game: {(o.LayersKeptOut.Count == 1 ? "its capture layer loads" : "their capture layers load")} " +
                       $"into every Vulkan game, also with the program closed, and on {PriorRules.Evidence.VulkanLayerCrashPcs} users' PCs SCP:SL crashed in a call that went through such a layer");
        }
        return layers.ToDictionary(l => l.Layer.DisableVar!, l => l.Layer.DisableValue is { Length: > 0 } v ? v : "1", StringComparer.OrdinalIgnoreCase);
    }

    // ---- the game's log ----------------------------------------------------------------------------------

    /// <summary>Where the game writes its log for the run in <paramref name="runDir"/>: outside the results folder.</summary>
    private static string ClientLog(string runDir)
    {
        Directory.CreateDirectory(AppPaths.ClientLogs);
        string path = Path.Combine(AppPaths.ClientLogs, Path.GetFileName(runDir) + ".log");
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return path;
    }

    /// <summary>
    /// Copies the game's log into the run's folder as player.log, without personal details (your Steam name and ID,
    /// the Windows user in paths: see <see cref="PersonalData"/>), then deletes the original.
    /// </summary>
    private void KeepLog(string clientLog, string runDir)
    {
        try
        {
            if (!File.Exists(clientLog)) return;
            string text;
            using (var fs = new FileStream(clientLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                text = sr.ReadToEnd();
            File.WriteAllText(Path.Combine(runDir, "player.log"), _c.Privacy.Log(text), new UTF8Encoding(false));
            File.Delete(clientLog);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- focus and priority -----------------------------------------------------------------------------

    /// <summary>
    /// Changes of the game's priority by another program in one run after which the session leaves the priority to
    /// that program (see <see cref="BenchContext.PriorityLeftToOther"/>). Process Lasso setting it once at the start of
    /// a few runs stays below this; a program that sets it every few seconds (about 20 times per run in one tune) is
    /// found within the run's warm-up in the scene, before its measurement starts.
    /// </summary>
    public const int ForeignPriorityChanges = 3;

    /// <summary>What the console says once when the session leaves the priority to another program.</summary>
    public static string ForeignPriorityWarning(string what, string by)
        => $"Another program keeps setting SCP:SL's priority ({what}{(by.Length > 0 ? "; " + by : "")}). Setting it back every time would " +
           "make each run a mix of both, so from now on the runs leave it as that program sets it, the way the game runs when you " +
           "play; the high priority check is left out. To measure Windows' default priority, close that program and start the tune again.";

    /// <summary>
    /// Why the session must stop when a frame-rate limit held the frames (<see cref="FrameMath.FindCap"/>; the game's own
    /// limits are off, so it comes from the driver or another program), or null: no limit, or --ignore-cap, which only
    /// notes it.
    /// </summary>
    private string? HeldAt(RunOutcome o, List<double> frameTimesMs)
    {
        if (FrameMath.FindCap(frameTimesMs, o.GpuBusyPct) is not { } cap) return null;
        o.CapFps = cap.Fps;
        if (_c.IgnoreCap)
        {
            if (!_c.CapNoted) o.Notes.Add(OutsideLimits.Counted(cap));
            _c.CapNoted = true;
            return null;
        }
        o.Capped = true;
        return OutsideLimits.Stopped(cap, _c.Profile.Gpu.Vendor);
    }

    /// <summary>A run that lost the game window's focus: not counted, and not the setting's doing (see <see cref="RunOutcome.FocusLost"/>).</summary>
    private RunOutcome FocusFail(RunOutcome o, FocusSampler? focus, bool stoppedEarly)
    {
        o.FocusLost = true;
        o.FocusLostTo = focus?.LostTo();
        if (stoppedEarly && focus != null) o.FocusPct = focus.End();
        string to = o.FocusLostTo is string name ? $" to {name}" : "";
        return Fail(o, stoppedEarly
            ? $"the game window lost focus{to} during the measurement (someone used the PC, or a program came to the front); stopped at once"
            : string.Create(CultureInfo.InvariantCulture,
                $"the game window was in front only {o.FocusPct:0}% of the measurement (needs {_c.MinFocusPct:0}%; it lost focus{to})"));
    }

    /// <summary>No keyboard or mouse input for this long counts as the PC being left alone (see <see cref="WaitForIdleUserAsync"/>).</summary>
    public static readonly TimeSpan IdleNeeded = TimeSpan.FromSeconds(10);
    /// <summary>The longest <see cref="WaitForIdleUserAsync"/> waits; the run is then measured anyway.</summary>
    public static readonly TimeSpan IdleMaxWait = TimeSpan.FromMinutes(10);

    /// <summary>
    /// After a run lost focus: waits until nobody has pressed a key or moved the mouse for <see cref="IdleNeeded"/> (at
    /// most <see cref="IdleMaxWait"/>), saying so on the console.
    /// </summary>
    public async Task WaitForIdleUserAsync(CancellationToken ct)
    {
        string key = "idle-" + (++_waits).ToString(CultureInfo.InvariantCulture);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < IdleMaxWait)
        {
            var idle = Native.UserIdle();
            if (idle == null || idle.Value >= IdleNeeded) return;
            _c.Ui.Status(string.Create(CultureInfo.InvariantCulture,
                $"Waiting until the PC is left alone (last key press or mouse move {idle.Value.TotalSeconds:0} s ago; the run starts {IdleNeeded.TotalSeconds:0} s after it)  " +
                $"{(int)sw.Elapsed.TotalMinutes}:{sw.Elapsed.Seconds:00}"), key);
            await Task.Delay(1000, ct);
        }
        _c.Ui.Warn("The PC is still being used; measuring again anyway. Runs need the game window in front and the PC left alone.");
    }

    // ---- a quiet PC before each run --------------------------------------------------------------------

    /// <summary>Other programs may use this many CPU cores before a run starts (raised if the PC never gets quieter).</summary>
    public const double QuietLimitCores = 0.75;
    public static readonly TimeSpan QuietMaxWait = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CrashReportMaxWait = TimeSpan.FromMinutes(3);
    private double _quietLimit = QuietLimitCores;

    private static readonly Func<int, string, bool> Ours = BackgroundCpu.Benchmark(Environment.ProcessId);

    /// <summary>
    /// Before a launch: waits while Windows writes a crash report (after a crashed run), then while other programs use
    /// more than <see cref="QuietLimitCores"/> CPU cores (a scan, an update, a download), each for a limited time. A
    /// run started on a busy PC measures that PC, not the settings. If the PC stays busy, that becomes its normal for
    /// the rest of the session, so the tune does not wait before every run.
    /// </summary>
    public async Task WaitForQuietPcAsync(CancellationToken ct)
    {
        try
        {
            await WaitQuietAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Waiting is a courtesy to the measurement: it never stops a tune.
            _c.Ui.Detail("quiet-PC check skipped: " + ex.Message);
        }
    }

    private async Task WaitQuietAsync(CancellationToken ct)
    {
        // Each wait is its own status line (also when the output is redirected, where a line is only written on a new key).
        string key = "wait-" + (++_waits).ToString(CultureInfo.InvariantCulture);
        var sw = Stopwatch.StartNew();
        bool waited = false;
        while (CrashReporters() is { Count: > 0 } reporters && sw.Elapsed < CrashReportMaxWait)
        {
            _c.Ui.Status($"Waiting for Windows to finish a crash report before the next run  {(int)sw.Elapsed.TotalMinutes}:{sw.Elapsed.Seconds:00}", key + "-crash");
            waited = true;
            await Task.Delay(2000, ct);
        }
        if (waited && CrashReporters() is { Count: > 0 } still)
        {
            // Probably a crash dialog waiting for a click: never wait for these again.
            foreach (var pid in still) _ignoredReporters.Add(pid);
            _c.Ui.Warn("Windows' crash reporting (WerFault) is still open, perhaps a crash dialog; continuing.");
        }

        var usage = await MeasureBackgroundAsync(TimeSpan.FromSeconds(1.5), ct);
        if (usage == null || usage.Cores <= _quietLimit) return;
        double lowest = usage.Cores;
        sw.Restart();
        while (usage != null && usage.Cores > _quietLimit && sw.Elapsed < QuietMaxWait)
        {
            string who = usage.TopText.Length > 0 ? $" ({usage.TopText})" : "";
            _c.Ui.Status(string.Create(CultureInfo.InvariantCulture,
                $"Waiting for the PC to settle before the next run: other programs use {usage.Cores:0.0} CPU cores{who}  {(int)sw.Elapsed.TotalMinutes}:{sw.Elapsed.Seconds:00}"), key + "-cpu");
            usage = await MeasureBackgroundAsync(TimeSpan.FromSeconds(3), ct);
            if (usage != null) lowest = Math.Min(lowest, usage.Cores);
        }
        if (usage != null && usage.Cores > _quietLimit)
        {
            _quietLimit = Math.Max(_quietLimit, lowest + 0.5);
            string who = usage.TopText.Length > 0 ? $" ({usage.TopText})" : "";
            _c.Ui.Warn(string.Create(CultureInfo.InvariantCulture,
                $"Other programs kept using about {lowest:0.0} CPU cores{who}, so the runs go on with that. Closing them makes the results steadier."));
        }
    }

    private readonly HashSet<int> _ignoredReporters = new();
    private int _waits;

    private static async Task<BackgroundCpu.Usage?> MeasureBackgroundAsync(TimeSpan span, CancellationToken ct)
    {
        var a = BackgroundCpu.Take();
        if (a == null) return null;
        await Task.Delay(span, ct);
        var b = BackgroundCpu.Take();
        return b == null ? null : BackgroundCpu.Between(a, b, Ours);
    }

    /// <summary>Process ids of Windows' crash reporting at work (WerFault), except ones already waited out.</summary>
    private List<int> CrashReporters()
    {
        var pids = new List<int>();
        foreach (var name in new[] { "WerFault", "WerFaultSecure" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                if (!_ignoredReporters.Contains(p.Id)) pids.Add(p.Id);
                p.Dispose();
            }
        return pids;
    }

    /// <summary>Null while the PC is in the power state the session started in (mains or battery, battery saver).</summary>
    private string? PowerProblem()
    {
        if (_c.Power == null || PowerState.Read() is not { } now || now == _c.Power) return null;
        return $"the PC is now {now.Words} (the session started {_c.Power.Words}), which changes the CPU and GPU clocks. " +
               "Keep it in one power state for the whole session";
    }

    private static double Pick(double? pluginQpcSec, double toolSec)
        => pluginQpcSec is double p && Math.Abs(p - toolSec) < 2.0 ? p : toolSec - 0.025;

    private static RunOutcome Fail(RunOutcome o, string reason)
    {
        o.Ok = false;
        o.FailReason = reason;
        return o;
    }

    /// <summary>
    /// Why a run read no frames, and what may help: the tool reads the game's frames from Windows' event tracing (DXGI's
    /// present events, else the graphics kernel's). NVIDIA's Vulkan driver presents through DXGI only with its "layered on
    /// DXGI" present method; other drivers have no such switch, so there the advice is DirectX 11 or 12.
    /// </summary>
    private string NoFramesText(TuneConfig cfg, PresentCapture capture, int frames)
    {
        string hint = cfg.Api != GraphicsApi.Vulkan ? ""
            : _c.Profile.Gpu.Vendor == GpuVendor.Nvidia
                ? " For Vulkan on NVIDIA set 'Vulkan/OpenGL present method' to 'Prefer layered on DXGI swapchain' (NVIDIA Control Panel, Manage 3D settings)."
                : " With Vulkan on this GPU the frames can't be read this way: tune DirectX 11 or 12 instead.";
        return $"no frames captured ({frames}; {capture.NoFramesWhy()}).{hint}";
    }

    /// <summary>A failure before the benchmark scene was ready (see <see cref="RunOutcome.StartupFailure"/>).</summary>
    private static RunOutcome StartupFail(RunOutcome o, string reason)
    {
        o.StartupFailure = true;
        return Fail(o, reason);
    }

    /// <summary>
    /// The longest extra wait, after the join timeout, for a client that is still getting somewhere: its log grew in
    /// the last <see cref="JoinStallLimit"/>, or it is logging in.
    /// </summary>
    private static readonly TimeSpan JoinGraceMax = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan JoinStallLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan JoinStep = TimeSpan.FromSeconds(5);

    /// <summary>How long a log file has not grown (its length read through a handle: a directory listing can lag).</summary>
    private sealed class LogProgress
    {
        private readonly string _path;
        private long _length = -1;
        private readonly Stopwatch _since = Stopwatch.StartNew();

        public LogProgress(string path)
        {
            _path = path;
            Check();
        }

        public TimeSpan QuietFor => _since.Elapsed;

        public void Check()
        {
            long length;
            try
            {
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                length = fs.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return;
            }
            if (length == _length) return;
            _length = length;
            _since.Restart();
        }
    }

    /// <summary>
    /// A game window "Not Responding" this long without a break, with its log quiet as long, is frozen: a loading screen
    /// hangs it for a few seconds, a game stuck in a deadlock (seen with two capture hooks in one game) for good.
    /// </summary>
    private static readonly TimeSpan FrozenAfter = TimeSpan.FromSeconds(20);

    /// <summary>
    /// After a crash or freeze with hooks in the game: the programs behind them can be closed for the next try (see
    /// <see cref="BenchContext.CloseHooks"/>; the user is asked once a session).
    /// </summary>
    private void OfferToCloseHooks(RunOutcome o)
    {
        // Implicit Vulkan layers stay in the game with their programs closed: closing them would only cost a launch.
        if (o.CrashOnlyInLayers) return;
        var hooks = o.CrashHooks is { Count: > 0 } inStack ? inStack : o.Hooks;
        if (hooks is not { Count: > 0 } || _c.CloseHooks == null) return;
        try
        {
            if (_c.CloseHooks(hooks))
            {
                o.HooksClosed = true;
                o.Notes.Add($"closed {PlayerLogParser.ProgramNames(hooks)} after this run (their hooks were in the game): the next try runs without them");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _c.Ui.Detail("closing overlay and capture programs: " + ex.Message);
        }
    }

    /// <summary>The game ran something other than the requested config: retrying won't help, the tuner drops the candidate.</summary>
    private static RunOutcome Reject(RunOutcome o, string reason)
    {
        o.Ok = false;
        o.Rejected = true;
        o.FailReason = reason;
        return o;
    }

    /// <summary>
    /// Null when the game runs on the CPUs the config asks for, else why not. A config with CPUs of its own
    /// (<see cref="TuneConfig.AffinityMask"/>) must have stayed on exactly those, in the process the run started (a game
    /// that re-launched itself got them only after it had started). On every other run <paramref name="atStart"/> notes
    /// when another program (such as Process Lasso) keeps the game off some CPUs (<see cref="RunOutcome.CpuLimit"/>).
    /// </summary>
    private string? CpusProblem(TuneConfig cfg, ClientSession client, RunOutcome o, bool atStart)
    {
        var now = client.CurrentAffinity;
        if (cfg.AffinityMask != 0)
        {
            if (client.Relaunched)
                return $"the game started itself again, so it could not be kept on {CpuAffinity.Words(cfg.AffinityMask)} from its start";
            if (client.AffinityError is string error)
                return $"the game could not be kept on {CpuAffinity.Words(cfg.AffinityMask)} ({error})";
            if (now is ulong mask && mask != cfg.AffinityMask)
                return $"the game did not stay on {CpuAffinity.Words(cfg.AffinityMask)}: it could use {CpuAffinity.Words(mask)} (another program, " +
                       "such as Process Lasso, may set the game's CPUs)";
            return null;
        }
        ulong all = _c.Profile.Cpu.AllMask;
        if (atStart && now is ulong limit && all != 0 && limit != all && _c.Profile.Cpu.ProcessorGroups == 1)
        {
            o.CpuLimit = CpuAffinity.CpuList(limit);
            if (_cpuLimitNoted != limit)
            {
                _cpuLimitNoted = limit;
                o.Notes.Add($"the game could use only {CpuAffinity.Words(limit)} of {CpuAffinity.Words(all)}: another program (such as Process Lasso) " +
                            "limits it, or SCPSL Auto-Tune itself was started on those CPUs; the runs measure the game that way");
            }
        }
        return null;
    }

    /// <summary>The CPU limit of another program that a run's notes already mentioned (said once, not on every run).</summary>
    private ulong _cpuLimitNoted;

    /// <summary>
    /// Null when the game runs at the priority the config asks for, else why not. A run at high priority
    /// (<see cref="TuneConfig.HighPriority"/>) must keep the CPU priority High; the parts of high priority Windows did
    /// not keep (a GPU priority some drivers refuse) are noted (<see cref="RunOutcome.PriorityPartial"/>). On a run at
    /// normal priority, <see cref="RunOutcome.PriorityOther"/> notes what another program (Process Lasso, Windows'
    /// Image File Execution Options) changed after the tool had set Windows' defaults.
    /// </summary>
    private string? PriorityProblem(TuneConfig cfg, ClientSession client, RunOutcome o, bool atStart)
    {
        var now = client.CurrentPriority;
        if (cfg.HighPriority)
        {
            if (client.PriorityProblems.FirstOrDefault(p => p.StartsWith("CPU priority", StringComparison.Ordinal)) is string cpu)
                return $"the game could not be set to high priority ({cpu})";
            if (now == null) return null;
            if (now.CpuClass is uint c && c != GamePriority.HighClass)
                return $"the game did not stay at high priority: its CPU priority was {GamePriority.ClassName(c)} (another program, such as " +
                       "Process Lasso, may set the game's priority)";
            var missing = GamePriority.Differences(now, high: true);
            if (missing.Count > 0)
            {
                var why = client.PriorityProblems.Where(p => !p.StartsWith("CPU priority", StringComparison.Ordinal)).ToList();
                o.PriorityPartial = string.Join(", ", missing) + (why.Count > 0 ? $" ({string.Join("; ", why)})" : "");
                string note = "high priority: Windows kept " + o.PriorityPartial;
                if (!atStart && !o.Notes.Contains(note)) o.Notes.Add(note);
            }
            else
            {
                o.PriorityPartial = null;
            }
            return null;
        }
        // Changed after the last look (the measurement itself was watched once a second): noted, not counted.
        if (now != null && GamePriority.Differences(now, high: false) is { Count: > 0 } other)
            NoteOtherPriority(o, client, other);
        return null;
    }

    /// <summary>
    /// Records that another program changed the game's priority in this run (<paramref name="found"/>, from
    /// <see cref="ClientSession.ApplyPriority"/> or <see cref="ClientSession.PriorityDrift"/>; nothing when empty): what
    /// it set, what may have done it (looked up once per run), and a note once per session.
    /// </summary>
    private void NoteOtherPriority(RunOutcome o, ClientSession client, List<string> found)
    {
        if (found.Count == 0) return;
        o.PriorityOther ??= string.Join(", ", found);
        o.PriorityBy ??= Priority.GamePriorityConflicts.WhoSets(_c.Game.ExePath, client.Pid) ?? "";
        if (_priorityOtherNoted == o.PriorityOther) return;
        _priorityOtherNoted = o.PriorityOther;
        o.Notes.Add($"the game had {o.PriorityOther}, which this run did not set" +
                    (o.PriorityBy.Length > 0 ? $" (set by {o.PriorityBy})" : " (another program set it)") +
                    "; each run sets its own priority back within a second");
    }

    /// <summary>The priority change of another program that a run's notes already mentioned (said once).</summary>
    private string? _priorityOtherNoted;

    /// <summary>
    /// The local benchmark server (LocalAdmin and its SCPSL.exe, in the server's folder) at the game's CPU and I/O
    /// priority: in a run at high priority, a server left at normal priority would get CPU time only after the game when
    /// the CPU is busy, which a real match (its server elsewhere) never sees. Back to normal for runs at normal priority.
    /// </summary>
    private void ServerPriority(bool high, int clientPid)
    {
        string dir = Path.GetFullPath(_c.Server.ServerDir).TrimEnd('\\') + "\\";
        foreach (var name in new[] { "LocalAdmin", "SCPSL" })
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                int pid = p.Id;
                p.Dispose();
                if (pid == clientPid) continue;
                IntPtr h = ProcessPriority.Open(pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (ProcessPriority.ImagePath(h) is string path && path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                        ProcessPriority.SetCpuIoBoost(h, high);
                }
                finally
                {
                    ProcessPriority.Close(h);
                }
            }
        }
    }

    /// <summary>
    /// Null when Player.log shows the requested graphics API and threading mode, else why not. A mode Unity is known to
    /// substitute (e.g. 3 for 2 while graphics jobs are on) is accepted and noted on the run.
    /// </summary>
    private string? CheckRequested(TuneConfig cfg, BootConfigDocument appliedDoc, PlayerLogInfo log, RunOutcome o)
    {
        o.VerifiedApi = log.Device;
        o.VerifiedThreadingMode = log.ThreadingModeToken;
        if (log.Api is GraphicsApi got && got != cfg.Api)
            return $"the game ran {log.Device} instead of {cfg.Api.PlayerLogDeviceName()}";
        if (log.ThreadingMode is int m && _c.SupportedKeys.Contains(ManagedKeys.GfxThreadingMode) &&
            TuneConfig.RequestedThreadingMode(appliedDoc) is int requested)
        {
            var expected = cfg.ExpectedThreadingModes(appliedDoc) ?? new[] { requested };
            if (!expected.Contains(m))
                return $"the game ran gfx-threading-mode {m} ({log.ThreadingModeToken}) although boot.config asked for {requested}";
            if (GfxThreadingModes.SubstitutionNote(cfg.Api, requested, m) is string note && !o.Notes.Contains(note))
                o.Notes.Add(note);
        }
        // The screen mode: borderless full screen is about 10% faster with DirectX 11 on some PCs, so a run must not mix them up.
        o.Screen = log.Screen;
        var check = ScreenModes.Check(_screen, cfg.Api, log.Screen);
        if (check == ScreenModes.LogCheck.NotBorderless && cfg.Borderless)
            return $"the game ran in {ScreenModes.LogWords(log.Screen)} although it was set to {ScreenModes.Words(ScreenMode.Borderless)}";
        o.ScreenFellBack = check == ScreenModes.LogCheck.FellBack;
        return null;
    }

    /// <summary>
    /// Why the game is gone: crashed (Unity's crash handler wrote to Player.log) or closed without a word, when (from
    /// how far Player.log got), its exit code, where it crashed (Unity's crash report, or Windows' event log when the
    /// game's own handler never ran) and which overlay or capture hooks were loaded. Fills the outcome's crash fields.
    /// </summary>
    private async Task<string> ExitReasonAsync(TuneConfig cfg, string playerLog, ClientSession? client, bool sceneReady, RunOutcome o)
    {
        List<string> lines;
        try
        {
            using var fs = new FileStream(playerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            lines = new List<string>();
            string? l;
            while ((l = sr.ReadLine()) != null) lines.Add(l);
        }
        catch (Exception) { lines = new List<string>(); }
        bool crashed = lines.Any(l => l.StartsWith("Crash!!!", StringComparison.Ordinal));
        // The hooks read from the game while it ran, and those its crash report lists; the ones the crash went through.
        o.Hooks = GameModules.Union(o.Hooks, PlayerLogParser.HookPrograms(lines));
        o.CrashHooks = crashed && PlayerLogParser.HooksInCrashStack(lines) is { Count: > 0 } inStack ? inStack : null;
        // On Vulkan, a hook can be an implicit layer: in the game whether its program runs or not.
        if (cfg.Api == GraphicsApi.Vulkan && o.CrashHooks is { Count: > 0 } through && VulkanLayer.Match(through, VulkanLayers.Implicit()) is { Count: > 0 } layers)
        {
            o.CrashLayers = layers.Select(x => x.Hook).ToList();
            var off = layers.Select(x => x.Layer.Off).OfType<string>().Distinct().ToList();
            o.LayersOff = off.Count > 0 ? off : null;
        }
        var stage = PlayerLogParser.Parse(lines).Stage;
        string when = sceneReady ? "during the run" : PlayerLogParser.StageText(stage);
        o.BeforeConnect = !sceneReady && stage == JoinStage.Starting;
        string msg = crashed ? $"the game crashed {when}" : $"the game closed {when} without an error message";
        o.ExitCode = client?.ExitCode;
        var crash = await CrashInfoAsync(lines, crashed, client, o.ExitCode, o.StartUtc);
        if (crash != null)
        {
            o.CrashModule = crash.Module;
            o.CrashCode = crash.Code;
            o.CrashSource = crash.Source;
        }
        else if (o.ExitCode is int ec && IsCrashCode(ec))
        {
            // A crash Windows should have recorded, but did not: say so when its error reporting is turned off.
            o.CrashNote = ErrorReporting.OffReason();
        }
        if (CrashParsing.Details(o.ExitCode, crash) is { Length: > 0 } details) msg += $" ({details})";
        string hooks = FailureText.Hooks(o, crashed: true);
        if (hooks.Length > 0)
            msg += hooks;
        else if (crashed && cfg.Api == GraphicsApi.Vulkan)
            msg += " (a rare Vulkan crash at startup or map load is known)";
        OfferToCloseHooks(o);
        return msg;
    }

    /// <summary>
    /// Where the game crashed: Unity's crash report when its crash handler ran, else Windows' record of the crash
    /// (waited for a few seconds when the exit code is an exception code: Windows writes it while it handles the
    /// crash), else the first frame of the stack trace in Player.log.
    /// </summary>
    private static async Task<CrashInfo?> CrashInfoAsync(List<string> lines, bool crashed, ClientSession? client, int? exitCode, DateTime startUtc)
    {
        if (crashed && UnityCrashReport(lines, startUtc) is { } unity) return unity;
        if (client != null && client.Pid > 0)
        {
            // Windows writes its record while it handles the crash: at least a few seconds for an exception code, and
            // longer while its crash reporting (WerFault) is still at work, which can take half a minute on a busy PC.
            bool crashCode = exitCode is not int c || IsCrashCode(c);
            var wait = crashCode ? TimeSpan.FromSeconds(6) : TimeSpan.Zero;
            var max = crashCode ? CrashRecordMaxWait : TimeSpan.Zero;
            if (await WindowsEventLog.FindCrashAsync(client.Pid, GameInstall.ExeName, startUtc, wait, CancellationToken.None,
                    busy: ErrorReporting.Busy, maxWait: max) is { } windows)
                return windows;
        }
        return crashed ? CrashParsing.FromPlayerLogStack(lines) : null;
    }

    /// <summary>The longest the crash lookup waits while Windows is still handling a crash (WerFault running).</summary>
    private static readonly TimeSpan CrashRecordMaxWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// An exit code that ends with a crash Windows records: exception codes (0xC0000005, 0xC0000409, 0xE06D7363 for a
    /// C++ exception, 0x80000003 for a breakpoint). -1 is the game ending itself, which it does not record.
    /// </summary>
    private static bool IsCrashCode(int exitCode)
    {
        uint code = unchecked((uint)exitCode);
        return (code >= 0xC0000000 && code != 0xFFFFFFFF) || code == 0x80000003;
    }

    /// <summary>error.log of the newest crash report (created during this run) in the folder Player.log names.</summary>
    private static CrashInfo? UnityCrashReport(List<string> lines, DateTime startUtc)
    {
        try
        {
            var folder = CrashParsing.UnityCrashFolder(lines);
            if (folder == null || !Directory.Exists(folder)) return null;
            var dir = new DirectoryInfo(folder).GetDirectories()
                .Where(d => d.CreationTimeUtc >= startUtc.AddSeconds(-10))
                .OrderByDescending(d => d.CreationTimeUtc)
                .FirstOrDefault();
            string? log = dir == null ? null : Path.Combine(dir.FullName, "error.log");
            return log != null && File.Exists(log) ? CrashParsing.FromUnityErrorLog(File.ReadAllText(log)) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static RunOutcome Fatal(RunOutcome o, string reason)
    {
        o.Ok = false;
        o.Fatal = true;
        o.FailReason = reason;
        return o;
    }

    // ---- shader warm-up (spec section 9) -------------------------------------------------------------

    /// <inheritdoc/>
    public bool? WarmupReadFrames { get; private set; }

    public async Task<bool> ShaderWarmupAsync(TuneConfig cfg, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        string runDir = Path.Combine(_c.SessionDir, "runs", $"shader-warmup-{Slug(cfg.ShortName)}");
        Directory.CreateDirectory(runDir);
        string playerLog = ClientLog(runDir);
        ClientSession? client = null;
        PresentCapture? capture = null;
        WarmupReadFrames = null;
        try
        {
            EnsureNoForeignClient();
            var boot = ApplyForRun(cfg);
            File.WriteAllBytes(Path.Combine(runDir, "boot.config"), PersonalData.BootConfig(boot));
            string pipelineKey = ExtraKeys.PipelineKey(BootConfigDocument.Parse(boot));
            await _c.WaitServerIdleAsync(ct);
            _c.Server.WriteControl(_c.Scenario with { Scenario = "warmup", RunId = "warmup" });
            var tail = new StatusLogTail(_c.Server.StatusLogPath);
            // The game's frames are counted too (not measured): an API whose frames can't be read is found here, not
            // after measured runs that all fail.
            capture = new PresentCapture();
            capture.Start();
            client = ClientSession.Start(_c.Game, playerLog, _c.Server.Port, cfg.Api, null, environment: WithoutLayers(cfg, new RunOutcome()));
            _c.CurrentClient = client;
            capture.AddTargetPid(client.Pid);
            _c.Ui.Progress("shader warm-up", 0, "starting the game");
            var localClient = client;
            string? Abort() => localClient.HasExited ? "the game exited during the warm-up" : null;
            var frames = capture;
            if (!await client.WaitForWindowAsync(_c.WindowTimeout, ct, pid => frames.AddTargetPid(pid))) { _c.Ui.Warn("warm-up: game window did not appear"); return false; }
            capture.AddTargetPid(client.Pid);
            client.BringToForeground();
            if (await tail.WaitForAsync(l => l.Event == "joined", _c.JoinTimeout + TimeSpan.FromSeconds(30), ct, null, Abort) == null)
            {
                _c.Ui.Warn("warm-up: the client never joined the server");
                return false;
            }
            _c.Ui.Progress("shader warm-up", 0, "in the game");
            var end = await tail.WaitForAsync(l => l.Event == "warmup-end", TimeSpan.FromMinutes(20), ct, l =>
            {
                if (l.Event == "warmup-progress")
                {
                    var parts = l.Args.Split(' ', 2);
                    if (parts.Length > 0 && parts[0].Contains('/'))
                    {
                        var ab = parts[0].Split('/');
                        if (int.TryParse(ab[0], out var a) && int.TryParse(ab[1], out var b) && b > 0)
                            _c.Ui.Progress("shader warm-up", (double)a / b, parts.Length > 1 ? parts[1] : "");
                    }
                }
                else if (l.Event == "warn") _c.Ui.Detail("plugin: " + l.Args);
                if (!localClient.IsForeground) localClient.BringToForeground();
            }, Abort);
            if (end == null) { _c.Ui.Warn("warm-up did not finish in 20 minutes"); return false; }
            // No DXGI presents in all that time: the graphics kernel's present events, for a few seconds.
            if (capture.DxgiPresentsForTarget == 0 && capture.EnableKernelFallback())
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            WarmupReadFrames = capture.PresentsSoFar > 0;
            await client.CloseAsync();
            _c.CurrentClient = null;
            RecordWarmup(cfg, started, pipelineKey);
            _c.Ui.Ok("Shader warm-up finished.");
            return true;
        }
        catch (RunAbortedException ex)
        {
            // The game is gone: why (a crash through an overlay or capture hook is named, and its program can be closed).
            string why = ex.Message;
            if (ex.Message.Contains("exited", StringComparison.Ordinal))
            {
                var o = new RunOutcome { StartUtc = started };
                if (client != null) o.Hooks = GameModules.Union(o.Hooks, GameModules.Hooks(client.Pid));
                why = await ExitReasonAsync(cfg, playerLog, client, sceneReady: false, o);
            }
            _c.Ui.Warn("warm-up: " + why);
            return false;
        }
        finally
        {
            if (client != null)
            {
                try { await client.CloseAsync(TimeSpan.FromSeconds(20)); } catch { }
                _c.CurrentClient = null;
            }
            capture?.Stop();
            KeepLog(playerLog, runDir);
        }
    }

    private void RecordWarmup(TuneConfig cfg, DateTime startedUtc, string pipelineKey)
    {
        var rec = new ToolState.WarmupRecord
        {
            Utc = DateTime.UtcNow,
            Driver = _c.Profile.Gpu.DriverDisplay,
            GameBuild = _c.Game.BuildId,
            Api = cfg.Api.Id(),
            PipelineKey = pipelineKey,
        };
        if (_c.Profile.Gpu.Vendor == GpuVendor.Nvidia)
        {
            try
            {
                var b = GlCache.Backup(startedUtc, rec.Driver);
                rec.GlCacheFolders = b.Folders;
                rec.BackupDir = b.BackupDir;
                if (b.Folders.Count > 0) _c.Ui.Detail($"NVIDIA shader cache backed up to {b.BackupDir}");
            }
            catch (Exception ex)
            {
                _c.Ui.Detail("GLCache backup skipped: " + ex.Message);
            }
        }
        _c.Tool.Warmups.Add(rec);
        _c.Tool.Save();
    }
}
