// Stub of the LabAPI 1.1.7 surface used by SLAutoTuneBench (github.com/northwood-studios/LabAPI, tag 1.1.7).
// Every member below exists in LabAPI with the same declaring type, name and signature.
using System;
using System.Collections.Generic;
using System.Reflection;
using InventorySystem.Items;
using MapGeneration;
using PlayerRoles;
using UnityEngine;

[assembly: AssemblyVersion("1.1.7.0")]

namespace LabApi.Loader.Features.Plugins
{
    public abstract class Plugin
    {
        public abstract string Name { get; }
        public abstract string Description { get; }
        public abstract string Author { get; }
        public virtual Version Version { get { return null; } }
        public abstract Version RequiredApiVersion { get; }
        public abstract void Enable();
        public abstract void Disable();
    }
}

namespace LabApi.Features.Console
{
    public static class Logger
    {
        public static void Info(object message) { }
        public static void Warn(object message) { }
        public static void Error(object message) { }
    }
}

namespace LabApi.Events
{
    public delegate void LabEventHandler();

    public delegate void LabEventHandler<in TEventArgs>(TEventArgs ev) where TEventArgs : EventArgs;
}

namespace LabApi.Events.Arguments.PlayerEvents
{
    using LabApi.Features.Wrappers;

    public class PlayerJoinedEventArgs : EventArgs
    {
        public Player Player { get { return null; } }
    }

    public class PlayerLeftEventArgs : EventArgs
    {
        public Player Player { get { return null; } }
    }

    public class PlayerDyingEventArgs : EventArgs
    {
        public Player Player { get { return null; } }
        public bool IsAllowed { get { return true; } set { } }
    }

    public class PlayerDamagingWindowEventArgs : EventArgs
    {
        public Player Player { get { return null; } }
        public bool IsAllowed { get { return true; } set { } }
    }
}

namespace LabApi.Events.Arguments.ServerEvents
{
    public class RoundEndingEventArgs : EventArgs
    {
        public bool IsAllowed { get { return true; } set { } }
    }

    public class RoundEndingConditionsCheckEventArgs : EventArgs
    {
        public bool CanEnd { get { return true; } set { } }
    }

    public class WaveRespawningEventArgs : EventArgs
    {
        public bool IsAllowed { get { return true; } set { } }
    }

    public class LczDecontaminationStartingEventArgs : EventArgs
    {
        public bool IsAllowed { get { return true; } set { } }
    }

    public class DoorDamagingEventArgs : EventArgs
    {
        public bool IsAllowed { get { return true; } set { } }
    }
}

namespace LabApi.Events.Arguments.WarheadEvents
{
    public class WarheadDetonatingEventArgs : EventArgs
    {
        public bool IsAllowed { get { return true; } set { } }
    }
}

namespace LabApi.Events.Handlers
{
    using LabApi.Events.Arguments.PlayerEvents;
    using LabApi.Events.Arguments.ServerEvents;
    using LabApi.Events.Arguments.WarheadEvents;

    public static partial class PlayerEvents
    {
        public static event LabEventHandler<PlayerJoinedEventArgs> Joined;
        public static event LabEventHandler<PlayerLeftEventArgs> Left;
        public static event LabEventHandler<PlayerDyingEventArgs> Dying;
        public static event LabEventHandler<PlayerDamagingWindowEventArgs> DamagingWindow;
    }

    public static partial class ServerEvents
    {
        public static event LabEventHandler WaitingForPlayers;
        public static event LabEventHandler RoundRestarted;
        public static event LabEventHandler RoundStarted;
        public static event LabEventHandler<RoundEndingEventArgs> RoundEnding;
        public static event LabEventHandler<RoundEndingConditionsCheckEventArgs> RoundEndingConditionsCheck;
        public static event LabEventHandler<WaveRespawningEventArgs> WaveRespawning;
        public static event LabEventHandler<LczDecontaminationStartingEventArgs> LczDecontaminationStarting;
        public static event LabEventHandler<DoorDamagingEventArgs> DoorDamaging;
    }

    public static partial class WarheadEvents
    {
        public static event LabEventHandler<WarheadDetonatingEventArgs> Detonating;
    }
}

namespace LabApi.Features.Wrappers
{
    public class Player
    {
        public static IReadOnlyCollection<Player> List { get { return null; } }
        public static Player Get(ReferenceHub referenceHub) { return null; }
        public ReferenceHub ReferenceHub { get { return null; } }
        public bool IsHost { get { return false; } }
        public bool IsDummy { get { return false; } }
        public bool IsPlayer { get { return false; } }
        public bool IsReady { get { return false; } }
        public bool IsAlive { get { return false; } }
        public bool IsDestroyed { get { return false; } }
        public string Nickname { get { return null; } }
        public RoleTypeId Role { get { return default(RoleTypeId); } set { } }
        public Vector3 Position { get { return default(Vector3); } set { } }
        public Vector2 LookRotation { get { return default(Vector2); } set { } }
        public bool IsGodModeEnabled { get { return false; } set { } }
        public Item CurrentItem { get { return null; } set { } }
        public FacilityZone Zone { get { return default(FacilityZone); } }
        public Room Room { get { return null; } }
        public void SetRole(RoleTypeId newRole, RoleChangeReason reason, RoleSpawnFlags flags) { }
        public Item AddItem(ItemType item, ItemAddReason reason) { return null; }
        public void ClearInventory(bool clearAmmo, bool clearItems) { }
        public void Kill() { }
    }

