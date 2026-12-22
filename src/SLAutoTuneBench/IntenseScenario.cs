using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LabApi.Features.Wrappers;
using MapGeneration;
using UnityEngine;

namespace SLAutoTuneBench
{
    /// <summary>
    /// "intense" benchmark scenario (spec 5.2). Everything is driven by real time and fixed rules, identical every run.
    /// Timeline from "ready": warm-up (20 s: the HCZ station, then the surface one, so first-visit costs stay out of
    /// the measurement), then measurement (40 s: 20 s at the HCZ station, 20 s at the surface one; --measure makes it
    /// longer, and the stations keep taking turns).
    /// <para>
    /// Stations (<see cref="StationDef"/>): the ground floor of the MicroHID room in HCZ and the helipad yard on the
    /// surface, both fixed points of the map. Before the first run second, <see cref="StationScan"/> checks the floor
    /// around each station and picks every spot the scene uses from floor that is flat, open and level with the
    /// camera: no grenade, dummy, item or body is ever over a pit, inside a wall or on a ledge.
    /// </para>
    /// <para>
    /// The player (NtfSergeant, god mode) stands at the station and turns 360 degrees every 15 s with an 8 degree pitch
    /// sway. 20 dummies: 8 patrol sideways in view, 6 walk in towards the camera and die (two death points per lane,
    /// alternating, so no body lands on another), 6 hold the other station. A frag goes off every 5 s and right after
    /// it the period's 7 items drop and 3 walkers die; every item is frozen in place 3 s after the frag and every body
    /// 4 s after it, so the next frag can never move an item or a body (the game skips frozen ones). Doors, flashbangs,
    /// lights, CASSIE (without the game's random glitches), teslas, elevators and the warhead alarm add load. The map's
    /// own random loot is removed and kept out; dropped items are capped at 40 and bodies at 16.
    /// </para>
    /// <para>
    /// What the game would roll per round is fixed before "ready": every door is closed (the game can open doors at
    /// random when it builds the map), every elevator is sent to its first floor and awaited there (the game starts each
    /// one on a random floor; <see cref="BenchDriver"/> sends them while the server waits, so that nobody waits for a
    /// ride here), the respawn timers are stopped (no helicopter or van arrives during a run of any length)
    /// and, in Christmas builds, SCP-2536 has no spot left to appear on.
    /// </para>
    /// </summary>
    internal sealed class IntenseScenario : Scenario
    {
        private static readonly string[] Roles = { "NtfPrivate", "ChaosRifleman", "ClassD", "Scientist", "FacilityGuard", "ChaosMarauder" };
        private static readonly string[] Guns = { "GunE11SR", "GunAK", "GunCrossvec", "GunFSP9", "GunCOM18", "GunLogicer" };
        // Dropped items: everyday loot in a fixed order. Only shapes that lie still where they land (round ones such as
        // the coin, the flashlight and the bottles could roll), no throwables (an explosion would set them off), no
        // SCP-244 (its fog grows) and no event, custom or debug items.
        private static readonly string[] DropItems =
        {
            "KeycardJanitor", "KeycardScientist", "KeycardResearchCoordinator", "KeycardZoneManager", "KeycardGuard",
            "KeycardMTFPrivate", "KeycardContainmentEngineer", "KeycardMTFOperative", "KeycardMTFCaptain",
            "KeycardFacilityManager", "KeycardChaosInsurgency", "KeycardO5",
            "Radio", "Medkit",
            "ArmorLight", "ArmorCombat", "ArmorHeavy",
            "GunCOM15", "GunCOM18", "GunCom45", "GunFSP9", "GunCrossvec", "GunE11SR", "GunAK", "GunShotgun",
            "GunRevolver", "GunLogicer", "GunFRMG0", "GunA7",
            "Ammo9x19", "Ammo556x45", "Ammo762x39", "Ammo12gauge", "Ammo44cal",
            "SCP268", "SCP1576", "SCP1344",
            "MicroHID", "ParticleDisruptor",
        };

        private const double StationPeriod = 20;
        private const double SpinPeriod = 15;
        private const double PitchDeg = 8;

        // Explosion periods: a frag at the start of each, then the period's items and deaths, then the freezes.
        public const double FragPeriod = 5, FragAt0 = 2.5;
        private const int ItemsPerPeriod = 7;
        private const double ItemAt0 = 0.10, ItemGap = 0.10, ItemFreezeAt = 3.0, BodyFreezeAt = 4.0;
        private const float ItemDrop = 0.30f, GrenadeHeight = 0.30f;
        private const int MaxPickups = 40, MaxBodies = 16;

        // Walkers: 10 s cycle = 3.5 s dead, 6 s walk, 0.5 s standing, death 0.3-0.7 s after a frag.
        private const double WalkCycle = 10, WalkSec = 6, StandSec = 0.5, DeathAt0 = 0.30, DeathGap = 0.20;
        private const double PatrolSpeed = 2.0;

        private enum Group { Patrol, Walk, Hold }

        private sealed class Bot
        {
            public Player P;
            public Group Group;
            public int Index;      // index inside its group
            public int GroupSize;
            public string Role;
            public string Gun;
            public bool RoleSet;
            public double GunAt = -1;
            public bool Dead;
            public long DeathsDone;
        }

        private sealed class Drop
        {
            public Pickup Pickup;
            public int Station, Spot;
            public bool Frozen;
        }

        private sealed class Body
        {
            public Ragdoll Ragdoll;
            public long Key = -1;
            public bool Frozen;
        }

