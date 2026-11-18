using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Runtime Harmony patches. Targets are resolved by type/method name so every patch is
    /// independent: if a game update renames one method, only that rule is skipped.
    /// </summary>
    public static class BehaviourPatches
    {
        private const string HarmonyId = "ifz.modpack";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static readonly Dictionary<MethodBase, PatchRule> Rules =
            new Dictionary<MethodBase, PatchRule>();

        private static readonly Dictionary<MethodBase, Stopwatch> Clocks =
            new Dictionary<MethodBase, Stopwatch>();

        /// <summary>
        /// Idempotent: drop everything this modpack patched before re-reading the config.
        /// Without this, Reload() would stack a second postfix on every enabled method. F-003.
        /// </summary>
        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("harmony unpatch failed: " + e.Message); }
            Rules.Clear();
            Clocks.Clear();
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled || cfg.HarmonyPatches == null) return 0;
            int applied = 0;

            foreach (PatchRule rule in cfg.HarmonyPatches)
            {
                if (rule == null || !rule.Enabled) continue;
                try
                {
                    Type type = ReflectionUtil.FindType(rule.Type);
                    if (type == null)
                    {
                        ModPackLog.Warn("patch skipped, type not found: " + rule.Type);
                        continue;
                    }
                    MethodInfo method = ReflectionUtil.FindMethod(type, rule.Method);
                    if (method == null)
                    {
                        ModPackLog.Warn("patch skipped, method not found: " + rule.Type + "." + rule.Method);
                        continue;
                    }

                    Rules[method] = rule;
                    HarmonyMethod prefix = null;
                    HarmonyMethod postfix = null;
                    switch (rule.Kind)
                    {
                        case "float":
                            postfix = Patch("FloatPostfix");
                            break;
                        case "int":
                            postfix = Patch("IntPostfix");
                            break;
                        case "object":
                            postfix = Patch("ObjectPostfix");
                            break;
                        case "throttle":
                            prefix = Patch("ThrottlePrefix");
                            break;
                        default:
                            ModPackLog.Warn("patch skipped, unknown kind: " + rule.Kind);
                            continue;
                    }

                    Harmony.Patch(method, prefix, postfix);
                    applied++;
                    ModPackLog.VerboseInfo("patched " + rule.Type + "." + rule.Method + " [" + rule.Kind + "]");
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("patch failed " + rule.Type + "." + rule.Method + " -> " + e.Message);
                }
            }

            ModPackLog.Info("harmony patches applied: " + applied + "/" + cfg.HarmonyPatches.Count);
            return applied;
        }

        private static HarmonyMethod Patch(string name)
        {
            return new HarmonyMethod(typeof(BehaviourPatches).GetMethod(
                name, BindingFlags.Public | BindingFlags.Static));
        }

        public static void FloatPostfix(ref float __result, MethodBase __originalMethod)
        {
            PatchRule r;
            if (!Rules.TryGetValue(__originalMethod, out r)) return;
            __result = __result * r.Multiplier + r.Add;
        }

        public static void IntPostfix(ref int __result, MethodBase __originalMethod)
        {
            PatchRule r;
            if (!Rules.TryGetValue(__originalMethod, out r)) return;
            __result = (int)Math.Round(__result * r.Multiplier + r.Add, MidpointRounding.AwayFromZero);
        }

        public static void ObjectPostfix(object __result, MethodBase __originalMethod)
        {
            PatchRule r;
            if (!Rules.TryGetValue(__originalMethod, out r)) return;
            if (__result == null || string.IsNullOrEmpty(r.ResultField)) return;
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo field = __result.GetType().GetField(r.ResultField, flags);
                if (field == null) return;
                float current = Convert.ToSingle(field.GetValue(__result), CultureInfo.InvariantCulture);
                object value = Convert.ChangeType(current * r.Multiplier + r.Add,
                                                 field.FieldType, CultureInfo.InvariantCulture);
                field.SetValue(__result, value);
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("object postfix skipped: " + e.Message);
            }
        }

        public static bool ThrottlePrefix(MethodBase __originalMethod)
        {
            PatchRule r;
            if (!Rules.TryGetValue(__originalMethod, out r)) return true;
            Stopwatch clock;
            if (!Clocks.TryGetValue(__originalMethod, out clock))
            {
                clock = Stopwatch.StartNew();
                Clocks[__originalMethod] = clock;
                return true;
            }
            if (clock.ElapsedMilliseconds < r.MinIntervalMs) return false;
            clock.Restart();
            return true;
        }
    }
}
