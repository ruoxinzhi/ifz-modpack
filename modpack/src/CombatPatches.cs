using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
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
            public float From;
            public float Until;
            public int Stacks;
            public Wound Earlier;
        }

        private static readonly Dictionary<object, Wound> Active = new Dictionary<object, Wound>();
        private static readonly List<KeyValuePair<object, Wound>> Batch = new List<KeyValuePair<object, Wound>>();
        private static int _totalApplied;

        public static int Count { get { return Active.Count; } }
        public static int TotalApplied { get { return _totalApplied; } }

        public static bool Add(object target, float damage, float maxHp, CombatSection s, float now)
        {
            if (target == null || s == null || !s.Bleeding || damage <= 0f) return false;
            float dps = CombatMath.BleedDps(damage, s.BleedDpsFraction, maxHp);
            if (dps <= 0f) return false;

            int stacks = 1;
            Active.TryGetValue(target, out var wound);
            if (wound != null && now < wound.From) wound = null;
            if (wound != null && now < wound.Until)
            {
                for (var open = wound; open != null && now < open.Until; open = open.Earlier)
                    open.Until = now + s.BleedSeconds;
                if (wound.Stacks >= s.BleedMaxStacks) return false;
                stacks += wound.Stacks;
            }
            // A hit may land after expiry but before Update has paid the preceding tail.
            Active[target] = new Wound { Dps = dps, From = now, Stacks = stacks,
                Until = now + s.BleedSeconds, Earlier = wound };
            return true;
        }

        /// <summary>Applies one tick of bleed damage to every live wound. Returns targets hit.</summary>
        public static int Tick(float now, float dt, Action<object, float> apply)
        {
            if (Active.Count == 0 || dt <= 0f || Batch.Count != 0) return 0;
            int applied = 0;
            // SetHp/InvokeOnDead can retire a wound, which invalidates a live Dictionary
            // enumerator on the game's Mono. Reuse a snapshot and ignore superseded entries.
            foreach (var pair in Active) Batch.Add(pair);
            try
            {
                foreach (var pair in Batch)
                {
                    if (!Active.TryGetValue(pair.Key, out var wound) || wound != pair.Value) continue;
                    float damage = 0f;
                    Wound lastOpen = null;
                    for (var stack = wound; stack != null; stack = stack.Earlier)
                    {
                        float end = Math.Min(now, stack.Until);
                        damage += stack.Dps * Math.Max(0f, end - Math.Max(now - dt, stack.From));
                        if (now < stack.Until) lastOpen = stack;
                    }
                    if (lastOpen == null) Active.Remove(pair.Key);
                    else lastOpen.Earlier = null;
                    if (damage <= 0f) continue;
                    if (apply != null) apply(pair.Key, damage);
                    applied++;
                }
            }
            finally { Batch.Clear(); }
            _totalApplied += applied;
            return applied;
        }

        public static void Remove(object target)
        {
            if (target != null) Active.Remove(target);
        }

        /// <summary>Open stacks as (dps, seconds left), newest first, for the save sidecar.</summary>
        public static void Snapshot(object target, float now, List<float> dps, List<float> remaining)
        {
            if (target == null || dps == null || remaining == null) return;
            Wound wound;
            if (!Active.TryGetValue(target, out wound)) return;
            for (var stack = wound; stack != null; stack = stack.Earlier)
            {
                float left = stack.Until - now;
                if (left <= 0f || stack.Dps <= 0f) continue;
                dps.Add(stack.Dps);
                remaining.Add(left);
            }
        }

        /// <summary>
        /// Rebuilds a saved stack chain. The bleed clock restarts at <paramref name="now"/>, so
        /// a load never charges for the time the game was closed.
        /// </summary>
        public static void Restore(object target, IList<float> dps, IList<float> remaining, float now)
        {
            if (target == null || dps == null || remaining == null) return;
            Active.Remove(target);
            int count = Math.Min(dps.Count, remaining.Count);
            Wound earlier = null;
            int stacks = 0;
            for (int i = count - 1; i >= 0; i--)          // oldest first, so Earlier links the chain
            {
                if (dps[i] <= 0f || remaining[i] <= 0f) continue;
                stacks++;
                earlier = new Wound
                {
                    Dps = dps[i], From = now, Until = now + remaining[i],
                    Stacks = stacks, Earlier = earlier
                };
            }
            if (earlier != null) Active[target] = earlier;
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
        private static ConditionalWeakTable<object, StrongBox<int>> Pending = new ConditionalWeakTable<object, StrongBox<int>>();
        // Mono's weak table is not enumerable. Keep only weak handles for the diagnostic
        // count, compacting in batches so old targets cannot evict a live stagger.
        private static readonly List<WeakReference> Tracked = new List<WeakReference>();
        private static int _nextSweep = 4096;
        private static int _total;

        public static int Count { get { Compact(); return Tracked.Count; } }
        public static int TotalStaggers { get { return _total; } }

        private static void Compact()
        {
            Tracked.RemoveAll(item => !(item.Target is StrongBox<int> state) || state.Value == 0);
            _nextSweep = Math.Max(4096, Tracked.Count * 2);
        }

        public static void Stagger(object target, int attacks)
        {
            if (target == null || attacks <= 0) return;
            if (!Pending.TryGetValue(target, out var current))
            {
                current = new StrongBox<int>();
                Pending.Add(target, current);
                if (Tracked.Count >= _nextSweep) Compact();
                Tracked.Add(new WeakReference(current));
            }
            current.Value = (int)Math.Min(int.MaxValue, (long)current.Value + attacks);
            _total++;
        }

        /// <summary>True means "skip this attack tick".</summary>
        public static bool Consume(object target)
        {
            if (target == null) return false;
            if (!Pending.TryGetValue(target, out var left)) return false;
            if (--left.Value == 0) Pending.Remove(target);
            return true;
        }

        internal static void Remove(object target)
        {
            if (Pending.TryGetValue(target, out var left)) left.Value = 0;
            Pending.Remove(target);
        }

        /// <summary>Pending suppressed attack ticks, without consuming one.</summary>
        public static int Peek(object target)
        {
            if (target == null) return 0;
            if (!Pending.TryGetValue(target, out var left) || left == null) return 0;
            return left.Value > 0 ? left.Value : 0;
        }

        /// <summary>Restores a saved stagger without counting it as a new one.</summary>
        public static void Restore(object target, int attacks)
        {
            if (target == null || attacks <= 0) return;
            if (!Pending.TryGetValue(target, out var current))
            {
                current = new StrongBox<int>();
                Pending.Add(target, current);
                if (Tracked.Count >= _nextSweep) Compact();
                Tracked.Add(new WeakReference(current));
            }
            current.Value = attacks;
        }

        public static void Clear()
        {
            Pending = new ConditionalWeakTable<object, StrongBox<int>>();
            Tracked.Clear();
            _nextSweep = 4096;
            _total = 0;
        }
    }

    /// <summary>Reload pacing for firearms: N shots, then a real pause.</summary>
    public static class ReloadPacing
    {
        private sealed class Magazine { public int Shots; public float Until; }
        private static ConditionalWeakTable<object, Magazine> Magazines = new ConditionalWeakTable<object, Magazine>();
        private static int _total;

        public static int TotalReloads { get { return _total; } }

        public static bool OnShot(object handler, int magazine, float now, float seconds)
        {
            if (handler == null || magazine <= 0) return false;
            var state = Magazines.GetOrCreateValue(handler);
            if (++state.Shots < magazine) return false;
            state.Shots = 0;
            state.Until = CombatMath.ReloadUntil(now, seconds);
            _total++;
            return true;
        }

        public static bool IsReloading(object handler, float now)
        {
            if (handler == null) return false;
            if (!Magazines.TryGetValue(handler, out var state) || state.Until <= 0f) return false;
            if (now < state.Until) return true;
            state.Until = 0f;
            return false;
        }

        /// <summary>Shots spent in the current magazine and the absolute end of the pause.</summary>
        public static void Peek(object handler, out int shots, out float until)
        {
            shots = 0;
            until = 0f;
            if (handler == null) return;
            if (!Magazines.TryGetValue(handler, out var state) || state == null) return;
            shots = state.Shots;
            until = state.Until;
        }

        public static void Restore(object handler, int shots, float until)
        {
            if (handler == null) return;
            var state = Magazines.GetOrCreateValue(handler);
            state.Shots = shots < 0 ? 0 : shots;
            state.Until = until;
        }

        public static void Clear()
        {
            Magazines = new ConditionalWeakTable<object, Magazine>();
            _total = 0;
        }
    }

    /// <summary>One fatal blow per cooldown leaves a soldier standing at 1 hp.</summary>
    public static class LastStand
    {
        private static ConditionalWeakTable<object, StrongBox<float>> UsedAt = new ConditionalWeakTable<object, StrongBox<float>>();
        private static int _total;

        public static int TotalSaves { get { return _total; } }

        public static bool TryUse(object target, float now, float cooldownSeconds)
        {
            if (target == null) return false;
            if (UsedAt.TryGetValue(target, out var used))
            {
                if (now - used.Value < cooldownSeconds) return false;
                used.Value = now;
            }
            else UsedAt.Add(target, new StrongBox<float>(now));
            _total++;
            return true;
        }

        /// <summary>
        /// Gives the cooldown back when the blow never reached the soldier: armour and a
        /// protector both end the native settlement without any HP loss.
        /// </summary>
        public static void Refund(object target)
        {
            if (target == null) return;
            StrongBox<float> used;
            bool had = UsedAt.TryGetValue(target, out used);
            UsedAt.Remove(target);
            if (had && _total > 0) _total--;
        }

        /// <summary>Seconds until the next save is available; 0 when it is ready.</summary>
        public static float Remaining(object target, float now, float cooldownSeconds)
        {
            if (target == null) return 0f;
            StrongBox<float> used;
            if (!UsedAt.TryGetValue(target, out used)) return 0f;
            float left = used.Value + cooldownSeconds - now;
            return left > 0f ? left : 0f;
        }

        /// <summary>Restores a saved cooldown as if the save had happened that long ago.</summary>
        public static void Restore(object target, float usedAt)
        {
            if (target == null) return;
            UsedAt.Remove(target);
            UsedAt.Add(target, new StrongBox<float>(usedAt));
        }

        public static void Clear()
        {
            UsedAt = new ConditionalWeakTable<object, StrongBox<float>>();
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
        private static MethodInfo _selectWeapon;
        private static PropertyInfo _hp;
        private static PropertyInfo _maxHp;
        private static Func<object, float> _readHp;
        private static Action<object, float> _writeHp;
        private static readonly Action<object, float> BleedTick = ApplyBleed;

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
            _readHp = null;
            _writeHp = null;
            _selectWeapon = ResolveSelectWeapon(fightHandler);
            if (_hp != null && _setHp != null)
            {
                try
                {
                    typeof(CombatPatches).GetMethod(nameof(BindHealth), BindingFlags.NonPublic | BindingFlags.Static)
                        .MakeGenericMethod(health).Invoke(null, null);
                }
                catch (Exception) { /* Nonstandard native signatures retain the reflection path. */ }
            }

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
                        typeof(CombatPatches).GetMethod("ReceiveDamagePrefix", BindingFlags.Public | BindingFlags.Static)),
                    null, null, new HarmonyMethod(
                        typeof(CombatPatches).GetMethod("ReceiveDamageFinalizer", BindingFlags.Public | BindingFlags.Static)));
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
            _selectWeapon = null;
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

        // Bind once to the actual native Health type. Open delegates retain no characters;
        // accessing a wounded target on each frame needs neither boxed floats nor argument arrays.
        private static void BindHealth<T>() where T : class
        {
            var read = (Func<T, float>)_hp.GetGetMethod().CreateDelegate(typeof(Func<T, float>));
            var write = (Action<T, float>)_setHp.CreateDelegate(typeof(Action<T, float>));
            _readHp = target => read((T)target);
            _writeHp = (target, value) => write((T)target, value);
        }

        private static float ReadHp(object health)
        {
            return _readHp != null ? _readHp(health) : ReadFloat(_hp, health, 0f);
        }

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
            try
            {
                float hp = ReadHp(__instance);
                if (hp <= 0f) { RetireWounds(__instance); return; }
                if (damageWeapon == null) return;                   // only weapon hits wound
                if (s.Bleeding && CombatMath.Roll(s.BleedChancePerHit, UnityEngine.Random.value)
                    && OpenWound(__instance, amount, s))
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

        private static bool OpenWound(object health, float damage, CombatSection settings)
        {
            float now = GameBridge.Now;
            if (!WoundSystem.Add(health, damage, ReadFloat(_maxHp, health, 0f), settings, now)) return false;
            if (_lastTick < 0f || now < _lastTick) _lastTick = now;
            return true;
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

        public static bool CanAttackThisFramePrefix(object __instance, object target, object weapon = null)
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
                // A magazine pause belongs to the firearm that emptied it. The native attack
                // picks its weapon by reach only after this gate, so a soldier holding a knife
                // must not be silenced by a rifle reload.
                object toUse = WeaponFor(__instance, target, weapon);
                if (toUse != null && IsMeleeWeapon(toUse)) return true;
                ModPackLog.VerboseInfo("still reloading, attack skipped");
                return false;
            }
            catch (Exception) { return true; }
        }

        /// <summary>
        /// The weapon the native attack would use: the explicit one when the caller passed it
        /// (AttackOnGround), otherwise the game's own reach selector, otherwise the equipped
        /// weapon. Null means "unknown", which keeps the magazine gate closed.
        /// </summary>
        private static object WeaponFor(object handler, object target, object weapon)
        {
            if (weapon != null) return weapon;
            object character = CharacterOf(handler);
            if (character == null) return null;
            if (_selectWeapon != null && target != null)
            {
                try
                {
                    object position = Member(target, "Position");
                    if (position != null)
                    {
                        ParameterInfo[] parameters = _selectWeapon.GetParameters();
                        object[] args = new object[parameters.Length];
                        args[0] = position;
                        for (int i = 1; i < parameters.Length; i++)
                            args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue
                                : (parameters[i].ParameterType.IsValueType
                                    ? Activator.CreateInstance(parameters[i].ParameterType) : null);
                        object selected = _selectWeapon.Invoke(handler, args);
                        if (selected != null) return selected;
                    }
                }
                catch (Exception e) { ModPackLog.VerboseInfo("reload weapon resolve: " + e.Message); }
            }
            return Member(character, "Weapon");
        }

        private static MethodInfo ResolveSelectWeapon(Type fightHandler)
        {
            if (fightHandler == null) return null;
            try
            {
                foreach (MethodInfo candidate in fightHandler.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (candidate.Name != "SelectWeaponToUseByReach") continue;
                    if (candidate.GetParameters().Length < 1) continue;
                    return candidate;
                }
            }
            catch (Exception e) { ModPackLog.Warn("reload weapon selector unavailable: " + e.Message); }
            return null;
        }

        public static void TryRemoveAmmoPostfix(object __instance, object weapon)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority
                || !s.ReloadPacing || __instance == null) return;
            if (weapon == null || IsMeleeWeapon(weapon)) return;
            try
            {
                if (ReloadPacing.OnShot(__instance, s.MagazineShots, GameBridge.Now, s.ReloadSeconds))
                {
                    Reloads++;
                    ModPackLog.VerboseInfo("magazine empty -> reloading for "
                                           + s.ReloadSeconds.ToString("0.0") + "s");
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("reload hook: " + e.Message); }
        }

        /// <summary>
        /// Character.ReceiveDamage: one fatal blow per cooldown leaves 1 hp. The cooldown is
        /// only spent when the blow really lands - the finalizer refunds it when armour or a
        /// protector ends the native settlement without any HP loss.
        /// </summary>
        public static bool ReceiveDamagePrefix(object __instance, ref float dmg, object attackedWith, object reason,
                                               out object[] __state, object[] __args = null)
        {
            __state = null;
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority
                || __instance == null || dmg <= 0f) return true;
            if (!NativeCompatibility.DamageAllowed(__instance, attackedWith, __args)) return true;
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
                float hp = ReadHp(health);
                if (hp <= 0f || dmg < hp) return true;                    // not fatal
                if (!LastStand.TryUse(health, GameBridge.Now, s.LastStandCooldownHours * GameBridge.HourSeconds)) return true;
                float clamped = CombatMath.LastStandDamage(dmg, hp);
                dmg = clamped;
                // The clamped damage travels with the state. A soldier already standing at 1 hp
                // loses nothing because last stand zeroed the blow; that is a save, not a block,
                // and must not hand the cooldown back.
                __state = new object[] { health, hp, clamped };
            }
            catch (Exception e) { ModPackLog.VerboseInfo("last-stand hook: " + e.Message); }
            return true;
        }

        /// <summary>Counts the save only when the soldier really lost HP; otherwise refunds it.</summary>
        public static void ReceiveDamageFinalizer(object __instance, object[] __state)
        {
            if (__state == null) return;
            try
            {
                object health = __state[0];
                float before = (float)__state[1];
                // Unknown clamp (state written by an older build) is treated as "the blow could
                // still have landed", so only a proven zeroed blow counts without an HP loss.
                float clamped = __state.Length > 2 ? (float)__state[2] : float.MaxValue;
                if (ReadHp(health) < before || clamped <= 0f)
                {
                    Saves++;
                    ModPackLog.Info("last stand: soldier survives a fatal blow at 1 hp");
                }
                else
                {
                    LastStand.Refund(health);
                    ModPackLog.VerboseInfo("last stand refunded: the blow never reached the soldier");
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("last-stand settle: " + e.Message); }
        }

        /// <summary>SwarmSpawner.GetAggroPoints: hordes grow as the colony gets older.</summary>
        public static void GetAggroPointsPostfix(ref float __result)
        {
            CombatSection s = _s;
            if (!_applied || s == null || !NetPatches.WorldAuthority
                || !s.HordeEscalation || __result <= 0f) return;
            try
            {
                int day = GameBridge.Day;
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
            float now = GameBridge.Now;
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
            try { WoundSystem.Tick(now, dt, BleedTick); }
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
            float hp = ReadHp(health);
            if (hp <= 0f)
            {
                RetireWounds(health);
                return;
            }
            float left = hp - damage;
            // SetHp does not emit OnHealthSubtracted: bleeding must not consume the
            // group's medkits, and must not rewrite the death reason of a real hit.
            if (_writeHp != null) _writeHp(health, left > 0f ? left : 0f);
            else _setHp.Invoke(health, new object[] { left > 0f ? left : 0f });
            if (left <= 0f)
            {
                RetireWounds(health);
                if (_invokeOnDead != null) _invokeOnDead.Invoke(health, null);
            }
        }

        private static void RetireWounds(object health)
        {
            WoundSystem.Remove(health);
            Suppression.Remove(health);
        }

        /// <summary>
        /// Wounds, staggers, magazine state and the last-stand cooldown of the player's own
        /// people. Without it a reload wipes a bleeding wound and hands back a spent last stand.
        /// </summary>
        internal static CombatProgress Capture(float now)
        {
            var data = new CombatProgress();
            CombatSection s = _s;
            if (!_applied || s == null) return data;
            float cooldown = s.LastStandCooldownHours * GameBridge.HourSeconds;
            List<object> citizens = GameBridge.PlayerCitizens();
            for (int i = 0; i < citizens.Count; i++)
            {
                object character = citizens[i];
                object health = GameBridge.HealthOf(character);
                if (health == null) continue;
                string id = GameplayPersistence.CharacterId(character);
                if (id == null || !GameplayPersistence.LiveCharacter(character, health)) continue;
                var entry = new CombatProgressEntry { Id = id };
                if (s.Bleeding) WoundSystem.Snapshot(health, now, entry.WoundDps, entry.WoundRemaining);
                if (s.Suppression)
                {
                    entry.Stagger = Suppression.Peek(health);
                    if (entry.Stagger <= 0) entry.Stagger = Suppression.Peek(character);
                }
                if (s.ReloadPacing)
                {
                    int shots;
                    float until;
                    ReloadPacing.Peek(Member(character, "FightModule"), out shots, out until);
                    entry.MagazineShots = shots;
                    entry.ReloadRemaining = until > now ? until - now : 0f;
                }
                if (s.LastStand) entry.LastStandRemaining = LastStand.Remaining(health, now, cooldown);
                if (entry.WoundDps.Count == 0 && entry.Stagger <= 0 && entry.MagazineShots <= 0
                    && entry.ReloadRemaining <= 0f && entry.LastStandRemaining <= 0f) continue;
                data.People.Add(entry);
            }
            return data;
        }

        internal static void Restore(CombatProgress data, IDictionary<string, object> people, float now)
        {
            ResetSession();
            CombatSection s = _s;
            if (!_applied || s == null || data == null || data.People == null || people == null) return;
            float cooldown = s.LastStandCooldownHours * GameBridge.HourSeconds;
            for (int i = 0; i < data.People.Count; i++)
            {
                CombatProgressEntry entry = data.People[i];
                if (entry == null) continue;
                object character;
                if (!people.TryGetValue(entry.Id, out character)) continue;
                object health = GameBridge.HealthOf(character);
                if (health == null || !GameplayPersistence.LiveCharacter(character, health)) continue;
                if (s.Bleeding) WoundSystem.Restore(health, entry.WoundDps, entry.WoundRemaining, now);
                if (s.Suppression && entry.Stagger > 0) Suppression.Restore(health, entry.Stagger);
                if (s.ReloadPacing && (entry.MagazineShots > 0 || entry.ReloadRemaining > 0f))
                    ReloadPacing.Restore(Member(character, "FightModule"),
                        entry.MagazineShots, entry.ReloadRemaining > 0f ? now + entry.ReloadRemaining : 0f);
                if (s.LastStand && entry.LastStandRemaining > 0f)
                    LastStand.Restore(health, now - (cooldown - entry.LastStandRemaining));
            }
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
            return ReloadPacing.IsReloading(handler, GameBridge.Now);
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
        private static PropertyInfo Prop(Type type, string name)
        { return GameBridge.Prop(type, name); }

        private static FieldInfo Field(Type type, string name)
        { return GameBridge.Field(type, name); }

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