    public class Item
    {
        public ItemType Type { get { return default(ItemType); } }
    }

    public class Room
    {
        public static IReadOnlyCollection<Room> List { get { return null; } }
        public static IEnumerable<Room> Get(RoomName roomName) { return null; }
        public bool IsDestroyed { get { return false; } }
        public RoomName Name { get { return default(RoomName); } }
        public FacilityZone Zone { get { return default(FacilityZone); } }
        public IEnumerable<Door> Doors { get { return null; } }
        public LightsController LightController { get { return null; } }
        public Transform Transform { get { return null; } }
        public Vector3 Position { get { return default(Vector3); } }
    }

    public class Door
    {
        public static IReadOnlyCollection<Door> List { get { return null; } }
        public bool IsDestroyed { get { return false; } }
        public bool IsOpened { get { return false; } set { } }
        public bool IsLocked { get { return false; } set { } }
        public Room[] Rooms { get { return null; } }
        public Vector3 Position { get { return default(Vector3); } }
    }

    public class ElevatorDoor : Door
    {
    }

    public class BreakableDoor : Door
    {
        public Interactables.Interobjects.DoorUtils.DoorDamageType IgnoreDamageSources { get { return default(Interactables.Interobjects.DoorUtils.DoorDamageType); } set { } }
        public bool IsBroken { get { return false; } set { } }
    }

    public class Window
    {
        public static IReadOnlyCollection<Window> List { get { return null; } }
        public bool IsDestroyed { get { return false; } }
        public bool IsBroken { get { return false; } }
        public float Health { get { return 0; } set { } }
        public Vector3 Position { get { return default(Vector3); } }
    }

    public class LightsController
    {
        public static IReadOnlyCollection<LightsController> List { get { return null; } }
        public Room Room { get { return null; } }
        public bool LightsEnabled { get { return true; } set { } }
        public void FlickerLights(float duration) { }
    }

    public class Pickup
    {
        public static IReadOnlyCollection<Pickup> List { get { return null; } }
        public static Pickup Create(ItemType type, Vector3 position) { return null; }
        public static Pickup Create(ItemType type, Vector3 position, Quaternion rotation, Vector3 scale, bool networkSpawn = true) { return null; }
        public bool IsDestroyed { get { return false; } }
        public ItemType Type { get { return default(ItemType); } }
        public Vector3 Position { get { return default(Vector3); } set { } }
        public Rigidbody Rigidbody { get { return null; } }
        public void Spawn() { }
        public void Destroy() { }
    }

    public class Projectile : Pickup
    {
    }

    public class TimedGrenadeProjectile : Projectile
    {
        public static TimedGrenadeProjectile SpawnActive(Vector3 pos, ItemType type, Player owner, double timeOverride) { return null; }
    }

    public class Ragdoll
    {
        public static IReadOnlyCollection<Ragdoll> List { get { return null; } }
        public bool IsDestroyed { get { return false; } }
        public Vector3 Position { get { return default(Vector3); } set { } }
        public void Destroy() { }
        public void Freeze() { }
    }

    public class Structure
    {
        public static IReadOnlyCollection<Structure> List { get { return null; } }
        public bool IsDestroyed { get { return false; } }
        public Vector3 Position { get { return default(Vector3); } set { } }
        public void Destroy() { }
    }

    public class Tesla
    {
        public static IReadOnlyCollection<Tesla> List { get { return null; } }
        public void Trigger() { }
    }

    public class Elevator
    {
        public static IReadOnlyCollection<Elevator> List { get { return null; } }
        public bool IsReady { get { return false; } }
        public int CurrentDestinationLevel { get { return 0; } }
        public void SetDestination(int targetLevel, bool force = false) { }
        public void SendToNextFloor() { }
    }

    public static class Announcer
    {
        public static void Message(string message, string customSubtitles, bool playBackground, float priority, float glitchScale) { }
    }

    public static class Warhead
    {
        public static bool IsDetonationInProgress { get { return false; } }
        public static void Start(bool isAutomatic, bool suppressSubtitles, Player activator) { }
        public static void Stop(Player activator) { }
    }

    public abstract class RespawnWave
    {
        public bool IsForcefullyPaused { get { return false; } set { } }
    }

    public class MtfWave : RespawnWave { }

    public class ChaosWave : RespawnWave { }

    public abstract class MiniRespawnWave : RespawnWave { }

    public class MiniMtfWave : MiniRespawnWave { }

    public class MiniChaosWave : MiniRespawnWave { }

    public static class RespawnWaves
    {
        public static MtfWave PrimaryMtfWave { get { return null; } }
        public static ChaosWave PrimaryChaosWave { get { return null; } }
        public static MiniMtfWave MiniMtfWave { get { return null; } }
        public static MiniChaosWave MiniChaosWave { get { return null; } }
    }

    public static class Round
    {
        public static bool IsRoundStarted { get { return false; } }
        public static bool IsLocked { get { return false; } set { } }
        public static bool IsLobbyLocked { get { return false; } set { } }
        public static void Start() { }
        public static void RestartSilently() { }
    }
}