        private readonly List<Bot> _bots = new List<Bot>();
        private StationDef _hczDef;
        private StationLayout _hczL, _surfL;
        private string _sceneProblem;
        private string _fingerprint = "none";
        private string _hczName = "";
        private float _stand = 1.1f;
        private string _standNote = "default";
        private int _station = -1;
        private int _setupPhase;
        private double _setupAt;
        private int _toSpawn;
        private int _spawnFailures;
        private int _structuresRemoved, _lootAtStart, _doorsClosed, _wavesPaused = -1;
        private int _elevatorsSettled = -1, _elevatorsTotal = -1, _treeSpotsRemoved = -1;
        private string _holiday = "unknown";
        private double _elevatorsSentAt;
        private const double ElevatorSettleMax = 25;
        private readonly List<Door> _lockedDoors = new List<Door>();
        // Per station (0 surface, 1 HCZ): each walker's lane and its turn on a shared lane.
        private readonly int[][] _laneOf = new int[2][], _shareOf = new int[2][];

        private bool _measureStarted, _measureEnded, _warheadStarted, _warheadStopped;
        private readonly List<Drop> _drops = new List<Drop>();
        private readonly Dictionary<long, Drop> _dropAt = new Dictionary<long, Drop>();
        private readonly HashSet<Pickup> _ours = new HashSet<Pickup>();
        private readonly int[] _dropsAtStation = new int[2];
        private readonly List<Body> _bodies = new List<Body>();
        private readonly Dictionary<long, Body> _bodyAt = new Dictionary<long, Body>();
        private readonly HashSet<Ragdoll> _knownRagdolls = new HashSet<Ragdoll>();
        private long _period = -1;
        private int _itemsThisPeriod;
        private bool _itemsFrozenThisPeriod, _bodiesFrozenThisPeriod;
        private int _itemsDropped, _itemsFrozen, _bodiesFrozen, _lateFreezes;
        private List<Door> _allDoors = new List<Door>();
        private List<Door> _nearDoors = new List<Door>();
        private int _sweep;
        private List<ItemType> _pickupPool = new List<ItemType>();

        private readonly Every _look = new Every(1.0 / 30, 0);
        private readonly Every _move = new Every(0.05, 0);
        private readonly Every _repin = new Every(0.25, 0);
        private readonly Every _holdPin = new Every(1.0, 0.5);
        private readonly Every _doors = new Every(0.4, 0.2);
        private readonly Every _flash = new Every(17, 8.5);
        private readonly Every _lights = new Every(9, 3);
        private readonly Every _flicker = new Every(9, 7.5);
        private readonly Every _cassie = new Every(14, 5);
        private readonly Every _tesla = new Every(2.5, 1.25);
        private readonly Every _elevators = new Every(11, 6);
        private readonly Every _guard = new Every(1.0, 0.5);

        // Broken windows + doors at "ready" (-1 = unknown): any more at the end means the map changed during the run.
        private int _brokenAtReady = -1;

        // One random stream per event type, all restarted at "ready": a late server tick that makes two events fall
        // into the same frame cannot shift one event's random values onto another.
        private Random _rngDoors, _rngFrag, _rngFlash, _rngItems;

        private StationLayout Layout => _station == 1 ? _hczL : _surfL;
        private StationLayout OtherLayout => _station == 1 ? _surfL : _hczL;
        private Vector3 Stand(Vector3 floor) => new Vector3(floor.x, floor.y + _stand, floor.z);
        private Vector3 Anchor => Stand(Layout.Floor);

        protected override void Begin()
        {
            Safe.Run("respawn timers", () => _wavesPaused = GameOps.PauseRespawnTimers());
            Safe.Run("player role", () => GameOps.SetRole(P, "NtfSergeant"));
            Safe.Run("god mode", () => P.IsGodModeEnabled = true);
            _setupPhase = 1;
            _setupAt = Clock.Now;
            _toSpawn = Settings.Bots;
        }

        protected override string Describe() => $"bots={_bots.Count} failed={_spawnFailures} hcz={_hczName} scene={(_sceneProblem == null ? _fingerprint : "error")}";

        protected override void OnReady()
        {
            _rngDoors = new Random(unchecked(Settings.Seed * 31 + 1));
            _rngFrag = new Random(unchecked(Settings.Seed * 31 + 2));
            _rngFlash = new Random(unchecked(Settings.Seed * 31 + 3));
            _rngItems = new Random(unchecked(Settings.Seed * 31 + 4));
            MapGuard.ClearLoot(IsOurs);
            _brokenAtReady = Broken();
            Status.Write("guard", $"{MapGuard.Describe()} loot-removed={MapGuard.LootRemoved} structures-removed={_structuresRemoved} doors-locked={_lockedDoors.Count}"
                + $" doors-closed={_doorsClosed} elevators={_elevatorsSettled}/{_elevatorsTotal} waves-paused={_wavesPaused} scp2536-spots-removed={_treeSpotsRemoved}");
        }

        private bool IsOurs(Pickup p) => _ours.Contains(p);

        /// <summary>Broken windows + breakable doors on the map now, or -1 if either count is unknown.</summary>
        private static int Broken()
        {
            int w = MapGuard.BrokenWindows(), d = MapGuard.BrokenDoors();
            return w < 0 || d < 0 ? -1 : w + d;
        }

