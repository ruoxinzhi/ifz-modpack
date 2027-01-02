using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Veterans and combat stress. Vanilla experience only feeds the knowledge/skill UI; a
    /// colonist who has survived twenty hordes shoots exactly as well as on day one, and takes
    /// a beating without any psychological cost. Here every kill is tracked per character:
    /// ranks raise real damage output, while accumulated stress from wounds lowers it, slows
    /// work, and at the threshold triggers a short "shell shock" where the soldier cannot fire.
    /// Rest (time away from damage) is the only cure, so rotation actually matters.
    /// </summary>
    [Serializable]
    public class VeterancySection
    {
        public bool Enabled = true;
        public int Rank1Kills = 3;
        public int Rank2Kills = 9;
        public int Rank3Kills = 20;
        public float DamageBonusPerRank = 0.07f;
        public float StressPerDamageFraction = 45f;   // stress per 100% max hp lost
        public float StressDecayPerHour = 9f;
        public float MaxStress = 100f;
        public float ShellShockAt = 80f;
        public float ShellShockSeconds = 10f;
        public float StressDamagePenalty = 0.35f;     // damage loss at full stress
        public float StressEfficiencyPenalty = 0.20f; // work loss at full stress
    }

    public sealed class VeteranState
    {
        public object Character;
        public object Health;
        public int Kills;
        public int Rank;
        public float Stress;
        public float ShellShockUntil = -1f;
    }

    public static class VeterancyMath
    {
        public static int RankFor(int kills, VeterancySection s)
        {
            if (s == null) return 0;
            if (s.Rank3Kills > 0 && kills >= s.Rank3Kills) return 3;
            if (s.Rank2Kills > 0 && kills >= s.Rank2Kills) return 2;
            if (s.Rank1Kills > 0 && kills >= s.Rank1Kills) return 1;
            return 0;
        }

        public static float DamageMultiplier(int rank, float stress, VeterancySection s)
        {
            if (s == null) return 1f;
            float bonus = 1f + rank * s.DamageBonusPerRank;
            float max = s.MaxStress > 0f ? s.MaxStress : 100f;
            float ratio = stress <= 0f ? 0f : (stress >= max ? 1f : stress / max);
            return bonus * (1f - ratio * s.StressDamagePenalty);
        }

        public static float EfficiencyMultiplier(float stress, VeterancySection s)
        {
            if (s == null) return 1f;
            float max = s.MaxStress > 0f ? s.MaxStress : 100f;
            float ratio = stress <= 0f ? 0f : (stress >= max ? 1f : stress / max);
            return 1f - ratio * s.StressEfficiencyPenalty;
        }
    }

    /// <summary>Per-character kill / stress ledger. Keyed on the game's Health object.</summary>
    public static class VeterancyControl
    {
        private static readonly Dictionary<object, VeteranState> States =
            new Dictionary<object, VeteranState>();
        private static int _nextPruneAt = 512;

        private static int _totalKills;
        private static int _promotions;
        private static int _shellShocks;

        public static int Tracked { get { return States.Count; } }
        public static int TotalKills { get { return _totalKills; } }
        public static int Promotions { get { return _promotions; } }
        public static int ShellShocks { get { return _shellShocks; } }

        public static void Reset()
        {
            States.Clear();
            _nextPruneAt = 512;
            _totalKills = 0;
            _promotions = 0;
            _shellShocks = 0;
        }

        public static VeteranState Get(object health)
        {
            if (health == null) return null;
            VeteranState st;
            return States.TryGetValue(health, out st) ? st : null;
        }

        public static VeteranState Ensure(object health, object character)
        {
            if (health == null) return null;
            VeteranState st;
            if (States.TryGetValue(health, out st))
            {
                if (character != null) st.Character = character;
                return st;
            }
            if (States.Count >= _nextPruneAt)
            {
                PruneDead();
                _nextPruneAt = States.Count + 256;
            }
            st = new VeteranState { Character = character, Health = health };
            States[health] = st;
            return st;
        }

        private static void PruneDead()
        {
            List<object> dead = null;
            foreach (KeyValuePair<object, VeteranState> pair in States)
            {
                VeteranState state = pair.Value;
                bool removed = !GameBridge.Alive(state.Health)
                    || (state.Character != null && !GameBridge.Alive(state.Character));
                if (!removed && GameBridge.HasMember(state.Health, "Hp"))
                    removed = GameBridge.HpOf(state.Health) <= 0f;
                if (!removed) continue;
                if (dead == null) dead = new List<object>();
                dead.Add(pair.Key);
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) States.Remove(dead[i]);
        }

        /// <summary>Returns the new rank when a promotion happened, otherwise 0.</summary>
        public static int AddKill(object health, object character, VeterancySection s)
        {
            if (s == null || health == null) return 0;
            VeteranState st = Ensure(health, character);
            if (st == null) return 0;
            st.Kills++;
            _totalKills++;
            int rank = VeterancyMath.RankFor(st.Kills, s);
            if (rank > st.Rank)
            {
                st.Rank = rank;
                _promotions++;
                return rank;
            }
            return 0;
        }

        /// <summary>Returns true when this hit pushed the soldier into shell shock.</summary>
        public static bool AddStress(object health, object character, float damage, float maxHp,
                                     float now, VeterancySection s)
        {
            if (s == null || health == null || damage <= 0f) return false;
            VeteranState st = Ensure(health, character);
            if (st == null) return false;
            float fraction = maxHp > 0f ? damage / maxHp : 0.1f;
            st.Stress += fraction * s.StressPerDamageFraction;
            float cap = s.MaxStress > 0f ? s.MaxStress : 100f;
            if (st.Stress > cap) st.Stress = cap;
            if (s.ShellShockAt > 0f && st.Stress >= s.ShellShockAt && now >= st.ShellShockUntil)
            {
                st.ShellShockUntil = now + s.ShellShockSeconds;
                st.Stress *= 0.6f;      // the panic itself burns off some tension
                _shellShocks++;
                return true;
            }
            return false;
        }

        public static bool IsShellShocked(object health, float now)
        {
            VeteranState st = Get(health);
            return st != null && st.ShellShockUntil > 0f && now < st.ShellShockUntil;
        }

        public static float DamageMultiplierFor(object health, VeterancySection s)
        {
            VeteranState st = Get(health);
            if (st == null) return 1f;
            return VeterancyMath.DamageMultiplier(st.Rank, st.Stress, s);
        }

        public static float EfficiencyFor(object health, VeterancySection s)
        {
            VeteranState st = Get(health);
            if (st == null) return 1f;
            return VeterancyMath.EfficiencyMultiplier(st.Stress, s);
        }

        public static void Decay(float dtSeconds, float hourSeconds, VeterancySection s)
        {
            if (s == null || dtSeconds <= 0f || States.Count == 0) return;
            float hours = hourSeconds > 0f ? dtSeconds / hourSeconds : 0f;
            if (hours <= 0f) return;
            float drop = s.StressDecayPerHour * hours;
            if (drop <= 0f) return;
            foreach (KeyValuePair<object, VeteranState> pair in States)
            {
                VeteranState st = pair.Value;
                if (st.Stress > 0f)
                {
                    st.Stress -= drop;
                    if (st.Stress < 0f) st.Stress = 0f;
                }
            }
        }

        public static string StatsLine()
        {
            return "veterancy | tracked=" + States.Count + " kills=" + _totalKills
                   + " promotions=" + _promotions + " shellShocks=" + _shellShocks;
        }

        internal static VeteranProgress Capture(float now)
        {
            var data = new VeteranProgress
            { TotalKills = _totalKills, Promotions = _promotions, ShellShocks = _shellShocks };
            foreach (VeteranState state in States.Values)
            {
                string id = GameplayPersistence.CharacterId(state.Character);
                if (id == null || !GameplayPersistence.LiveCharacter(state.Character, state.Health)) continue;
                data.People.Add(new VeteranProgressEntry
                {
                    Id = id, Kills = state.Kills, Rank = state.Rank, Stress = state.Stress,
                    ShellShockRemaining = Math.Max(0f, state.ShellShockUntil - now)
                });
            }
            return data;
        }

        internal static void Restore(VeteranProgress data, IDictionary<string, object> people, float now)
        {
            _totalKills = data.TotalKills; _promotions = data.Promotions; _shellShocks = data.ShellShocks;
            foreach (VeteranProgressEntry entry in data.People)
            {
                object character;
                if (!people.TryGetValue(entry.Id, out character)) continue;
                object health = GameBridge.HealthOf(character);
                States[health] = new VeteranState
                {
                    Character = character, Health = health, Kills = entry.Kills, Rank = entry.Rank,
                    Stress = entry.Stress, ShellShockUntil = now + entry.ShellShockRemaining
                };
            }
            _nextPruneAt = Math.Max(512, States.Count + 256);
            VeterancyPatches.RestoreClock(now);
        }
    }

    public static class VeterancyPatches
    {
        private const string HarmonyId = "ifz.modpack.veterancy";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static VeterancySection _s;
        private static float _lastTickSample = -1f;

        public static bool Applied { get { return _applied; } }
        internal static void RestoreClock(float now) { _lastTickSample = now; }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled)
            {
                RemoveAll();
                return 0;
            }
            VeterancySection section = cfg.Veterancy;
            if (section == null || !section.Enabled)
            {
                RemoveAll();
                ModPackLog.VerboseInfo("veterancy layer disabled by config");
                return 0;
            }
            RemoveHooks();

            Type handler = ReflectionUtil.FindType("Gameplay.Units.Characters.CharacterFightHandler");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            if (handler == null || character == null)
            {
                ModPackLog.Warn("veterancy layer skipped: Character/CharacterFightHandler not found");
                return 0;
            }

            _s = section;
            int applied = 0;

            MethodInfo getDamage = handler.GetMethod("GetDamage",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (getDamage != null)
            {
                Harmony.Patch(getDamage, null, new HarmonyMethod(
                    typeof(VeterancyPatches).GetMethod("GetDamagePostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            MethodInfo killFeed = handler.GetMethod("OnSuccessfulAttack",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (killFeed != null)
            {
                Harmony.Patch(killFeed, null, new HarmonyMethod(
                    typeof(VeterancyPatches).GetMethod("KillPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            MethodInfo receiveDamage = character.GetMethod("ReceiveDamage",
                BindingFlags.Public | BindingFlags.Instance);
            if (receiveDamage != null)
            {
                // Stress is settled from the HP the soldier really lost, so the hook is a
                // prefix/finalizer pair: armour, immunity and a protector all end without any
                // HP loss and must not raise stress (the same rule as the Anchor wound count).
                Harmony.Patch(receiveDamage, new HarmonyMethod(
                        typeof(VeterancyPatches).GetMethod("ReceiveDamagePrefix",
                            BindingFlags.Public | BindingFlags.Static)),
                    null, null, new HarmonyMethod(
                        typeof(VeterancyPatches).GetMethod("ReceiveDamageFinalizer",
                            BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            MethodInfo canAttack = handler.GetMethod("CanAttackThisFrame",
                BindingFlags.Public | BindingFlags.Instance);
            if (canAttack != null)
            {
                Harmony.Patch(canAttack, new HarmonyMethod(
                    typeof(VeterancyPatches).GetMethod("CanAttackPrefix",
                        BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            PropertyInfo efficiency = character.GetProperty("WorkerEfficiencyModifier",
                BindingFlags.Public | BindingFlags.Instance);
            if (efficiency != null && efficiency.GetGetMethod() != null)
            {
                Harmony.Patch(efficiency.GetGetMethod(), null, new HarmonyMethod(
                    typeof(VeterancyPatches).GetMethod("EfficiencyPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("veterancy layer armed: hooks=" + applied
                            + " ranks=" + section.Rank1Kills + "/" + section.Rank2Kills + "/" + section.Rank3Kills
                            + " dmg=+" + (section.DamageBonusPerRank * 100f).ToString("0") + "%/rank"
                            + " shellShock=" + section.ShellShockAt.ToString("0") + "@" + section.ShellShockSeconds + "s");
            return applied;
        }

        public static void RemoveAll()
        {
            RemoveHooks();
            ResetSession();
        }

        private static void RemoveHooks()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("veterancy unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
        }

        /// <summary>Release references to a finished world without disabling the layer.</summary>
        public static void ResetSession()
        {
            _lastTickSample = -1f;
            VeterancyControl.Reset();
        }

        /// <summary>Veteran rank raises damage; stress lowers it.</summary>
        public static void GetDamagePostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __result <= 0f) return;
            try
            {
                object owner = GameBridge.OwnerOf(__instance);
                if (owner == null || !GameBridge.IsPlayer(owner)) return;
                object health = GameBridge.HealthOf(owner);
                float multiplier = VeterancyControl.DamageMultiplierFor(health, _s);
                if (multiplier > 0.001f && Math.Abs(multiplier - 1f) > 0.001f) __result *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("veterancy damage hook: " + e.Message); }
        }

        /// <summary>Credit the kill once the target is actually dead.</summary>
        public static void KillPostfix(object __instance, object opponent)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || opponent == null) return;
            try
            {
                object owner = GameBridge.OwnerOf(__instance);
                if (owner == null || !GameBridge.IsPlayer(owner)) return;
                if (!GameBridge.HasMember(opponent, "Health")) return;
                object targetHealth = GameBridge.HealthOf(opponent);
                if (targetHealth == null || GameBridge.HpOf(targetHealth) > 0f) return;
                object ownerHealth = GameBridge.HealthOf(owner);
                int rank = VeterancyControl.AddKill(ownerHealth, owner, _s);
                if (rank > 0)
                {
                    ModPackLog.Info("veteran promoted to rank " + rank + " after "
                                    + VeterancyControl.Get(ownerHealth).Kills + " kills");
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("veterancy kill hook: " + e.Message); }
        }

        /// <summary>
        /// Samples the soldier's HP before the native settlement. Armour, immunity and a
        /// protector all end without this character losing HP, so nominal damage is not stress
        /// yet - the finalizer turns the real difference into stress.
        /// </summary>
        public static void ReceiveDamagePrefix(object __instance, ref float dmg, out object[] __state,
                                               object attackedWith = null, object[] __args = null)
        {
            __state = null;
            if (!_applied || _s == null || !NetPatches.WorldAuthority
                || __instance == null || dmg <= 0f) return;
            if (!NativeCompatibility.DamageAllowed(__instance, attackedWith, __args)) return;
            try
            {
                if (!GameBridge.IsPlayer(__instance)) return;
                GameBridge.Track(__instance);
                object health = GameBridge.HealthOf(__instance);
                if (health == null) return;
                __state = new object[] { health, GameBridge.HpOf(health) };
            }
            catch (Exception e) { ModPackLog.VerboseInfo("veterancy stress hook: " + e.Message); }
        }

        /// <summary>
        /// Every real wound adds stress; passing the threshold triggers shell shock. A blocked
        /// hit, a hit handed to a protector and overkill beyond the last HP point all settle to
        /// what the soldier actually lost.
        /// </summary>
        public static void ReceiveDamageFinalizer(object __instance, object[] __state)
        {
            if (__state == null) return;
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __instance == null) return;
            try
            {
                object health = __state[0];
                float lost = (float)__state[1] - GameBridge.HpOf(health);
                if (lost <= 0f) return;
                float maxHp = GameBridge.MaxHpOf(health);
                if (VeterancyControl.AddStress(health, __instance, lost, maxHp, GameBridge.Now, _s))
                {
                    ModPackLog.Info("shell shock: soldier pinned under fire ("
                                    + _s.ShellShockSeconds.ToString("0") + "s)");
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("veterancy stress hook: " + e.Message); }
        }

        /// <summary>Shell-shocked soldiers cannot fire for the configured window.</summary>
        public static bool CanAttackPrefix(object __instance)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __instance == null) return true;
            try
            {
                object owner = GameBridge.OwnerOf(__instance);
                if (owner == null) return true;
                object health = GameBridge.HealthOf(owner);
                if (VeterancyControl.IsShellShocked(health, GameBridge.Now)) return false;
            }
            catch (Exception) { }
            return true;
        }

        public static void EfficiencyPostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority
                || __instance == null || __result <= 0f) return;
            try
            {
                object health = GameBridge.HealthOf(__instance);
                if (health == null) return;
                float multiplier = VeterancyControl.EfficiencyFor(health, _s);
                if (multiplier < 0.999f) __result *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("veterancy efficiency hook: " + e.Message); }
        }

        public static void Tick()
        {
            if (!_applied || _s == null || VeterancyControl.Tracked == 0) return;
            float now = GameBridge.Now;
            if (now <= 0f) return;
            if (_lastTickSample < 0f) { _lastTickSample = now; return; }
            float dt = now - _lastTickSample;
            // F-008: an older save rewinds GameplayTime; re-anchor so pressure decays again.
            if (dt <= 0f) { _lastTickSample = now; return; }
            _lastTickSample = now;
            if (dt > 5f) dt = 5f;
            VeterancyControl.Decay(dt, GameBridge.HourSeconds, _s);
        }
    }
}
