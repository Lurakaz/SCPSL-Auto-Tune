using System;
using System.Linq;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Events.Arguments.WarheadEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Console;
using LabApi.Features.Wrappers;
using LabApi.Loader.Features.Plugins;
using UnityEngine;

namespace SLAutoTuneBench
{
    /// <summary>
    /// SCPSL Auto-Tune benchmark plugin. Completely passive unless the SLAT_DIR environment variable is set (the tool
    /// sets it only for its own benchmark server on its own port).
    /// </summary>
    public sealed class BenchPlugin : Plugin
    {
        public override string Name => "SLAutoTuneBench";
        public override string Description => "SCPSL Auto-Tune in-game benchmark scenario (passive unless SLAT_DIR is set).";
        public override string Author => "SCPSL Auto-Tune";
        public override Version Version => new Version(1, 7, 0);
        public override Version RequiredApiVersion => new Version(1, 0, 0);

        private GameObject _host;

        public override void Enable()
        {
            Settings.LoadEnv();
            if (!Settings.Active)
            {
                Logger.Info("[SLAutoTuneBench] passive (SLAT_DIR not set)");
                return;
            }
            Status.Init(Settings.Dir);
            Hooks.Register();
            Safe.Run("driver", () =>
            {
                _host = new GameObject("SLAutoTuneBench");
                UnityEngine.Object.DontDestroyOnLoad(_host);
                _host.AddComponent<BenchDriver>();
            });
            Status.Write("plugin-ok", "v1.7.0 scenario=" + Settings.Scenario + " bots=" + Settings.Bots);
            Logger.Info("[SLAutoTuneBench] active, status -> " + Settings.Dir);
        }

        public override void Disable()
        {
            if (!Settings.Active) return;
            Hooks.Unregister();
            if (_host != null) Safe.Run("driver", () => UnityEngine.Object.Destroy(_host));
            _host = null;
        }
    }

    internal static class Hooks
    {
        // Each subscription is its own small method: if a game update removes one event, the others still work.
        public static void Register()
        {
            Safe.Run("event WaitingForPlayers", () => ServerEvents.WaitingForPlayers += OnWaitingForPlayers);
            Safe.Run("event RoundEnding", () => ServerEvents.RoundEnding += OnRoundEnding);
            Safe.Run("event RoundEndingConditionsCheck", () => ServerEvents.RoundEndingConditionsCheck += OnRoundEndingConditionsCheck);
            Safe.Run("event WaveRespawning", () => ServerEvents.WaveRespawning += OnWaveRespawning);
            Safe.Run("event LczDecontaminationStarting", () => ServerEvents.LczDecontaminationStarting += OnDecontamination);
            Safe.Run("event Detonating", () => WarheadEvents.Detonating += OnDetonating);
            Safe.Run("event Joined", () => PlayerEvents.Joined += OnJoined);
            Safe.Run("event Left", () => PlayerEvents.Left += OnLeft);
            Safe.Run("event Dying", () => PlayerEvents.Dying += OnDying);
            Safe.Run("event DamagingWindow", () => PlayerEvents.DamagingWindow += OnDamagingWindow);
            Safe.Run("event DoorDamaging", () => ServerEvents.DoorDamaging += OnDoorDamaging);
        }

        public static void Unregister()
        {
            Safe.Run("event WaitingForPlayers", () => ServerEvents.WaitingForPlayers -= OnWaitingForPlayers);
            Safe.Run("event RoundEnding", () => ServerEvents.RoundEnding -= OnRoundEnding);
            Safe.Run("event RoundEndingConditionsCheck", () => ServerEvents.RoundEndingConditionsCheck -= OnRoundEndingConditionsCheck);
            Safe.Run("event WaveRespawning", () => ServerEvents.WaveRespawning -= OnWaveRespawning);
            Safe.Run("event LczDecontaminationStarting", () => ServerEvents.LczDecontaminationStarting -= OnDecontamination);
            Safe.Run("event Detonating", () => WarheadEvents.Detonating -= OnDetonating);
            Safe.Run("event Joined", () => PlayerEvents.Joined -= OnJoined);
            Safe.Run("event Left", () => PlayerEvents.Left -= OnLeft);
            Safe.Run("event Dying", () => PlayerEvents.Dying -= OnDying);
            Safe.Run("event DamagingWindow", () => PlayerEvents.DamagingWindow -= OnDamagingWindow);
            Safe.Run("event DoorDamaging", () => ServerEvents.DoorDamaging -= OnDoorDamaging);
        }