        /// <summary>Dummies that still exist (walkers that are dead for a moment count: they respawn).</summary>
        private int PresentBots() => _bots.Count(b => b.P != null && !Safe.Get("bot present", () => b.P.IsDestroyed, false));

        /// <summary>
        /// 1 = HCZ, 0 = surface. Warm-up: HCZ for the first half, then the surface. Measurement: 20 s each, HCZ first.
        /// </summary>
        private static int StationAt(double t)
        {
            double warm = Settings.WarmupSec;
            if (t < warm) return t < warm / 2 ? 1 : 0;
            return (int)Math.Floor((t - warm) / StationPeriod) % 2 == 0 ? 1 : 0;
        }

        // ---- setup ------------------------------------------------------------------------------------------------

        protected override bool SetupStep(double now)
        {
            switch (_setupPhase)
            {
                case 1:
                    if (now - _setupAt < 1.5) return false;
                    Safe.Run("god mode", () => P.IsGodModeEnabled = true);
                    Safe.Run("doors", () => _allDoors = GameOps.NonElevatorDoors());
                    Safe.Run("pickup pool", () =>
                    {
                        var pool = new List<ItemType>();
                        foreach (var name in DropItems)
                        {
                            ItemType it;
                            if (E.TryOf(name, out it) && !pool.Contains(it)) pool.Add(it);
                        }
                        _pickupPool = pool;
                    });
                    PrepareMap();
                    CloseDoors();
                    // Again, for one that was not there yet when the driver sent them (one already there does nothing).
                    GameOps.ElevatorsToFirstFloor();
                    _elevatorsSentAt = now;
                    Safe.Run("scp-2536 spots", () => _treeSpotsRemoved = GameOps.RemoveScp2536Spots());
                    _holiday = Safe.Get("holiday", GameOps.ActiveHoliday, "unknown");
                    _setupPhase = 2;
                    _setupAt = now;
                    return false;
                case 2:
                    // A frame later: the removed loot and structures are gone from the physics scene by now.
                    if (now - _setupAt < 0.25) return false;
                    BuildScene();
                    // Dropped onto the HCZ station from a little above any standing height; measured once it stands.
                    if (_hczL.Problem == null) Safe.Run("player to station", () => P.Position = new Vector3(_hczL.Floor.x, _hczL.Floor.y + 1.3f, _hczL.Floor.z));
                    _setupPhase = 3;
                    _setupAt = now;
                    return false;
                case 3:
                    for (int k = 0; k < 4 && _bots.Count + _spawnFailures < _toSpawn; k++) SpawnBot(_bots.Count + _spawnFailures);
                    if (_bots.Count + _spawnFailures >= _toSpawn)
                    {
                        AssignGroups();
                        int walkers = _bots.Count(b => b.Group == Group.Walk);
                        AssignLanes(1, _hczL, walkers);
                        AssignLanes(0, _surfL, walkers);
                        _setupPhase = 4;
                        _setupAt = now;
                    }
                    return false;
                case 4:
                    foreach (var b in _bots)
                    {
                        if (!b.RoleSet)
                        {
                            var bot = b;
                            Safe.Run("bot role", () => GameOps.SetRole(bot.P, bot.Role));
                            Safe.Run("bot god mode", () => bot.P.IsGodModeEnabled = true);
                            b.RoleSet = true;
                        }
                    }
                    if (now - _setupAt < 1.5) return false;
                    // Every elevator on its first floor and stopped before the timeline moves them (at most 25 s after
                    // they were sent there, counted from phase 1: a ride takes a few seconds).
                    if (!ElevatorsSettled() && now - _elevatorsSentAt < ElevatorSettleMax) return false;
                    if (_elevatorsSettled < _elevatorsTotal)
                        Status.Write("warn", $"{_elevatorsTotal - _elevatorsSettled} of {_elevatorsTotal} elevators were not stopped on their first floor after {ElevatorSettleMax:0} s");
                    MeasureStand();
                    foreach (var b in _bots)
                    {
                        var bot = b;
                        Safe.Run("bot gun", () => GameOps.Give(bot.P, bot.Gun, true));
                        b.GunAt = -1;
                    }
                    if (_spawnFailures > 0) Status.Write("warn", $"{_spawnFailures} of {_toSpawn} dummies could not be spawned");
                    return true;
            }
            return true;
        }

