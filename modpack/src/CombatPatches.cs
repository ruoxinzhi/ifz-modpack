using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    public enum HitZone
    {
        Body = 0,
        Head = 1,
        Limb = 2
    }

    /// <summary>
    /// Pure math for the combat layer. No Unity state, no reflection - everything here is a
    /// function of its arguments so the harness can assert on it without a game runtime.
    /// </summary>
    public static class CombatMath
    {
        /// <summary>Roll a hit zone from a single [0,1) roll.</summary>
        public static HitZone RollZone(float headChance, float limbChance, float roll)
        {
            if (roll < 0f) roll = 0f;
            if (roll >= 1f) roll = 0.999999f;
            if (roll < headChance) return HitZone.Head;
            if (roll < headChance + limbChance) return HitZone.Limb;
            return HitZone.Body;
        }

        public static float ZoneMultiplier(HitZone zone, CombatSection s)
        {
            if (s == null) return 1f;
            if (zone == HitZone.Head) return s.HeadMultiplier;
            if (zone == HitZone.Limb) return s.LimbMultiplier;
            return 1f;
        }

        /// <summary>Closer targets are easier to hit in a vital spot; very long shots are not.</summary>
        public static float RangeHeadFactor(float distance)
        {
            if (distance < 0f) return 1f;          // unknown range: neutral
            if (distance <= 6f) return 1.20f;
            if (distance <= 14f) return 1.00f;
            if (distance <= 30f) return 0.80f;
            return 0.55f;
        }

        /// <summary>Melee swings land on limbs and shoulders far more often than on heads.</summary>
        public static float MeleeHeadFactor(bool isMelee)
        {
            return isMelee ? 0.45f : 1f;
        }

        public static float MeleeLimbFactor(bool isMelee)
        {
            return isMelee ? 1.60f : 1f;
        }

        /// <summary>Bleed damage per second for one wound, capped against burst damage.</summary>
        public static float BleedDps(float damage, float fraction, float maxHp)
        {
            if (damage <= 0f || fraction <= 0f) return 0f;
            float dps = damage * fraction;
            float cap = maxHp > 0f ? maxHp * 0.03f : 0f;   // never more than 3% max hp / s
            if (cap > 0f && dps > cap) dps = cap;
            if (dps < 0.5f) dps = 0.5f;                    // a wound always matters a little
            return dps;
        }

        public static bool Roll(float chance, float roll)
        {
            if (chance <= 0f) return false;
            if (chance >= 1f) return true;
            return roll < chance;
        }

        /// <summary>Aggro points the spawner hands to the swarm definition.</summary>
        public static float ScaleAggro(float baseAggro, int day, float growthPerDay, float maxMultiplier)
        {
            if (baseAggro <= 0f) return baseAggro;
            if (growthPerDay <= 0f) return baseAggro;
            if (day < 1) day = 1;
            float multiplier = 1f + growthPerDay * (day - 1);
            if (maxMultiplier > 0f && multiplier > maxMultiplier) multiplier = maxMultiplier;
            return baseAggro * multiplier;
        }

        /// <summary>Damage actually applied when a last stand saves the soldier: leaves 1 hp.</summary>
        public static float LastStandDamage(float incoming, float hp)
        {
            if (hp <= 0f) return 0f;
            float allowed = hp - 1f;
            if (allowed < 0f) allowed = 0f;
            return incoming > allowed ? allowed : incoming;
        }

        public static float ReloadUntil(float now, float seconds)
        {
            if (seconds <= 0f) return now;
            return now + seconds;
        }
    }

    /// <summary>
    /// Bleeding wounds. Registered when a weapon hit lands, then ticked from the runner's
    /// Update. State is keyed on the game's own Health instance so nothing has to be serialized.
    /// </summary>
    public static class WoundSystem
    {
        private sealed class Wound
        {
            public float Dps;
            public float Until;
            public int Stacks;
        }

        private static readonly Dictionary<object, Wound> Active = new Dictionary<object, Wound>();
        private static int _totalApplied;

        public static int Count { get { return Active.Count; } }
        public static int TotalApplied { get { return _totalApplied; } }

        public static bool Add(object target, float damage, float maxHp, CombatSection s, float now)
        {
            if (target == null || s == null || !s.Bleeding || damage <= 0f) return false;
            float dps = CombatMath.BleedDps(damage, s.BleedDpsFraction, maxHp);
            if (dps <= 0f) return false;

            Wound wound;
            if (Active.TryGetValue(target, out wound))
            {
                if (wound.Stacks >= s.BleedMaxStacks)
                {
                    wound.Until = now + s.BleedSeconds;   // refresh, do not stack further
                    return false;
                }
                wound.Stacks++;
                wound.Dps += dps;
                wound.Until = now + s.BleedSeconds;
                return true;
            }
            Active[target] = new Wound { Dps = dps, Stacks = 1, Until = now + s.BleedSeconds };
            return true;
        }

        /// <summary>Applies one tick of bleed damage to every live wound. Returns targets hit.</summary>
        public static int Tick(float now, float dt, Action<object, float> apply)
        {
            if (Active.Count == 0 || dt <= 0f) return 0;
            List<object> expired = null;
            int applied = 0;
            foreach (KeyValuePair<object, Wound> pair in Active)
            {
                Wound wound = pair.Value;
                if (now >= wound.Until)
                {
                    if (expired == null) expired = new List<object>();
                    expired.Add(pair.Key);
                    continue;
                }
                float damage = wound.Dps * dt;
                if (damage <= 0f) continue;
                if (apply != null) apply(pair.Key, damage);
                applied++;
            }
            Remove(expired);
            _totalApplied += applied;
            return applied;
        }

        private static void Remove(List<object> keys)
        {
            if (keys == null) return;
            for (int i = 0; i < keys.Count; i++) Active.Remove(keys[i]);
        }

        public static void Remove(object target)
        {
            if (target != null) Active.Remove(target);
        }

        public static void Clear()
        {
            Active.Clear();
            _totalApplied = 0;
        }
    }

    /// <summary>Suppression: a staggered character loses its next attack ticks.</summary>
    public static class Suppression
    {
        private static readonly Dictionary<object, int> Pending = new Dictionary<object, int>();
        private static int _total;

        public static int Count { get { return Pending.Count; } }
        public static int TotalStaggers { get { return _total; } }

        public static void Stagger(object target, int attacks)
        {
            if (target == null || attacks <= 0) return;
            int current;
            Pending.TryGetValue(target, out current);
            Pending[target] = current + attacks;
            _total++;
            if (Pending.Count > 4096) Pending.Clear();
        }

        /// <summary>True means "skip this attack tick".</summary>
        public static bool Consume(object target)
        {
            if (target == null) return false;
            int left;
            if (!Pending.TryGetValue(target, out left)) return false;
            if (left <= 1) Pending.Remove(target);
            else Pending[target] = left - 1;
            return true;
        }

        public static void Clear()
        {
            Pending.Clear();
            _total = 0;
        }
    }

    /// <summary>Reload pacing for firearms: N shots, then a real pause.</summary>
    public static class ReloadPacing
    {
        private static readonly Dictionary<object, int> Shots = new Dictionary<object, int>();
        private static readonly Dictionary<object, float> Until = new Dictionary<object, float>();
        private static int _total;

        public static int TotalReloads { get { return _total; } }

        public static bool OnShot(object handler, int magazine, float now, float seconds)
        {
            if (handler == null || magazine <= 0) return false;
            int shots;
            Shots.TryGetValue(handler, out shots);
            shots++;
            if (shots < magazine)
            {
                Shots[handler] = shots;
                return false;
            }
            Shots[handler] = 0;
            Until[handler] = CombatMath.ReloadUntil(now, seconds);
            _total++;
            if (Shots.Count > 4096) Clear();
            return true;
        }

        public static bool IsReloading(object handler, float now)
        {
            if (handler == null) return false;
            float ready;
            if (!Until.TryGetValue(handler, out ready)) return false;
            if (now >= ready)
            {
                Until.Remove(handler);
                return false;
            }
            return true;
        }

        public static void Clear()
        {
            Shots.Clear();
            Until.Clear();
            _total = 0;
        }
    }

    /// <summary>One fatal blow per cooldown leaves a soldier standing at 1 hp.</summary>
    public static class LastStand
    {
        private static readonly Dictionary<object, float> UsedAt = new Dictionary<object, float>();
        private static int _total;

        public static int TotalSaves { get { return _total; } }

        public static bool TryUse(object target, float now, float cooldownSeconds)
        {
            if (target == null) return false;
            float used;
            if (UsedAt.TryGetValue(target, out used) && now - used < cooldownSeconds) return false;
            UsedAt[target] = now;
            _total++;
            if (UsedAt.Count > 4096) UsedAt.Clear();
            return true;
        }

        public static void Clear()
        {
            UsedAt.Clear();
            _total = 0;
        }
    }

    /// <summary>
    /// Harmony wiring for all combat subsystems. Every target is resolved by name at runtime,
    /// so the plugin keeps no compile-time dependency on the game assemblies.
    /// </summary>
    public static class CombatPatches
    {
        private const string HarmonyId = "ifz.modpack.combat";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);

        private static CombatSection _s;
        private static bool _applied;
        private static bool _applyingBleed;
        private static float _lastTick = -1f;
        private static float _lastStatsLog = -1f;

        private static MethodInfo _subtractHp;
        private static MethodInfo _setHp;
        private static MethodInfo _invokeOnDead;
        private static PropertyInfo _hp;
        private static PropertyInfo _maxHp;

        private static Type _timeType;

        // ---- counters, surfaced in the log so the player can see the systems working ----
        public static int HeadHits;
        public static int LimbHits;
        public static int AmbushShots;
        public static float LastHeadChance;

        // ambush state: fight-handler -> [last ambush consume time (game seconds)]
        private static System.Runtime.CompilerServices.ConditionalWeakTable<object, float[]>
            _ambush = new System.Runtime.CompilerServices.ConditionalWeakTable<object, float[]>();
        public static int BleedHits;
        public static int Staggers;
        public static int Reloads;
        public static int Saves;
        public static int Escalations;

        public static bool Applied { get { return _applied; } }
        public static CombatSection Settings { get { return _s; } }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            CombatSection section = cfg.Combat;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("combat layer disabled by config");
                return 0;
            }
            _s = section;
            _lastTick = -1f;
            _lastStatsLog = -1f;
            ResetCounters();

            Type fightHandler = ReflectionUtil.FindType("Gameplay.Units.Characters.CharacterFightHandler");
            Type health = ReflectionUtil.FindType("Gameplay.Units.Health");
            Type fightSimulator = ReflectionUtil.FindType("Gameplay.Simulators.Fight.FightSimulator");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            Type spawner = ReflectionUtil.FindType("Gameplay.Units.Spawning.SwarmSpawner");
            _timeType = ReflectionUtil.FindType("Controllers.Time.TimeController");

            if (health == null || fightHandler == null)
            {
                ModPackLog.Warn("combat layer skipped: Health/CharacterFightHandler not found");
                return 0;
            }
            _subtractHp = health.GetMethod("SubtractHp", BindingFlags.Public | BindingFlags.Instance);
            // A bleed tick is not a hit. Health.SubtractHp fires OnHealthSubtracted (the
            // medkit consumer spends res_drugs on it) and overwrites LastDeathReason, so
            // every bleeding second silently drained the group's medicine and made the
            // death log blame bleeding for shots that actually killed. SetHp preserves
            // the hit's reason; InvokeOnDead raises the native death event without damage.
            _setHp = health.GetMethod("SetHp", BindingFlags.Public | BindingFlags.Instance);
            _invokeOnDead = health.GetMethod("InvokeOnDead", BindingFlags.Public | BindingFlags.Instance);
            _hp = health.GetProperty("Hp", BindingFlags.Public | BindingFlags.Instance);
            _maxHp = health.GetProperty("MaxHp", BindingFlags.Public | BindingFlags.Instance);

            int applied = 0;

            // 1. aimed shots -> real damage multipliers
            MethodInfo getDamage = fightHandler.GetMethod("GetDamage",
                BindingFlags.NonPublic | BindingFlags.Instance);
            // The postfix returns immediately when HitLocations is off, so installing it
            // for the ambush multiplier alone produced a "hook" that could never fire -
            // a config knob that silently did nothing.
            if (section.HitLocations && getDamage != null)
            {
                Harmony.Patch(getDamage, null, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("GetDamagePostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // Both effects originate at the native weapon-hit boundary.
            if ((section.Bleeding || section.Suppression) && _subtractHp != null)
            {
                Harmony.Patch(_subtractHp, null, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("SubtractHpPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 3. suppression -> the target loses attack ticks
            MethodInfo simAttack = fightSimulator == null ? null : ReflectionUtil.FindMethod(fightSimulator, "Attack");
            if (section.Suppression && simAttack != null)
            {
                Harmony.Patch(simAttack, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("SimulateAttackPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            // 4. reload pacing
            MethodInfo canAttack = fightHandler.GetMethod("CanAttackThisFrame",
                BindingFlags.Public | BindingFlags.Instance);
            MethodInfo removeAmmo = fightHandler.GetMethod("TryRemoveAmmo",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if ((section.ReloadPacing || section.AmbushHeadChanceMultiplier > 0f) && canAttack != null && removeAmmo != null)
            {
                Harmony.Patch(canAttack, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("CanAttackThisFramePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                Harmony.Patch(removeAmmo, null, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("TryRemoveAmmoPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied += 2;
            }

            // 5. last stand
            MethodInfo receiveDamage = character == null ? null : ReflectionUtil.FindMethod(character, "ReceiveDamage");
            if ((section.LastStand || section.CoverDamageReduction > 0f) && receiveDamage != null)
            {
                Harmony.Patch(receiveDamage, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("ReceiveDamagePrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            // 6. horde escalation
            // NOTE: must be a postfix. A prefix that writes __result is overwritten by the
            // original method's return value, so the earlier "prefix(ref __result)" version
            // silently did nothing (F-006).
            MethodInfo aggro = spawner == null ? null : ReflectionUtil.FindMethod(spawner, "GetAggroPoints");
            if (section.HordeEscalation && aggro != null)
            {
                Harmony.Patch(aggro, null, new HarmonyMethod(
                    typeof(CombatPatches).GetMethod("GetAggroPointsPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("combat layer armed: hooks=" + applied
                            + " | zones=" + section.HitLocations
                            + " bleed=" + (section.Bleeding ? section.BleedChancePerHit.ToString("0.00") : "off")
                            + " suppress=" + (section.Suppression ? section.StaggerChancePerRangedHit.ToString("0.00") : "off")
                            + " reload=" + (section.ReloadPacing ? section.MagazineShots + "rnd/" + section.ReloadSeconds.ToString("0.0") + "s" : "off")
                            + " lastStand=" + (section.LastStand ? section.LastStandCooldownHours + "h" : "off")
                            + " escalation=" + (section.HordeEscalation ? "+" + (section.AggroGrowthPerDay * 100f).ToString("0.0") + "%/day" : "off"));
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("combat unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            ResetSession();
        }

        public static void ResetSession()
        {
            _applyingBleed = false;
            _lastTick = -1f;
            _lastStatsLog = -1f;
            WoundSystem.Clear();
            Suppression.Clear();
            ReloadPacing.Clear();
            LastStand.Clear();
            _ambush = new System.Runtime.CompilerServices.ConditionalWeakTable<object, float[]>();
            ResetCounters();
        }

        private static void ResetCounters()
        {
            HeadHits = 0;
            LimbHits = 0;
            AmbushShots = 0;
            LastHeadChance = 0f;
            BleedHits = 0;
            Staggers = 0;
            Reloads = 0;
            Saves = 0;
            Escalations = 0;
        }

        // ------------------------------------------------------------------ hooks

        public static void GetDamagePostfix(object __instance, object weapon, object opponent, ref float __result)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority || !s.HitLocations) return;
            try
            {
                if (__result <= 0f || opponent == null) return;
                if (!HasMember(opponent, "FightModule")) return;   // structures/walls have no anatomy

                bool melee = IsMeleeWeapon(weapon);
                float distance = Distance(__instance, opponent);
                float headChance = s.HeadChance * CombatMath.MeleeHeadFactor(melee)
                                   * CombatMath.RangeHeadFactor(distance);
                float[] ambush;
                if (s.AmbushHeadChanceMultiplier > 0f
                    && _ambush.TryGetValue(__instance, out ambush)
                    && GameBridge.Now - ambush[0] >= s.AmbushCooldownSeconds
                    && OverwatchPatches.IsGarrisoned(CharacterOf(__instance)))
                {
                    headChance *= s.AmbushHeadChanceMultiplier;
                    ambush[0] = GameBridge.Now;
                    AmbushShots++;
                    LastHeadChance = headChance;
                    ModPackLog.VerboseInfo("ambush shot: head chance x"
                        + s.AmbushHeadChanceMultiplier.ToString("0.00"));
                }
                LastHeadChance = headChance;
                float limbChance = s.LimbChance * CombatMath.MeleeLimbFactor(melee);
                HitZone zone = CombatMath.RollZone(headChance, limbChance, UnityEngine.Random.value);
                if (zone == HitZone.Body) return;

                float multiplier = CombatMath.ZoneMultiplier(zone, s);
                __result *= multiplier;
                if (zone == HitZone.Head) HeadHits++;
                else LimbHits++;
                ModPackLog.VerboseInfo("hit zone " + zone + " x" + multiplier.ToString("0.00")
                                       + " -> " + __result.ToString("0.0") + " dmg");
            }
            catch (Exception e) { ModPackLog.VerboseInfo("hit-zone hook: " + e.Message); }
        }

        public static void SubtractHpPostfix(object __instance, float amount, object subtractionReason, object damageWeapon)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority || _applyingBleed) return;
            if (__instance == null || amount <= 0f) return;
            if (damageWeapon == null) return;                       // only weapon hits wound
            try
            {
                float hp = ReadFloat(_hp, __instance, 0f);
                if (hp <= 0f) return;                               // already dead
                float now = Now();
                float maxHp = ReadFloat(_maxHp, __instance, 0f);
                if (s.Bleeding && CombatMath.Roll(s.BleedChancePerHit, UnityEngine.Random.value)
                    && WoundSystem.Add(__instance, amount, maxHp, s, now))
                {
                    BleedHits++;
                    ModPackLog.VerboseInfo("wound opened: " + amount.ToString("0.0") + " dmg -> bleeding");
                }
                if (s.Suppression && !IsMeleeWeapon(damageWeapon))
                {
                    if (CombatMath.Roll(s.StaggerChancePerRangedHit, UnityEngine.Random.value))
                    {
                        Suppression.Stagger(__instance, s.StaggerAttacks);
                        Staggers++;
                    }
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("wound hook: " + e.Message); }
        }

        /// <summary>
        /// FightSimulator.Attack(ICharacter): a staggered target loses the tick. Wounds are
        /// registered against the target's Health (that is what SubtractHp sees), so the lookup
        /// goes through the character's Health first and falls back to the character itself.
        /// </summary>
        public static bool SimulateAttackPrefix(object character)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority
                || !_s.Suppression || character == null) return true;
            object health = Member(character, "Health");
            if (health != null && Suppression.Consume(health)) return false;
            if (Suppression.Consume(character)) return false;
            return true;
        }

        public static bool CanAttackThisFramePrefix(object __instance, object target)
        {
            if (!NetPatches.WorldAuthority) return true;
            try
            {
                // ambush arming: an attack attempt from inside a building marks the shooter
                // (Stage 27); the first shot after the cooldown elapsed gets the head bonus
                CombatSection cs = _s;
                if (_applied && cs != null && cs.AmbushHeadChanceMultiplier > 0f && __instance != null)
                {
                    object ch = CharacterOf(__instance);
                    if (OverwatchPatches.IsGarrisoned(ch) && !_ambush.TryGetValue(__instance, out _))
                        _ambush.Add(__instance, new float[] { float.NegativeInfinity });
                }
            }
            catch (Exception) { }
            if (!_applied || _s == null || !_s.ReloadPacing || __instance == null) return true;
            try
            {
                if (!IsReloading(__instance)) return true;
                ModPackLog.VerboseInfo("still reloading, attack skipped");
                return false;
            }
            catch (Exception) { return true; }
        }

        public static void TryRemoveAmmoPostfix(object __instance, object weapon)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority
                || !s.ReloadPacing || __instance == null) return;
            if (weapon == null || IsMeleeWeapon(weapon)) return;
            try
            {
                if (ReloadPacing.OnShot(__instance, s.MagazineShots, Now(), s.ReloadSeconds))
                {
                    Reloads++;
                    ModPackLog.VerboseInfo("magazine empty -> reloading for "
                                           + s.ReloadSeconds.ToString("0.0") + "s");
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("reload hook: " + e.Message); }
        }

        /// <summary>Character.ReceiveDamage: one fatal blow per cooldown leaves 1 hp.</summary>
        public static bool ReceiveDamagePrefix(object __instance, ref float dmg, object attackedWith, object reason)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority
                || __instance == null || dmg <= 0f) return true;
            try
            {
                // garrison cover: walls and rooftops stop bullets (Stage 27)
                if (s.CoverDamageReduction > 0f
                    && OverwatchPatches.IsGarrisoned(__instance)
                    && !IsMeleeWeapon(attackedWith))
                {
                    dmg *= 1f - s.CoverDamageReduction;
                    ModPackLog.VerboseInfo("garrison cover: incoming x"
                        + (1f - s.CoverDamageReduction).ToString("0.00"));
                }
            }
            catch (Exception) { }
            if (!s.LastStand) return true;
            try
            {
                if (reason != null && !string.Equals(reason.ToString(), "Enemy", StringComparison.Ordinal)) return true;
                if (!IsPlayer(__instance)) return true;
                object health = Member(__instance, "Health");
                if (health == null) return true;
                float hp = ReadFloat(_hp, health, 0f);
                if (hp <= 0f || dmg < hp) return true;                    // not fatal
                if (!LastStand.TryUse(health, Now(), s.LastStandCooldownHours * HourSeconds())) return true;
                dmg = CombatMath.LastStandDamage(dmg, hp);
                Saves++;
                ModPackLog.Info("last stand: soldier survives a fatal blow at 1 hp");
            }
            catch (Exception e) { ModPackLog.VerboseInfo("last-stand hook: " + e.Message); }
            return true;
        }

        /// <summary>SwarmSpawner.GetAggroPoints: hordes grow as the colony gets older.</summary>
        public static void GetAggroPointsPostfix(ref float __result)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority
                || !s.HordeEscalation || __result <= 0f) return;
            try
            {
                int day = Day();
                float scaled = CombatMath.ScaleAggro(__result, day, s.AggroGrowthPerDay, s.MaxAggroMultiplier);
                if (Math.Abs(scaled - __result) > 0.001f)
                {
                    Escalations++;
                    ModPackLog.VerboseInfo("horde escalation day " + day + ": "
                                           + __result.ToString("0") + " -> " + scaled.ToString("0") + " aggro");
                    __result = scaled;
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("escalation hook: " + e.Message); }
        }

        // ------------------------------------------------------------------ ticker

        /// <summary>Called from ModPackRunner.Update; drives bleeding in game time.</summary>
        public static void Tick()
        {
            if (!_applied || _s == null) return;
            float now = Now();
            LogStatsIfDue(now);
            if (!_s.Bleeding) return;
            if (WoundSystem.Count == 0)
            {
                _lastTick = -1f;
                return;
            }
            if (now <= 0f) return;
            if (_lastTick < 0f)
            {
                _lastTick = now;
                return;
            }
            float dt = now - _lastTick;
            // F-008: loading an older save resets GameplayTime to 0. Re-anchor the cursor instead
            // of returning early, otherwise every later delta stays negative and bleeding stops
            // for the whole session.
            if (dt <= 0f) { _lastTick = now; return; }
            _lastTick = now;
            if (dt > 5f) dt = 5f;               // after a load/pause, never dump a huge hit
            _applyingBleed = true;
            try { WoundSystem.Tick(now, dt, ApplyBleed); }
            catch (Exception e) { ModPackLog.VerboseInfo("bleed tick: " + e.Message); }
            finally { _applyingBleed = false; }
        }

        /// <summary>One INFO line every few game minutes so the player can see the layer working.</summary>
        private static void LogStatsIfDue(float now)
        {
            if (now <= 0f) return;
            if (!HasEvents()) return;
            if (_lastStatsLog > 0f && now - _lastStatsLog < 300f) return;
            _lastStatsLog = now;
            ModPackLog.Info(StatsLine());
        }

        private static bool HasEvents()
        {
            return HeadHits > 0 || LimbHits > 0 || BleedHits > 0 || Staggers > 0
                   || Reloads > 0 || Saves > 0 || Escalations > 0 || WoundSystem.Count > 0;
        }

        /// <summary>
        /// One bleed tick. Internal so the harness can drive a single tick without
        /// standing up a whole combat scene.
        /// </summary>
        internal static void ApplyBleed(object health, float damage)
        {
            if (health == null || _setHp == null) return;
            float hp = ReadFloat(_hp, health, 0f);
            if (hp <= 0f)
            {
                WoundSystem.Remove(health);
                return;
            }
            float left = hp - damage;
            // SetHp does not emit OnHealthSubtracted: bleeding must not consume the
            // group's medkits, and must not rewrite the death reason of a real hit.
            _setHp.Invoke(health, new object[] { left > 0f ? left : 0f });
            if (left <= 0f && _invokeOnDead != null)
                _invokeOnDead.Invoke(health, null);
        }

        public static string StatsLine()
        {
            return "combat | headshots=" + HeadHits + " limbs=" + LimbHits
                   + " wounds=" + BleedHits + " staggers=" + Staggers
                   + " reloads=" + Reloads + " saves=" + Saves + " escalatedSwarms=" + Escalations
                   + " bleedingNow=" + WoundSystem.Count;
        }

        // ------------------------------------------------------------------ helpers

        private static bool IsReloading(object handler)
        {
            if (_s == null) return false;
            return ReloadPacing.IsReloading(handler, Now());
        }

        private static float Now()
        {
            if (_timeType != null)
            {
                try
                {
                    PropertyInfo p = _timeType.GetProperty("GameplayTime", BindingFlags.Public | BindingFlags.Static);
                    if (p != null) return Convert.ToSingle(p.GetValue(null, null));
                }
                catch (Exception) { }
            }
            try { return Time.time; }
            catch (Exception) { return 0f; }
        }

        private static int Day()
        {
            if (_timeType == null) return 1;
            try
            {
                PropertyInfo p = _timeType.GetProperty("Day", BindingFlags.Public | BindingFlags.Static);
                if (p != null) return Convert.ToInt32(p.GetValue(null, null));
            }
            catch (Exception) { }
            return 1;
        }

        private static float HourSeconds()
        {
            if (_timeType == null) return 60f;
            try
            {
                PropertyInfo p = _timeType.GetProperty("HourLengthInGts", BindingFlags.Public | BindingFlags.Static);
                if (p != null)
                {
                    float v = Convert.ToSingle(p.GetValue(null, null));
                    return v > 0f ? v : 60f;
                }
            }
            catch (Exception) { }
            return 60f;
        }

        private static object CharacterOf(object fightHandler)
        {
            return fightHandler == null ? null : Member(fightHandler, "_character");
        }

        private static bool IsMeleeWeapon(object weapon)
        {
            if (weapon == null) return false;
            try
            {
                PropertyInfo p = Prop(weapon.GetType(), "IsMelee");
                return p != null && (bool)p.GetValue(weapon, null);
            }
            catch (Exception) { return false; }
        }

        private static bool IsPlayer(object character)
        {
            try
            {
                PropertyInfo p = Prop(character.GetType(), "Fraction");
                if (p == null) return false;
                object value = p.GetValue(character, null);
                return value != null && string.Equals(value.ToString(), "Player", StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        private static float Distance(object handler, object opponent)
        {
            try
            {
                if (handler == null) return -1f;
                FieldInfo characterField = Field(handler.GetType(), "_character");
                object character = characterField == null ? null : characterField.GetValue(handler);
                if (character == null) return -1f;
                return Vector3.Distance(PositionOf(character), PositionOf(opponent));
            }
            catch (Exception) { return -1f; }
        }

        private static Vector3 PositionOf(object target)
        {
            PropertyInfo p = Prop(target.GetType(), "Position");
            if (p == null) throw new InvalidOperationException("no Position");
            return (Vector3)p.GetValue(target, null);
        }

        private static object Member(object target, string name)
        {
            if (target == null) return null;
            PropertyInfo p = Prop(target.GetType(), name);
            if (p != null) return p.GetValue(target, null);
            FieldInfo f = Field(target.GetType(), name);
            return f == null ? null : f.GetValue(target);
        }

        private static bool HasMember(object target, string name)
        {
            if (target == null) return false;
            Type t = target.GetType();
            return Prop(t, name) != null || Field(t, name) != null;
        }

        // Reflection lookups by name are cached per (type, member): combat code runs on every
        // attack tick, so a string-based GetProperty per call would be measurable overhead.
        private static readonly Dictionary<string, PropertyInfo> Props =
            new Dictionary<string, PropertyInfo>();
        private static readonly Dictionary<string, FieldInfo> Fields =
            new Dictionary<string, FieldInfo>();

        private static PropertyInfo Prop(Type type, string name)
        {
            string key = type.FullName + "." + name;
            PropertyInfo cached;
            if (Props.TryGetValue(key, out cached)) return cached;
            PropertyInfo found = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic |
                                                        BindingFlags.Instance);
            Props[key] = found;
            return found;
        }

        private static FieldInfo Field(Type type, string name)
        {
            string key = type.FullName + "." + name;
            FieldInfo cached;
            if (Fields.TryGetValue(key, out cached)) return cached;
            FieldInfo found = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic |
                                                  BindingFlags.Instance);
            Fields[key] = found;
            return found;
        }

        private static float ReadFloat(PropertyInfo p, object target, float fallback)
        {
            if (p == null || target == null) return fallback;
            try { return Convert.ToSingle(p.GetValue(target, null)); }
            catch (Exception) { return fallback; }
        }

        private static object EnumValue(MethodInfo method, int index, string name)
        {
            try
            {
                ParameterInfo[] parameters = method.GetParameters();
                if (index >= parameters.Length) return null;
                Type enumType = parameters[index].ParameterType;
                if (!enumType.IsEnum) return null;
                return Enum.Parse(enumType, name);
            }
            catch (Exception) { return null; }
        }
    }
}
