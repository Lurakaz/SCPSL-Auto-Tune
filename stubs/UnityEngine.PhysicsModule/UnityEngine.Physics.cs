// Stub of the parts of UnityEngine.PhysicsModule used by SLAutoTuneBench. Signatures match Unity 6 (checked against
// the game's IL2CPP metadata: every member below is present in the game build, so the server's Mono build has it).
using System.Reflection;
[assembly: AssemblyVersion("0.0.0.0")]

namespace UnityEngine
{
    public enum QueryTriggerInteraction
    {
        UseGlobal = 0,
        Ignore = 1,
        Collide = 2,
    }

    public struct RaycastHit
    {
        public Vector3 point { get { return default(Vector3); } set { } }
        public Vector3 normal { get { return default(Vector3); } set { } }
        public float distance { get { return 0; } set { } }
        public Collider collider { get { return null; } }
    }

    public class Collider : Component
    {
    }

    public class Rigidbody : Component
    {
        public bool isKinematic { get { return false; } set { } }
        public bool IsSleeping() { return false; }
    }

    public class Physics
    {
        public static bool Raycast(Vector3 origin, Vector3 direction, out RaycastHit hitInfo, float maxDistance, int layerMask, QueryTriggerInteraction queryTriggerInteraction) { hitInfo = default(RaycastHit); return false; }
        public static bool CheckCapsule(Vector3 start, Vector3 end, float radius, int layerMask, QueryTriggerInteraction queryTriggerInteraction) { return false; }
        public static bool Linecast(Vector3 start, Vector3 end, int layerMask, QueryTriggerInteraction queryTriggerInteraction) { return false; }
    }
}