        /// <summary>
        /// Before the scan: the map's random parts near the stations go (loot everywhere, the structures the map may or
        /// may not place at the HCZ station) and the HCZ station room's doors to the corridors are closed and locked.
        /// </summary>
        private void PrepareMap()
        {
            var hczRoom = Safe.Get("hcz room", () => GameOps.FindRoom(Settings.HczRoom), null);
            _hczDef = Settings.HczRoom == StationDef.MicroHid.RoomName ? StationDef.MicroHid : StationDef.Generic(Settings.HczRoom);
            if (hczRoom != null)
            {
                var room = hczRoom;
                var def = _hczDef;
                Safe.Run("station structures", () =>
                {
                    var spots = new List<Vector3>();
                    for (int i = 0; i + 1 < def.StructureSpots.Length; i += 2)
                        spots.Add(room.Transform.TransformPoint(new Vector3(def.StructureSpots[i], def.Y, def.StructureSpots[i + 1])));
                    foreach (var s in Structure.List.ToList())
                    {
                        if (s == null || s.IsDestroyed) continue;
                        var p = s.Position;
                        if (spots.Any(q => Math.Abs(p.y - q.y) < 2f && (p.x - q.x) * (p.x - q.x) + (p.z - q.z) * (p.z - q.z) < 1.5f * 1.5f))
                        {
                            s.Destroy();
                            _structuresRemoved++;
                        }
                    }
                });
                if (def.LockOuterDoors)
                    Safe.Run("station doors", () =>
                    {
                        var connectors = new List<Vector3>();
                        for (int i = 0; i + 1 < def.ConnectorSpots.Length; i += 2)
                            connectors.Add(room.Transform.TransformPoint(new Vector3(def.ConnectorSpots[i], def.Y, def.ConnectorSpots[i + 1])));
                        foreach (var d in Door.List.ToList())
                        {
                            if (d == null || d.IsDestroyed) continue;
                            var rooms = d.Rooms;
                            var p = d.Position;
                            bool outer = rooms != null && rooms.Length >= 2 && rooms.Contains(room);
                            bool atConnector = connectors.Any(q => Math.Abs(p.y - q.y) < 1.5f && (p.x - q.x) * (p.x - q.x) + (p.z - q.z) * (p.z - q.z) < 1.5f * 1.5f);
                            if (!outer && !atConnector) continue;
                            d.IsOpened = false;
                            d.IsLocked = true;
                            _lockedDoors.Add(d);
                        }
                        _allDoors = _allDoors.Where(x => !_lockedDoors.Contains(x)).ToList();
                    });
            }
            MapGuard.ClearLoot(IsOurs);
            _lootAtStart = MapGuard.LootRemoved;
        }

        /// <summary>
        /// Every door the scenario toggles starts closed: the game can open doors at random when it builds the map
        /// (a door with a random initial state), and a toggled door's state during the run depends on its state at the
        /// start.
        /// </summary>
        private void CloseDoors()
        {
            foreach (var d in _allDoors)
            {
                var door = d;
                Safe.Run("door close", () =>
                {
                    if (door == null || door.IsDestroyed || !door.IsOpened) return;
                    door.IsOpened = false;
                    _doorsClosed++;
                });
            }
        }

        /// <summary>True when every elevator is stopped on its first floor (counts in the guard line).</summary>
        private bool ElevatorsSettled()
        {
            var list = Safe.Get("elevator list", () => Elevator.List.ToList(), new List<Elevator>());
            _elevatorsTotal = list.Count;
            _elevatorsSettled = list.Count(e => Safe.Get("elevator state", () => e.IsReady && e.CurrentDestinationLevel == 0, false));
            return _elevatorsSettled == _elevatorsTotal;
        }

        private void BuildScene()
        {
            Safe.Run("layer masks", StationScan.InitMasks);
            var doors = Safe.Get("door list", () => Door.List.ToList(), new List<Door>());
            var hczRoom = Safe.Get("hcz room", () => GameOps.FindRoom(Settings.HczRoom), null);
            var outside = Safe.Get("surface room", () => GameOps.FindRoom(StationDef.Surface.RoomName), null);
            _hczName = hczRoom != null ? E.Name(hczRoom.Name) : Settings.HczRoom;
            _hczL = hczRoom == null ? Failed(_hczDef, null, $"room {Settings.HczRoom} not found")
                : Safe.Get("hcz scan", () => StationScan.Build(_hczDef, hczRoom, doors), null) ?? Failed(_hczDef, hczRoom, "the floor scan failed (see warn lines)");
            _surfL = outside == null ? Failed(StationDef.Surface, null, "the surface room was not found")
                : Safe.Get("surface scan", () => StationScan.Build(StationDef.Surface, outside, doors), null) ?? Failed(StationDef.Surface, outside, "the floor scan failed (see warn lines)");
            _sceneProblem = _hczL.Problem ?? _surfL.Problem;
            _fingerprint = StationScan.Fingerprint(_hczL, _surfL);
            foreach (var l in new[] { _hczL, _surfL })
            {
                Status.Write("scene-spots", $"{l.Label} {l.Canonical}");
                if (l.Shift > 0) Status.Write("warn", string.Format(CultureInfo.InvariantCulture, "{0} station moved {1:0.00} m to the nearest open floor", l.Label, l.Shift));
            }
            Status.Write("scene", $"v=4 hcz={_hczName} holiday={_holiday} {_hczL.Counts()} {_surfL.Counts()} fp={_fingerprint}");
            if (_sceneProblem != null) Status.Write("scene-error", _sceneProblem);
        }

        /// <summary>
        /// An empty layout at the station's nominal point (or where the player is, without the room): the run goes on so
        /// the tool gets its lines, but it is not counted ("scene=error").
        /// </summary>
        private StationLayout Failed(StationDef def, Room room, string why)
        {
            var l = new StationLayout { Label = def.Label, RoomName = def.RoomName, Room = room, Problem = why };
            l.Floor = room != null
                ? Safe.Get("station point", () => room.Transform.TransformPoint(new Vector3(def.X, def.Y, def.Z)), Vector3.zero)
                : Safe.Get("player position", () => P.Position, Vector3.zero);
            if (room == null) l.Floor = new Vector3(l.Floor.x, l.Floor.y - _stand, l.Floor.z);
            return l;
        }

