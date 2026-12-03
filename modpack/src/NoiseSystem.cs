using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Combat noise. The vanilla game never connects how loudly you fight with what comes for
    /// you, so a player can empty a machine gun outside the base and nothing answers. This
    /// system accumulates a settlement-wide heat value from every attack, decays it over game
    /// time, and feeds it back into the horde: louder colonies get bigger swarms and more
    /// frequent night raids. Melee is quiet, firearms are not, so it creates a real choice.
    /// </summary>
    [Serializable]
    public class NoiseSection
    {
        public bool Enabled = true;
        public float NoisePerShot = 6f;          // heat per firearm attack
        public float NoisePerMelee = 1.2f;       // heat per melee swing
        public float DecayPerHour = 4f;          // heat lost per game hour
        public float MaxHeat = 120f;
        public float AggroBonusPerHeat = 0.012f; // +1.2% swarm size per heat
        public float MaxAggroBonus = 1.20f;      // capped at +120%
        public float RaidChanceBonusPerHeat = 0.004f;
        public float MaxRaidChanceBonus = 0.30f;
    }

    public static class NoiseHeat
    {
        public static NoiseSection Settings { get; private set; }
        public static bool Armed { get; private set; }

        private static float _heat;
        private static int _shots;
        private static int _melee;
        private static float _lastDecay = -1f;
        private static float _lastLog = -1f;

        public static float Heat { get { return _heat; } }
        public static int Shots { get { return _shots; } }
        public static int MeleeSwings { get { return _melee; } }

        public static float AggroMultiplier
        {
            get
            {
                NoiseSection s = Settings;
                if (!Armed || s == null || s.AggroBonusPerHeat <= 0f) return 1f;
                float bonus = _heat * s.AggroBonusPerHeat;
                if (bonus > s.MaxAggroBonus) bonus = s.MaxAggroBonus;
                return 1f + bonus;
            }
        }

        public static float RaidChanceBonus
        {
            get
            {
                NoiseSection s = Settings;
                if (!Armed || s == null || s.RaidChanceBonusPerHeat <= 0f) return 0f;
                float bonus = _heat * s.RaidChanceBonusPerHeat;
                if (bonus > s.MaxRaidChanceBonus) bonus = s.MaxRaidChanceBonus;
                return bonus;
            }
        }

        public static void Arm(NoiseSection settings)
        {
            Settings = settings;
            Armed = settings != null && settings.Enabled;
            Reset();
        }

        public static void Reset()
        {
            _heat = 0f;
            _shots = 0;
            _melee = 0;
            _lastDecay = -1f;
            _lastLog = -1f;
        }

        public static void Disarm()
        {
            Armed = false;
            Settings = null;
            Reset();
        }

        /// <summary>Registers one attack. Firearms are loud, melee is nearly silent.</summary>
        public static void AddNoise(bool melee)
        {
            NoiseSection s = Settings;
            if (!Armed || s == null) return;
            float amount = melee ? s.NoisePerMelee : s.NoisePerShot;
            if (amount <= 0f) return;
            _heat += amount;
            if (s.MaxHeat > 0f && _heat > s.MaxHeat) _heat = s.MaxHeat;
            if (melee) _melee++;
            else _shots++;
        }

        /// <summary>Decay is expressed per game hour so it scales with the day-length setting.</summary>
        public static void Tick(float now, float dt)
        {
            NoiseSection s = Settings;
            if (!Armed || s == null) return;
            if (dt > 0f && s.DecayPerHour > 0f && _heat > 0f)
            {
                float hour = GameBridge.HourSeconds;
                _heat -= s.DecayPerHour * (dt / hour);
                if (_heat < 0f) _heat = 0f;
            }
            if (_heat > 0f && _lastLog > 0f && now - _lastLog >= 300f)
            {
                _lastLog = now;
                ModPackLog.Info(StatsLine());
            }
            else if (_heat > 0f && _lastLog < 0f)
            {
                _lastLog = now;
            }
            _lastDecay = now;
        }

        public static string StatsLine()
        {
            return "noise | heat=" + _heat.ToString("0.0") + "/" + (Settings == null ? 0f : Settings.MaxHeat).ToString("0")
                   + " aggro=x" + AggroMultiplier.ToString("0.00")
                   + " raidBonus=+" + (RaidChanceBonus * 100f).ToString("0.0") + "%"
                   + " shots=" + _shots + " melee=" + _melee;
        }
    }

    /// <summary>
    /// Harmony wiring for the noise layer: one hook counts attacks, one hook feeds the heat
    /// into the swarm spawner's aggro evaluation (which decides how large the next wave is).
    /// </summary>
    public static class NoisePatches
    {
        private const string HarmonyId = "ifz.modpack.noise";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static NoiseSection _s;
        private static float _lastTickSample = -1f;

        public static bool Applied { get { return _applied; } }

        public static void ResetSession()
        {
            NoiseHeat.Reset();
            _lastTickSample = -1f;
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            NoiseSection section = cfg.Noise;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("noise layer disabled by config");
                return 0;
            }

            Type handler = ReflectionUtil.FindType("Gameplay.Units.Characters.CharacterFightHandler");
            Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
            MethodInfo attack = handler == null ? null : GameBridge.Method(handler, "TryRemoveAmmo");
            MethodInfo aggro = spawner == null ? null : ReflectionUtil.FindMethod(spawner, "GetAggroPoints");
            if (attack == null || aggro == null)
            {
                ModPackLog.Warn("noise layer skipped: TryRemoveAmmo/GetAggroPoints not found");
                return 0;
            }

            _s = section;
            NoiseHeat.Arm(section);
            int applied = 0;
            Harmony.Patch(attack, null, new HarmonyMethod(
                typeof(NoisePatches).GetMethod("AttackPostfix", BindingFlags.Public | BindingFlags.Static)));
            applied++;
            Harmony.Patch(aggro, null, new HarmonyMethod(
                typeof(NoisePatches).GetMethod("AggroPostfix", BindingFlags.Public | BindingFlags.Static)));
            applied++;

            _applied = applied > 0;
            _lastTickSample = -1f;
            ModPackLog.Info("noise layer armed: hooks=" + applied
                            + " shot=" + section.NoisePerShot + " melee=" + section.NoisePerMelee
                            + " decay=" + section.DecayPerHour + "/h"
                            + " maxAggro=+" + (section.MaxAggroBonus * 100f).ToString("0") + "%"
                            + " maxRaid=+" + (section.MaxRaidChanceBonus * 100f).ToString("0") + "%");
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("noise unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            NoiseHeat.Disarm();
        }

        /// <summary>Every attack (hit or miss) passes through TryRemoveAmmo.</summary>
        public static void AttackPostfix(object __instance, object weapon)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority) return;
            try
            {
                object owner = GameBridge.OwnerOf(__instance);
                if (owner == null || !GameBridge.IsPlayer(owner)) return;
                NoiseHeat.AddNoise(GameBridge.IsMeleeWeapon(weapon));
            }
            catch (Exception e) { ModPackLog.VerboseInfo("noise attack hook: " + e.Message); }
        }

        /// <summary>Louder colony -> larger swarm. The spawner reads this when sizing a wave.</summary>
        public static void AggroPostfix(ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            float multiplier = NoiseHeat.AggroMultiplier;
            if (multiplier <= 1.0001f) return;
            try
            {
                __result *= multiplier;
                ModPackLog.VerboseInfo("noise aggro x" + multiplier.ToString("0.00")
                                       + " -> " + __result.ToString("0"));
            }
            catch (Exception e) { ModPackLog.VerboseInfo("noise aggro hook: " + e.Message); }
        }

        /// <summary>Called from ModPackRunner.Update with game-time delta.</summary>
        public static void Tick()
        {
            if (!_applied || _s == null) return;
            float now = GameBridge.Now;
            if (now <= 0f) return;
            if (_lastTickSample < 0f) { _lastTickSample = now; return; }
            float dt = now - _lastTickSample;
            // F-008: an older save rewinds GameplayTime; re-anchor so heat decay keeps running.
            if (dt <= 0f) { _lastTickSample = now; return; }
            _lastTickSample = now;
            if (dt > 5f) dt = 5f;
            NoiseHeat.Tick(now, dt);
        }
    }
}
