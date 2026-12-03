using System;
using System.Collections.Generic;
using System.Linq;
using LabApi.Features.Wrappers;
using PlayerRoles;
using UnityEngine;

namespace SLAutoTuneBench
{
    /// <summary>
    /// Vulkan shader warm-up (spec section 9): draws everything once so NVIDIA's driver cache holds every pipeline.
    /// Walks through every room (~1.1 s each with a 360 degree spin, toggling the room's doors), shows every role as
    /// a dummy and as the player's own view (SCPs, 079, spectator included), every item on the floor and in hand,
    /// every status effect, every grenade type, then lights, warhead, teslas, elevators and doors.
    /// </summary>
    internal sealed class WarmupScenario : Scenario
    {
        private static readonly HashSet<string> SkipRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "None", "Destroyed", "CustomRole", "Overwatch", "Filmmaker",
        };

        private sealed class Step
        {
            public string Name;
            public double Duration;
            public Action OnStart;
            public Action<double> OnTick;
            public Action OnEnd;
        }

        private readonly List<Step> _steps = new List<Step>();
        private int _index = -1;
        private double _stepStart;
        private bool _ended;
        private Player _dummy;
        private readonly List<Pickup> _pickups = new List<Pickup>();
        private Vector3 _home;
        private double _begunAt;

        protected override void Begin()
        {
            Safe.Run("player role", () => GameOps.SetRole(P, "NtfSergeant"));
            Safe.Run("god mode", () => P.IsGodModeEnabled = true);
            _begunAt = Clock.Now;
        }

        protected override bool SetupStep(double now)
        {
            if (now - _begunAt < 1.5) return false;
            Safe.Run("god mode", () => P.IsGodModeEnabled = true);
            _home = Safe.Get("home", () => P.Position, Vector3.zero);
            _dummy = Safe.Get("spawn dummy", () => GameOps.SpawnDummy("SLAT-warmup"), null);
            BuildSteps();
            return true;
        }

        protected override string Describe() => $"steps={_steps.Count}";

        private void Add(string name, double duration, Action start = null, Action<double> tick = null, Action end = null)
            => _steps.Add(new Step { Name = name, Duration = duration, OnStart = start, OnTick = tick, OnEnd = end });