        private static bool Active => BenchDriver.Instance != null && BenchDriver.Instance.ScenarioActive;

        private static void OnWaitingForPlayers()
        {
            Safe.Run("waiting", () =>
            {
                BenchDriver.Instance?.ResetForNewRound();
                Status.Write("waiting");
            });
        }

        private static void OnJoined(PlayerJoinedEventArgs ev)
        {
            Safe.Run("joined", () =>
            {
                var p = ev.Player;
                if (!GameOps.IsRealPlayer(p)) return;
                // No name: the tool keeps personal details out of its files (it only needs to know someone joined).
                Status.Write("joined");
                BenchDriver.Instance?.OnPlayerJoined(p);
            });
        }

        private static void OnLeft(PlayerLeftEventArgs ev)
        {
            Safe.Run("left", () =>
            {
                var p = ev.Player;
                if (p == null || p.IsDummy || p.IsHost) return;
                var d = BenchDriver.Instance;
                if (d == null || d.BenchPlayer != p) return;
                Status.Write("left");
                // An empty server goes idle and stalls timers: restart the round right away (next frame).
                d.OnPlayerLeft();
            });
        }

        private static void OnRoundEnding(RoundEndingEventArgs ev) { if (Active) ev.IsAllowed = false; }

        private static void OnRoundEndingConditionsCheck(RoundEndingConditionsCheckEventArgs ev) { if (Active) ev.CanEnd = false; }

        private static void OnWaveRespawning(WaveRespawningEventArgs ev) { if (Active) ev.IsAllowed = false; }

        private static void OnDecontamination(LczDecontaminationStartingEventArgs ev) { if (Active) ev.IsAllowed = false; }

        // Safety net: the alarm is stopped long before detonation, but a detonation would end the round and ruin the run.
        private static void OnDetonating(WarheadDetonatingEventArgs ev) { if (Active) ev.IsAllowed = false; }

        private static void OnDying(PlayerDyingEventArgs ev)
        {
            var d = BenchDriver.Instance;
            if (d != null && d.ScenarioActive && ev.Player != null && ev.Player == d.BenchPlayer) ev.IsAllowed = false;
        }

        // The map must not change during a run (see MapGuard): no window breaks (the glass in front of SCP-079's
        // recontainment button would start the overcharge), no door is blown off.
        private static void OnDamagingWindow(PlayerDamagingWindowEventArgs ev)
        {
            if (!Active || MapGuard.Arming) return;
            ev.IsAllowed = false;
            MapGuard.WindowHitsBlocked++;
        }

        private static void OnDoorDamaging(DoorDamagingEventArgs ev)
        {
            if (!Active) return;
            ev.IsAllowed = false;
            MapGuard.DoorHitsBlocked++;
        }
    }

    /// <summary>Per-frame driver (Unity Update on the server's main thread).</summary>
    internal sealed class BenchDriver : MonoBehaviour
    {
        public static BenchDriver Instance;

        private enum State { Idle, WaitReady, StartRound, Running }

        private State _state = State.Idle;
        private double _stateSince;
        private bool _restartRequested;
        private Scenario _scenario;

        public Player BenchPlayer { get; private set; }
        public bool ScenarioActive => _state == State.Running || _state == State.StartRound;

        private void Awake() { Instance = this; }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }

        public void ResetForNewRound()
        {
            StopScenario();
            BenchPlayer = null;
            _state = State.Idle;
            _elevatorsAt = Clock.Now + ElevatorDelay;
        }

        /// <summary>
        /// The game starts every elevator on a random floor, and the scene needs them all on the first one: sent there while
        /// the server waits for the game (which takes half a minute to join), the ride costs no run any time.
        /// </summary>
        private void SendElevatorsEarly()
        {
            if (_elevatorsAt < 0 || Clock.Now < _elevatorsAt) return;
            _elevatorsAt = -1;
            if (_state == State.Idle || _state == State.WaitReady) GameOps.ElevatorsToFirstFloor();
        }

