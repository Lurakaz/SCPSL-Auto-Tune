// Stub of the SCP:SL game types that appear in LabAPI signatures used by SLAutoTuneBench.
// Enums are deliberately EMPTY: the plugin must resolve every value by name at runtime
// (Enum.Parse against the real type), so no stub value can ever be compiled into it.
using System;
using System.Reflection;
[assembly: AssemblyVersion("0.0.0.0")]

public class ReferenceHub
{
}

public enum ItemType
{
}

namespace PlayerRoles
{
    public enum RoleTypeId : sbyte
    {
    }

    public enum RoleChangeReason : byte
    {
    }

    [Flags]
    public enum RoleSpawnFlags : byte
    {
    }
}

namespace MapGeneration
{
    public enum RoomName
    {
    }

    public enum FacilityZone
    {
    }
}

namespace InventorySystem.Items
{
    public enum ItemAddReason : byte
    {
    }
}

namespace Interactables.Interobjects.DoorUtils
{
    [Flags]
    public enum DoorDamageType : byte
    {
    }
}
