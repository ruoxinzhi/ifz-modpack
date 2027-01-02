// Minimal stand-ins for the game's external assemblies. They let the four real
// modpack/src/*.cs files run under a plain .NET 8 host, with no Unity/Mono game runtime.
// Only the APIs the modpack actually calls are implemented.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace UnityEngine
{
    public class Object
    {
        private bool _destroyed;
        public static object Found;
        public static readonly Dictionary<Type, Object[]> Registry = new Dictionary<Type, Object[]>();
        public static int FindObjectsOfTypeCalls;

        public static void Destroy(Object value)
        {
            if (!ReferenceEquals(value, null)) value._destroyed = true;
        }

        public static bool operator ==(Object left, Object right)
        {
            bool leftNull = ReferenceEquals(left, null) || left._destroyed;
            bool rightNull = ReferenceEquals(right, null) || right._destroyed;
            return leftNull || rightNull ? leftNull == rightNull : ReferenceEquals(left, right);
        }

        public static bool operator !=(Object left, Object right) { return !(left == right); }
        public static implicit operator bool(Object value) { return value != null; }
        public override bool Equals(object other) { return this == (other as Object); }
        public override int GetHashCode() { return base.GetHashCode(); }

        public static void DontDestroyOnLoad(Object o) { }
        public static T FindObjectOfType<T>() where T : Object { return Found as T; }
        public static Object[] FindObjectsOfType(Type t)
        {
            FindObjectsOfTypeCalls++;
            Object[] found;
            return Registry.TryGetValue(t, out found) ? found : new Object[0];
        }
        public static Object[] FindObjectsOfType(Type t, bool includeInactive)
        {
            FindObjectsOfTypeCalls++;
            Object[] found;
            return Registry.TryGetValue(t, out found) ? found : new Object[0];
        }
    }

    public class ScriptableObject : Object { }

    public static class Resources
    {
        // Test-side stand-in for Resources.FindObjectsOfTypeAll: keys are registered asset
        // types, values are the loaded instances of exactly that type.
        public static readonly Dictionary<Type, Object[]> All = new Dictionary<Type, Object[]>();

        public static Object[] FindObjectsOfTypeAll(Type t)
        {
            List<Object> result = new List<Object>();
            foreach (KeyValuePair<Type, Object[]> pair in All)
                if (t.IsAssignableFrom(pair.Key)) result.AddRange(pair.Value);
            return result.ToArray();
        }
    }

    public class Component : Object
    {
        public GameObject gameObject = new GameObject("stub");
        public Transform transform { get; set; } = new Transform();
    }

    public class Transform : Object
    {
        private Vector3 _position;
        private Vector3 _localPosition;
        public Vector3 position { get { return _position; } set { _position = value; } }
        public Vector3 localPosition { get { return _localPosition; } set { _localPosition = value; } }
        public Quaternion rotation { get; set; } = Quaternion.identity;
        public Vector3 localScale { get; set; } = new Vector3(1f, 1f, 1f);
        public Vector3 eulerAngles { get { return rotation.eulerAngles; } set { rotation = Quaternion.Euler(value.x, value.y, value.z); } }
        public Transform parent { get; private set; }
        public void SetParent(Transform value, bool worldPositionStays = true) { parent = value; }
    }

    public struct Quaternion
    {
        public float x, y, z, w;
        private Vector3 _euler;
        public Quaternion(float x, float y, float z, float w)
        { this.x = x; this.y = y; this.z = z; this.w = w; _euler = new Vector3(); }
        public static Quaternion identity { get { return new Quaternion(0f, 0f, 0f, 1f); } }
        public Vector3 eulerAngles { get { return _euler; } }
        public static Quaternion Euler(float x, float y, float z)
        { Quaternion value = identity; value._euler = new Vector3(x, y, z); return value; }
    }

    public class Behaviour : Component { }

    public class MonoBehaviour : Behaviour
    {
        public object StartCoroutine(IEnumerator routine) { return null; }
    }

    public enum PrimitiveType { Sphere, Capsule, Cylinder, Cube, Plane, Quad }

    public class GameObject : Object
    {
        private readonly System.Collections.Generic.List<Component> _components =
            new System.Collections.Generic.List<Component>();
        public string name;
        public int layer;
        public Transform transform { get; private set; } = new Transform();
        public GameObject(string n) { name = n; }
        public T AddComponent<T>() where T : Component, new()
        {
            var component = new T { gameObject = this, transform = transform };
            _components.Add(component);
            return component;
        }
        public Component AddComponent(Type type)
        {
            var component = Activator.CreateInstance(type) as Component;
            if (component == null) return null;
            component.gameObject = this; component.transform = transform;
            _components.Add(component);
            return component;
        }
        public T GetComponent<T>() where T : Component
        {
            for (int i = 0; i < _components.Count; i++)
                if (_components[i] is T) return (T)_components[i];
            return null;
        }
        public static GameObject CreatePrimitive(PrimitiveType type)
        {
            var gameObject = new GameObject(type.ToString());
            gameObject.AddComponent<MeshRenderer>();
            gameObject.AddComponent<Collider>();
            return gameObject;
        }
    }

    public class Collider : Component { public bool enabled = true; }
    public class MeshRenderer : Renderer { }
    public class Renderer : Component
    {
        public Material material { get; set; } = new Material(Shader.Find("stub"));
        public Material sharedMaterial { get { return material; } set { material = value; } }
    }
    public class Shader : Object
    {
        public string name;
        public static Shader Find(string name) { return string.IsNullOrEmpty(name) ? null : new Shader { name = name }; }
    }
    public class Material : Object
    {
        public Shader shader;
        public Color color;
        public Material(Shader shader) { this.shader = shader; }
        public void EnableKeyword(string keyword) { }
    }

    public static class LayerMask
    {
        // Real layer indices come from the game's TagManager; the stub only needs distinct,
        // non-negative ids so BuildPatches.OnlyRoadOverlap can compare them.
        public static int NameToLayer(string name)
        {
            if (name == "Road") return 29;
            if (name == "Blockade") return 30;
            if (name == "Building") return 6;
            if (name == "Tower") return 7;
            return -1;
        }
    }

    public class WaitForSeconds
    {
        public WaitForSeconds(float seconds) { }
    }

    public enum RuntimeInitializeLoadType
    {
        AfterSceneLoad, BeforeSceneLoad, AfterAssembliesLoaded,
        BeforeSplashScreen, SubsystemRegistration
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class RuntimeInitializeOnLoadMethodAttribute : Attribute
    {
        public RuntimeInitializeOnLoadMethodAttribute() { }
        public RuntimeInitializeOnLoadMethodAttribute(RuntimeInitializeLoadType t) { }
    }

    public static class Application
    {
        public static string version { get; set; } = "";
        public static string dataPath = "";
        public static string persistentDataPath = "";
        public static int targetFrameRate = -1;
    }

    public static class PlayerPrefs
    {
        public static readonly Dictionary<string, int> Ints = new Dictionary<string, int>();
        public static bool HasKey(string k) { return Ints.ContainsKey(k); }
        public static int GetInt(string k) { return GetInt(k, 0); }
        public static int GetInt(string k, int fallback)
        {
            int v;
            return Ints.TryGetValue(k, out v) ? v : fallback;
        }
        public static void SetInt(string k, int v) { Ints[k] = v; }
        public static void DeleteKey(string k) { Ints.Remove(k); }
        public static void Save() { }
    }

    public static class QualitySettings
    {
        public static int vSyncCount = 1;
        public static float lodBias = 1.5f;
        public static int maximumLODLevel = 0;
        public static float shadowDistance = 150f;
        public static int antiAliasing = 4;
    }

    public static class Mathf
    {
        public static int Clamp(int v, int a, int b) { return v < a ? a : (v > b ? b : v); }
        public static float Clamp(float v, float a, float b) { return v < a ? a : (v > b ? b : v); }
        public static int Max(int a, int b) { return a > b ? a : b; }
        public static float Max(float a, float b) { return a > b ? a : b; }
        public static int Min(int a, int b) { return a < b ? a : b; }
        public static float Min(float a, float b) { return a < b ? a : b; }
        public static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
        public static float Abs(float v) { return v < 0f ? -v : v; }
    }

    public struct Vector3
    {
        public float x, y, z;
        public float magnitude { get { return (float)Math.Sqrt(x * x + y * y + z * z); } }
        public Vector3 normalized
        {
            get
            {
                float length = magnitude;
                return length > 1e-5f ? new Vector3(x / length, y / length, z / length) : new Vector3();
            }
        }
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero { get { return new Vector3(0f, 0f, 0f); } }
        public static float Distance(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x, dy = a.y - b.y, dz = a.z - b.z;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }

    public struct Color
    {
        public float r, g, b, a;
        public Color(float red, float green, float blue, float alpha = 1f)
        { r = red; g = green; b = blue; a = alpha; }
        public static Color gray { get { return new Color(.5f, .5f, .5f); } }
    }

    public struct Vector2
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
    }

    /// <summary>Only the Rect surface the build layer touches: containment tests for map bounds.</summary>
    public struct Rect
    {
        public float x, y, width, height;
        public Rect(float x, float y, float width, float height)
        {
            this.x = x; this.y = y; this.width = width; this.height = height;
        }

        public float xMin { get { return x; } }
        public float yMin { get { return y; } }
        public float xMax { get { return x + width; } }
        public float yMax { get { return y + height; } }

        public bool Contains(Vector2 p)
        {
            return p.x >= x && p.x <= x + width && p.y >= y && p.y <= y + height;
        }

        public bool Contains(Rect r)
        {
            return r.x >= x && r.y >= y && r.x + r.width <= x + width && r.y + r.height <= y + height;
        }
    }

    public static class Time
    {
        public static int frameCount;
        public static float time;
        public static float unscaledDeltaTime;
        public static float unscaledTime;
    }

    public static class Random
    {
        // Deterministic by default so tests never flake; tests may set Value explicitly.
        public static float Value = 0f;
        public static float value { get { return Value; } }
    }

    public static class Debug
    {
        public static readonly List<string> Messages = new List<string>();
        public static void Log(object message) { Messages.Add(message == null ? "" : message.ToString()); }
    }

    public enum KeyCode
    {
        None = 0, Escape = 27,
        Alpha1 = 49, Alpha2 = 50, Alpha3 = 51, Alpha4 = 52,
        A = 65, B = 66, D = 68, E = 69, F = 70, H = 72, I = 73, J = 74, K = 75, M = 77, N = 78, O = 79, R = 82, T = 84, V = 86,
        G = 71, X = 88, LeftBracket = 91, RightBracket = 93,
        RightAlt = 307, LeftAlt = 308,
        Alpha0 = 48, C = 67, LeftArrow = 276, RightArrow = 277,
        UpArrow = 273, DownArrow = 274, Return = 10, Enter = 13, KeypadEnter = 271
    }

    public static class Input
    {
        public static string compositionString { get; set; } = "";
        public static KeyCode Released;
        public static bool GetKeyUp(KeyCode key) { return key == Released; }
        // Test-side stand-in: tests set Down[KeyCode.Alpha1] = true and call DecisionPanel.Tick().
        public static readonly Dictionary<KeyCode, bool> Down = new Dictionary<KeyCode, bool>();
        public static bool GetKeyDown(KeyCode key)
        {
            bool v;
            return Down.TryGetValue(key, out v) && v;
        }

        public static bool GetKey(KeyCode key)
        {
            bool v;
            return Down.TryGetValue(key, out v) && v;
        }
    }
}

namespace UnityEngine.Rendering
{
    public static class OnDemandRendering
    {
        public static int renderFrameInterval { get; set; } = 1;
    }
}

namespace HarmonyLib
{
    public sealed class CodeInstruction
    {
        public System.Reflection.Emit.OpCode opcode;
        public object operand;
        public CodeInstruction(System.Reflection.Emit.OpCode opcode, object operand = null)
        { this.opcode = opcode; this.operand = operand; }
    }
    public sealed class HarmonyMethod
    {
        public MethodInfo Method;
        public HarmonyMethod(MethodInfo m) { Method = m; }
    }

    public sealed class Harmony
    {
        public string Id { get; private set; }
        // Real Harmony.UnpatchAll(id) only removes that owner's patches, so the stub has to be
        // id-scoped too - otherwise BehaviourPatches.Apply / GameplayPatches.Apply would wipe
        // each other's bookkeeping and the "N patches active" assertions would be meaningless.
        public static readonly HashSet<string> Active = new HashSet<string>();
        public static int PatchCalls;
        public static int UnpatchCalls;
        public static Func<MethodBase, Exception> PatchFailure;
        public static Action<MethodBase, MethodInfo> PrefixInstalled;

        public Harmony(string id) { Id = id; }

        public void Patch(MethodBase original, HarmonyMethod prefix, HarmonyMethod postfix,
            HarmonyMethod transpiler = null, HarmonyMethod finalizer = null)
        {
            PatchCalls++;
            Exception failure = PatchFailure == null ? null : PatchFailure(original);
            if (failure != null) throw failure;
            if (prefix != null) PrefixInstalled?.Invoke(original, prefix.Method);
            Active.Add(Id + "|" + original.DeclaringType.FullName + "." + original.Name
                       + "|" + (prefix != null) + "|" + (postfix != null));
        }

        public void UnpatchAll(string id)
        {
            UnpatchCalls++;
            string tag = id + "|";
            List<string> remove = new List<string>();
            foreach (string key in Active)
                if (key.StartsWith(tag, StringComparison.Ordinal)) remove.Add(key);
            foreach (string key in remove) Active.Remove(key);
        }

        public static int CountFor(string id)
        {
            string tag = id + "|";
            int n = 0;
            foreach (string key in Active)
                if (key.StartsWith(tag, StringComparison.Ordinal)) n++;
            return n;
        }
    }
}

namespace Controllers.Time
{
    // The real TimeController.DayOfYearInGame is an INSTANCE property; WeatherController holds
    // the live instance in _timeController. This stand-in exercises that reflection path.
    public class TimeControllerState { public int DayOfYearInGame; }
}

namespace Gameplay.Units.Characters
{
    // Mirrors the game's official per-character update divider (vanilla MaxFrames = 15).
    public static class UpdateFrameProvider
    {
        public static int MaxFrames = 15;
    }
}

namespace Gameplay.Units.Characters
{
    // The vanilla view-range consumer: Character.CalculateViewRange folds the day/night
    // base and the per-height structure bonus; the overwatch postfix multiplies the result.
    public class CharactersConfig
    {
        public float BaseView = 100f;

        public float CalculateViewRange(Character character, float terrainBonus, float skillModifer)
        {
            float structureBonus = character != null && character.Enterable != null
                ? character.Enterable.InsideViewRadiusModifier
                : 0f;
            return BaseView * (1f + structureBonus + terrainBonus);
        }
    }
}

namespace Gameplay.Units.Movements
{
    // Real Movement.Repath() is the A* entry point; the stub just records calls so the
    // debounce prefix can be asserted against a live instance.
    public class Movement
    {
        public int RepathCalls;
        public void Repath() { RepathCalls++; }
    }
}

// Stage 18: minimal stand-ins for the real agricultural chain. SolarTermPatches resolves
// these types by NAME, so the harness can assert the patches attached to genuine methods.
namespace Data.Resorces
{
    public class ResourceData
    {
        private Gameplay.GameResources.ResourceID _type;
        public float BaseTradeValue { get; set; }
        public Gameplay.GameResources.ResourceID ResourceType { get { return _type; } }
        public ResourceData(Gameplay.GameResources.ResourceID type) { _type = type; }
    }
}

namespace Gameplay.Rebuilding
{
    public class Structure
    {
        public object _objectAppearance;

        // Stage 26 overwatch: the real Structure.GetHeight() feeds the vanilla view-range
        // curve; the postfix reflects these members, so the stub carries them too.
        public float HeightMeters;
        public float InsideViewRadiusModifier;
        public float GetHeight() { return HeightMeters; }
    }

    // Mirrors Gameplay/Rebuilding/BuildBlockReason.cs - order matters, it is the enum the
    // game's own validators hand back through `out BuildBlockReason`.
    public enum BuildBlockReason
    {
        None,
        TooCloseToOther,
        InvalidSlope,
        OverlappingOther,
        OutsideOfMap,
        InWater,
        InsideBuilding,
        OnRoad,
        WaterAreaOnGround,
        ResourceDepleted
    }

    /// <summary>
    /// Stand-in for the real base class: it first checks its own rule (slope), then delegates to
    /// MapObjectValidator. That two-stage shape is what the build layer patches, so the harness
    /// can assert both hooks independently.
    /// </summary>
    public class ValidatableStructure : Gameplay.ObjectOnMap.IValidationSubject
    {
        public static bool StubSlopeValid = true;
        public static BuildBlockReason StubOwnReason = BuildBlockReason.None;

        protected Gameplay.ObjectOnMap.MapObjectValidator MapObjectValidator;

        public ValidatableStructure()
        {
            MapObjectValidator = new Gameplay.ObjectOnMap.MapObjectValidator(this);
        }

        public virtual bool IsInValidPosition(out BuildBlockReason buildBlockReason,
            List<UnityEngine.Collider> exclude = null)
        {
            if (!IsTerrainSlopeValid())
            {
                buildBlockReason = StubOwnReason == BuildBlockReason.None
                    ? BuildBlockReason.InvalidSlope
                    : StubOwnReason;
                return false;
            }
            return MapObjectValidator.IsInValidPosition(out buildBlockReason, exclude);
        }
        public bool IsTerrainSlopeValid() { return StubSlopeValid; }
        private bool IsInCorrectDistanceFromOtherStructures(out BuildBlockReason reason)
        { reason = BuildBlockReason.None; return true; }
    }
}

namespace Gameplay.ObjectOnMap
{
    public interface IValidationSubject { }

    /// <summary>
    /// Mirrors the real validator's public surface. StubResult/StubReason let a test drive the
    /// postfix through every BuildBlockReason branch without a Unity physics scene.
    /// </summary>
    public class MapObjectValidator
    {
        public static bool StubResult = true;
        public static Gameplay.Rebuilding.BuildBlockReason StubReason =
            Gameplay.Rebuilding.BuildBlockReason.None;
        public static int StubOverlapCount;
        public static int StubOverlapLayer = -1;

        private readonly IValidationSubject _subject;

        public MapObjectValidator(IValidationSubject subject) { _subject = subject; }

        public bool IsInValidPosition(out Gameplay.Rebuilding.BuildBlockReason buildBlockReason,
            List<UnityEngine.Collider> exclude = null)
        {
            buildBlockReason = StubResult
                ? Gameplay.Rebuilding.BuildBlockReason.None
                : StubReason;
            return StubResult;
        }

        public UnityEngine.Collider[] GetOverlappedCollider(out int overlappedObjectsCount)
        {
            overlappedObjectsCount = StubOverlapCount;
            UnityEngine.Collider[] result =
                new UnityEngine.Collider[Math.Max(1, StubOverlapCount)];
            for (int i = 0; i < StubOverlapCount; i++)
                result[i] = new UnityEngine.Collider
                {
                    gameObject = new UnityEngine.GameObject("c") { layer = StubOverlapLayer }
                };
            return result;
        }

        private bool IsInMapBound(Utilities.ValueTypes.BoundingBox boundingBox) { return true; }
        private bool IsBlockingConstruction(UnityEngine.Collider c) { return true; }
        public bool IsInWater(Utilities.ValueTypes.BoundingBox boundingBox) { return true; }
        public bool IsOnWater(object nodesCache) { return true; }
        public bool IsInsideBuilding(object nodesCache) { return true; }
    }
}

namespace Utilities.ValueTypes
{
    public struct BoundingBox
    {
        public UnityEngine.Rect RectValue;
        public UnityEngine.Rect AsRect() { return RectValue; }
    }
}

namespace MapEssentials
{
    public sealed class TerrainMapper
    {
        public float TerrainHeight;
        public bool ThrowOnSample;
        public float GetTerrainHeight(UnityEngine.Vector3 position)
        {
            if (ThrowOnSample) throw new InvalidOperationException("terrain unavailable");
            return TerrainHeight;
        }
    }

    public static class Map
    {
        public static System.Threading.Tasks.Task Generate() => System.Threading.Tasks.Task.CompletedTask;
        public static object Coordinate { get; set; }
        public static UnityEngine.Rect RawBound;
        public static UnityEngine.Rect Bound;
        public static TerrainMapper Mapper { get; set; }
    }
}

namespace Settings
{
    public sealed class SettingsApplier { public void Apply(bool init = false) { } }
    public enum TemperatureUnits { Celsius, Fahrenheit }

    public sealed class GameSettings
    {
        public static GameSettings Instance { get; } = new GameSettings();
        public TemperatureUnits Temperature { get; set; }
    }
}

namespace GameInput
{
    public class DefaultGameCursor
    {
        public virtual void OnReleasedPrimary(float holdTime) { }
        public virtual void OnReleasedSecondary(float holdTime) { }
    }
}

namespace Gameplay.Units.Cursors
{
    public sealed class SquadCursor : GameInput.DefaultGameCursor
    {
        public override void OnReleasedPrimary(float holdTime) { }
        public override void OnReleasedSecondary(float holdTime) { }
    }

    public sealed class SquadWeaponCursor : GameInput.DefaultGameCursor
    {
        public override void OnReleasedPrimary(float holdTime) { }
        public override void OnReleasedSecondary(float holdTime) { }
    }
}

namespace Gameplay.Rebuilding.CustomBuildings
{
    public enum InvalidReason
    {
        None, WallSize, NodesNumber, Angels, Intersection, MinSize, MaxSize,
        Colliding, NodesDistance, Position, Slope
    }

    public class CustomBuildingData
    {
        public static string StubReason = "None";

        public InvalidReason InValidReason { get; private set; }

        private void TestIsValid()
        {
            InValidReason = (InvalidReason)Enum.Parse(typeof(InvalidReason), StubReason);
        }

        public void RunTestIsValid() { TestIsValid(); }
        private bool IsSlopeCorrect() { return true; }
        private bool ArePointsOnGround() { return true; }
        private bool FilterWaterTag(object node) { return true; }
    }
}

namespace Gameplay.Rebuilding.Walls
{
    public class WallConstructor
    {
        public static bool StubValid = true;
        public bool IsValid() { return StubValid; }
        public bool IsValid(out Gameplay.Rebuilding.BuildBlockReason reason)
        { reason = Gameplay.Rebuilding.BuildBlockReason.None; return StubValid; }
    }
}

namespace Gameplay.Rebuilding.Farmlands
{
    public class FarmlandAppearance { }
    public class GreenhouseAppearance : FarmlandAppearance { }
    public class Farmland : Gameplay.Rebuilding.Structure { }
}

namespace Gameplay.Production
{
    public class ProductionWork
    {
        public Gameplay.Rebuilding.Structure Structure;
        public float GetCurrentTemperatureEfficiency() { return 1f; }
        public bool CanExecute() { return true; }
        private bool CanStoreProductionProfit() { return true; }
        private void ProduceResources(ProductionData productionData) { }
    }
}

public class ProductionData
{
    public List<KeyValuePair<Data.Resorces.ResourceData, float>> GetProfitPairs()
    {
        return new List<KeyValuePair<Data.Resorces.ResourceData, float>>();
    }
}

// Stage 22 stand-ins: the decoy layer reflects into these shapes at runtime.
namespace Gameplay.Units.Enemy
{
    public enum TargetType { None, Human }
    public enum CharacterDefenceType { None, Human }
}

namespace Gameplay.Core
{
    public class OpponentsContainer
    {
        public readonly HashSet<object> TargetedBy = new HashSet<object>();
    }
}

namespace Gameplay.Units.Interfaces
{
    public interface IGroup { }
    public interface ITargetable
    {
        Gameplay.Core.OpponentsContainer OpponentsContainer { get; }
        int OpponentNumber { get; }
        Gameplay.Units.Enemy.TargetType TargetType { get; }
        Gameplay.Units.Enemy.CharacterDefenceType DefenceType { get; }
        bool IsWorker { get; }
        UnityEngine.Vector3 Position { get; }
        bool CanBeTargeted(IGroup group);
    }
}

namespace Gameplay.Units.Enemy
{
    public class TargetHandler
    {
        public object LastTarget;
        private object _absoluteTarget;
        public object Target { get { return LastTarget; } }
        public bool LastTemporary = true;
        public bool LastCanBeInterrupt = true;

        public void SetTarget(object value, bool temporary = true, bool canBeInterrupt = true)
        {
            if (!temporary) _absoluteTarget = value;
            LastTarget = value ?? _absoluteTarget;
            LastTemporary = temporary;
            LastCanBeInterrupt = canBeInterrupt;
        }
    }
}

namespace Gameplay.Units
{
    public class Group : UnityEngine.MonoBehaviour
    {
        private void HandleShowGroupCharacters(System.Collections.Generic.IReadOnlyList<Gameplay.Units.Characters.Character> characters) { }
        public event System.Action<Group> OnEmpty;
        public string Id { get; set; }
        public string Type { get; set; }
        public UnityEngine.Vector3 StubPos;
        public bool StubEmpty;
        public UnityEngine.Vector3 LastMoveTarget;
        public int MoveCount;
        public Gameplay.Units.Enemy.TargetHandler StubHandler =
            new Gameplay.Units.Enemy.TargetHandler();
        public Gameplay.Units.Player.OrdersHandlers OrdersHandlers { get; } =
            new Gameplay.Units.Player.OrdersHandlers();

        public UnityEngine.Vector3 Position { get { return StubPos; } }
        public bool IsEmpty() { return StubEmpty; }
        public void MoveTo(UnityEngine.Vector3 position)
        {
            LastMoveTarget = position;
            MoveCount++;
        }
        public void Retire() { OnEmpty?.Invoke(this); }
        public Gameplay.Units.Enemy.TargetHandler TargetHandler { get { return StubHandler; } }
    }

    public class SquadsController
    {
        public readonly System.Collections.Generic.List<Group> StubSquads =
            new System.Collections.Generic.List<Group>();
        public System.Collections.Generic.IReadOnlyList<Group> Squads { get { return StubSquads; } }
        public readonly System.Collections.Generic.List<Group> StubSelected =
            new System.Collections.Generic.List<Group>();

        public System.Collections.Generic.IReadOnlyList<Group> SelectedSquads
        {
            get { return StubSelected; }
        }
        public int SquadDecreases;
        public void DecreaseMaxSquadCount(object structure) { SquadDecreases++; }
    }

    public sealed class SquadCreatorController
    {
        public readonly System.Collections.Generic.List<object> StructuresWithSquadCreator =
            new System.Collections.Generic.List<object>();
        public int SquadCreatorRemovals;
        public void RemoveStructureWithSquadCreator(object structure)
        {
            if (StructuresWithSquadCreator.Remove(structure)) SquadCreatorRemovals++;
        }
    }
}

namespace Gameplay.Units.Player
{
    public sealed class OrdersHandlers
    {
        public Gameplay.Units.Orders.MoveOrder LastOrder;
        public bool LastClearOrders, LastOverrideClearByShifting, LastCheckLoop;
        public int ClearCalls;
        public bool GiveOrder(Gameplay.Units.Orders.MoveOrder order, bool clearOrders,
            bool overrideClearByShifting, bool checkLoop)
        {
            LastOrder = order; LastClearOrders = clearOrders;
            LastOverrideClearByShifting = overrideClearByShifting; LastCheckLoop = checkLoop;
            return true;
        }
        public void ClearOrders() { ClearCalls++; }
    }
}

namespace Gameplay.Units.Swarms
{
    public sealed class ExpeditionMovementStub
    {
        private readonly Swarm _swarm;
        public int Teleports;
        public ExpeditionMovementStub(Swarm swarm) { _swarm = swarm; }
        public void Teleport(UnityEngine.Vector3 position)
        { Teleports++; _swarm.transform.position = position; }
    }

    public class Swarm : UnityEngine.MonoBehaviour
    {
        /// <summary>Stands in for HqController.MainHeadquarter - Add() aims groups at it.</summary>
        public static readonly object StubHq = new object();

        // Private on purpose: DecoyPatches resolves it with NonPublic|Instance reflection.
        private readonly System.Collections.Generic.List<Gameplay.Units.Group> _groups =
            new System.Collections.Generic.List<Gameplay.Units.Group>();
        private readonly System.Collections.Generic.List<Gameplay.Units.Virtual.VirtualGroup> _virtualGroups =
            new System.Collections.Generic.List<Gameplay.Units.Virtual.VirtualGroup>();

        public UnityEngine.Transform StubTransform = new UnityEngine.Transform();
        public string Id { get; set; }
        private readonly ExpeditionMovementStub _movement;
        public Swarm() { _movement = new ExpeditionMovementStub(this); }
        public ExpeditionMovementStub Movement { get { return _movement; } }
        public class Factory
        {
            public readonly System.Collections.Generic.List<Swarm> Created = new System.Collections.Generic.List<Swarm>();
            public Swarm Create(string id)
            {
                var swarm = new Swarm { Id = id }; Created.Add(swarm); return swarm;
            }
        }
        public System.Collections.Generic.IReadOnlyList<Gameplay.Units.Group> Groups { get { return _groups; } }
        public System.Collections.Generic.IReadOnlyList<Gameplay.Units.Virtual.VirtualGroup> VirtualGroups
        {
            get { return _virtualGroups; }
        }

        public void AddVirtual(Gameplay.Units.Virtual.VirtualGroup group)
        {
            _virtualGroups.Add(group);
        }

        public void Add(Gameplay.Units.Virtual.VirtualGroup group)
        {
            // Native Swarm.Add(VirtualGroup) refuses additions after physical groups.
            if (_groups.Count == 0) AddVirtual(group);
        }

        public void Add(Gameplay.Units.Group group)
        {
            group.TargetHandler.SetTarget(StubHq, false, true);
            _groups.Add(group);
        }

        public void StartAttackingHq()
        {
            for (int i = 0; i < _groups.Count; i++)
                _groups[i].TargetHandler.SetTarget(StubHq, false, true);
        }

        public int StubGroupCount { get { return _groups.Count; } }
    }
}

namespace Gameplay.Units.Virtual
{
    public class VirtualGroup : UnityEngine.MonoBehaviour
    {
        public string ID { get; set; }
        public string Type { get; set; }
        public readonly System.Collections.Generic.List<object> StubCharacters =
            new System.Collections.Generic.List<object>();
        public System.Collections.Generic.IReadOnlyList<object> ICharacters { get { return StubCharacters; } }
        public bool Retired;
        public void KillAllCharacters(Gameplay.Units.SubtractionHpReason reason = Gameplay.Units.SubtractionHpReason.None)
        { StubCharacters.Clear(); Retired = true; }
    }
}

namespace UI
{
    // The load-speed layer only calls the game's own public skip switch.
    public class LoadingScreenCanvas : UnityEngine.MonoBehaviour
    {
        public static int SkipCalls;
        public int IntroPlayed;

        public void MarkIntroToBeSkipped() { SkipCalls++; }

        public void PlayIntro(System.Action onFinish)
        {
            IntroPlayed++;
            if (onFinish != null) onFinish();
        }
    }
}

namespace ZenjectExtensions.Installers
{
    public static class ScenesManager
    {
        public static bool IsSceneSwitching;
        public static bool IsMainSceneActive { get; set; } = true;
    }

    // The game's own "a run is underway" switch - the mod reads it (static field) to defer
    // HUD creation until the player actually enters a game.
    public class GameInitializer
    {
        public static bool IsGameStarted;
        public static int Padding { get; set; } = 1;
        public static int ExpeditionSize { get; set; } = 9;
    }
}

// ---------------------------------------------------------------------------
// Load-speed loader chain (Stage 24). Name-for-name mirrors of the real
// reflection targets so FindType resolves them inside the host: MapData /
// FileReader / UnityTile / IdAssigner and the serializer fields. Before this
// chain existed the parallel loader was never armed in the harness (the Stage
// 22 comment said so), which is exactly how a real-machine-only stall shipped.
// ---------------------------------------------------------------------------

namespace MapOperator.Runtime.Providers.IO
{
    public static class FileReader
    {
        public static int Reads;
        public static bool FailNextRead;
        public static readonly System.Collections.Generic.Dictionary<string, byte[]> Files =
            new System.Collections.Generic.Dictionary<string, byte[]>();

        public static async System.Threading.Tasks.Task<byte[]> LoadFromDiskAsync(
            object cacheParameters, string fileName, System.Threading.CancellationToken token)
        {
            Reads++;
            if (FailNextRead)
            {
                FailNextRead = false;
                throw new System.IO.IOException("simulated disk failure");
            }
            byte[] data;
            Files.TryGetValue(fileName, out data);
            await System.Threading.Tasks.Task.Yield();
            return data;
        }
    }
}

namespace MapOperator.Runtime.Data
{
    public class IdAssigner
    {
        public static int Creations;
        public static bool FailNextGetHighestId;
        public int Calls;

        public IdAssigner() { Creations++; }

        public void GetHighestId(object dataTile)
        {
            Calls++;
            if (FailNextGetHighestId)
            {
                FailNextGetHighestId = false;
                throw new System.InvalidOperationException("simulated id failure");
            }
        }
    }

    public class DataTile
    {
        public int IdsCleared;
        public void ClearAddedObjectsID() { IdsCleared++; }
    }

    public interface IDataTileSerializer
    {
        System.Threading.Tasks.Task<object> Deserialize(byte[] data,
            System.Threading.CancellationToken token);
    }

    public class MessagePackDataTileSerializer : IDataTileSerializer
    {
        public static int Calls;
        public static bool FailNext;
        public async System.Threading.Tasks.Task<object> Deserialize(byte[] data,
            System.Threading.CancellationToken token)
        {
            Calls++;
            if (FailNext)
            {
                FailNext = false;
                throw new System.IO.InvalidDataException("simulated deserialize failure");
            }
            await System.Threading.Tasks.Task.Yield();
            return new DataTile();
        }
    }

    public class JsonDataTileSerializer : IDataTileSerializer
    {
        public static int Calls;
        public static bool FailNext;
        public async System.Threading.Tasks.Task<object> Deserialize(byte[] data,
            System.Threading.CancellationToken token)
        {
            Calls++;
            if (FailNext)
            {
                FailNext = false;
                throw new System.IO.InvalidDataException("simulated deserialize failure");
            }
            await System.Threading.Tasks.Task.Yield();
            return new DataTile();
        }
    }

    public class CacheParameters
    {
        public string GetCachePath() { return "cache-root"; }
        public string GetFileName(string tile, string extension) { return tile + "." + extension; }
        public string GetFileName(string tile) { return tile + ".bin"; }
        public bool FileExists(string name)
        {
            return MapOperator.Runtime.Providers.IO.FileReader.Files.ContainsKey(name);
        }
    }

    public class TileGridStub : System.Collections.IEnumerable
    {
        private readonly System.Collections.Generic.List<MapOperator.Runtime.Geography.Tiles.UnityTile>
            _tiles = new System.Collections.Generic.List<MapOperator.Runtime.Geography.Tiles.UnityTile>();

        public int TilesCount { get { return _tiles.Count; } }
        public void Add(MapOperator.Runtime.Geography.Tiles.UnityTile tile) { _tiles.Add(tile); }
        public System.Collections.IEnumerator GetEnumerator() { return _tiles.GetEnumerator(); }
    }

    public class MapData
    {
        public int Cleared;
        public readonly System.Collections.Generic.List<object> Added =
            new System.Collections.Generic.List<object>();
        public static int VanillaRuns;

        private readonly IDataTileSerializer _byteDataTileSerializer = new MessagePackDataTileSerializer();
        private readonly IDataTileSerializer _jsonDataTileSerializer = new JsonDataTileSerializer();

        public readonly System.Collections.Generic.Dictionary<string, object> ObjectsInTiles =
            new System.Collections.Generic.Dictionary<string, object>();

        public TileGridStub TileGrid { get; private set; }
        private IdAssigner IdAssigner { get; set; }

        public void Clear()
        {
            Cleared++;
            Added.Clear();
            ObjectsInTiles.Clear();
        }

        private void Add(DataTile dataTile) { Added.Add(dataTile); }

        // The vanilla method the prefix replaces; the parameter names are the Harmony contract.
        public async System.Threading.Tasks.Task<bool> LoadFromFile(TileGridStub tileGrid,
            CacheParameters cacheParameters, System.Threading.CancellationToken token,
            bool reassignID = false, System.Action<float> progressUpdated = null)
        {
            VanillaRuns++;
            Clear();
            TileGrid = tileGrid;
            IdAssigner = new IdAssigner();
            await System.Threading.Tasks.Task.Yield();
            return true;
        }
    }
}

namespace MapOperator.Runtime.Geography.Tiles
{
    public class GoogleTile
    {
        private readonly string _name;
        public GoogleTile(string name) { _name = name; }
        public override string ToString() { return _name; }
    }

    public class UnityTile
    {
        public GoogleTile GoogleTile { get; set; }
    }
}

// ---------------------------------------------------------------------------
// Download retry chain (Stage 25): name-for-name mirror of the game's single
// download funnel, RequestsDispatcher.GetResponse. The stub can inject the
// transient-failure / permanent-failure / cancellation scenarios.
// ---------------------------------------------------------------------------

namespace MapOperator.Runtime.Providers.Downloaders
{
    public class URLRequest { }

    public class Response
    {
        public readonly string Tag;
        public Response(string tag) { Tag = tag; }
    }

    public class RequestsDispatcher
    {
        public static int Calls;
        public static int FailNext;       // first N calls fault, then succeed
        public static bool FailAlways;    // every call faults

        public async System.Threading.Tasks.Task<Response> GetResponse(URLRequest request,
            System.Threading.CancellationToken token)
        {
            Calls++;
            if (token.IsCancellationRequested)
                throw new System.OperationCanceledException(token);
            if (FailNext > 0)
            {
                FailNext--;
                throw new InvalidOperationException("simulated download failure");
            }
            if (FailAlways)
                throw new InvalidOperationException("simulated download failure");
            await System.Threading.Tasks.Task.Yield();
            return new Response("ok");
        }
    }
}


// ---------------------------------------------------------------------------
// Trade pricing chain (Stage 28) + tower doctrine (Stage 27). Name-for-name
// mirrors of the real reflection targets.
// ---------------------------------------------------------------------------

namespace Data.Resorces
{
    public class ResourcesDataContainer
    {
        public ResourceData[] Resources =
        {
            new ResourceData(Gameplay.GameResources.ResourceID.res_wood) { BaseTradeValue = 1f },
            new ResourceData(Gameplay.GameResources.ResourceID.res_food_rations) { BaseTradeValue = 1f },
        };

        public ResourceData GetResourceDataByType(Gameplay.GameResources.ResourceID id)
        {
            foreach (ResourceData d in Resources)
                if (d.ResourceType == id) return d;
            return null;
        }
    }
}

namespace Gameplay.GameResources
{
    public class ResourcesContainer
    {
        public System.Collections.Generic.Dictionary<Gameplay.GameResources.ResourceID, float> Resources =
            new System.Collections.Generic.Dictionary<Gameplay.GameResources.ResourceID, float>();
        public float SpaceLeftInCrates;
    }
}

namespace Trade
{
    public enum OfferType { Unacceptable, Acceptable, Generous, NoSpace, Canceled, ThreatenHostile, Empty }

    public class VendorConfig
    {
        public static float LastRatio;

        public OfferType GetOfferType(float ratio)
        {
            LastRatio = ratio;
            if (ratio >= 1.5f) return OfferType.Generous;
            if (ratio >= 0.8f) return OfferType.Acceptable;
            return OfferType.Unacceptable;
        }
    }

    public class TradingController
    {
        private object _currentContractor;
        private Gameplay.GameResources.ResourcesContainer _vendorOffer;
        private void UpdateOffer(bool force = false) { }
    }

    public class TradeHelper
    {
        private readonly Data.Resorces.ResourcesDataContainer _resourcesDataContainer;
        private readonly VendorConfig _vendorConfig;

        public TradeHelper(Data.Resorces.ResourcesDataContainer resourcesDataContainer,
            VendorConfig vendorConfig)
        {
            _resourcesDataContainer = resourcesDataContainer;
            _vendorConfig = vendorConfig;
        }

        // The vanilla formula, mirrored: value the two containers, map the ratio.
        public OfferType GetAttractiveness(Gameplay.GameResources.ResourcesContainer player, Gameplay.GameResources.ResourcesContainer contractor)
        {
            float playerSum = 0f, vendorSum = 0f;
            foreach (System.Collections.Generic.KeyValuePair<Gameplay.GameResources.ResourceID, float> r in player.Resources)
                if (r.Value > 0f) playerSum += _resourcesDataContainer.GetResourceDataByType(r.Key).BaseTradeValue * r.Value;
            foreach (System.Collections.Generic.KeyValuePair<Gameplay.GameResources.ResourceID, float> r in contractor.Resources)
                if (r.Value > 0f) vendorSum += _resourcesDataContainer.GetResourceDataByType(r.Key).BaseTradeValue * r.Value;
            if (vendorSum <= 0f) return playerSum > 0f ? OfferType.Generous : OfferType.Empty;
            return _vendorConfig.GetOfferType(playerSum / vendorSum);
        }
    }
}

namespace Gameplay.Buildings
{
    public class AreaOfEffectVisualizer { public float ViewRadius; }
}

namespace Gameplay.Rebuilding.Towers
{
    public class OutCircleCollider { public float radius; }
    public class CollisionDetector { public OutCircleCollider Collider = new OutCircleCollider(); }

    public class StructureDefenceModule
    {
        public Gameplay.Buildings.AreaOfEffectVisualizer fieldOfViewVisualizer = new Gameplay.Buildings.AreaOfEffectVisualizer();
        public CollisionDetector collisionDetector = new CollisionDetector();

        public void UpdateFieldOfView()
        {
            fieldOfViewVisualizer.ViewRadius = 100f;
            collisionDetector.Collider.radius = 100f;
        }
    }
}

// --- Stage 76: the city picker's three throttled consumers -------------------------
// Real shapes (global namespace unless noted):
//   TilesGraphicManager   - ctor caches IsValid() in _compilationVersionIsValid,
//                           Download() then awaits Task.Delay(10000) per tile;
//                           MaxDownloadTiles is the in-flight cap.
//   MapTiler.TilesStatsManager - Awake caches the same flag, Download() awaits
//                           1000 ms x tile-count before the info panel can render.
//   MaxServerRequestsValidator.Validate - with the flag false it throws away every
//                           mirror and sets MaxRequests = 1, so requests go one by one.
public class TilesGraphicManager
{
    public static int MaxDownloadTiles = 30;

    private bool _compilationVersionIsValid;

    public TilesGraphicManager() { }

    // The picker's ctor takes four arguments; the mod binds the postfix by arity.
    public TilesGraphicManager(object dispatcher, object graphicConfig,
        object controller, object tilesManager) { }

    public bool CompilationVersionIsValid { get { return _compilationVersionIsValid; } }

    public void AddToQueue(int tile) { }
}

namespace MapTiler
{
    public class TilesStatsManager
    {
        private bool _compilationVersionIsValid;

        private void Awake() { }

        public bool CompilationVersionIsValid { get { return _compilationVersionIsValid; } }
    }
}

public static class MaxServerRequestsValidator
{
    public static int Calls;

    public static void Validate(object serversConfig) { Calls++; }
}
