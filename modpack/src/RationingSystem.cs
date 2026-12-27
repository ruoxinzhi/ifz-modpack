using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Automatic rationing. The colony quietly starves while the player is busy fighting, and
    /// the only lever is a manual law. This system watches the stockroom against the number of
    /// mouths, and when the buffer gets thin it shifts the colony onto half or quarter rations:
    /// consumption drops (food lasts longer) but work efficiency drops with it. It releases on
    /// its own once the stock recovers, so famine becomes a slow pressure instead of a surprise
    /// wipe. Values are only ever lowered with Math.Min, so a stricter manual ration law wins.
    /// </summary>
    [Serializable]
    public class RationingSection
    {
        public bool Enabled = true;
        public float CheckHours = 2f;
        public float DaysForFullRations = 6f;
        public float DaysForHalfRations = 3f;
        public float HalfConsumption = 0.65f;
        public float QuarterConsumption = 0.40f;
        public float HalfEfficiency = 0.90f;
        public float QuarterEfficiency = 0.75f;
        public float DailyFoodPerCitizen = 1.0f;
    }

    public static class RationingMath
    {
        /// <summary>0 = full rations, 1 = half, 2 = quarter.</summary>
        public static int LevelFor(float daysOfFood, RationingSection s)
        {
            if (s == null) return 0;
            if (s.DaysForHalfRations > 0f && daysOfFood < s.DaysForHalfRations) return 2;
            if (s.DaysForFullRations > 0f && daysOfFood < s.DaysForFullRations) return 1;
            return 0;
        }

        public static float ConsumptionFactor(int level, RationingSection s)
        {
            if (s == null || level <= 0) return 1f;
            if (level >= 2) return s.QuarterConsumption > 0f ? s.QuarterConsumption : 1f;
            return s.HalfConsumption > 0f ? s.HalfConsumption : 1f;
        }

        public static float EfficiencyFactor(int level, RationingSection s)
        {
            if (s == null || level <= 0) return 1f;
            if (level >= 2) return s.QuarterEfficiency > 0f ? s.QuarterEfficiency : 1f;
            return s.HalfEfficiency > 0f ? s.HalfEfficiency : 1f;
        }

        /// <summary>Days of food left, given a daily need per citizen.</summary>
        public static float DaysOfFood(float food, int citizens, RationingSection s)
        {
            float perCitizen = s == null || s.DailyFoodPerCitizen <= 0f ? 1f : s.DailyFoodPerCitizen;
            float need = Mathf.Max(1, citizens) * perCitizen;
            if (need <= 0f) return 999f;
            return (food < 0f ? 0f : food) / need;
        }
    }

    public static class RationingState
    {
        internal sealed class Ledger
        { internal int Level, Citizens, Changes; internal float Days; }
        private static readonly Dictionary<string, Ledger> Colonies = new Dictionary<string, Ledger>(StringComparer.Ordinal);
        internal static Ledger For(string owner)
        { Ledger value; return Colonies.TryGetValue(owner, out value) ? value : null; }
        public static int Level { get { Ledger state = For(GameplayColonies.LocalOwner); return state == null ? 0 : state.Level; } }
        public static float DaysOfFood { get { Ledger state = For(GameplayColonies.LocalOwner); return state == null ? 0f : state.Days; } }
        public static int LastCitizens { get { Ledger state = For(GameplayColonies.LocalOwner); return state == null ? 0 : state.Citizens; } }
        public static int Changes { get { Ledger state = For(GameplayColonies.LocalOwner); return state == null ? 0 : state.Changes; } }

        public static void Reset()
        {
            Colonies.Clear();
        }

        /// <summary>Returns the new level when it changed, otherwise -1.</summary>
        public static int Update(float days, int citizens, RationingSection s)
        { return UpdateFor(GameplayColonies.LocalOwner, days, citizens, s); }

        internal static int UpdateFor(string owner, float days, int citizens, RationingSection s)
        {
            Ledger state = For(owner);
            if (state == null) Colonies[owner] = state = new Ledger();
            state.Days = days;
            state.Citizens = citizens;
            int level = RationingMath.LevelFor(days, s);
            if (level == state.Level) return -1;
            state.Level = level;
            state.Changes++;
            return level;
        }

        internal static void ApplyRemote(string owner, int level, float days, int citizens, int changes)
        { Colonies[owner] = new Ledger { Level = level, Days = days, Citizens = citizens, Changes = changes }; }

        public static float ConsumptionFactor(RationingSection s)
        {
            return RationingMath.ConsumptionFactor(Level, s);
        }

        public static float EfficiencyFactor(RationingSection s)
        {
            return RationingMath.EfficiencyFactor(Level, s);
        }

        public static string LevelName()
        {
            return Level <= 0 ? "full" : (Level == 1 ? "half" : "quarter");
        }
    }

    public static class RationingPatches
    {
        private const string HarmonyId = "ifz.modpack.rationing";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static RationingSection _s;
        private static float _checkAccum;
        private static float _lastSample = -1f;
        [ThreadStatic] private static string _foodOwner;

        public static bool Applied { get { return _applied; } }

        public static void ResetSession()
        {
            _checkAccum = 0f;
            _lastSample = -1f;
            RationingState.Reset();
            _foodOwner = null;
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            RationingSection section = cfg.Rationing;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("rationing layer disabled by config");
                return 0;
            }

            Type laws = ReflectionUtil.FindType("Gameplay.Laws.LawsController");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            MethodInfo consumption = laws == null ? null
                : laws.GetMethod("GetConsumptionModifier", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo efficiency = null;
            if (character != null)
            {
                PropertyInfo p = character.GetProperty("WorkerEfficiencyModifier",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) efficiency = p.GetGetMethod();
            }
            if (consumption == null && efficiency == null)
            {
                ModPackLog.Warn("rationing layer skipped: no efficiency/consumption target");
                return 0;
            }

            _s = section;
            _checkAccum = 0f;
            _lastSample = -1f;
            int applied = 0;
            if (consumption != null)
            {
                Harmony.Patch(consumption, null, new HarmonyMethod(
                    typeof(RationingPatches).GetMethod("ConsumptionPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }
            if (efficiency != null)
            {
                Harmony.Patch(efficiency, null, new HarmonyMethod(
                    typeof(RationingPatches).GetMethod("EfficiencyPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // Capture the live stockroom when the spawner asks it for ammo; that call is
            // guaranteed once per game hour, so resources resolve even when Zenject's project
            // container does not expose the scene-bound controller.
            Type stockrooms = ReflectionUtil.FindType("Controllers.StockroomsController");
            MethodInfo quantity = stockrooms == null ? null
                : stockrooms.GetMethod("GetResourceQuantity", BindingFlags.Public | BindingFlags.Instance);
            if (quantity != null)
            {
                Harmony.Patch(quantity, null, new HarmonyMethod(
                    typeof(RationingPatches).GetMethod("CaptureStockroomsPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }
            Type consumer = ReflectionUtil.FindType("Gameplay.Units.FoodConsuming.FoodConsumer");
            MethodInfo eat = consumer == null ? null : ReflectionUtil.FindMethod(consumer, "TryToConsume");
            if (eat != null)
            {
                const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
                Harmony.Patch(eat, new HarmonyMethod(typeof(RationingPatches).GetMethod("FoodContextPrefix", hidden)),
                    null, null, new HarmonyMethod(typeof(RationingPatches).GetMethod("FoodContextFinalizer", hidden)));
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("rationing layer armed: hooks=" + applied
                            + " full>=" + section.DaysForFullRations + "d"
                            + " half>=" + section.DaysForHalfRations + "d"
                            + " quarterConsumption=" + section.QuarterConsumption.ToString("0.00"));
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("rationing unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            ResetSession();
        }

        /// <summary>Never raises consumption: a stricter manual law stays in effect.</summary>
        public static void ConsumptionPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            if (_foodOwner == "") return;
            RationingState.Ledger state = RationingState.For(_foodOwner ?? GameplayColonies.LocalOwner);
            float factor = RationingMath.ConsumptionFactor(state == null ? 0 : state.Level, _s);
            if (factor <= 0f || factor >= 0.999f) return;
            try
            {
                if (factor < __result) __result = factor;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("rationing consumption hook: " + e.Message); }
        }

        public static void EfficiencyPostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f
                || !GameBridge.IsPlayer(__instance)) return;
            RationingState.Ledger state = RationingState.For(GameplayColonies.OwnerOf(__instance));
            float factor = RationingMath.EfficiencyFactor(state == null ? 0 : state.Level, _s);
            if (factor <= 0f || factor >= 0.999f) return;
            try { __result *= factor; }
            catch (Exception e) { ModPackLog.VerboseInfo("rationing efficiency hook: " + e.Message); }
        }

        public static void CaptureStockroomsPostfix(object __instance)
        {
            if (__instance != null) GameBridge.CaptureStockrooms(__instance);
        }

        private static void FoodContextPrefix(object __instance, out object __state)
        {
            __state = _foodOwner;
            object person = GameBridge.Member(__instance, "_owner");
            _foodOwner = GameBridge.IsPlayer(person) ? GameplayColonies.OwnerOf(person) : "";
        }

        private static Exception FoodContextFinalizer(object __state, Exception __exception)
        { _foodOwner = __state as string; return __exception; }

        internal static float? ConsumptionFor(string owner)
        {
            string previous = _foodOwner;
            try
            {
                _foodOwner = owner;
                object laws = GameBridge.Resolve("Gameplay.Laws.LawsController");
                MethodInfo method = laws == null ? null : RefCache.Method(laws.GetType(), "GetConsumptionModifier", 0, false);
                if (method == null) return null;
                float value = Convert.ToSingle(method.Invoke(laws, null));
                return float.IsNaN(value) || float.IsInfinity(value) || value < 0f ? (float?)null : value;
            }
            catch (Exception) { return null; }
            finally { _foodOwner = previous; }
        }

        public static void Tick()
        {
            if (!_applied || _s == null) return;
            float now = GameBridge.Now;
            if (now <= 0f || GameBridge.Paused) return;
            float hour = GameBridge.HourSeconds;
            if (_lastSample < 0f) { _lastSample = now; return; }
            float dt = now - _lastSample;
            // F-008: an older save rewinds GameplayTime; re-anchor so ration tiers keep updating.
            if (dt <= 0f) { _lastSample = now; return; }
            _lastSample = now;
            if (dt > 5f) dt = 5f;
            _checkAccum += dt;
            if (_checkAccum < Mathf.Max(0.5f, _s.CheckHours) * hour) return;
            _checkAccum = 0f;
            Evaluate();
        }

        /// <summary>Reads the stockroom once per check; safe when the container is not resolved yet.</summary>
        public static void Evaluate()
        {
            if (_s == null) return;
            try
            {
                foreach (KeyValuePair<string, int> colony in GameplayColonies.Population())
                {
                    float rations = GameplayColonies.Resource(colony.Key, "res_food_rations");
                    float cans = GameplayColonies.Resource(colony.Key, "res_cans");
                    if (rations < 0f || cans < 0f) continue;
                    float food = rations + cans;
                    int citizens = colony.Value;
                    float days = RationingMath.DaysOfFood(food, citizens, _s);
                    int level = RationingState.UpdateFor(colony.Key, days, citizens, _s);
                    if (level >= 0)
                    {
                        ModPackLog.Info("rationing changed | owner=" + colony.Key + " level=" + level
                                        + " | food=" + food.ToString("0") + " citizens=" + citizens
                                        + " days=" + days.ToString("0.0"));
                        GameplayPresentation.RecordEvent(colony.Key, "自动配给变化",
                            (level == 0 ? "恢复正常配给。" : level == 1 ? "改为节省配给。" : "改为紧急配给。")
                            + "按正常饭量，口粮和罐头够 " + citizens + " 人吃约 " + days.ToString("0.0")
                            + " 天。耗粮为平时的 " + (RationingMath.ConsumptionFactor(level, _s) * 100f).ToString("0.#")
                            + "%，工作效率为平时的 " + (RationingMath.EfficiencyFactor(level, _s) * 100f).ToString("0.#") + "%。", 0f);
                    }
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("rationing evaluate: " + e.Message); }
        }
    }
}