        /// <summary>
        /// Height of a standing player above the floor, read from the benchmark player standing at the HCZ station.
        /// Dummies are placed at this height, so they stand on the floor instead of dropping onto it.
        /// </summary>
        private void MeasureStand()
        {
            if (_hczL == null || _hczL.Problem != null) return;
            float y = Safe.Get("stand height", () => P.Position.y - _hczL.Floor.y, float.NaN);
            if (!float.IsNaN(y) && y >= 0.5f && y <= 1.4f)
            {
                _stand = (float)Math.Round(y, 2);
                _standNote = "measured";
            }
            Status.Write("stand", string.Format(CultureInfo.InvariantCulture, "height={0:0.00} source={1}", _stand, _standNote));
        }

        private void SpawnBot(int i)
        {
            var p = Safe.Get("spawn dummy", () => GameOps.SpawnDummy("SLAT-" + (i + 1)), null);
            if (p == null) { _spawnFailures++; return; }
            _bots.Add(new Bot { P = p, Role = Roles[i % Roles.Length], Gun = Guns[i % Guns.Length] });
        }

        /// <summary>For 20 bots: 8 patrol, 6 walk in, 6 hold the other station (scaled for other counts).</summary>
        private void AssignGroups()
        {
            int n = _bots.Count;
            int patrol = (int)Math.Round(n * 0.4);
            int walk = (int)Math.Round(n * 0.3);
            for (int i = 0; i < n; i++)
            {
                var b = _bots[i];
                b.Group = i < patrol ? Group.Patrol : i < patrol + walk ? Group.Walk : Group.Hold;
            }
            foreach (var g in new[] { Group.Patrol, Group.Walk, Group.Hold })
            {
                var members = _bots.Where(b => b.Group == g).ToList();
                for (int k = 0; k < members.Count; k++)
                {
                    members[k].Index = k;
                    members[k].GroupSize = members.Count;
                }
            }
        }

        /// <summary>
        /// One lane per walker while there are enough. A walker without its own lane shares a lane that has a far point
        /// with a walker of the other half (it dies 5 s apart from it) and takes the other point.
        /// </summary>
        private void AssignLanes(int station, StationLayout l, int walkers)
        {
            var lane = new int[walkers];
            var share = new int[walkers];
            int n = l.Lanes.Count;
            var users = new List<int>[Math.Max(1, n)];
            for (int i = 0; i < users.Length; i++) users[i] = new List<int>();
            for (int w = 0; w < walkers && n > 0; w++)
            {
                int pick = w < n ? w : -1;
                for (int j = 0; j < n && pick < 0; j++)
                    if (l.Lanes[j].HasFar && users[j].Count == 1 && users[j][0] % 2 != w % 2) pick = j;
                for (int j = 0; j < n && pick < 0; j++)
                    if (l.Lanes[j].HasFar && users[j].Count == 1) pick = j;
                if (pick < 0) pick = w % n;
                share[w] = users[pick].Count;
                users[pick].Add(w);
                lane[w] = pick;
            }
            _laneOf[station] = lane;
            _shareOf[station] = share;
        }

        // ---- timeline -----------------------------------------------------------------------------------------

        protected override void Tick(double t)
        {
            TimelineEvents(t);

            int station = StationAt(t);
            if (station != _station) SwitchStation(station);

            if (_look.Due(t)) Safe.Run("view", () =>
            {
                float yaw = (float)((t / SpinPeriod * 360.0) % 360.0);
                float pitch = (float)(PitchDeg * Math.Sin(2 * Math.PI * t / SpinPeriod));
                P.LookRotation = new Vector2(pitch, yaw);
            });
            if (_repin.Due(t)) Safe.Run("re-pin", () =>
            {
                var a = Anchor;
                if (GameOps.Dist(P.Position, a) > 0.6f) P.Position = a;
            });
            Periods(t);
            if (_move.Due(t)) MoveBots(t);
            if (_holdPin.Due(t)) PinHolders();
            if (_doors.Due(t)) Doors();
            // Not in the measurement's last 2 seconds: its glare would be measured for a moment only.
            if (_flash.Due(t) && !MeasurementEndsWithin(t, 2)) Flash();
            if (_lights.Due(t)) ZoneBlackout();
            if (_flicker.Due(t)) RoomFlicker();
            // Glitch scale 0: with any other value the game adds random glitches and stutters to every announcement.
            if (_cassie.Due(t)) Safe.Run("cassie", () => Announcer.Message("pitch_1 attention all personnel", "", true, 0f, 0f));
            if (_tesla.Due(t)) Safe.Run("tesla", () => { foreach (var x in Tesla.List.ToList()) x.Trigger(); });
            if (_elevators.Due(t)) Safe.Run("elevators", () => { foreach (var e in Elevator.List.ToList()) if (e.IsReady) e.SendToNextFloor(); });
            if (_guard.Due(t)) MapGuard.ClearLoot(IsOurs);
        }

        private static bool MeasurementEndsWithin(double t, double seconds)
        {
            double end = Settings.WarmupSec + Settings.MeasureSec;
            return t < end && t >= end - seconds;
        }

