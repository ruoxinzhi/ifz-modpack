using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Wires the 24 solar terms into the game's REAL agricultural chain. Both hook targets have
    /// verified consumers:
    ///   ProductionWork.GetCurrentTemperatureEfficiency() -> ProductionWork.cs:489 advances
    ///       CurrentProductionTime, and is displayed by NeedsPanel / ProductionBar tooltips.
    ///   ProductionData.GetProfitPairs()                 -> ProductionWork.cs:609 ProduceResources
    ///       is the actual harvest quantity. Several UI panels call it too, so the tooltip shows
    ///       the season-adjusted number rather than a stale base value.
    ///
    /// Both adjustments are postfixes. Harvest queries carry the calling production work or
    /// native production panel's structure, so shared data cannot penalize greenhouses or
    /// workshops which happen to produce the same resource as open farmland.
    /// </summary>
    public static class SolarTermPatches
    {
        private const string HarmonyId = "ifz.modpack.solarterm";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static SolarTermSection _s;
        private static bool _applied;
        private static SolarTerm _current;
        private static int _lastDay = -1;
        private static int _forcedDay = -1;
        private static long _growthAdjusted;
        private static long _harvestAdjusted;
        private static long _stopsPrevented;
        [ThreadStatic] private static object _profitStructure;

        /// <summary>
        /// ProductionWork.CanExecute (0.26.10) refuses to run when the temperature efficiency is
        /// below this value. The frost penalty is meant to slow a field, never to switch it
        /// off on its own, so a field the game itself would run is kept just above it.
        /// </summary>
        public const float NativeStopEfficiency = 0.001f;

        /// <summary>
        /// &gt; 0 while the game's own IsTooColdToFarm / IsTooHotToFarm is asking. Those drive
        /// the native winter/drought notifications; they keep their vanilla meaning unless
        /// SolarTermSection.AffectNativeFarmAlerts says otherwise. Reset every Tick, so an
        /// exception inside the game can never leave the probe stuck.
        /// </summary>
        private static int _alertProbe;

        private static readonly Dictionary<Type, bool> FarmlandTypes = new Dictionary<Type, bool>();
        private static readonly Dictionary<Type, ConstructorInfo> PairCtors =
            new Dictionary<Type, ConstructorInfo>();

        public static bool Applied { get { return _applied; } }
        public static SolarTerm Current { get { return _current; } }
        public static long GrowthAdjusted { get { return _growthAdjusted; } }
        public static long HarvestAdjusted { get { return _harvestAdjusted; } }
        public static long StopsPrevented { get { return _stopsPrevented; } }

        /// <summary>Test seam: drive the calendar without a live TimeController.</summary>
        public static void ForceDayForTest(int dayOfYear) { _forcedDay = dayOfYear; }
        public static void ClearForcedDay() { _forcedDay = -1; }

        public static float Temperature
        {
            get { return EnvironmentModel.Temperature; }
        }

        /// <summary>
        /// TimeController.DayOfYearInGame is an INSTANCE property. WeatherController keeps the
        /// live TimeController in its _timeController field, and EnvironmentModel already
        /// captures that controller through its own Update patch (Zenject cannot resolve it).
        /// </summary>
        public static int DayOfYear()
        {
            if (_forcedDay >= 0) return _forcedDay;
            try
            {
                object weather = EnvironmentModel.Controller;
                object time = weather == null ? null : GameBridge.Member(weather, "_timeController");
                object value = time == null ? null : GameBridge.Member(time, "DayOfYearInGame");
                if (value != null) return Convert.ToInt32(value);
            }
            catch (Exception) { }
            return GameBridge.Day % SolarTerms.DaysPerYear;
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            SolarTermSection section = cfg.SolarTerms;
            if (section == null || !section.Enabled) return 0;
            _s = section;

            int applied = 0;
            MethodInfo growth = typeof(SolarTermPatches).GetMethod(
                "GrowthPostfix", BindingFlags.Public | BindingFlags.Static);
            Type work = ReflectionUtil.FindType("Gameplay.Production.ProductionWork");
            MethodInfo efficiency = work == null ? null : work.GetMethod(
                "GetCurrentTemperatureEfficiency", BindingFlags.Public | BindingFlags.Instance);
            if (efficiency != null)
            {
                Harmony.Patch(efficiency, null, new HarmonyMethod(growth));
                applied++;
            }
            else ModPackLog.Warn("solar terms skipped: ProductionWork.GetCurrentTemperatureEfficiency not found");

            // 0.26.10 notifications: winter / drought ask the same efficiency. Keep them on
            // the game's own reading unless the profile wants the season to count too.
            if (efficiency != null && !section.AffectNativeFarmAlerts)
            {
                MethodInfo enter = typeof(SolarTermPatches).GetMethod(
                    "AlertProbePrefix", BindingFlags.Public | BindingFlags.Static);
                MethodInfo leave = typeof(SolarTermPatches).GetMethod(
                    "AlertProbePostfix", BindingFlags.Public | BindingFlags.Static);
                string[] alerts = { "IsTooColdToFarm", "IsTooHotToFarm" };
                for (int i = 0; i < alerts.Length; i++)
                {
                    MethodInfo alert = work.GetMethod(alerts[i], BindingFlags.Public | BindingFlags.Instance,
                                                      null, Type.EmptyTypes, null);
                    if (alert == null) continue;          // older game: no such alert
                    Harmony.Patch(alert, new HarmonyMethod(enter), new HarmonyMethod(leave));
                    applied++;
                }
            }

            MethodInfo profit = typeof(SolarTermPatches).GetMethod(
                "ProfitPostfix", BindingFlags.Public | BindingFlags.Static);
            Type data = ReflectionUtil.FindType("ProductionData");
            MethodInfo pairs = data == null ? null : data.GetMethod(
                "GetProfitPairs", BindingFlags.Public | BindingFlags.Instance);
            if (pairs != null)
            {
                Harmony.Patch(pairs, null, new HarmonyMethod(profit));
                applied++;
                applied += PatchProfitContext(work, "CanExecute", false);
                applied += PatchProfitContext(work, "CanStoreProductionProfit", false);
                applied += PatchProfitContext(work, "ProduceResources", false);
                applied += PatchProfitContext(ReflectionUtil.FindType("UI.InfoPanels.NestedUIElements.ProductionBar"),
                    "RefreshBar", false);
                applied += PatchProfitContext(ReflectionUtil.FindType("UI.InfoPanels.NestedUIElements.ProductionPanel"),
                    "SetProduction", true);
            }
            else ModPackLog.Warn("solar terms skipped: ProductionData.GetProfitPairs not found");

            if (applied > 0)
            {
                if (!WeatherPatches.Applied)
                {
                    Type weather = ReflectionUtil.FindType("Controllers.Weather.WeatherController");
                    MethodInfo update = weather == null ? null : ReflectionUtil.FindMethod(weather, "Update");
                    if (update != null)
                    {
                        Harmony.Patch(update, new HarmonyMethod(typeof(WeatherPatches).GetMethod("CapturePrefix")), null);
                        applied++;
                    }
                }
                EnvironmentModel.Refresh(true);
                _applied = true;
                _current = SolarTerms.ForDay(DayOfYear());
                _lastDay = DayOfYear();
                ModPackLog.Info("solar terms armed: hooks=" + applied + " term=" + _current.Name
                                + " growth=" + _current.Growth.ToString("0.00")
                                + " yield=" + _current.Yield.ToString("0.00"));
                ModPackHud.SetSolarTerm(Display());
            }
            return applied;
        }

        private static int PatchProfitContext(Type owner, string name, bool fromArgument)
        {
            MethodInfo method = owner == null ? null : ReflectionUtil.FindMethod(owner, name);
            if (method == null) return 0;
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            Harmony.Patch(method, new HarmonyMethod(typeof(SolarTermPatches).GetMethod(
                fromArgument ? "ProfitPanelContextPrefix" : "ProfitContextPrefix", flags)), null, null,
                new HarmonyMethod(typeof(SolarTermPatches).GetMethod("ProfitContextFinalizer", flags)));
            return 1;
        }

        private static void ProfitContextPrefix(object __instance, out object __state)
        {
            __state = _profitStructure;
            object work = GameBridge.Member(__instance, "_productionWork") ?? __instance;
            _profitStructure = GameBridge.Member(work, "Structure");
        }

        private static void ProfitPanelContextPrefix(object productionWork, out object __state)
        {
            ProfitContextPrefix(productionWork, out __state);
        }

        private static Exception ProfitContextFinalizer(object __state, Exception __exception)
        {
            _profitStructure = __state;
            return __exception;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("solar-term unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _current = null;
            _lastDay = -1;
            _forcedDay = -1;
            _alertProbe = 0;
            _profitStructure = null;
            FarmlandTypes.Clear();
            PairCtors.Clear();
            ModPackHud.SetSolarTerm("");
        }

        /// <summary>Once per frame; re-anchors unconditionally so an older save cannot freeze it.</summary>
        public static void Tick()
        {
            if (!_applied || _s == null) return;
            EnvironmentModel.Refresh(false);
            _alertProbe = 0;
            int day = DayOfYear();
            if (day == _lastDay) return;
            _lastDay = day;                       // F-008: always re-anchor, including a rewind
            SolarTerm next = SolarTerms.ForDay(day);
            if (next == _current) return;
            _current = next;
            ModPackLog.Info("solar term changed | day=" + day + " | " + Display());
            ModPackHud.SetSolarTerm(Display());
        }

        public static string Display()
        {
            if (_s == null || _current == null) return "";
            return SolarTerms.Display(_current, Temperature,
                                      _s.FrostTemperatureC, _s.MaxFrostPenalty);
        }

        private static float GrowthFactor()
        {
            return SolarTerms.GrowthFactor(_current, Temperature,
                                          _s.FrostTemperatureC, _s.MaxFrostPenalty);
        }

        private static float YieldFactor()
        {
            return SolarTerms.YieldFactor(_current, Temperature,
                                         _s.FrostTemperatureC, _s.MaxFrostPenalty);
        }

        private static bool IsCrop(object resourceType)
        {
            if (resourceType == null || _s == null) return false;
            string id = resourceType.ToString();
            List<string> crops = _s.CropResourceIds;
            if (crops == null) return false;
            for (int i = 0; i < crops.Count; i++)
                if (string.Equals(crops[i], id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsFarmland(object structure)
        {
            if (structure == null) return false;
            Type type = structure.GetType();
            bool known;
            if (FarmlandTypes.TryGetValue(type, out known)) return known;
            string name = type.FullName;
            known = name != null && name.IndexOf("Farmland", StringComparison.Ordinal) >= 0;
            FarmlandTypes[type] = known;
            return known;
        }

        /// <summary>GreenhouseAppearance derives from FarmlandAppearance; a greenhouse ignores seasons.</summary>
        private static bool IsGreenhouse(object structure)
        {
            object appearance = GameBridge.Member(structure, "AppearanceHandler");
            if (appearance == null) appearance = InheritedField(structure, "_objectAppearance");
            if (appearance == null) appearance = GameBridge.Member(structure, "ObjectAppearance");
            if (appearance == null) return false;
            string name = appearance.GetType().Name;
            return name != null && name.IndexOf("Greenhouse", StringComparison.Ordinal) >= 0;
        }

        /// <summary>Type.GetField does not return inherited non-public fields; walk the chain.</summary>
        private static object InheritedField(object target, string name)
        {
            for (Type t = target.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                                               BindingFlags.Instance);
                if (f == null) continue;
                try { return f.GetValue(target); }
                catch (Exception) { return null; }
            }
            return null;
        }

        public static void AlertProbePrefix() { _alertProbe++; }

        public static void AlertProbePostfix() { if (_alertProbe > 0) _alertProbe--; }

        /// <summary>
        /// Season-adjusted efficiency that never switches a running field off by itself:
        /// if the game would run it (vanilla &gt;= the stop line), the result stays above the
        /// line; if the game already stops it, the season does not bring it back.
        /// </summary>
        public static float KeepRunning(float vanilla, float adjusted)
        {
            if (adjusted < 0f) adjusted = 0f;
            if (vanilla >= NativeStopEfficiency && adjusted < NativeStopEfficiency)
                return NativeStopEfficiency * 1.5f;
            return adjusted;
        }

        /// <summary>Postfix on ProductionWork.GetCurrentTemperatureEfficiency().</summary>
        public static void GrowthPostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || _alertProbe > 0) return;
            try
            {
                object structure = GameBridge.Member(__instance, "Structure");
                if (!IsFarmland(structure)) return;
                if (_s.GreenhouseImmune && IsGreenhouse(structure)) return;
                float factor = GrowthFactor();
                if (Mathf.Abs(factor - 1f) < 0.001f) return;
                float vanilla = __result;
                float adjusted = KeepRunning(vanilla, vanilla * factor);
                if (adjusted > vanilla * factor + 1e-6f) _stopsPrevented++;
                __result = adjusted;
                _growthAdjusted++;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("solar term growth: " + e.Message); }
        }

        /// <summary>
        /// Postfix on ProductionData.GetProfitPairs(). GetProfitPairs builds a fresh list on every
        /// call, so mutating the returned items cannot corrupt the shared ScriptableObject.
        /// KeyValuePair is a struct; replace the boxed element with a new instance of the SAME
        /// generic type so the list type stays valid for every caller (game + UI + analytics).
        /// </summary>
        public static void ProfitPostfix(object __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result == null) return;
            if (!IsFarmland(_profitStructure) || (_s.GreenhouseImmune && IsGreenhouse(_profitStructure))) return;
            IList list = __result as IList;
            if (list == null || list.Count == 0) return;
            float factor = YieldFactor();
            if (Mathf.Abs(factor - 1f) < 0.001f) return;
            try
            {
                for (int i = 0; i < list.Count; i++)
                {
                    object item = list[i];
                    if (item == null) continue;
                    object key = GameBridge.Member(item, "Key");
                    object value = GameBridge.Member(item, "Value");
                    if (key == null || value == null) continue;
                    if (!IsCrop(GameBridge.Member(key, "ResourceType"))) continue;
                    float amount = Convert.ToSingle(value) * factor;
                    // 0.26.10 also calls GetProfitPairs from CanExecute / CanStoreProductionProfit
                    // every work tick, so the pair constructor is looked up once per type.
                    list[i] = PairCtor(item.GetType()).Invoke(new object[] { key, amount });
                    _harvestAdjusted++;
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("solar term harvest: " + e.Message); }
        }

        private static ConstructorInfo PairCtor(Type pairType)
        {
            ConstructorInfo ctor;
            if (PairCtors.TryGetValue(pairType, out ctor)) return ctor;
            Type[] args = pairType.IsGenericType ? pairType.GetGenericArguments() : Type.EmptyTypes;
            ctor = args.Length == 2 ? pairType.GetConstructor(args) : null;
            if (ctor == null) throw new MissingMethodException(pairType.FullName, ".ctor(key, value)");
            PairCtors[pairType] = ctor;
            return ctor;
        }
    }
}
