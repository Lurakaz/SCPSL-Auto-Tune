using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LabApi.Features.Wrappers;
using MapGeneration;
using PlayerRoles;
using UnityEngine;

namespace SLAutoTuneBench
{
    /// <summary>
    /// Game operations. LabAPI calls are direct (signatures from LabAPI 1.1.7); game internals that LabAPI does not
    /// wrap (dummy spawning, the full effect list) are found by reflection so a game update degrades gracefully.
    /// </summary>
    internal static class GameOps
    {
        public static bool IsRealPlayer(Player p) => p != null && !p.IsHost && !p.IsDummy && p.IsPlayer;

        // Player.SetRole(RoleTypeId, RoleChangeReason, RoleSpawnFlags) and Player.AddItem(ItemType, ItemAddReason):
        // the reason/flags enum types are taken from the real method signatures, so their namespaces and values
        // are never compiled into this plugin.
        private static MethodInfo _setRole;
        private static MethodInfo _addItem;

        private static MethodInfo SetRoleMethod()
        {
            if (_setRole != null) return _setRole;
            _setRole = typeof(Player).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "SetRole" && m.GetParameters().Length == 3 && m.GetParameters()[0].ParameterType == typeof(RoleTypeId));
            if (_setRole == null) throw new MissingMethodException("Player.SetRole(RoleTypeId, reason, flags) not found");
            return _setRole;
        }

