using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Bite transmission. Vanilla only rolls sickness at sunset from abstract sources; a zombie
    /// that mauls a colonist never leaves a wound that matters. This system adds a second,
    /// independent infection track: every infected hit can transmit, the disease incubates,
    /// then drains health and work efficiency until it either burns out or kills. Drugs from the
    /// stockroom shorten it, which finally gives the medicine resource a combat-time purpose.
    /// </summary>
    [Serializable]
    public class InfectionSection
    {
        public bool Enabled = true;
        public float BiteChancePerHit = 0.16f;
        public float SeverityPerBite = 0.14f;
        public float IncubationHours = 4f;
        public float HoursToDeath = 36f;         // symptomatic 0 -> 1 in this many hours
        public float EfficiencyPenalty = 0.40f;  // at severity 1
        public float HpDrainPerHourFraction = 0.02f;
        public bool DrugsCure = true;
        public float DrugCureSeverity = 0.35f;
        public float DrugCheckHours = 2f;
        public float NaturalRecoveryChancePerHour = 0.03f;
        public int MaxCases = 96;
    }

    public sealed class InfectionCase
    {
        public object Character;
        public object Health;
        public float Severity;
        public float SymptomaticAt;
        public float NextDrugCheck;

        public bool Symptomatic(float now) { return now >= SymptomaticAt; }
    }

    /// <summary>
    /// Pure state machine: no Unity types, no reflection. The patch layer supplies the clock,
    /// the dice, the drug supply and the two game callbacks (damage / death), so the whole
    /// progression can be asserted in the harness with deterministic rolls.
    /// </summary>
    public static class InfectionControl
    {
        private static readonly Dictionary<object, InfectionCase> Active =
            new Dictionary<object, InfectionCase>();

        private static int _infected;
        private static int _deaths;
        private static int _cured;
        private static int _doses;

        public static int Count { get { return Active.Count; } }
        public static int TotalInfected { get { return _infected; } }
        public static int TotalDeaths { get { return _deaths; } }
        public static int TotalCured { get { return _cured; } }
        public static int DosesUsed { get { return _doses; } }

        public static void Reset()
        {
            Active.Clear();
            _infected = 0;
            _deaths = 0;
            _cured = 0;
            _doses = 0;
        }

        public static InfectionCase Get(object health)
        {
            if (health == null) return null;
            InfectionCase c;
            return Active.TryGetValue(health, out c) ? c : null;
        }

        /// <summary>Registers a bite. Re-bites deepen an existing infection instead of stacking cases.</summary>
        public static bool Infect(object health, object character, float severity, float now,
                                  float incubationSeconds, float hourSeconds, InfectionSection s)
        {
            if (health == null || s == null || !s.Enabled) return false;
            InfectionCase existing;
            if (Active.TryGetValue(health, out existing))
            {
                existing.Severity += severity;
                if (existing.Severity > 0.99f) existing.Severity = 0.99f;
                return false;
            }
            if (s.MaxCases > 0 && Active.Count >= s.MaxCases) return false;
            Active[health] = new InfectionCase
            {
                Character = character,
                Health = health,
                Severity = Mathf.Clamp(severity, 0.01f, 0.99f),
                SymptomaticAt = now + incubationSeconds,
                NextDrugCheck = now + Mathf.Max(0.5f, s.DrugCheckHours)
                                    * (hourSeconds > 0f ? hourSeconds : 60f),
            };
            _infected++;
            return true;
        }

        /// <summary>
        /// One game hour of disease progression for every case.
        /// <paramref name="roll"/> is the dice source; <paramref name="consumeDrug"/> returns true
        /// when a dose was actually taken from the stockroom.
        /// </summary>
        public static int AdvanceHour(float now, float hourSeconds, InfectionSection s,
                                      Func<float> roll, Func<object, bool> consumeDrug,
                                      Action<object, float> damage, Action<object> kill)
        {
            if (s == null || !s.Enabled || Active.Count == 0) return 0;
            if (hourSeconds <= 0f) return 0;

            List<object> remove = null;
            int deaths = 0;
            foreach (KeyValuePair<object, InfectionCase> pair in Active)
            {
                InfectionCase c = pair.Value;
                bool retired = !GameBridge.Alive(c.Health)
                    || (c.Character != null && !GameBridge.Alive(c.Character));
                if (!retired && GameBridge.HasMember(c.Health, "Hp"))
                    retired = GameBridge.HpOf(c.Health) <= 0f;
                if (retired)
                {
                    if (remove == null) remove = new List<object>();
                    remove.Add(pair.Key);
                    continue;
                }
                if (!c.Symptomatic(now)) continue;

                // treatment first: a dose taken this hour slows the disease
                if (s.DrugsCure && now >= c.NextDrugCheck)
                {
                    c.NextDrugCheck = now + Mathf.Max(0.5f, s.DrugCheckHours) * hourSeconds;
                    if (consumeDrug != null && consumeDrug(c.Character))
                    {
                        _doses++;
                        c.Severity -= s.DrugCureSeverity;
                        if (c.Severity < 0.03f)
                        {
                            if (remove == null) remove = new List<object>();
                            remove.Add(pair.Key);
                            _cured++;
                            continue;
                        }
                    }
                }

                float growth = s.HoursToDeath > 0f ? 1f / s.HoursToDeath : 1f;
                c.Severity += growth;

                if (roll != null && c.Severity < 0.6f
                    && s.NaturalRecoveryChancePerHour > 0f
                    && roll() < s.NaturalRecoveryChancePerHour)
                {
                    if (remove == null) remove = new List<object>();
                    remove.Add(pair.Key);
                    _cured++;
                    continue;
                }

                if (c.Severity >= 1f)
                {
                    if (remove == null) remove = new List<object>();
                    remove.Add(pair.Key);
                    _deaths++;
                    deaths++;
                    if (kill != null) kill(c.Character);
                    continue;
                }

                if (damage != null && s.HpDrainPerHourFraction > 0f)
                {
                    float maxHp = GameBridge.MaxHpOf(c.Health);
                    if (maxHp > 0f) damage(c.Health, maxHp * s.HpDrainPerHourFraction * c.Severity);
                }
            }

            if (remove != null)
                for (int i = 0; i < remove.Count; i++) Active.Remove(remove[i]);
            return deaths;
        }

        /// <summary>Same as EfficiencyFor but uses the configured penalty and caches nothing extra.</summary>
        public static float EfficiencyFor(object health, float now, InfectionSection s)
        {
            if (s == null) return 1f;
            InfectionCase c = Get(health);
            if (c == null || !c.Symptomatic(now)) return 1f;
            float severity = Mathf.Clamp(c.Severity, 0f, 1f);
            return 1f - severity * s.EfficiencyPenalty;
        }

        public static void Remove(object health)
        {
            if (health != null) Active.Remove(health);
        }

        internal static InfectionProgress Capture(float now)
        {
            var data = new InfectionProgress
            {
                Infected = _infected, Deaths = _deaths, Cured = _cured, Doses = _doses,
                HourAccum = InfectionPatches.HourAccum
            };
            foreach (InfectionCase state in Active.Values)
            {
                string id = GameplayPersistence.CharacterId(state.Character);
                if (id == null || !GameplayPersistence.LiveCharacter(state.Character, state.Health)) continue;
                data.Cases.Add(new InfectionProgressEntry
                {
                    Id = id, Severity = state.Severity,
                    IncubationRemaining = Math.Max(0f, state.SymptomaticAt - now),
                    DrugCheckRemaining = Math.Max(0f, state.NextDrugCheck - now)
                });
            }
            return data;
        }

        internal static void Restore(InfectionProgress data, IDictionary<string, object> people, float now)
        {
            _infected = data.Infected; _deaths = data.Deaths; _cured = data.Cured; _doses = data.Doses;
            foreach (InfectionProgressEntry entry in data.Cases)
            {
                object character;
                if (!people.TryGetValue(entry.Id, out character)) continue;
                object health = GameBridge.HealthOf(character);
                Active[health] = new InfectionCase
                {
                    Character = character, Health = health, Severity = entry.Severity,
                    SymptomaticAt = now + entry.IncubationRemaining,
                    NextDrugCheck = now + entry.DrugCheckRemaining
                };
            }
            InfectionPatches.RestoreClock(data.HourAccum, now);
        }

        public static string StatsLine()
        {
            return "infection | active=" + Active.Count + " infected=" + _infected
                   + " deaths=" + _deaths + " cured=" + _cured + " doses=" + _doses;
        }
    }

    public static class InfectionPatches
    {
        private const string HarmonyId = "ifz.modpack.infection";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static InfectionSection _s;

        private static Type _characterType;
        private static Type _healthType;
        private static MethodInfo _subtractHp;
        private static MethodInfo _kill;
        private static object _sicknessReason;
        private static float _hourAccum;
        private static float _lastSample = -1f;

        public static bool Applied { get { return _applied; } }

        /// <summary>Active settings, so the event director can start an outbreak.</summary>
        public static InfectionSection Settings { get { return _s; } }
        internal static float HourAccum { get { return _hourAccum; } }
        internal static void RestoreClock(float hourAccum, float now)
        {
            _hourAccum = hourAccum;
            _lastSample = now;
        }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled)
            {
                RemoveAll();
                return 0;
            }
            InfectionSection section = cfg.Infection;
            if (section == null || !section.Enabled)
            {
                RemoveAll();
                ModPackLog.VerboseInfo("infection layer disabled by config");
                return 0;
            }
            RemoveHooks();

            _characterType = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            _healthType = ReflectionUtil.FindType("Gameplay.Units.Health");
            MethodInfo receiveDamage = _characterType == null ? null
                : _characterType.GetMethod("ReceiveDamage", BindingFlags.Public | BindingFlags.Instance);
            if (receiveDamage == null || receiveDamage.ReturnType != typeof(bool)
                || receiveDamage.GetParameters().Length < 4 || _healthType == null)
            {
                ModPackLog.Warn("infection layer skipped: ReceiveDamage/Health not found");
                return 0;
            }

            _s = section;
            _subtractHp = _healthType.GetMethod("SubtractHp", BindingFlags.Public | BindingFlags.Instance);
            _kill = _characterType == null ? null
                : _characterType.GetMethod("Kill", BindingFlags.Public | BindingFlags.Instance);
            _sicknessReason = _kill == null ? null : EnumValue(_kill, 0, "Sickness");
            int applied = 0;
            Harmony.Patch(receiveDamage,
                new HarmonyMethod(typeof(InfectionPatches).GetMethod(nameof(ReceiveDamagePrefix))),
                new HarmonyMethod(typeof(InfectionPatches).GetMethod(nameof(ReceiveDamagePostfix))));
            applied++;

            // per-character fever slows work; the getter is the single funnel for that number
            MethodInfo efficiency = null;
            if (_characterType != null)
            {
                PropertyInfo p = _characterType.GetProperty("WorkerEfficiencyModifier",
                    BindingFlags.Public | BindingFlags.Instance);
                if (p != null) efficiency = p.GetGetMethod();
            }
            if (efficiency != null)
            {
                Harmony.Patch(efficiency, null, new HarmonyMethod(
                    typeof(InfectionPatches).GetMethod("EfficiencyPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("infection layer armed: hooks=" + applied
                            + " bite=" + section.BiteChancePerHit.ToString("0.00")
                            + " incubate=" + section.IncubationHours + "h"
                            + " fatal=" + section.HoursToDeath + "h"
                            + " drugs=" + (section.DrugsCure ? section.DrugCureSeverity.ToString("0.00") + "/dose" : "off"));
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
            catch (Exception e) { ModPackLog.Warn("infection unpatch failed: " + e.Message); }
            _applied = false;
            _s = null;
            _characterType = _healthType = null;
            _subtractHp = _kill = null;
            _sicknessReason = null;
        }

        /// <summary>Release references to a finished world without disabling the layer.</summary>
        public static void ResetSession()
        {
            _hourAccum = 0f;
            _lastSample = -1f;
            InfectionControl.Reset();
        }

        // Both supported versions pass IDamageApplier fourth. ReceiveDamage can recurse
        // into a protector and return true on both victims; each call needs its own HP sample.
        public static void ReceiveDamagePrefix(object __instance, object attackedWith, object __3, out float __state)
        {
            __state = 0f;
            if (!_applied || _s == null || !NetPatches.WorldAuthority
                || __3 == null || !GameBridge.IsMeleeWeapon(attackedWith) || !GameBridge.IsPlayer(__instance)) return;
            object attacker = GameBridge.Member(__3, "Character");
            if (GameBridge.CharacterTypeOf(attacker) == 1)
                __state = GameBridge.HpOf(GameBridge.HealthOf(__instance));
        }

        public static void ReceiveDamagePostfix(object __instance, bool __result, float __state)
        {
            if (!__result || __state <= 0f || !_applied || _s == null || !NetPatches.WorldAuthority
                || !GameBridge.Alive(__instance)) return;
            try
            {
                object health = GameBridge.HealthOf(__instance);
                float remaining = GameBridge.HpOf(health);
                if (!(remaining > 0f && remaining < __state)) return;
                GameBridge.Track(__instance);
                // Cold and wet conditions make a bite take hold far more often (weather layer).
                float chance = _s.BiteChancePerHit * EnvironmentModel.InfectionRisk;
                if (chance > 1f) chance = 1f;
                if (!CombatMath.Roll(chance, UnityEngine.Random.value)) return;
                float now = GameBridge.Now;
                float hour = GameBridge.HourSeconds;
                if (InfectionControl.Infect(health, __instance, _s.SeverityPerBite, now,
                                            _s.IncubationHours * hour, hour, _s))
                {
                    ModPackLog.Info("infection: a colonist was bitten (severity "
                                    + _s.SeverityPerBite.ToString("0.00") + ")");
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("infection bite hook: " + e.Message); }
        }

        /// <summary>Fever slows the victim's work until the disease resolves.</summary>
        public static void EfficiencyPostfix(object __instance, ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority
                || __instance == null || __result <= 0f) return;
            try
            {
                object health = GameBridge.HealthOf(__instance);
                if (health == null) return;
                float multiplier = InfectionControl.EfficiencyFor(health, GameBridge.Now, _s);
                if (multiplier < 0.999f) __result *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("infection efficiency hook: " + e.Message); }
        }

        /// <summary>Advances the disease in whole game hours; cheap no-op when nobody is infected.</summary>
        public static void Tick()
        {
            if (!_applied || _s == null) return;
            if (InfectionControl.Count == 0) { _hourAccum = 0f; _lastSample = -1f; return; }
            float now = GameBridge.Now;
            if (now <= 0f) return;
            if (_lastSample < 0f) { _lastSample = now; return; }
            float dt = now - _lastSample;
            // F-008: loading an older save rewinds GameplayTime to 0. Without re-anchoring, the
            // incubation/incubation timers never advance again in this session.
            if (dt <= 0f) { _lastSample = now; return; }
            _lastSample = now;
            if (dt > 5f) dt = 5f;

            float hour = GameBridge.HourSeconds;
            _hourAccum += dt;
            int guard = 0;
            while (_hourAccum >= hour && guard++ < 24)
            {
                _hourAccum -= hour;
                int deaths = InfectionControl.AdvanceHour(now, hour, _s,
                    () => UnityEngine.Random.value, TryTakeDrug, ApplyFeverDamage, KillFromInfection);
                if (deaths > 0)
                    ModPackLog.Info("infection killed " + deaths + " colonist(s) | "
                                    + InfectionControl.StatsLine());
            }
        }

        private static bool TryTakeDrug(object patient)
        {
            if (!NetPatches.Hosting) return GameBridge.ConsumeResource("res_drugs", 1f);
            string owner = NetPopulation.AttributedOwner(patient)
                ?? NetCoop.OwnerOfGroup(GameBridge.Member(patient, "IGroup"));
            if (string.IsNullOrEmpty(owner)) return false;
            string colony = NetCoop.CurrentOwner, purse = NetTreasury.CurrentOwner;
            try
            {
                NetCoop.Enter(owner);
                return NetTreasury.TrySpend("res_drugs", 1f);
            }
            finally
            {
                NetCoop.Enter(colony);
                NetTreasury.Enter(purse);
            }
        }

        private static void ApplyFeverDamage(object health, float amount)
        {
            if (_subtractHp == null || health == null || amount <= 0f) return;
            if (GameBridge.HpOf(health) <= 0f) return;
            try
            {
                object[] args = _subtractHp.GetParameters().Length >= 4
                    ? new object[] { amount, _sicknessReason, null, true }
                    : new object[] { amount, _sicknessReason };
                _subtractHp.Invoke(health, args);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("fever damage: " + e.Message); }
        }

        private static void KillFromInfection(object character)
        {
            if (character == null || _kill == null) return;
            try { _kill.Invoke(character, new object[] { _sicknessReason }); }
            catch (Exception e) { ModPackLog.VerboseInfo("infection death: " + e.Message); }
        }

        private static object EnumValue(MethodInfo method, int index, string name)
        {
            try
            {
                ParameterInfo[] parameters = method.GetParameters();
                if (index >= parameters.Length) return null;
                Type t = parameters[index].ParameterType;
                return t.IsEnum ? Enum.Parse(t, name) : null;
            }
            catch (Exception) { return null; }
        }
    }
}