        /// <summary>After the round is waiting for players: the map's elevators are in place by then.</summary>
        private const double ElevatorDelay = 2;
        private double _elevatorsAt = -1;

        public void OnPlayerJoined(Player p)
        {
            Settings.LoadControl();
            Status.ResetWarnings();
            StopScenario();
            BenchPlayer = p;
            _state = State.WaitReady;
            _stateSince = Clock.Now;
        }

        public void OnPlayerLeft()
        {
            StopScenario();
            BenchPlayer = null;
            _state = State.Idle;
            _restartRequested = true;
        }

        private void StopScenario()
        {
            if (_scenario != null)
            {
                var s = _scenario;
                _scenario = null;
                Safe.Run("cleanup", s.Cleanup);
            }
        }

        private void Update()
        {
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                Status.Warn("tick", e);
            }
        }

        private void Tick()
        {
            if (_restartRequested)
            {
                _restartRequested = false;
                Status.Write("restart");
                Safe.Run("restart", GameOps.RestartRound);
                return;
            }
            SendElevatorsEarly();
            switch (_state)
            {
                case State.WaitReady:
                    TickWaitReady();
                    break;
                case State.StartRound:
                    TickStartRound();
                    break;
                case State.Running:
                    TickRunning();
                    break;
            }
        }

        private void TickWaitReady()
        {
            var p = BenchPlayer;
            if (p == null || p.IsDestroyed) { _state = State.Idle; return; }
            if (!p.IsReady && Clock.Now - _stateSince < 30) return;
            Safe.Run("round lock", () =>
            {
                Round.IsLocked = true;
                Round.IsLobbyLocked = false;
            });
            if (!Safe.Get("round state", () => Round.IsRoundStarted, false))
                Safe.Run("round start", Round.Start);
            _state = State.StartRound;
            _stateSince = Clock.Now;
        }

        private void TickStartRound()
        {
            bool started = Safe.Get("round state", () => Round.IsRoundStarted, true);
            if (!started && Clock.Now - _stateSince < 20) return;
            if (!started) Status.Write("warn", "round did not report started; continuing");
            var p = BenchPlayer;
            if (p == null || p.IsDestroyed) { _state = State.Idle; return; }
            Safe.Run("map guard", MapGuard.Arm);
            _scenario = Settings.Scenario == "warmup" ? (Scenario)new WarmupScenario() : new IntenseScenario();
            _scenario.Start(p);
            _state = State.Running;
        }

        private void TickRunning()
        {
            var p = BenchPlayer;
            if (p == null || p.IsDestroyed || _scenario == null) { _state = State.Idle; return; }
            _scenario.Update(Clock.Now);
        }
    }

    /// <summary>Base for scenarios: setup runs over several frames, then the timeline starts at "ready".</summary>
    internal abstract class Scenario
    {
        protected Player P;
        protected Random Rng;
        protected double ReadyAt = -1;

        public void Start(Player p)
        {
            P = p;
            Rng = new Random(Settings.Seed);
            Status.ScenarioTime = 0;
            Begin();
        }

        public void Update(double now)
        {
            if (ReadyAt < 0)
            {
                if (SetupStep(now))
                {
                    ReadyAt = now;
                    Rng = new Random(Settings.Seed); // identical sequence every run from "ready" on
                    OnReady();
                    Status.ScenarioTime = 0;
                    Status.Write("ready", Describe());
                }
                return;
            }
            double t = now - ReadyAt;
            Status.ScenarioTime = t;
            Tick(t);
        }

        protected abstract void Begin();

        /// <summary>Returns true when setup is complete.</summary>
        protected abstract bool SetupStep(double now);

        protected abstract void Tick(double t);

        protected virtual string Describe() => "";

        /// <summary>Called once at "ready", before the timeline starts (restart the scenario's random streams here).</summary>
        protected virtual void OnReady() { }

        public virtual void Cleanup() { }
    }
}