        private static MethodInfo AddItemMethod()
        {
            if (_addItem != null) return _addItem;
            _addItem = typeof(Player).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "AddItem" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(ItemType));
            if (_addItem == null) throw new MissingMethodException("Player.AddItem(ItemType, reason) not found");
            return _addItem;
        }

        private static object EnumValue(Type t, string name, string fallback)
        {
            try { return Enum.Parse(t, name, true); }
            catch { return Enum.Parse(t, fallback, true); }
        }

        public static void SetRole(Player p, string role) => SetRole(p, E.Of<RoleTypeId>(role), "All");

        public static void SetRoleNoLoadout(Player p, RoleTypeId role) => SetRole(p, role, "UseSpawnpoint");

        /// <summary>Role with its loadout but no spawn point: the player stays where it is (the caller moves it next).</summary>
        public static void SetRoleInPlace(Player p, string role) => SetRole(p, E.Of<RoleTypeId>(role), "AssignInventory");

        private static void SetRole(Player p, RoleTypeId role, string flags)
        {
            var m = SetRoleMethod();
            var ps = m.GetParameters();
            m.Invoke(p, new object[] { role, EnumValue(ps[1].ParameterType, "RemoteAdmin", "RemoteAdmin"), EnumValue(ps[2].ParameterType, flags, "All") });
        }

        public static Item Give(Player p, string itemName, bool hold)
        {
            ItemType type;
            if (!E.TryOf(itemName, out type)) return null;
            return Give(p, type, hold);
        }

        public static Item Give(Player p, ItemType type, bool hold)
        {
            var m = AddItemMethod();
            var item = m.Invoke(p, new object[] { type, EnumValue(m.GetParameters()[1].ParameterType, "AdminCommand", "AdminCommand") }) as Item;
            if (hold && item != null) p.CurrentItem = item;
            return item;
        }

        public static Vector3 Up(Vector3 v, float h) => new Vector3(v.x, v.y + h, v.z);

        public static Vector3 Offset(Vector3 center, double angleRad, double radius, double up = 0)
            => new Vector3(center.x + (float)(Math.Cos(angleRad) * radius), center.y + (float)up, center.z + (float)(Math.Sin(angleRad) * radius));

        /// <summary>Yaw (degrees) that looks from <paramref name="from"/> towards <paramref name="to"/>.</summary>
        public static float YawTowards(Vector3 from, Vector3 to)
            => (float)(Math.Atan2(to.x - from.x, to.z - from.z) * 180.0 / Math.PI);

        public static float Dist(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        // ---- dummies (DummyUtils is not wrapped by LabAPI) -------------------------------------------

        private static MethodInfo _spawnDummy;
        private static MethodInfo _destroyAll;
        private static bool _dummyLookupDone;

        private static Type FindType(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }
                foreach (var t in types)
                    if (t != null && t.Name == name) return t;
            }
            return null;
        }

        private static void LookupDummy()
        {
            if (_dummyLookupDone) return;
            _dummyLookupDone = true;
            var t = FindType("DummyUtils");
            if (t == null) return;
            _spawnDummy = t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "SpawnDummy" && typeof(ReferenceHub).IsAssignableFrom(m.ReturnType))
                .OrderBy(m => m.GetParameters().Length).FirstOrDefault();
            _destroyAll = t.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "DestroyAllDummies" && m.GetParameters().Length == 0);
        }

        public static Player SpawnDummy(string nickname)
        {
            LookupDummy();
            if (_spawnDummy == null) throw new MissingMethodException("DummyUtils.SpawnDummy not found in this game build");
            var ps = _spawnDummy.GetParameters();
            var args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                if (i == 0 && ps[i].ParameterType == typeof(string)) args[i] = nickname;
                else if (ps[i].HasDefaultValue) args[i] = ps[i].DefaultValue;
                else args[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
            }
            var hub = _spawnDummy.Invoke(null, args) as ReferenceHub;
            return hub == null ? null : Player.Get(hub);
        }

        public static void DestroyDummies(IEnumerable<Player> dummies)
        {
            LookupDummy();
            if (_destroyAll != null)
            {
                Safe.Run("destroy dummies", () => _destroyAll.Invoke(null, null));
                return;
            }
            var netServer = FindType("NetworkServer");
            var destroy = netServer?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(m => m.Name == "Destroy" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType.Name == "GameObject");
            foreach (var d in dummies)
            {
                if (d == null) continue;
                var dummy = d;
                Safe.Run("destroy dummy", () =>
                {
                    if (dummy.IsDestroyed) return;
                    var hub = dummy.ReferenceHub;
                    var go = hub.GetType().GetProperty("gameObject")?.GetValue(hub, null);
                    if (go != null && destroy != null) destroy.Invoke(null, new[] { go });
                });
            }
        }

        // ---- status effects (full list is not wrapped by LabAPI) ----------------------------------------

        public static List<object> AllEffects(Player p)
        {
            var hub = (object)p.ReferenceHub;
            var t = hub.GetType();
            object controller = t.GetField("playerEffectsController", BindingFlags.Public | BindingFlags.Instance)?.GetValue(hub)
                                ?? t.GetProperty("playerEffectsController", BindingFlags.Public | BindingFlags.Instance)?.GetValue(hub, null);
            if (controller == null) throw new MissingFieldException("ReferenceHub.playerEffectsController not found");
            var ct = controller.GetType();
            object all = ct.GetProperty("AllEffects", BindingFlags.Public | BindingFlags.Instance)?.GetValue(controller, null)
                         ?? ct.GetField("AllEffects", BindingFlags.Public | BindingFlags.Instance)?.GetValue(controller);
            var list = new List<object>();
            if (all is IEnumerable e)
                foreach (var x in e) if (x != null) list.Add(x);
            return list;
        }

        public static void SetEffect(object effect, byte intensity, float duration)
        {
            var m = effect.GetType().GetMethod("ServerSetState", BindingFlags.Public | BindingFlags.Instance, null,
                new[] { typeof(byte), typeof(float), typeof(bool) }, null);
            if (m == null) throw new MissingMethodException("StatusEffectBase.ServerSetState(byte, float, bool) not found");
            m.Invoke(effect, new object[] { intensity, duration, false });
        }

        public static string EffectName(object effect) => effect.GetType().Name;

        // ---- map ----------------------------------------------------------------------------------------

        public static Room FindRoom(string roomName)
        {
            RoomName rn;
            if (!E.TryOf(roomName, out rn)) return null;
            return Room.Get(rn).FirstOrDefault(r => r != null && !r.IsDestroyed);
        }

        /// <summary>Every elevator to its first floor (nothing happens to one that is there).</summary>
        public static void ElevatorsToFirstFloor() =>
            Safe.Run("elevators to the first floor", () => { foreach (var e in Elevator.List.ToList()) e.SetDestination(0, false); });

        public static List<Door> NonElevatorDoors() =>
            Door.List.Where(d => d != null && !d.IsDestroyed && !(d is ElevatorDoor)).ToList();

        /// <summary>The game build's holiday ("None", "Christmas", ...), or "unknown". A holiday build has its own room variants.</summary>
        public static string ActiveHoliday()
        {
            var t = Type.GetType("GameCore.Version, Assembly-CSharp");
            var f = t == null ? null : t.GetField("ActiveHoliday", BindingFlags.Public | BindingFlags.Static);
            var v = f == null ? null : f.GetValue(null);
            return v == null ? "unknown" : v.ToString();
        }

        /// <summary>
        /// Removes every spot where SCP-2536 may appear (returns how many). In Christmas builds it is a tree that the game
        /// places next to a player at random times, one of its spots on the floor of the MicroHID room. The game keeps the
        /// spots in a list that each one leaves when it is destroyed, so none is left to appear on.
        /// </summary>
        public static int RemoveScp2536Spots()
        {
            var t = Type.GetType("Christmas.Scp2536.Scp2536Spawnpoint, Assembly-CSharp");
            var f = t == null ? null : t.GetField("Spawnpoints", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var all = f == null ? null : f.GetValue(null) as IEnumerable;
            if (all == null) return 0;
            var spots = all.OfType<UnityEngine.Object>().ToList();
            foreach (var s in spots) UnityEngine.Object.Destroy(s);
            return spots.Count;
        }

        /// <summary>
        /// Stops every respawn wave's timer (returns how many): no wave, so no helicopter or van arrives at the surface
        /// station during a run of any length. The game's first wave would come 330 s into the round, its helicopter
        /// 18 s before that, which a long measurement (--measure) would reach.
        /// </summary>
        public static int PauseRespawnTimers()
        {
            int n = 0;
            foreach (var w in new RespawnWave[] { RespawnWaves.PrimaryMtfWave, RespawnWaves.PrimaryChaosWave, RespawnWaves.MiniMtfWave, RespawnWaves.MiniChaosWave })
            {
                if (w == null) continue;
                w.IsForcefullyPaused = true;
                n++;
            }
            return n;
        }

        public static void RestartRound()
        {
            Round.RestartSilently();
        }
    }
}
