using System;
using System.Collections.Generic;
using System.Linq;
using Interactables.Interobjects.DoorUtils;
using LabApi.Features.Wrappers;
using UnityEngine;

namespace SLAutoTuneBench
{
    /// <summary>
    /// Keeps the benchmark's explosions from changing the map, so every run measures the same scene.
    /// <para>
    /// While a scenario runs no window and no door can be damaged. Two independent layers each do this on their own:
    /// the game's damage events are cancelled (see <see cref="Hooks"/>), and every window's health is raised so high
    /// that nothing can break it while every breakable door ignores grenade damage. So a frag can never break the
    /// glass in front of SCP-079's recontainment button (that starts the overcharge: an HCZ blackout with every HCZ
    /// door closed and locked), any other window, or blow a door off.
    /// </para>
    /// <para>
    /// The map's own loot (items on the floor, locker contents, items that appear when a door opens for the first time)
    /// is random on every round, so it is removed at the start and kept out during the run: the only pickups are the
    /// scenario's own drops (which never include throwables, so no explosion can set off a chain).
    /// </para>
    /// </summary>
    internal static class MapGuard
    {
        /// <summary>Health given to every window: far beyond anything a run's explosions can deal.</summary>
        public const float WindowHealth = 1e9f;

        /// <summary>Window and door damage cancelled since <see cref="Arm"/>.</summary>
        public static int WindowHitsBlocked;
        public static int DoorHitsBlocked;

        /// <summary>Map pickups removed since <see cref="Arm"/>.</summary>
        public static int LootRemoved;

        /// <summary>True while the guard itself changes window health (its own hook must not cancel that).</summary>
        public static bool Arming;

        public static int WindowsArmed, WindowsTotal, DoorsArmed, DoorsTotal;

        /// <summary>Arms both layers for a new scenario and resets the counters. Safe to call more than once.</summary>
        public static void Arm()
        {
            WindowHitsBlocked = 0;
            DoorHitsBlocked = 0;
            LootRemoved = 0;
            WindowsArmed = WindowsTotal = DoorsArmed = DoorsTotal = 0;
            // Separate calls: if a game update removes one wrapper, the other layer still arms.
            Safe.Run("window guard", ArmWindows);
            Safe.Run("door guard", ArmDoors);
        }

        /// <summary>"windows=12/12 doors=140/140": how many windows and breakable doors carry the second layer.</summary>
        public static string Describe() => $"windows={WindowsArmed}/{WindowsTotal} doors={DoorsArmed}/{DoorsTotal}";

        private static void ArmWindows()
        {
            int armed = 0, total = 0;
            var windows = Safe.Get("windows", () => Window.List.ToList(), new List<Window>());
            foreach (var w in windows)
            {
                if (w == null || Safe.Get("window state", () => w.IsDestroyed, true)) continue;
                total++;
                var win = w;
                Safe.Run("window guard", () =>
                {
                    // LabAPI applies the difference as (negative) damage, so health rises to the new value.
                    if (win.Health < WindowHealth)
                    {
                        Arming = true;
                        try { win.Health = WindowHealth; }
                        finally { Arming = false; }
                    }
                    if (win.Health >= WindowHealth * 0.5f) armed++;
                });
            }
            WindowsArmed = armed;
            WindowsTotal = total;
        }

        private static void ArmDoors()
        {
            int armed = 0, total = 0;
            DoorDamageType grenade;
            if (!E.TryOf("Grenade", out grenade))
            {
                Status.Write("warn", "door guard: DoorDamageType.Grenade not found");
                return;
            }
            long g = Convert.ToInt64(grenade);
            var doors = Safe.Get("doors", () => Door.List.ToList(), new List<Door>());
            foreach (var d in doors)
            {
                var bd = d as BreakableDoor;
                if (bd == null || Safe.Get("door state", () => bd.IsDestroyed, true)) continue;
                total++;
                Safe.Run("door guard", () =>
                {
                    long ignored = Convert.ToInt64(bd.IgnoreDamageSources);
                    if ((ignored & g) != g)
                        bd.IgnoreDamageSources = (DoorDamageType)Enum.ToObject(typeof(DoorDamageType), ignored | g);
                    if ((Convert.ToInt64(bd.IgnoreDamageSources) & g) == g) armed++;
                });
            }
            DoorsArmed = armed;
            DoorsTotal = total;
        }

        /// <summary>Windows broken now (-1 if unknown).</summary>
        public static int BrokenWindows() =>
            Safe.Get("broken windows", () => Window.List.ToList().Count(w => w != null && !w.IsDestroyed && w.IsBroken), -1);

        /// <summary>Breakable doors broken now (-1 if unknown).</summary>
        public static int BrokenDoors() =>
            Safe.Get("broken doors", () => Door.List.ToList().OfType<BreakableDoor>().Count(d => !d.IsDestroyed && d.IsBroken), -1);

        /// <summary>
        /// Removes every pickup that <paramref name="keep"/> does not claim. Live projectiles (the scenario's own grenades
        /// in flight) are never touched.
        /// </summary>
        public static void ClearLoot(Func<Pickup, bool> keep)
        {
            Safe.Run("loot guard", () =>
            {
                foreach (var pk in Pickup.List.ToList())
                {
                    if (pk == null || pk is Projectile || pk.IsDestroyed || keep(pk)) continue;
                    pk.Destroy();
                    LootRemoved++;
                }
            });
        }
    }
}