        private void TimelineEvents(double t)
        {
            double warm = Settings.WarmupSec;
            double measure = Settings.MeasureSec;
            if (!_measureStarted && t >= warm)
            {
                _measureStarted = true;
                if (!_warheadStarted)
                {
                    _warheadStarted = true;
                    Safe.Run("warhead start", () => Warhead.Start(false, true, null));
                }
                Status.Write("measure-start", $"run={Settings.RunId} bots={PresentBots()}");
            }
            // The alarm must stop before detonation: at warm-up + min(measure, 60) s, never restarted.
            if (_warheadStarted && !_warheadStopped && t >= warm + Math.Min(measure, 60))
            {
                _warheadStopped = true;
                Safe.Run("warhead stop", () => Warhead.Stop(null));
            }
            if (_measureStarted && !_measureEnded && t >= warm + measure)
            {
                _measureEnded = true;
                int now = Broken();
                int broken = _brokenAtReady < 0 || now < 0 ? -1 : Math.Max(0, now - _brokenAtReady);
                Status.Write("guard", $"blocked-windows={MapGuard.WindowHitsBlocked} blocked-doors={MapGuard.DoorHitsBlocked} loot-removed={MapGuard.LootRemoved - _lootAtStart}"
                    + $" broken-windows={MapGuard.BrokenWindows()} broken-doors={MapGuard.BrokenDoors()}");
                Status.Write("physics", $"items-dropped={_itemsDropped} items-frozen={_itemsFrozen} bodies-frozen={_bodiesFrozen} late-freezes={_lateFreezes}");
                Status.Write("measure-end", $"run={Settings.RunId} bots={PresentBots()}" + (broken >= 0 ? $" broken={broken}" : ""));
            }
        }

        private void SwitchStation(int station)
        {
            _station = station;
            var anchor = Anchor;
            Safe.Run("station teleport", () => P.Position = anchor);
            Status.Write("station", station == 0 ? "surface" : _hczName);
            Safe.Run("near doors", () => _nearDoors = _allDoors.Where(d => !d.IsDestroyed && GameOps.Dist(d.Position, anchor) <= 45f).ToList());
            PinHolders(force: true);
        }

        /// <summary>Index of the explosion period that contains t (-1 before the first frag).</summary>
        public static long PeriodAt(double t) => t < FragAt0 ? -1 : (long)Math.Floor((t - FragAt0) / FragPeriod);

        /// <summary>
        /// Explosion periods: frag at the start, then the items one by one, then the item freeze and the body freeze.
        /// Anything still unfrozen when a new period starts (only after a server stall) is frozen before its frag.
        /// </summary>
        private void Periods(double t)
        {
            long k = PeriodAt(t);
            if (k < 0) return;
            if (k != _period)
            {
                if (_period >= 0)
                {
                    _lateFreezes += FreezeItems() + FreezeBodies();
                }
                _period = k;
                _itemsThisPeriod = 0;
                _itemsFrozenThisPeriod = _bodiesFrozenThisPeriod = false;
                Frag();
            }
            double phase = t - (FragAt0 + FragPeriod * k);
            while (_itemsThisPeriod < ItemsPerPeriod && phase >= ItemAt0 + ItemGap * _itemsThisPeriod)
            {
                _itemsThisPeriod++;
                DropItem();
            }
            if (!_itemsFrozenThisPeriod && phase >= ItemFreezeAt)
            {
                _itemsFrozenThisPeriod = true;
                FreezeItems();
            }
            if (!_bodiesFrozenThisPeriod && phase >= BodyFreezeAt)
            {
                _bodiesFrozenThisPeriod = true;
                FreezeBodies();
            }
        }

        private void Frag()
        {
            var l = Layout;
            if (l.Frags.Count == 0) return;
            var p = l.Frags[_rngFrag.Next(l.Frags.Count)];
            Grenade("GrenadeHE", new Vector3(p.x, p.y + GrenadeHeight, p.z));
        }

        private void Flash()
        {
            var l = Layout;
            if (l.Flashes.Count == 0) return;
            var p = l.Flashes[_rngFlash.Next(l.Flashes.Count)];
            Grenade("GrenadeFlash", new Vector3(p.x, p.y + GrenadeHeight, p.z));
        }

        private void Grenade(string type, Vector3 pos)
        {
            Safe.Run("grenade " + type, () =>
            {
                ItemType it;
                if (E.TryOf(type, out it)) TimedGrenadeProjectile.SpawnActive(pos, it, P, 0.05);
            });
        }

        /// <summary>
        /// One item onto the station's next item spot, dropped from 30 cm with the spot's own heading. A spot holds one
        /// item: an older one still there goes first. An item that could not be frozen (no standard physics) is not kept.
        /// </summary>
        private void DropItem()
        {
            var l = Layout;
            if (_pickupPool.Count == 0 || l.Items.Count == 0) return;
            var type = _pickupPool[_rngItems.Next(_pickupPool.Count)];
            int st = _station;
            int spot = _dropsAtStation[st] % l.Items.Count;
            _dropsAtStation[st]++;
            long key = st * 1000L + spot;
            Drop old;
            if (_dropAt.TryGetValue(key, out old)) RemoveDrop(old);
            var floor = l.Items[spot];
            var pos = new Vector3(floor.x, floor.y + ItemDrop, floor.z);
            var rot = Quaternion.Euler(0f, l.ItemYaw[spot], 0f);
            Safe.Run("pickup", () =>
            {
                var pk = Pickup.Create(type, pos, rot, new Vector3(1f, 1f, 1f), false);
                if (pk == null) return;
                if (pk.Rigidbody == null)
                {
                    pk.Destroy();
                    Status.Write("warn", $"pickup {type} has no standard physics; not dropped");
                    return;
                }
                _ours.Add(pk);
                pk.Spawn();
                var d = new Drop { Pickup = pk, Station = st, Spot = spot };
                _drops.Add(d);
                _dropAt[key] = d;
                _itemsDropped++;
                while (_drops.Count > MaxPickups) RemoveDrop(_drops[0]);
            });
        }

