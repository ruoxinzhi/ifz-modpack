using System;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// One place to resolve reflected members. A miss is resolved once and cached; a
    /// failure is reported once (at the right level) instead of being silently swallowed
    /// or re-attempted on every frame / every tile.
    ///
    /// Rules:
    /// - Callers pass a "required" flag. Required failures log Warn; optional probes
    ///   (Unity API shape differences, version guards) log VerboseInfo so normal runs
    ///   do not fill the log - the 118 empty catches are mostly optional probes.
    /// - The cache is keyed by Type + member name + signature, so two callers asking for
    ///   the same member share one resolution.
    /// - Reset() drops everything. ModPack.Reload and assembly-count changes call it.
    ///
    /// This is deliberately plain System.Reflection: the offline harness compiles it
    /// without any Unity or game assembly.
    /// </summary>
    public static class RefCache
    {
        private sealed class Key : IEquatable<Key>
        {
            public readonly Type Type;
            public readonly string Name;
            public readonly string Signature;   // "" = any / first by name

            public Key(Type type, string name, string signature)
            {
                Type = type;
                Name = name;
                Signature = signature ?? "";
            }

            public bool Equals(Key other)
            {
                return other != null && Type == other.Type
                       && Name == other.Name && Signature == other.Signature;
            }

            public override bool Equals(object obj) { return Equals(obj as Key); }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Type == null ? 0 : Type.GetHashCode();
                    h = h * 31 + (Name == null ? 0 : Name.GetHashCode());
                    return h * 31 + Signature.GetHashCode();
                }
            }
        }

        private static readonly Dictionary<Key, MemberInfo> Members =
            new Dictionary<Key, MemberInfo>();

        private static readonly HashSet<Key> Reported = new HashSet<Key>();
        private static int _assemblyGeneration;
        private static int _cachedGeneration = -1;

        static RefCache()
        {
            AppDomain.CurrentDomain.AssemblyLoad += delegate
            {
                System.Threading.Interlocked.Increment(ref _assemblyGeneration);
            };
        }

        private static void ExpireIfNeeded()
        {
            int now = System.Threading.Volatile.Read(ref _assemblyGeneration);
            if (now == _cachedGeneration) return;
            _cachedGeneration = now;
            Members.Clear();
            Reported.Clear();
        }

        public static void Reset()
        {
            Members.Clear();
            Reported.Clear();
            _cachedGeneration = System.Threading.Volatile.Read(ref _assemblyGeneration);
        }

        private static void Report(string kind, Key key, bool required)
        {
            // Report a failed lookup once, not per tile or per frame.
            if (!Reported.Add(key)) return;
            string msg = "ref miss " + kind + ": "
                         + (key.Type == null ? "?" : key.Type.FullName) + "." + key.Name;
            if (key.Signature.Length > 0) msg += " (" + key.Signature + ")";
            if (required) ModPackLog.Warn(msg + " - feature may not work");
            else ModPackLog.VerboseInfo(msg);
        }

        /// <summary>
        /// Find the first method by name with the given parameter count, or no-arg when
        /// parameterCount is -1. Ambiguous overloads are never guessed: when more than one
        /// candidate matches we log a warning and return null (the caller degrades safely).
        /// </summary>
        public static MethodInfo Method(Type type, string name, int parameterCount,
                                        bool required = true)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            ExpireIfNeeded();
            Key key = new Key(type, name, "n=" + parameterCount);
            MemberInfo hit;
            if (Members.TryGetValue(key, out hit)) return hit as MethodInfo;

            MethodInfo found = null;
            int matches = 0;
            try
            {
                foreach (MethodInfo m in type.GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                    | BindingFlags.Static))
                {
                    if (m.Name != name) continue;
                    if (parameterCount >= 0 && m.GetParameters().Length != parameterCount) continue;
                    found = m;
                    matches++;
                    if (matches > 1) break;
                }
            }
            catch (Exception) { /* caller handles the null */ }

            if (matches > 1)
            {
                // An ambiguous name never resolves itself: cache the refusal and warn once
                // instead of rescanning the type and repeating the warning on every call.
                if (Reported.Add(key) && required)
                    ModPackLog.Warn("ref ambiguous: " + type.FullName + "." + name
                                    + " has " + matches + "+ overloads with " + parameterCount
                                    + " args; pick an explicit signature");
                Members[key] = null;
                return null;
            }
            if (found == null) Report("method", key, required);
            Members[key] = found;
            return found;
        }

        /// <summary>Method with an exact signature; the safe choice when overloads exist.</summary>
        public static MethodInfo Method(Type type, string name, Type[] args,
                                        bool required = true)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            ExpireIfNeeded();
            string sig = args == null ? "()" : Join(args);
            Key key = new Key(type, name, sig);
            MemberInfo hit;
            if (Members.TryGetValue(key, out hit)) return hit as MethodInfo;

            MethodInfo found = null;
            try
            {
                found = type.GetMethod(name,
                    BindingFlags.Public | BindingFlags.NonPublic
                    | BindingFlags.Instance | BindingFlags.Static,
                    null, args ?? Type.EmptyTypes, null);
            }
            catch (Exception) { /* ambiguous or inaccessible */ }
            if (found == null) Report("method", key, required);
            Members[key] = found;
            return found;
        }

        public static PropertyInfo Property(Type type, string name, bool required = true)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            ExpireIfNeeded();
            Key key = new Key(type, name, "prop");
            MemberInfo hit;
            if (Members.TryGetValue(key, out hit)) return hit as PropertyInfo;

            PropertyInfo found = null;
            try { found = type.GetProperty(name, Flags); }
            catch (Exception) { }
            if (found == null) Report("property", key, required);
            Members[key] = found;
            return found;
        }

        public static FieldInfo Field(Type type, string name, bool required = true)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            ExpireIfNeeded();
            Key key = new Key(type, name, "field");
            MemberInfo hit;
            if (Members.TryGetValue(key, out hit)) return hit as FieldInfo;

            FieldInfo found = null;
            try { found = type.GetField(name, Flags); }
            catch (Exception) { }
            if (found == null) Report("field", key, required);
            Members[key] = found;
            return found;
        }

        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic
                                           | BindingFlags.Instance | BindingFlags.Static;

        private static string Join(Type[] args)
        {
            string s = "";
            for (int i = 0; i < args.Length; i++)
                s += (i == 0 ? "" : ",") + (args[i] == null ? "?" : args[i].Name);
            return s;
        }
    }
}
