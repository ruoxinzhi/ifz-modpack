using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    /// <summary>
    /// Applies field-level overrides to the game's config assets.
    ///
    /// Three facts learned from a real in-game run (Stage 9) shape this engine:
    ///  1. Configs.GetConfigs() only returns Config : ScriptableObject singletons (55 assets).
    ///     Map generator configs (WeatherGeneratorConfig, BuildingsConfig ...) derive from
    ///     GeneratorConfig, NOT Config, so they are invisible to GetConfigs(). They live in
    ///     MapGeneratorConfigs which implements IEnumerable&lt;GeneratorConfig&gt;.
    ///  2. Some fields belong to nested collections, e.g. ResearchConfig.researchBonuses
    ///     (private ResearchBonus[] of structs) and SwarmConfig.Swarms (List&lt;SwarmData&gt;).
    ///     Rules may use "collection[].member" to address every element.
    ///  3. Struct elements must be written back into their array/list or the edit is lost.
    ///
    /// All game types are resolved by name at runtime, so a version mismatch degrades
    /// gracefully instead of breaking plugin load. Relative modes stay idempotent (F-002).
    /// </summary>
    public static class ConfigOverrideEngine
    {
        private const string ConfigsTypeName = "JutsuGamesConfig.Runtime.Configs";
        private const string GeneratorBaseTypeName = "MapOperator.Runtime.Configs.GeneratorConfig";
        private const string GeneratorContainerTypeName = "MapOperator.Runtime.Configs.MapGeneratorConfigs";
        private const BindingFlags MemberFlags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static Type _configsType;

        /// <summary>Single write path for both Apply and Restore, including struct write-back.</summary>
        private sealed class Baseline
        {
            public object Instance;
            public object Value;
            public FieldInfo Field;
            public PropertyInfo Property;
            public object Container;
            public int Index;
            public bool WriteBack;

            public void Write(object value)
            {
                // Refresh a boxed struct before each field write so another rule on a
                // sibling member is not overwritten by an earlier boxed snapshot.
                if (WriteBack)
                {
                    Array sourceArray = Container as Array;
                    IList sourceList = Container as IList;
                    if (sourceArray != null) Instance = sourceArray.GetValue(Index);
                    else if (sourceList != null) Instance = sourceList[Index];
                }
                if (Field != null) Field.SetValue(Instance, value);
                else Property.SetValue(Instance, value, null);
                if (!WriteBack) return;
                Array array = Container as Array;
                if (array != null)
                {
                    array.SetValue(Instance, Index);
                    return;
                }
                IList list = Container as IList;
                if (list != null) list[Index] = Instance;
            }
        }

        private sealed class Prepared
        {
            public ConfigOverride Rule;
            public string Mode;
            public Type MemberType;
            public Baseline Baseline;
            public MemberKey Key;
        }

        // Key actual members, not rule spelling: aliases and replacement rules must
        // share one pristine value, while distinct config instances remain independent.
        private sealed class MemberKey : IEquatable<MemberKey>
        {
            public object Owner;
            public MemberInfo Member;
            public int Index;

            public bool Equals(MemberKey other)
            {
                return other != null && ReferenceEquals(Owner, other.Owner)
                    && Index == other.Index && Member.Equals(other.Member);
            }

            public override bool Equals(object other) { return Equals(other as MemberKey); }
            public override int GetHashCode()
            {
                return RuntimeHelpers.GetHashCode(Owner) ^ Member.GetHashCode() ^ Index;
            }
        }

        /// <summary>Pristine value of every member before the modpack ever touched it (F-002).</summary>
        private static readonly Dictionary<MemberKey, Baseline> Baselines =
            new Dictionary<MemberKey, Baseline>();

        /// <summary>
        /// Number of enabled rules whose target instance/member could not be resolved in the
        /// last Apply(). ModPackRunner uses it to retry after late-loading map assets appear.
        /// </summary>
        public static int MissingTargets { get; private set; }

        /// <summary>最近一次恢复中失败、仍保留基线等待重试的成员数。</summary>
        public static int RestoreFailures { get; private set; }

        public static bool IsReady()
        {
            try
            {
                Type t = FindConfigsType();
                if (t == null) return false;
                FieldInfo ready = t.GetField("IsInitialized", BindingFlags.Public | BindingFlags.Static);
                if (ready != null) return (bool)ready.GetValue(null);
                return true; // older builds without the flag
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool Enabled(ModPackConfig cfg, ConfigOverride rule)
        {
            if (rule == null || !rule.Enabled) return false;
            // Asset lookup accepts short and full names without regard to case. Group is
            // just a profile label; a renamed or missing group must not bypass this guard.
            if (cfg.Performance?.UseLegacyTuning == true
                || !(string.Equals(rule.Type, "MapEssentials.MapConfig", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(rule.Type, "MapConfig", StringComparison.OrdinalIgnoreCase))) return true;
            switch (rule.Field)
            {
                case "trees": case "grass": case "decorations": case "vehicles":
                case "banners": case "graveyards": case "streetlights": case "roofElements":
                    return false;
                default: return true;
            }
        }

        public static int Apply(ModPackConfig cfg)
        {
            MissingTargets = 0;
            if (cfg == null || !cfg.Enabled || cfg.ConfigOverrides == null)
            {
                Restore();
                return 0;
            }
            Type configsType = FindConfigsType();
            if (configsType == null)
            {
                ModPackLog.Warn("Configs type not found - config overrides skipped");
                Restore();
                return 0;
            }

            if (!IsReady())
            {
                foreach (ConfigOverride rule in cfg.ConfigOverrides)
                    if (Enabled(cfg, rule)) MissingTargets++;
                Restore();
                return 0;
            }

            Dictionary<string, List<object>> instances =
                new Dictionary<string, List<object>>(StringComparer.OrdinalIgnoreCase);
            try
            {
                MethodInfo getConfigs = configsType.GetMethod("GetConfigs", BindingFlags.Public | BindingFlags.Static);
                if (getConfigs == null)
                {
                    ModPackLog.Warn("Configs.GetConfigs() not found - config overrides skipped");
                    Restore();
                    return 0;
                }
                IEnumerable all = getConfigs.Invoke(null, null) as IEnumerable;
                if (all != null)
                {
                    foreach (object obj in all) AddInstance(instances, obj);
                }
            }
            catch (Exception e)
            {
                ModPackLog.Error("GetConfigs() failed", e);
                Restore();
                return 0;
            }

            // Generator configs are NOT Config singletons. Scan loaded ScriptableObjects and
            // the MapGeneratorConfigs container so rules against them can actually land.
            AddGeneratorAssets(instances);
            AddRuleTypeAssets(instances, cfg);

            HashSet<object> unique = new HashSet<object>();
            foreach (List<object> list in instances.Values)
                foreach (object o in list) unique.Add(o);
            ModPackLog.Info("config assets discovered: " + unique.Count);

            // Pass 1: resolve every target and snapshot pristine values BEFORE writing anything,
            // so two rules on the same member cannot compound within one pass either.
            List<Prepared> prepared = new List<Prepared>();
            foreach (ConfigOverride ov in cfg.ConfigOverrides)
            {
                if (!Enabled(cfg, ov) || string.IsNullOrEmpty(ov.Type) || string.IsNullOrEmpty(ov.Field)) continue;
                string mode = NormalizeMode(ov.Mode);
                if (mode == null)
                {
                    // F-005: never silently fall back to multiply for an unrecognised mode.
                    ModPackLog.Warn("unknown override mode '" + ov.Mode + "' for "
                                    + ov.Type + "." + ov.Field + " - rule skipped");
                    continue;
                }
                if (mode == "set" && ov.Value == null)
                {
                    ModPackLog.Warn("set override without Value: " + ov.Type + "." + ov.Field
                                    + " - rule skipped");
                    continue;
                }

                List<object> targets;
                if (!instances.TryGetValue(ov.Type, out targets) || targets.Count == 0)
                {
                    MissingTargets++;
                    ModPackLog.Warn("override skipped, config not found: " + ov.Type + "." + ov.Field);
                    continue;
                }

                int before = prepared.Count;
                foreach (object target in targets)
                {
                    try
                    {
                        PrepareRule(ov, mode, target, prepared);
                    }
                    catch (Exception e)
                    {
                        ModPackLog.Warn("override failed " + ov.Type + "." + ov.Field + " -> " + e.Message);
                    }
                }
                if (prepared.Count == before)
                {
                    MissingTargets++;
                    ModPackLog.Warn("override skipped, member not found: " + ov.Type + "." + ov.Field);
                }
            }

            // Pass 2: write from baselines. Count rules, not individual member writes, so a
            // collection rule applied to N elements still counts as one rule.
            HashSet<ConfigOverride> succeeded = new HashSet<ConfigOverride>();
            HashSet<MemberKey> activeMembers = new HashSet<MemberKey>();
            foreach (Prepared p in prepared)
            {
                try
                {
                    object value = Compute(p.Rule, p.Mode, p.MemberType, p.Baseline.Value);
                    p.Baseline.Write(value);
                    activeMembers.Add(p.Key);
                    ModPackLog.VerboseInfo("set " + p.Rule.Type + "." + p.Rule.Field + " -> " + value);
                    succeeded.Add(p.Rule);
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("override failed " + p.Rule.Type + "." + p.Rule.Field + " -> " + e.Message);
                }
            }
            // Disabled, removed, unresolved or invalid rules no longer own a member.
            // Keep a baseline while any successfully applied rule still owns it.
            RestoreInactive(activeMembers);
            int applied = succeeded.Count;
            ModPackLog.Info("config overrides applied: " + applied + "/" + cfg.ConfigOverrides.Count
                            + " | unresolved rules: " + MissingTargets
                            + " | restore failures: " + RestoreFailures);
            return applied;
        }

        /// <summary>Reverts every member to its pristine value; used when the mod is disabled at runtime.</summary>
        public static int Restore()
        {
            int restored = RestoreInactive(new HashSet<MemberKey>());
            ModPackLog.Info("config overrides restored: " + restored
                            + " | restore failures: " + RestoreFailures);
            return restored;
        }

        private static int RestoreInactive(HashSet<MemberKey> activeMembers)
        {
            RestoreFailures = 0;
            List<MemberKey> restored = new List<MemberKey>();
            foreach (KeyValuePair<MemberKey, Baseline> pair in Baselines)
            {
                if (activeMembers.Contains(pair.Key)) continue;
                try
                {
                    pair.Value.Write(pair.Value.Value);
                    restored.Add(pair.Key);
                }
                catch (Exception e)
                {
                    // Preserve a failed restoration for a later retry, including when
                    // its collection or asset is temporarily unavailable during load.
                    RestoreFailures++;
                    ModPackLog.Warn("baseline restore failed " + pair.Key.Member.DeclaringType.FullName
                                    + "." + pair.Key.Member.Name + ": " + e.Message);
                }
            }
            foreach (MemberKey key in restored) Baselines.Remove(key);
            return restored.Count;
        }

        private static void AddInstance(Dictionary<string, List<object>> map, object obj)
        {
            if (obj == null) return;
            Type t = obj.GetType();
            if (!string.IsNullOrEmpty(t.FullName)) Add(map, t.FullName, obj);
            Add(map, t.Name, obj);
        }

        private static void Add(Dictionary<string, List<object>> map, string key, object obj)
        {
            List<object> list;
            if (!map.TryGetValue(key, out list))
            {
                list = new List<object>();
                map[key] = list;
            }
            if (!list.Contains(obj)) list.Add(obj);
        }

        private static IEnumerable LoadedAssets(Type type)
        {
            if (type == null) return new object[0];
            try
            {
                IEnumerable found = UnityEngine.Resources.FindObjectsOfTypeAll(type) as IEnumerable;
                return found ?? (IEnumerable)new object[0];
            }
            catch (Exception e)
            {
                ModPackLog.Warn("asset scan failed for " + type.FullName + ": " + e.Message);
                return new object[0];
            }
        }

        private static void AddGeneratorAssets(Dictionary<string, List<object>> map)
        {
            Type generatorBase = ReflectionUtil.FindType(GeneratorBaseTypeName);
            if (generatorBase != null)
                foreach (object obj in LoadedAssets(generatorBase)) AddInstance(map, obj);

            Type containerType = ReflectionUtil.FindType(GeneratorContainerTypeName);
            if (containerType == null) return;
            foreach (object container in LoadedAssets(containerType))
            {
                IEnumerable sequence = container as IEnumerable;
                if (sequence == null) continue;
                foreach (object obj in sequence) AddInstance(map, obj);
            }
        }

        private static void AddRuleTypeAssets(Dictionary<string, List<object>> map, ModPackConfig cfg)
        {
            foreach (ConfigOverride ov in cfg.ConfigOverrides)
            {
                if (!Enabled(cfg, ov) || string.IsNullOrEmpty(ov.Type) || map.ContainsKey(ov.Type)) continue;
                Type type = ReflectionUtil.FindType(ov.Type);
                if (type == null) continue;
                foreach (object obj in LoadedAssets(type)) AddInstance(map, obj);
            }
        }

        private static void PrepareRule(ConfigOverride ov, string mode, object target, List<Prepared> prepared)
        {
            int marker = ov.Field.IndexOf("[].", StringComparison.Ordinal);
            if (marker <= 0)
            {
                PrepareMember(ov, mode, target, ov.Field, null, -1, false, prepared);
                return;
            }

            string collectionName = ov.Field.Substring(0, marker);
            string memberName = ov.Field.Substring(marker + 3);
            if (memberName.Length == 0) return;
            FieldInfo collectionField = FindField(target.GetType(), collectionName);
            PropertyInfo collectionProp = collectionField == null
                ? FindProperty(target.GetType(), collectionName) : null;
            object container = collectionField != null
                ? collectionField.GetValue(target)
                : (collectionProp != null ? collectionProp.GetValue(target, null) : null);
            IEnumerable sequence = container as IEnumerable;
            if (sequence == null) return;

            int index = 0;
            foreach (object element in sequence)
            {
                if (element != null)
                {
                    // Value-type elements (ResearchBonus is a struct) are boxed by the
                    // enumerator; the edit must be written back into the array/list.
                    PrepareMember(ov, mode, element, memberName, container, index,
                                  element.GetType().IsValueType, prepared);
                }
                index++;
            }
        }

        private static void PrepareMember(ConfigOverride ov, string mode, object target,
                                          string member, object container, int index,
                                          bool writeBack, List<Prepared> prepared)
        {
            FieldInfo field = FindField(target.GetType(), member);
            PropertyInfo prop = field == null ? FindProperty(target.GetType(), member) : null;
            if (field == null && (prop == null || !prop.CanWrite)) return;

            Type memberType = field != null ? field.FieldType : prop.PropertyType;
            object current = field != null ? field.GetValue(target) : prop.GetValue(target, null);
            MemberKey key = new MemberKey
            {
                Owner = writeBack ? container : target,
                Member = field != null ? (MemberInfo)field : prop,
                Index = writeBack ? index : -1,
            };

            Baseline baseline;
            if (!Baselines.TryGetValue(key, out baseline))
            {
                baseline = new Baseline
                {
                    Instance = target, Value = current, Field = field, Property = prop,
                    Container = container, Index = index, WriteBack = writeBack,
                };
                Baselines[key] = baseline;
            }
            prepared.Add(new Prepared
            {
                Rule = ov, Mode = mode, MemberType = memberType, Baseline = baseline, Key = key,
            });
        }

        private static FieldInfo FindField(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                FieldInfo field = t.GetField(name, MemberFlags);
                if (field != null) return field;
            }
            return null;
        }

        private static PropertyInfo FindProperty(Type type, string name)
        {
            for (Type t = type; t != null; t = t.BaseType)
            {
                PropertyInfo prop = t.GetProperty(name, MemberFlags);
                if (prop != null) return prop;
            }
            return null;
        }

        /// <summary>Returns null for an unknown mode so the caller can warn and skip the rule. F-005.</summary>
        private static string NormalizeMode(string raw)
        {
            string mode = string.IsNullOrEmpty(raw) ? "multiply" : raw.Trim().ToLowerInvariant();
            if (mode == "multiply" || mode == "add" || mode == "set") return mode;
            return null;
        }

        /// <summary>Relative modes are computed from the pristine baseline, not the live value.</summary>
        private static object Compute(ConfigOverride ov, string mode, Type targetType, object baseline)
        {
            if (mode == "set") return ConvertValue(ov.Value, targetType);
            if (targetType == typeof(bool) || targetType == typeof(string) || baseline == null)
                throw new InvalidOperationException("relative override requires a numeric baseline");

            double cur = Convert.ToDouble(baseline, CultureInfo.InvariantCulture);
            double next = mode == "add" ? cur + ov.Delta : cur * ov.Factor;
            if (double.IsNaN(next) || double.IsInfinity(next)
                || (targetType == typeof(float) && Math.Abs(next) > float.MaxValue))
                throw new OverflowException("override value out of range");
            if (targetType.IsEnum)
                return Enum.ToObject(targetType, checked((int)Math.Round(next, MidpointRounding.AwayFromZero)));
            // 整数和枚举统一使用远离零舍入，避免 0.5 边界出现不同结果。
            if (targetType == typeof(int) || targetType == typeof(short)
                || targetType == typeof(byte) || targetType == typeof(long))
                return Convert.ChangeType(Math.Round(next, MidpointRounding.AwayFromZero),
                    targetType, CultureInfo.InvariantCulture);
            return Convert.ChangeType(next, targetType, CultureInfo.InvariantCulture);
        }

        private static object ConvertValue(object raw, Type target)
        {
            if (raw == null) return null;
            JValue jv = raw as JValue;
            if (jv != null) raw = jv.Value;
            if (raw == null) return null;
            if (target.IsInstanceOfType(raw)) return raw;
            if (target.IsEnum) return Enum.Parse(target, Convert.ToString(raw, CultureInfo.InvariantCulture), true);
            Type underlying = Nullable.GetUnderlyingType(target);
            if (underlying != null) target = underlying;
            return Convert.ChangeType(raw, target, CultureInfo.InvariantCulture);
        }

        private static Type FindConfigsType()
        {
            if (_configsType != null) return _configsType;
            _configsType = ReflectionUtil.FindType(ConfigsTypeName);
            return _configsType;
        }
    }

    public static class ReflectionUtil
    {
        private static readonly Dictionary<string, Type> Resolved =
            new Dictionary<string, Type>();
        private static int _assemblyCount;

        static ReflectionUtil()
        {
            _assemblyCount = AppDomain.CurrentDomain.GetAssemblies().Length;
            AppDomain.CurrentDomain.AssemblyLoad += delegate
            {
                int count = AppDomain.CurrentDomain.GetAssemblies().Length;
                lock (Resolved)
                {
                    Resolved.Clear();
                    _assemblyCount = count;
                }
            };
        }

        /// <summary>
        /// Resolve a type by full name. Names that were written with the decompiler's
        /// folder prefix ("Ifz.X") still resolve: the prefix is stripped and the rest is
        /// looked up again. Misses are cached, but the cache is dropped when a new
        /// assembly appears, so a type that loads later is found on the next call.
        /// </summary>
        public static Type FindType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            lock (Resolved)
            {
                Type cached;
                if (Resolved.TryGetValue(fullName, out cached)) return cached;
            }
            Type found = Exact(fullName);
            if (found == null && fullName.StartsWith("Ifz.", StringComparison.Ordinal))
            {
                string stripped = fullName.Substring(4);
                found = Exact(stripped);
                if (found != null)
                    ModPackLog.Info("type resolved without the Ifz prefix: " + stripped);
            }
            lock (Resolved)
            {
                Resolved[fullName] = found;
            }
            return found;
        }

        /// <summary>Find a type that only newer supported game builds provide.</summary>
        public static Type FindOptionalType(string fullName)
        {
            return FindType(fullName);
        }

        private static Type Exact(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = asm.GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }

        public static MethodInfo FindMethod(Type type, string name)
        {
            MethodInfo best = null;
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                     BindingFlags.Instance | BindingFlags.Static))
            {
                if (m.Name != name) continue;
                if (best == null || m.GetParameters().Length < best.GetParameters().Length) best = m;
            }
            return best;
        }
    }
}