        private void RemoveDrop(Drop d)
        {
            _drops.Remove(d);
            long key = d.Station * 1000L + d.Spot;
            Drop cur;
            if (_dropAt.TryGetValue(key, out cur) && cur == d) _dropAt.Remove(key);
            _ours.Remove(d.Pickup);
            Safe.Run("pickup remove", () => { if (d.Pickup != null && !d.Pickup.IsDestroyed) d.Pickup.Destroy(); });
        }

        /// <summary>Makes every unfrozen dropped item kinematic (explosions skip those). Returns how many.</summary>
        private int FreezeItems()
        {
            int n = 0;
            foreach (var d in _drops)
            {
                if (d.Frozen) continue;
                d.Frozen = true;
                var pk = d.Pickup;
                Safe.Run("item freeze", () =>
                {
                    if (pk == null || pk.IsDestroyed) return;
                    var rb = pk.Rigidbody;
                    if (rb != null) { rb.isKinematic = true; _itemsFrozen++; }
                });
                n++;
            }
            return n;
        }

        /// <summary>Freezes every unfrozen body for all clients (no more physics; explosions skip it). Returns how many.</summary>
        private int FreezeBodies()
        {
            int n = 0;
            foreach (var b in _bodies)
            {
                if (b.Frozen) continue;
                b.Frozen = true;
                var r = b.Ragdoll;
                Safe.Run("body freeze", () =>
                {
                    if (r == null || r.IsDestroyed) return;
                    r.Freeze();
                    _bodiesFrozen++;
                });
                n++;
            }
            return n;
        }

        private void RemoveBody(Body b)
        {
            _bodies.Remove(b);
            Body cur;
            if (b.Key >= 0 && _bodyAt.TryGetValue(b.Key, out cur) && cur == b) _bodyAt.Remove(b.Key);
            Safe.Run("body remove", () => { if (b.Ragdoll != null && !b.Ragdoll.IsDestroyed) b.Ragdoll.Destroy(); });
        }

        // ---- dummies -------------------------------------------------------------------------------------------

        private void MoveBots(double t)
        {
            var l = Layout;
            var cam = Anchor;
            foreach (var b in _bots)
            {
                var bot = b;
                if (bot.P == null || Safe.Get("bot state", () => bot.P.IsDestroyed, true)) continue;
                if (bot.GunAt >= 0 && t >= bot.GunAt)
                {
                    bot.GunAt = -1;
                    Safe.Run("bot gun", () => GameOps.Give(bot.P, bot.Gun, true));
                }
                if (bot.Group == Group.Patrol) Patrol(bot, t, l, cam);
                else if (bot.Group == Group.Walk) Walk(bot, t, l, cam);
            }
        }

        /// <summary>Back and forth along the bot's segment at a steady pace, facing the camera.</summary>
        private void Patrol(Bot bot, double t, StationLayout l, Vector3 cam)
        {
            if (l.Patrols.Count == 0) return;
            var s = l.Patrols[bot.Index % l.Patrols.Count];
            int share = bot.Index / l.Patrols.Count;
            double len = Math.Max(0.5, GameOps.Dist(s.A, s.B));
            double period = 2 * len / PatrolSpeed;
            double u = ((t + bot.Index * 0.37 * period + share * period / 2) % period) / period;
            double f = u < 0.5 ? 2 * u : 2 - 2 * u;
            var floor = new Vector3(s.A.x + (float)((s.B.x - s.A.x) * f), s.A.y + (float)((s.B.y - s.A.y) * f), s.A.z + (float)((s.B.z - s.A.z) * f));
            var pos = Stand(floor);
            Safe.Run("patrol", () =>
            {
                bot.P.Position = pos;
                bot.P.LookRotation = new Vector2(0, GameOps.YawTowards(pos, cam));
            });
        }

        /// <summary>First death time of walker w: 0.3-0.7 s after a frag, half of the walkers in even periods.</summary>
        private static double FirstDeath(int w) => FragAt0 + FragPeriod * (w % 2) + DeathAt0 + DeathGap * (w / 2);

        /// <summary>
        /// Walk-in cycle, a pure function of time: dead 3.5 s, walk 6 s from the lane start to this cycle's death point
        /// (near and far alternate), stand 0.5 s, die. Before the first death the walker waits at the lane start.
        /// </summary>
        private void Walk(Bot bot, double t, StationLayout l, Vector3 cam)
        {
            if (l.Lanes.Count == 0) return;
            double first = FirstDeath(bot.Index);
            double u = t - first;
            long next = u < 0 ? 0 : (long)Math.Floor(u / WalkCycle) + 1;     // index of the next death
            double untilDeath = first + WalkCycle * next - t;

            // A death that came due since the last tick (the walker dies on its own schedule, at the active station).
            if (next > bot.DeathsDone)
            {
                long due = next - 1;
                bot.DeathsDone = next;
                if (!bot.Dead && t - (first + WalkCycle * due) < 1.0) Die(bot, l, due);
            }

            var lane = l.Lanes[_laneOf[_station][bot.Index]];
            Vector3 floor;
            if (untilDeath > StandSec + WalkSec)
            {
                if (next > 0) return;            // dead until the walk starts
                floor = lane.Start;
            }
            else if (untilDeath > StandSec)
            {
                var target = DeathPoint(bot, l, next, out _);
                double f = (StandSec + WalkSec - untilDeath) / WalkSec;
                floor = new Vector3(lane.Start.x + (float)((target.x - lane.Start.x) * f), lane.Start.y + (float)((target.y - lane.Start.y) * f), lane.Start.z + (float)((target.z - lane.Start.z) * f));
            }
            else
            {
                floor = DeathPoint(bot, l, next, out _);
            }

            if (bot.Dead || !Safe.Get("walker alive", () => bot.P.IsAlive, true))
            {
                // Back in place (no spawn point: the game would put it anywhere for a moment), then onto the lane.
                bot.Dead = false;
                Safe.Run("walker respawn", () => GameOps.SetRoleInPlace(bot.P, bot.Role));
                Safe.Run("bot god mode", () => bot.P.IsGodModeEnabled = true);
                bot.GunAt = t + 0.4;
            }
            var pos = Stand(floor);
            Safe.Run("walk", () =>
            {
                bot.P.Position = pos;
                bot.P.LookRotation = new Vector2(0, GameOps.YawTowards(pos, cam));
            });
        }

