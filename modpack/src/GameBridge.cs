using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Shared runtime access for the new gameplay systems. Everything here is resolved by name
    /// so the mod keeps no compile-time reference to the game assemblies (the same rule the
    /// config engine and the patch layers follow). No game state is cached longer than needed:
    /// properties are re-read, singleton controllers are resolved once and re-tried on failure.
    /// </summary>
    public static class GameBridge
    {
        private static ClockReaders _clock;
        private static float _lastTimeResolveAttempt = -1f;

        private static object _stockrooms;
        private static float _lastResolveAttempt = -1f;
        private static Type _resourceIdType;
        private static Type _addReasonType;
        private static PropertyInfo _pContainer;

        private static readonly List<object> Seen = new List<object>();

        private struct MemberCacheKey : IEquatable<MemberCacheKey>
        {
            private readonly Type _type;
            private readonly string _name;
            public MemberCacheKey(Type type, string name) { _type = type; _name = name; }
            public bool Equals(MemberCacheKey other)
            { return ReferenceEquals(_type, other._type) && string.Equals(_name, other._name, StringComparison.Ordinal); }
            public override bool Equals(object value)
            { return value is MemberCacheKey && Equals((MemberCacheKey)value); }
            public override int GetHashCode()
            {
                unchecked
                {
                    int typeHash = _type == null ? 0 : RuntimeHelpers.GetHashCode(_type);
                    int nameHash = _name == null ? 0 : StringComparer.Ordinal.GetHashCode(_name);
                    return (typeHash * 397) ^ nameHash;
                }
            }
        }

        private static readonly Dictionary<MemberCacheKey, PropertyInfo> Props = new Dictionary<MemberCacheKey, PropertyInfo>();
        private static readonly Dictionary<MemberCacheKey, FieldInfo> Fields = new Dictionary<MemberCacheKey, FieldInfo>();
        private static readonly Dictionary<MemberCacheKey, MethodInfo> Methods = new Dictionary<MemberCacheKey, MethodInfo>();
        private struct MethodParamKey : IEquatable<MethodParamKey>
        {
            private readonly Type _type;
            private readonly string _name;
            private readonly int _paramCount;
            public MethodParamKey(Type type, string name, int paramCount) { _type = type; _name = name; _paramCount = paramCount; }
            public bool Equals(MethodParamKey other)
            { return ReferenceEquals(_type, other._type) && _paramCount == other._paramCount && string.Equals(_name, other._name, StringComparison.Ordinal); }
            public override bool Equals(object value)
            { return value is MethodParamKey && Equals((MethodParamKey)value); }
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = _type == null ? 0 : RuntimeHelpers.GetHashCode(_type);
                    h = (h * 397) ^ (_name == null ? 0 : StringComparer.Ordinal.GetHashCode(_name));
                    return (h * 397) ^ _paramCount;
                }
            }
        }
        private static readonly Dictionary<MethodParamKey, MethodInfo> MethodsByArity = new Dictionary<MethodParamKey, MethodInfo>();
        private static readonly Dictionary<MemberCacheKey, FieldInfo> DeclaredFields = new Dictionary<MemberCacheKey, FieldInfo>();

        private struct MethodSignatureKey : IEquatable<MethodSignatureKey>
        {
            private readonly Type _type;
            private readonly string _name;
            private readonly Type[] _argTypes;
            private readonly int _flags;
            public MethodSignatureKey(Type type, string name, Type[] argTypes, int flags)
            { _type = type; _name = name; _argTypes = argTypes; _flags = flags; }
            public bool Equals(MethodSignatureKey other)
            {
                if (!ReferenceEquals(_type, other._type) || _flags != other._flags
                    || !string.Equals(_name, other._name, StringComparison.Ordinal)) return false;
                Type[] a = _argTypes, b = other._argTypes;
                if (ReferenceEquals(a, b)) return true;
                if (a == null || b == null || a.Length != b.Length) return false;
                for (int i = 0; i < a.Length; i++) if (!ReferenceEquals(a[i], b[i])) return false;
                return true;
            }
            public override bool Equals(object value)
            { return value is MethodSignatureKey && Equals((MethodSignatureKey)value); }
            public override int GetHashCode()
            {
                unchecked
                {
                    int h = _type == null ? 0 : RuntimeHelpers.GetHashCode(_type);
                    h = (h * 397) ^ (_name == null ? 0 : StringComparer.Ordinal.GetHashCode(_name));
                    h = (h * 397) ^ _flags;
                    if (_argTypes != null)
                        for (int i = 0; i < _argTypes.Length; i++)
                            h = (h * 397) ^ (_argTypes[i] == null ? 0 : RuntimeHelpers.GetHashCode(_argTypes[i]));
                    return h;
                }
            }
        }

        private static readonly Dictionary<MethodSignatureKey, MethodInfo> MethodsBySignature =
            new Dictionary<MethodSignatureKey, MethodInfo>();

        /// <summary>
        /// Instance or static method with an exact parameter list, cached. Type.GetMethod walks
        /// the whole method table on every call, and the sync hot paths resolve one per icon,
        /// per character and per part, so an uncached lookup there costs more than the work
        /// around it. <paramref name="argTypes"/> must not be mutated after the first call.
        /// </summary>
        public static MethodInfo MethodWith(Type type, string name, Type[] argTypes, BindingFlags flags)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            if (argTypes == null) argTypes = Type.EmptyTypes;
            var key = new MethodSignatureKey(type, name, argTypes, (int)flags);
            MethodInfo cached;
            if (MethodsBySignature.TryGetValue(key, out cached)) return cached;
            MethodInfo found = type.GetMethod(name, flags, null, argTypes, null);
            MethodsBySignature[key] = found;
            return found;
        }

        /// <summary>Same lookup with the flags Type.GetMethod(name, types) uses by default.</summary>
        public static MethodInfo MethodWith(Type type, string name, Type[] argTypes)
        {
            return MethodWith(type, name, argTypes,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
        }

        /// <summary>Public or non-public instance method that takes no parameters, cached.</summary>
        public static MethodInfo MethodNoArgs(Type type, string name)
        {
            return MethodWith(type, name, Type.EmptyTypes,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        }

        public static void Reset()
        {
            _clock = null;
            _lastTimeResolveAttempt = -1f;
            ClearResolveCache();
            GameplayColonies.InvalidatePopulation();
            _resourceIdType = null;
            _addReasonType = null;
            _pContainer = null;
            Seen.Clear();
        }

        // ------------------------------------------------------------------ game time

        // Bind accessors, never values: pauses, save rewinds and calendar changes can
        // happen within one frame. Only nonstandard signatures need boxed reflection.
        private sealed class ClockReaders
        {
            public readonly Func<float> Now, HourSeconds, DaySeconds;
            public readonly Func<int> Hour, Day;
            public readonly Func<bool> Paused;

            public ClockReaders(Type type)
            {
                Now = Bind<float>(RefCache.Property(type, "GameplayTime"), Convert.ToSingle);
                Hour = Bind<int>(RefCache.Property(type, "HourInt"), Convert.ToInt32);
                Day = Bind<int>(RefCache.Property(type, "Day"), Convert.ToInt32);
                HourSeconds = Duration(RefCache.Property(type, "HourLengthInGts"));
                DaySeconds = Duration(RefCache.Property(type, "DayLengthInSeconds"));
                Paused = Bind<bool>(RefCache.Property(type, "IsPaused"), value => (bool)value);
            }

            private static Func<float> Duration(PropertyInfo property)
            {
                // Native periods are ints. Other numeric types must retain fractional seconds.
                if (property?.PropertyType != typeof(int)) return Bind<float>(property, Convert.ToSingle);
                var seconds = Bind<int>(property, Convert.ToInt32);
                return () => seconds();
            }

            private static Func<T> Bind<T>(PropertyInfo property, Func<object, T> convert)
            {
                if (property == null) return null;
                try
                {
                    MethodInfo getter = property.GetGetMethod(true);
                    if (getter != null && getter.IsStatic && getter.ReturnType == typeof(T))
                        return (Func<T>)getter.CreateDelegate(typeof(Func<T>));
                }
                catch (Exception) { /* Runtime disallows binding: keep the original reflection path. */ }
                return () => convert(property.GetValue(null, null));
            }
        }

        private static ClockReaders ResolveClockReaders()
        {
            float now = ResolveClock();
            if (_lastTimeResolveAttempt >= 0f && now >= _lastTimeResolveAttempt &&
                now - _lastTimeResolveAttempt < 5f) return null;
            _lastTimeResolveAttempt = now;
            Type type = ReflectionUtil.FindType("Controllers.Time.TimeController");
            if (type == null) return null;
            return _clock = new ClockReaders(type);
        }

        private static ClockReaders Clock { get { return _clock ?? ResolveClockReaders(); } }

        /// <summary>True once the game's gameplay clock has been resolved.</summary>
        public static bool TimeKnown
        {
            get { return Clock?.Now != null; }
        }

        /// <summary>
        /// Gameplay seconds. Returns 0 while the clock type is still missing: Unity's
        /// Time.time is wall-clock, so mixing it in here made a pause or a speed change
        /// drift every timed layer, and the switch to the real clock on the next retry
        /// looked like elapsed time. 0 is the "unknown" sentinel the callers already
        /// guard with `now <= 0`; a wall clock would silently pass that guard.
        /// </summary>
        public static float Now
        {
            get
            {
                var read = Clock?.Now;
                if (read == null) return 0f;
                try { return read(); }
                catch (Exception) { return 0f; }
            }
        }

        public static int Hour
        {
            get
            {
                var read = Clock?.Hour;
                if (read == null) return 0;
                try { return read(); }
                catch (Exception) { return 0; }
            }
        }

        public static int Day
        {
            get
            {
                var read = Clock?.Day;
                if (read == null) return 1;
                try { return read(); }
                catch (Exception) { return 1; }
            }
        }

        public static float HourSeconds
        {
            get
            {
                var read = Clock?.HourSeconds;
                if (read == null) return 60f;
                try
                {
                    float v = read();
                    return v > 0f ? v : 60f;
                }
                catch (Exception) { return 60f; }
            }
        }

        public static float DaySeconds
        {
            get
            {
                var read = Clock?.DaySeconds;
                if (read == null) return HourSeconds * 24f;
                try
                {
                    float v = read();
                    return v > 0f ? v : HourSeconds * 24f;
                }
                catch (Exception) { return HourSeconds * 24f; }
            }
        }

        public static bool Paused
        {
            get
            {
                var read = Clock?.Paused;
                if (read == null) return false;
                try { return read(); }
                catch (Exception) { return false; }
            }
        }

        // ------------------------------------------------------------------ characters

        /// <summary>True for a living UnityEngine object, false for null or destroyed.</summary>
        public static bool Alive(object target)
        {
            if (target == null) return false;
            UnityEngine.Object unity = target as UnityEngine.Object;
            if (unity != null) return true;
            return !(target is UnityEngine.Object);   // destroyed Unity object compares null
        }

        public static object Member(object target, string name)
        {
            if (target == null) return null;
            PropertyInfo p = Prop(target.GetType(), name);
            if (p != null && p.CanRead)
            {
                try { return p.GetValue(target, null); }
                catch (Exception) { }
            }
            FieldInfo f = Field(target.GetType(), name);
            if (f != null)
            {
                try { return f.GetValue(target); }
                catch (Exception) { }
            }
            return null;
        }

        public static bool HasMember(object target, string name)
        {
            if (target == null) return false;
            Type t = target.GetType();
            return Prop(t, name) != null || Field(t, name) != null;
        }

        /// <summary>Current games include rubble; older supported builds expose only demolition.</summary>
        public static bool IsDemolishedOrRubble(object structure)
        {
            if (structure == null) return false;
            string member = HasMember(structure, "IsDemolishedOrRubble")
                ? "IsDemolishedOrRubble" : "IsDemolished";
            return Equals(Member(structure, member), true);
        }

        public static bool IsPlayer(object character)
        {
            object fraction = Member(character, "Fraction");
            return fraction != null && string.Equals(fraction.ToString(), "Player", StringComparison.Ordinal);
        }

        /// <summary>0 = human, 1 = infected, 2 = animal, -1 = not a character.</summary>
        public static int CharacterTypeOf(object character)
        {
            object type = Member(character, "Type");
            if (type == null) return -1;
            string name = type.ToString();
            if (name == "Infected") return 1;
            if (name == "Animal") return 2;
            if (name == "Human") return 0;
            return -1;
        }

        public static object HealthOf(object character)
        {
            return Member(character, "Health");
        }

        public static float HpOf(object health)
        {
            return ReadFloat(Prop(health == null ? typeof(object) : health.GetType(), "Hp"), health, 0f);
        }

        public static float MaxHpOf(object health)
        {
            return ReadFloat(Prop(health == null ? typeof(object) : health.GetType(), "MaxHp"), health, 0f);
        }

        public static void Track(object character)
        {
            if (character == null) return;
            for (int i = 0; i < Seen.Count; i++)
                if (ReferenceEquals(Seen[i], character)) return;
            if (Seen.Count >= 256) Seen.RemoveAt(0);
            Seen.Add(character);
        }

        /// <summary>Citizens from the game controller, falling back to the characters this mod saw.</summary>
        public static List<object> PlayerCitizens()
        {
            List<object> result = new List<object>();
            object controller = _citizens ?? Resolve("Controllers.CharacterLogic.CitizensController");
            if (controller != null)
            {
                object list = Member(controller, "Citizens");
                IEnumerable items = list as IEnumerable;
                if (items != null)
                {
                    foreach (object item in items)
                        if (Alive(item) && IsPlayer(item)) result.Add(item);
                    // A live, empty roster is authoritative. Seen is only for a missing roster.
                    return result;
                }
            }
            for (int i = 0; i < Seen.Count; i++)
            {
                object c = Seen[i];
                if (Alive(c) && IsPlayer(c) && HpOf(HealthOf(c)) > 0f) result.Add(c);
            }
            return result;
        }

        /// <summary>Count live player citizens without allocating a temporary list.</summary>
        public static int PlayerCitizenCount()
        {
            object controller = _citizens ?? Resolve("Controllers.CharacterLogic.CitizensController");
            if (controller != null)
            {
                IEnumerable items = Member(controller, "Citizens") as IEnumerable;
                if (items != null)
                {
                    int count = 0;
                    foreach (object item in items)
                        if (Alive(item) && IsPlayer(item)) count++;
                    return count;
                }
            }
            int fallback = 0;
            for (int i = 0; i < Seen.Count; i++)
            {
                object c = Seen[i];
                if (Alive(c) && IsPlayer(c) && HpOf(HealthOf(c)) > 0f) fallback++;
            }
            return fallback;
        }

        // ------------------------------------------------------------------ resources

        /// <summary>Main stockroom container, resolved through Zenject once and re-tried on failure.</summary>
        public static object Stockrooms()
        {
            if (_stockrooms != null) return _stockrooms;
            float now = ResolveClock();
            if (_lastResolveAttempt >= 0f && now >= _lastResolveAttempt && now - _lastResolveAttempt < 5f) return null;
            _lastResolveAttempt = now;
            _stockrooms = Resolve("Controllers.StockroomsController");
            return _stockrooms;
        }

        /// <summary>
        /// Scene-context singletons are not always visible from the project container. Any
        /// patched instance method is a reliable capture point, so the layers also hand us the
        /// live instance the first time the game calls it.
        /// </summary>
        public static void CaptureStockrooms(object instance)
        {
            if (instance != null && !NetTreasury.IsPrivatePurse(instance)) _stockrooms = instance;
        }

        private static object _citizens;

        public static void CaptureCitizens(object instance)
        {
            if (instance != null && !ReferenceEquals(_citizens, instance))
            {
                _citizens = instance;
                GameplayColonies.InvalidatePopulation();
            }
        }

        /// <summary>Resolve a game singleton from the Zenject project container, or null.</summary>
        public static object Resolve(string typeName)
        {
            Type wanted = ReflectionUtil.FindType(typeName);
            if (wanted == null) return null;
            return ResolveType(wanted);
        }

        /// <summary>Same container lookup for a type we already hold (nested factories).</summary>
        // Container resolution is not cheap: two property lookups, a method lookup and a
        // Zenject resolve. It is called 10-20 times a second from the sync loops, so the
        // result is cached briefly. A scene change can invalidate it, hence the TTL.
        private static readonly Dictionary<Type, object> Resolved =
            new Dictionary<Type, object>();
        private static readonly Dictionary<Type, float> ResolvedAt = new Dictionary<Type, float>();
        private const float ResolveTtlSeconds = 1f;

        private static float ResolveClock()
        {
            try { return UnityEngine.Time.unscaledTime; }
            catch (Exception) { return Environment.TickCount / 1000f; }
        }

        public static void ClearResolveCache()
        {
            Resolved.Clear();
            ResolvedAt.Clear();
            _stockrooms = _citizens = null;
            _lastResolveAttempt = -1f;
        }

        public static object ResolveType(Type wanted)
        {
            if (wanted == null) return null;
            float now = ResolveClock();
            object cached;
            float at;
            if (Resolved.TryGetValue(wanted, out cached) && ResolvedAt.TryGetValue(wanted, out at)
                && now >= at && now - at < ResolveTtlSeconds)
            {
                // Unity destroys objects on scene change; a dead reference throws on use.
                if (!(cached is UnityEngine.Object) || (UnityEngine.Object)cached != null)
                    return cached;
            }
            object fresh = ResolveUncached(wanted);
            Resolved[wanted] = fresh;
            ResolvedAt[wanted] = now;
            return fresh;
        }

        private static object ResolveUncached(Type wanted)
        {
            try
            {
                Type pcType = ReflectionUtil.FindType("Zenject.ProjectContext");
                if (pcType != null)
                {
                    PropertyInfo hasInstance = pcType.GetProperty("HasInstance",
                        BindingFlags.Public | BindingFlags.Static);
                    if (hasInstance == null || (bool)hasInstance.GetValue(null, null))
                    {
                        PropertyInfo instance = pcType.GetProperty("Instance",
                            BindingFlags.Public | BindingFlags.Static);
                        object context = instance == null ? null : instance.GetValue(null, null);
                        object value = ResolveFromContainer(Member(context, "Container"), wanted);
                        if (value != null) return value;
                    }
                }
            }
            catch (Exception) { }

            // GameInstaller owns time, groups and stockrooms in a SceneContext. A
            // project container cannot resolve its children; retry the live scene
            // containers rather than treating an installed hook as a working bridge.
            try
            {
                Type sceneType = ReflectionUtil.FindType("Zenject.SceneContext");
                if (sceneType == null) return null;
                foreach (object scene in UnityEngine.Resources.FindObjectsOfTypeAll(sceneType))
                {
                    if (!Alive(scene)) continue;
                    object value = ResolveFromContainer(Member(scene, "Container"), wanted);
                    if (value != null) return value;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static object ResolveFromContainer(object container, Type wanted)
        {
            if (container == null) return null;
            try
            {
                MethodInfo resolve = container.GetType().GetMethod("Resolve", new[] { typeof(Type) });
                return resolve == null ? null : resolve.Invoke(container, new object[] { wanted });
            }
            catch (Exception) { return null; }
        }

        private static object ResourceEnum(string name)
        {
            if (_resourceIdType == null)
                _resourceIdType = ReflectionUtil.FindType("Gameplay.GameResources.ResourceID");
            if (_resourceIdType == null) return null;
            try { return Enum.Parse(_resourceIdType, name); }
            catch (Exception) { return null; }
        }

        private static object Container()
        {
            object stockrooms = Stockrooms();
            if (stockrooms == null) return null;
            if (_pContainer == null)
                _pContainer = Prop(stockrooms.GetType(), "Container");
            if (_pContainer == null) return null;
            try { return _pContainer.GetValue(stockrooms, null); }
            catch (Exception) { return null; }
        }

        public static float ResourceQuantity(string resource)
        {
            object container = Container();
            object id = ResourceEnum(resource);
            if (container == null || id == null) return -1f;
            try
            {
                MethodInfo m = Method(container.GetType(), "GetResourceQuantity");
                if (m == null) return -1f;
                return Convert.ToSingle(m.Invoke(container, new object[] { id }));
            }
            catch (Exception) { return -1f; }
        }

        /// <summary>Positive means "unknown" (-1) so callers can choose a safe branch.</summary>
        public static bool ConsumeResource(string resource, float quantity)
        {
            object container = Container();
            object id = ResourceEnum(resource);
            if (container == null || id == null) return false;
            try
            {
                MethodInfo m = Method(container.GetType(), "TryRemoveResource");
                if (m == null) return false;
                object[] args = m.GetParameters().Length >= 3
                    ? new object[] { id, quantity, false }
                    : new object[] { id, quantity };
                object ok = m.Invoke(container, args);
                return ok is bool && (bool)ok;
            }
            catch (Exception) { return false; }
        }

        public static bool AddResource(string resource, float quantity)
        {
            object container = Container();
            object id = ResourceEnum(resource);
            if (container == null || id == null || quantity <= 0f) return false;
            try
            {
                MethodInfo m = Method(container.GetType(), "ForceAddResource");
                if (m == null) return false;
                if (_addReasonType == null)
                    _addReasonType = ReflectionUtil.FindType("Gameplay.GameResources.ResourceAddReason");
                object reason = _addReasonType == null ? null : Enum.Parse(_addReasonType, "None");
                m.Invoke(container, new object[] { id, quantity, reason });
                return true;
            }
            catch (Exception) { return false; }
        }

        // ------------------------------------------------------------------ reflection caches

        public static PropertyInfo Prop(Type type, string name)
        {
            if (type == null) return null;
            var key = new MemberCacheKey(type, name);
            PropertyInfo cached;
            if (Props.TryGetValue(key, out cached)) return cached;
            PropertyInfo found = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic |
                                                       BindingFlags.Instance);
            Props[key] = found;
            return found;
        }

        public static FieldInfo Field(Type type, string name)
        {
            if (type == null) return null;
            var key = new MemberCacheKey(type, name);
            FieldInfo cached;
            if (Fields.TryGetValue(key, out cached)) return cached;
            FieldInfo found = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                                                   BindingFlags.Instance);
            Fields[key] = found;
            return found;
        }

        public static MethodInfo Method(Type type, string name)
        {
            if (type == null) return null;
            var key = new MemberCacheKey(type, name);
            MethodInfo cached;
            if (Methods.TryGetValue(key, out cached)) return cached;
            MethodInfo found = type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic |
                                                    BindingFlags.Instance);
            Methods[key] = found;
            return found;
        }

        public static MethodInfo Method(Type type, string name, int paramCount)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            var key = new MethodParamKey(type, name, paramCount);
            MethodInfo cached;
            if (MethodsByArity.TryGetValue(key, out cached)) return cached;
            MethodInfo found = null;
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (method.Name == name && method.GetParameters().Length == paramCount)
                {
                    found = method;
                    break;
                }
            }
            MethodsByArity[key] = found;
            return found;
        }

        public static FieldInfo DeclaredField(Type type, string name)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            var key = new MemberCacheKey(type, name);
            FieldInfo cached;
            if (DeclaredFields.TryGetValue(key, out cached)) return cached;
            FieldInfo found = null;
            for (Type current = type; current != null; current = current.BaseType)
            {
                found = current.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                if (found != null) break;
            }
            DeclaredFields[key] = found;
            return found;
        }

        public static float ReadFloat(PropertyInfo p, object target, float fallback)
        {
            if (p == null || target == null) return fallback;
            try { return Convert.ToSingle(p.GetValue(target, null)); }
            catch (Exception) { return fallback; }
        }

        /// <summary>Character behind a CharacterFightHandler, via its private _character field.</summary>
        public static object OwnerOf(object fightHandler)
        {
            if (fightHandler == null) return null;
            FieldInfo f = Field(fightHandler.GetType(), "_character");
            if (f == null) return null;
            try { return f.GetValue(fightHandler); }
            catch (Exception) { return null; }
        }

        public static bool IsMeleeWeapon(object weapon)
        {
            object v = Member(weapon, "IsMelee");
            return v is bool && (bool)v;
        }
    }
}