        private void BuildSteps()
        {
            // 1. every room, with a spin and its doors toggled
            var rooms = Safe.Get("rooms", () => Room.List.Where(r => r != null && !r.IsDestroyed)
                .OrderBy(r => E.Name(r.Zone)).ThenBy(r => E.Name(r.Name)).ThenBy(r => r.Position.x).ThenBy(r => r.Position.z).ToList(), new List<Room>());
            for (int i = 0; i < rooms.Count; i++)
            {
                var room = rooms[i];
                int n = i;
                Add($"room {E.Name(room.Name)}", 1.1,
                    start: () =>
                    {
                        Safe.Run("room teleport", () => P.Position = GameOps.Up(room.Position, 1.1f));
                        Safe.Run("room doors", () => { foreach (var d in room.Doors.ToList()) d.IsOpened = !d.IsOpened; });
                        if (n % 10 == 0) Progress($"rooms {n + 1}/{rooms.Count}");
                    },
                    tick: f => Safe.Run("spin", () => P.LookRotation = new Vector2(0, (float)(360 * f))),
                    end: () => Safe.Run("room doors", () => { foreach (var d in room.Doors.ToList()) d.IsOpened = !d.IsOpened; }));
            }

            // 2. every role, as a dummy in front of the player and as the player's own view
            var roles = Safe.Get("roles", () => E.All<RoleTypeId>().Where(r => !SkipRoles.Contains(E.Name(r))).ToList(), new List<RoleTypeId>());
            Add("roles", 0.5, start: () =>
            {
                Progress("roles");
                Safe.Run("home", () => P.Position = _home);
            });
            foreach (var role in roles)
            {
                var r = role;
                Add($"dummy role {E.Name(r)}", 1.2, start: () =>
                {
                    if (_dummy == null) return;
                    Safe.Run("dummy role " + E.Name(r), () => GameOps.SetRoleNoLoadout(_dummy, r));
                    Safe.Run("dummy place", () => _dummy.Position = GameOps.Offset(P.Position, 0, 3));
                });
                Add($"own role {E.Name(r)}", 1.5, start: () =>
                {
                    Safe.Run("own role " + E.Name(r), () => GameOps.SetRoleNoLoadout(P, r));
                    Safe.Run("god mode", () => P.IsGodModeEnabled = true);
                });
            }
            Add("back to human", 1.5, start: () =>
            {
                Safe.Run("player role", () => GameOps.SetRole(P, "NtfSergeant"));
                Safe.Run("god mode", () => P.IsGodModeEnabled = true);
                Safe.Run("home", () => P.Position = _home);
            });

            // 3. every item on the floor and in hand
            var items = Safe.Get("items", () => E.All<ItemType>().Where(t => E.Name(t) != "None").ToList(), new List<ItemType>());
            Add("items", 0.2, start: () => Progress("items"));
            foreach (var it in items)
            {
                var item = it;
                Add($"item {E.Name(item)}", 0.4,
                    start: () =>
                    {
                        Safe.Run("item pickup", () =>
                        {
                            var pk = Pickup.Create(item, GameOps.Offset(P.Position, 0, 2, 0.5));
                            if (pk == null) return;
                            pk.Spawn();
                            _pickups.Add(pk);
                        });
                        Safe.Run("item hold " + E.Name(item), () => GameOps.Give(P, item, true));
                    },
                    end: () => Safe.Run("clear inventory", () => P.ClearInventory(true, true)));
            }
            Add("clear pickups", 0.5, start: () =>
            {
                foreach (var pk in _pickups) Safe.Run("pickup cleanup", () => { if (!pk.IsDestroyed) pk.Destroy(); });
                _pickups.Clear();
            });

            // 4. every status effect
            var effects = Safe.Get("effects", () => GameOps.AllEffects(P), new List<object>());
            Add("effects", 0.2, start: () => Progress($"effects ({effects.Count})"));
            foreach (var e in effects)
            {
                var eff = e;
                Add("effect " + GameOps.EffectName(eff), 0.5,
                    start: () => Safe.Run("effect " + GameOps.EffectName(eff), () => GameOps.SetEffect(eff, 1, 2f)));
            }
            Add("effects off", 1.0, start: () =>
            {
                foreach (var e in effects) Safe.Run("effect off", () => GameOps.SetEffect(e, 0, 0f));
                Safe.Run("god mode", () => P.IsGodModeEnabled = true);
            });

            // 5. every grenade type
            foreach (var g in new[] { "GrenadeHE", "GrenadeFlash", "SCP018", "SCP2176" })
            {
                var type = g;
                Add("grenade " + type, 3.0, start: () => Safe.Run("grenade " + type, () =>
                {
                    ItemType it;
                    if (E.TryOf(type, out it)) TimedGrenadeProjectile.SpawnActive(GameOps.Offset(P.Position, 0, 6, 0.5), it, P, 0.3);
                }));
            }

            // 6. lights, warhead, teslas, elevators, doors
            Add("lights", 2.5, start: () =>
            {
                Progress("facility");
                Safe.Run("lights", () => { foreach (var lc in LightsController.List.ToList()) lc.FlickerLights(2f); });
            });
            Add("warhead", 6, start: () => Safe.Run("warhead start", () => Warhead.Start(false, true, null)),
                end: () => Safe.Run("warhead stop", () => Warhead.Stop(null)));
            Add("teslas", 2.5, start: () => Safe.Run("tesla", () => { foreach (var t in Tesla.List.ToList()) t.Trigger(); }));
            Add("elevators", 3, start: () => Safe.Run("elevators", () => { foreach (var e in Elevator.List.ToList()) if (e.IsReady) e.SendToNextFloor(); }));
            Add("doors open", 3, start: () => Safe.Run("all doors", () => { foreach (var d in GameOps.NonElevatorDoors()) d.IsOpened = true; }));
            Add("doors close", 2, start: () => Safe.Run("all doors", () => { foreach (var d in GameOps.NonElevatorDoors()) d.IsOpened = false; }));
        }

        private void Progress(string what) => Status.Write("warmup-progress", $"{Math.Max(0, _index) + 1}/{_steps.Count} {what}");

        protected override void Tick(double t)
        {
            if (_ended) return;
            if (_index < 0 || t - _stepStart >= _steps[_index].Duration)
            {
                if (_index >= 0) Safe.Run("step end", () => _steps[_index].OnEnd?.Invoke());
                _index++;
                if (_index >= _steps.Count)
                {
                    _ended = true;
                    Status.Write("warmup-end", $"steps={_steps.Count}");
                    return;
                }
                _stepStart = t;
                Safe.Run("step start", () => _steps[_index].OnStart?.Invoke());
            }
            var step = _steps[_index];
            if (step.OnTick != null)
            {
                double f = Math.Min(1.0, (t - _stepStart) / Math.Max(0.01, step.Duration));
                Safe.Run("step tick", () => step.OnTick(f));
            }
        }

        public override void Cleanup()
        {
            Safe.Run("warhead stop", () => { if (Warhead.IsDetonationInProgress) Warhead.Stop(null); });
            foreach (var pk in _pickups) Safe.Run("pickup cleanup", () => { if (!pk.IsDestroyed) pk.Destroy(); });
            _pickups.Clear();
            if (_dummy != null) GameOps.DestroyDummies(new[] { _dummy });
        }
    }
}