        /// <summary>
        /// Death point of the walker's death number <paramref name="n"/>: on a lane with a far point, near and far
        /// alternate (the lane's second user starts with the other one).
        /// </summary>
        private Vector3 DeathPoint(Bot bot, StationLayout l, long n, out long key)
        {
            int laneIdx = _laneOf[_station][bot.Index];
            var lane = l.Lanes[laneIdx];
            bool far = lane.HasFar && ((n + _shareOf[_station][bot.Index]) & 1) == 1;
            key = laneIdx * 2 + (far ? 1 : 0);
            return far ? lane.Far : lane.Near;
        }

        private void Die(Bot bot, StationLayout l, long n)
        {
            long key;
            var point = DeathPoint(bot, l, n, out key);
            key += _station * 1000L;
            Body old;
            if (_bodyAt.TryGetValue(key, out old)) RemoveBody(old);
            bot.Dead = true;
            var p = Stand(point);
            // Standing still on the death point first: the body starts from rest.
            Safe.Run("walker place", () => bot.P.Position = p);
            // Emptied first: a dead player drops its whole inventory, which would pile up pickups at its feet.
            Safe.Run("walker inventory", () => bot.P.ClearInventory(true, true));
            Safe.Run("walker death", () =>
            {
                bot.P.IsGodModeEnabled = false;
                bot.P.Kill();
            });
            Safe.Run("bodies", () =>
            {
                Body first = null;
                foreach (var r in Ragdoll.List.ToList())
                {
                    if (r == null || !_knownRagdolls.Add(r)) continue;
                    var body = new Body { Ragdoll = r };
                    if (first == null) { first = body; body.Key = key; _bodyAt[key] = body; }
                    _bodies.Add(body);
                }
                while (_bodies.Count > MaxBodies) RemoveBody(_bodies[0]);
            });
        }

        private void PinHolders(bool force = false)
        {
            var other = OtherLayout;
            if (other == null || other.Holds.Count == 0) return;
            var look = Stand(other.Floor);
            foreach (var b in _bots.Where(x => x.Group == Group.Hold))
            {
                var bot = b;
                var pos = Stand(other.Holds[bot.Index % other.Holds.Count]);
                Safe.Run("hold", () =>
                {
                    if (bot.P == null || bot.P.IsDestroyed) return;
                    if (force || GameOps.Dist(bot.P.Position, pos) > 1f)
                    {
                        bot.P.Position = pos;
                        bot.P.LookRotation = new Vector2(0, GameOps.YawTowards(pos, look));
                    }
                });
            }
        }

        // ---- other load ----------------------------------------------------------------------------------------

        private void Doors()
        {
            Safe.Run("doors near", () =>
            {
                if (_nearDoors.Count == 0) return;
                for (int i = 0; i < 4; i++)
                {
                    var d = _nearDoors[_rngDoors.Next(_nearDoors.Count)];
                    if (_rngDoors.NextDouble() < 0.35 && !d.IsDestroyed) d.IsOpened = !d.IsOpened;
                }
            });
            Safe.Run("doors sweep", () =>
            {
                if (_allDoors.Count == 0) return;
                for (int i = 0; i < 6; i++)
                {
                    var d = _allDoors[_sweep++ % _allDoors.Count];
                    if (!d.IsDestroyed) d.IsOpened = !d.IsOpened;
                }
            });
            // A door opened for the first time may spawn the map's random items behind it: gone in the same frame.
            MapGuard.ClearLoot(IsOurs);
        }

        private void ZoneBlackout()
        {
            Safe.Run("zone lights", () =>
            {
                var zone = P.Zone;
                foreach (var lc in LightsController.List.ToList())
                {
                    var room = lc.Room;
                    if (room != null && room.Zone.Equals(zone)) lc.FlickerLights(1.5f);
                }
            });
        }

        private void RoomFlicker()
        {
            Safe.Run("room flicker", () =>
            {
                var room = P.Room;
                var lc = room?.LightController;
                if (lc != null) lc.FlickerLights(0.4f);
            });
        }

        public override void Cleanup()
        {
            Safe.Run("warhead stop", () => { if (_warheadStarted && !_warheadStopped) Warhead.Stop(null); });
            foreach (var d in _drops.ToList()) RemoveDrop(d);
            foreach (var d in _lockedDoors) Safe.Run("door unlock", () => { if (!d.IsDestroyed) d.IsLocked = false; });
            _lockedDoors.Clear();
            GameOps.DestroyDummies(_bots.Select(b => b.P).ToList());
            _bots.Clear();
        }
    }
}
