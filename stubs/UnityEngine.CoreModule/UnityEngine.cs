// Stub of the parts of UnityEngine.CoreModule used by SLAutoTuneBench. Signatures match Unity 6.
using System.Reflection;
[assembly: AssemblyVersion("0.0.0.0")]

namespace UnityEngine
{
    public struct Vector3
    {
        public float x;
        public float y;
        public float z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero { get { return default(Vector3); } }
        public static Vector3 up { get { return default(Vector3); } }
        public float magnitude { get { return 0; } }
        public Vector3 normalized { get { return default(Vector3); } }
        public static float Distance(Vector3 a, Vector3 b) { return 0; }
        public static Vector3 operator +(Vector3 a, Vector3 b) { return a; }
        public static Vector3 operator -(Vector3 a, Vector3 b) { return a; }
        public static Vector3 operator *(Vector3 a, float d) { return a; }
        public static Vector3 operator *(float d, Vector3 a) { return a; }
    }

    public struct Vector2
    {
        public float x;
        public float y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
    }

    public struct Quaternion
    {
        public float x;
        public float y;
        public float z;
        public float w;
        public static Quaternion identity { get { return default(Quaternion); } }
        public static Quaternion Euler(float x, float y, float z) { return default(Quaternion); }
        public static Vector3 operator *(Quaternion rotation, Vector3 point) { return point; }
    }

    public struct LayerMask
    {
        public static int NameToLayer(string layerName) { return 0; }
    }

    public class Object
    {
        public static void DontDestroyOnLoad(Object target) { }
        public static void Destroy(Object obj) { }
    }

    public class Component : Object
    {
        public GameObject gameObject { get { return null; } }
        public Transform transform { get { return null; } }
    }

    public class Transform : Component
    {
        public Vector3 position { get { return default(Vector3); } set { } }
        public Quaternion rotation { get { return default(Quaternion); } set { } }
        public Vector3 TransformPoint(Vector3 position) { return position; }
        public Vector3 InverseTransformPoint(Vector3 position) { return position; }
        public Vector3 TransformDirection(Vector3 direction) { return direction; }
    }

    public class Behaviour : Component
    {
        public bool enabled { get { return true; } set { } }
    }

    public class MonoBehaviour : Behaviour
    {
    }

    public sealed class GameObject : Object
    {
        public GameObject(string name) { }
        public T AddComponent<T>() where T : Component { return null; }
    }

    public class Time
    {
        public static float realtimeSinceStartup { get { return 0; } }
    }
}
