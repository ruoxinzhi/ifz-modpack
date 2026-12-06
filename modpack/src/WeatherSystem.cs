using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Weather as a gameplay system. The vanilla game simulates a full weather model (temperature,
    /// clouds, precipitation, wind, seasons, frost, storms) and only ever uses it for sky shaders
    /// and tooltips - the weather panel even prints "low temperature affects production efficiency"
    /// while nothing in the codebase applies such a penalty. This layer makes the weather bite:
    /// cold and heat cost work speed (heating fuel buys the penalty back), a downpour drowns
    /// gunfire so hordes notice you less, wind carries the report further, and a blizzard can jam a
    /// rifle for a frame. Cold, wet conditions also make infected bites take hold more often.
    /// </summary>
    [Serializable]
    public class WeatherSection
    {
        public bool Enabled = true;
        public float SampleSeconds = 5f;           // how often the weather controller is re-read

        // --- thresholds (vanilla WeatherConfig ships 20C / 35C but nobody reads them) ---
        public float ColdTemperature = 6f;         // cold stress starts here
        public float ColdSpan = 20f;               // ...and saturates this far below it
        public float HeatTemperature = 26f;        // heat stress starts here
        public float HeatSpan = 10f;

        // --- work efficiency ---
        public float ColdEfficiencyPenalty = 0.20f; // at full cold, -20% work speed
        public float HeatEfficiencyPenalty = 0.12f;
        public float HeatingRelief = 1f;            // 1 = full fuel coverage removes the cold penalty
        public float MinEfficiencyFactor = 0.70f;

        // --- wounds fester faster in the cold and wet ---
        public float ColdInfectionBonus = 0.35f;
        public float WetInfectionBonus = 0.20f;

        // --- horde appetite ---
        public float StormAggroReduction = 0.30f;   // rain/snow damps gunfire
        public float WindAggroBonus = 0.18f;        // wind carries it
        public float MaxAggroBonus = 0.20f;
        public float MinAggroFactor = 0.55f;

        // --- blizzard weapon jams ---
        public bool BlizzardMisfire = true;
        public float MisfireChance = 0.10f;

        // --- thresholds borrowed from the shipped weather config (kept in sync by the presets) ---
        public float MinPrecipitation = 1f;
        public float LightningPrecipitation = 8f;
        public float HeavyCloudsPercent = 90f;

        public float LogIntervalSeconds = 600f;
    }

    public static class WeatherPatches
    {
        private const string HarmonyId = "ifz.modpack.weather";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static WeatherSection _s;
        private static float _lastLog = -1f;
        private static int _misfires;

        public static bool Applied { get { return _applied; } }
        public static int Misfires { get { return _misfires; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            WeatherSection section = cfg.Weather;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("weather layer disabled by config");
                return 0;
            }

            Type weather = ReflectionUtil.FindType("Controllers.Weather.WeatherController");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
            Type handler = ReflectionUtil.FindType("Gameplay.Units.Characters.CharacterFightHandler");
            if (weather == null)
            {
                ModPackLog.Warn("weather layer skipped: WeatherController not found");
                return 0;
            }

            _s = section;
            EnvironmentModel.Configure(section);
            _misfires = 0;
            _lastLog = -1f;
            int applied = 0;

            // 1. capture the scene-bound controller from its own Update tick
            MethodInfo update = weather.GetMethod("Update", BindingFlags.NonPublic | BindingFlags.Instance);
            if (update == null)
                update = weather.GetMethod("Update", BindingFlags.Public | BindingFlags.Instance);
            if (update != null)
            {
                Harmony.Patch(update, new HarmonyMethod(
                    typeof(WeatherPatches).GetMethod("CapturePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            // 2. cold and heat slow the colony down (real consumer: WorkModule divides by efficiency)
            MethodInfo efficiency = null;
            if (character != null)
            {
                PropertyInfo p = character.GetProperty("WorkerEfficiencyModifier",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) efficiency = p.GetGetMethod();
            }
            if (efficiency != null)
            {
                Harmony.Patch(efficiency, null, new HarmonyMethod(
                    typeof(WeatherPatches).GetMethod("EfficiencyPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 3. storms damp gunfire, wind carries it
            MethodInfo aggro = spawner == null ? null : ReflectionUtil.FindMethod(spawner, "GetAggroPoints");
            if (aggro != null)
            {
                Harmony.Patch(aggro, null, new HarmonyMethod(
                    typeof(WeatherPatches).GetMethod("AggroPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 4. a blizzard can cost you the shot
            MethodInfo canAttack = handler == null ? null : ReflectionUtil.FindMethod(handler, "CanAttackThisFrame");
            if (section.BlizzardMisfire && canAttack != null)
            {
                Harmony.Patch(canAttack, new HarmonyMethod(
                    typeof(WeatherPatches).GetMethod("MisfirePrefix",
                        BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            _applied = applied > 0;
            if (applied == 0) EnvironmentModel.Reset();
            ModPackLog.Info("weather layer armed: hooks=" + applied
                            + " cold<=" + section.ColdTemperature + "C"
                            + " heat>=" + section.HeatTemperature + "C"
                            + " work=-" + (section.ColdEfficiencyPenalty * 100f).ToString("0") + "%/-"
                            + (section.HeatEfficiencyPenalty * 100f).ToString("0") + "%"
                            + " stormAggro=-" + (section.StormAggroReduction * 100f).ToString("0") + "%"
                            + " misfire=" + (section.MisfireChance * 100f).ToString("0") + "%");
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("weather unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            ResetSession();
            EnvironmentModel.Reset();
        }

        public static void ResetSession()
        {
            _lastLog = -1f;
            _misfires = 0;
            EnvironmentModel.ResetSession();
        }

        public static void CapturePrefix(object __instance)
        {
            if (__instance != null) EnvironmentModel.Capture(__instance);
        }

        /// <summary>Cold/heat work penalty, reduced by however much heating fuel the colony could burn.</summary>
        public static void EfficiencyPostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            try
            {
                float coverage = GameBridge.IsPlayer(__instance)
                    ? LogisticsState.CoverageFor(GameplayColonies.OwnerOf(__instance)) : 0f;
                float factor = EnvironmentModel.EfficiencyFactor(coverage);
                if (factor > 0f && factor < 0.999f) __result *= factor;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("weather efficiency hook: " + e.Message); }
        }

        public static void AggroPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            try
            {
                float factor = EnvironmentModel.AggroFactor();
                if (factor > 0.001f && (factor < 0.999f || factor > 1.001f)) __result *= factor;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("weather aggro hook: " + e.Message); }
        }

        /// <summary>
        /// A blizzard jams a firearm for a single attack frame. Melee is unaffected (you can
        /// always swing), and the roll is per attempt so sustained fire still gets through.
        /// </summary>
        public static bool MisfirePrefix(object __instance, object weapon, object target = null,
                                         Vector3? targetPosition = null)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return true;
            try
            {
                if (!EnvironmentModel.BlizzardConditions) return true;
                object used = AttackWeapon(__instance, weapon, target, targetPosition);
                object melee = GameBridge.Member(used, "IsMelee");
                if (!(melee is bool) || (bool)melee) return true;
                if (!CombatMath.Roll(_s.MisfireChance, UnityEngine.Random.value)) return true;
                _misfires++;
                if (_misfires <= 5 || _misfires % 20 == 0)
                    ModPackLog.Info("weather: blizzard jammed a shot (" + _misfires + " total)");
                return false;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("weather misfire hook: " + e.Message);
                return true;
            }
        }

        private static object AttackWeapon(object handler, object weapon, object target, Vector3? targetPosition)
        {
            if (weapon != null) return weapon;
            if (handler == null) return null;
            object position = targetPosition.HasValue ? (object)targetPosition.Value : GameBridge.Member(target, "Position");
            if (position is Vector3)
            {
                // The native selector can choose fists at close range even while a rifle is equipped.
                MethodInfo select = RefCache.Method(handler.GetType(), "SelectWeaponToUseByReach", 2, false);
                return select == null ? null : select.Invoke(handler, new object[] { position, null });
            }
            return GameBridge.Member(GameBridge.OwnerOf(handler), "Weapon");
        }

        public static void Tick()
        {
            if (!_applied || _s == null) return;
            try
            {
                if (GameBridge.Paused) return;
                EnvironmentModel.Refresh(false);
                float now = GameBridge.Now;
                if (_lastLog < 0f) { _lastLog = now; return; }
                float interval = _s.LogIntervalSeconds > 30f ? _s.LogIntervalSeconds : 30f;
                if (now - _lastLog < interval) return;
                _lastLog = now;
                ModPackLog.Info(EnvironmentModel.StatsLine()
                                + " efficiency=x" + EnvironmentModel.EfficiencyFactor(
                                      LogisticsState.HeatingCoverage).ToString("0.00")
                                + " jams=" + _misfires);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("weather tick: " + e.Message); }
        }
    }
}
