using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    public enum SpecRole
    {
        None = 0,
        Sharpshooter = 1,
        Breacher = 2,
        Anchor = 3,
    }

    /// <summary>
    /// Survivor specialisation. Vanilla skills are generic percentages; every colonist who has
    /// fired a rifle for a week still fights like a recruit with a different icon. Here each
    /// colonist's actual conduct decides a role: ranged kills make a Sharpshooter (deadly at
    /// distance, clumsy up close), melee kills make a Breacher (hits harder in the scrum and
    /// shrugs off some damage), and simply soaking hits makes an Anchor (takes noticeably less
    /// damage - the person you put on the barricade). Mixing roles inside one squad adds a small
    /// synergy bonus to everyone, so army composition starts to matter.
    /// </summary>
    [Serializable]
    public class SpecializationSection
    {
        public bool Enabled = true;
        public int KillsToSpecialise = 5;
        public int HitsToAnchor = 30;
        public float LongRangeBonus = 0.22f;     // Sharpshooter beyond LongRangeMeters
        public float LongRangeMeters = 20f;
        public float CloseRangePenalty = 0.10f;  // Sharpshooter inside CloseRangeMeters
        public float CloseRangeMeters = 8f;
        public float BreacherMeleeBonus = 0.25f;
        public float BreacherIncomingReduction = 0.10f;
        public float AnchorIncomingReduction = 0.18f;
        public float SquadSynergyBonus = 0.05f;  // per extra distinct role in the squad
        public int SquadSynergyMaxRoles = 3;
    }

    public sealed class SpecState
    {
        public object Character;
        public int RangedKills;
        public int MeleeKills;
        public int Hits;
        public int Role;
    }

    public static class SpecMath
    {
        public static int RoleFor(int rangedKills, int meleeKills, int hits, SpecializationSection s)
        {
            if (s == null) return 0;
            int need = s.KillsToSpecialise > 0 ? s.KillsToSpecialise : 1;
            if (rangedKills >= need && rangedKills >= meleeKills) return (int)SpecRole.Sharpshooter;
            if (meleeKills >= need && meleeKills > rangedKills) return (int)SpecRole.Breacher;
            int hitsNeed = s.HitsToAnchor > 0 ? s.HitsToAnchor : 1;
            if (hits >= hitsNeed) return (int)SpecRole.Anchor;
            return (int)SpecRole.None;
        }

        public static float DamageMultiplier(int role, bool melee, float distance, SpecializationSection s)
        {
            if (s == null) return 1f;
            if (role == (int)SpecRole.Sharpshooter)
            {
                if (melee) return 1f;                       // a marksman is not a brawler
                if (distance >= s.LongRangeMeters) return 1f + s.LongRangeBonus;
                if (distance <= s.CloseRangeMeters) return 1f - s.CloseRangePenalty;
                return 1f;
            }
            if (role == (int)SpecRole.Breacher && melee) return 1f + s.BreacherMeleeBonus;
            return 1f;
        }

        public static float IncomingMultiplier(int role, SpecializationSection s)
        {
            if (s == null) return 1f;
            if (role == (int)SpecRole.Anchor) return 1f - s.AnchorIncomingReduction;
            if (role == (int)SpecRole.Breacher) return 1f - s.BreacherIncomingReduction;
            return 1f;
        }

        public static float SquadBonus(int distinctRoles, SpecializationSection s)
        {
            if (s == null || distinctRoles <= 1) return 0f;
            int extra = distinctRoles - 1;
            int cap = s.SquadSynergyMaxRoles > 1 ? s.SquadSynergyMaxRoles - 1 : 1;
            if (extra > cap) extra = cap;
            return extra * s.SquadSynergyBonus;
        }

        public static string RoleName(int role)
        {
            if (role == (int)SpecRole.Sharpshooter) return "sharpshooter";
            if (role == (int)SpecRole.Breacher) return "breacher";
            if (role == (int)SpecRole.Anchor) return "anchor";
            return "none";
        }
    }

    /// <summary>Per-character conduct ledger, keyed on the game's Health object.</summary>
    public static class SpecControl
    {
        private static readonly Dictionary<object, SpecState> States =
            new Dictionary<object, SpecState>();

        private static int _specialisations;
        private static int _nextPruneAt = 512;

        private static object _cachedGroup;
        private static float _cachedBonus;
        private static float _cachedAt = -999f;

        public static int Tracked { get { return States.Count; } }
        public static int Specialisations { get { return _specialisations; } }

        public static void Reset()
        {
            States.Clear();
            _specialisations = 0;
            _nextPruneAt = 512;
            _cachedGroup = null;
            _cachedBonus = 0f;
            _cachedAt = -999f;
        }

        public static SpecState Get(object health)
        {
            if (health == null) return null;
            SpecState st;
            return States.TryGetValue(health, out st) ? st : null;
        }

        public static SpecState Ensure(object health, object character)
        {
            if (health == null) return null;
            SpecState st;
            if (States.TryGetValue(health, out st))
            {
                if (character != null) st.Character = character;
                return st;
            }
            if (States.Count >= _nextPruneAt)
            {
                var dead = new List<object>();
                foreach (KeyValuePair<object, SpecState> pair in States)
                    if (!GameplayPersistence.LiveCharacter(pair.Value.Character, pair.Key)) dead.Add(pair.Key);
                for (int i = 0; i < dead.Count; i++) States.Remove(dead[i]);
                _nextPruneAt = States.Count + 256;
            }
            st = new SpecState { Character = character };
            States[health] = st;
            return st;
        }

        /// <summary>Records one kill. Returns the role when it changed, else None.</summary>
        public static int RecordKill(object health, object character, bool melee, SpecializationSection s)
        {
            if (s == null || health == null) return 0;
            SpecState st = Ensure(health, character);
            if (st == null) return 0;
            if (melee) st.MeleeKills++;
            else st.RangedKills++;
            return Promote(st, s);
        }

        /// <summary>Records a wound taken. Wounds are how non-killers earn the Anchor role.</summary>
        public static int RecordHit(object health, object character, SpecializationSection s)
        {
            if (s == null || health == null) return 0;
            SpecState st = Ensure(health, character);
            if (st == null) return 0;
            st.Hits++;
            return Promote(st, s);
        }

        private static int Promote(SpecState st, SpecializationSection s)
        {
            int role = SpecMath.RoleFor(st.RangedKills, st.MeleeKills, st.Hits, s);
            if (role == st.Role) return 0;
            st.Role = role;
            if (role != (int)SpecRole.None) _specialisations++;
            return role;
        }

        public static int RoleOf(object health)
        {
            SpecState st = Get(health);
            return st == null ? 0 : st.Role;
        }

        public static float DamageMultiplierFor(object health, bool melee, float distance,
                                                SpecializationSection s)
        {
            SpecState st = Get(health);
            if (st == null) return 1f;
            return SpecMath.DamageMultiplier(st.Role, melee, distance, s);
        }

        public static float IncomingMultiplierFor(object health, SpecializationSection s)
        {
            SpecState st = Get(health);
            if (st == null) return 1f;
            return SpecMath.IncomingMultiplier(st.Role, s);
        }

        /// <summary>
        /// Squad synergy: distinct specialisations fighting together. The scan is cached for a
        /// few seconds of game time because it walks the squad on every shot.
        /// </summary>
        public static float SquadBonusFor(object character, SpecializationSection s)
        {
            if (s == null || character == null || s.SquadSynergyBonus <= 0f) return 0f;
            object group = GameBridge.Member(character, "IGroup");
            if (group == null) return 0f;
            float now = GameBridge.Now;
            if (ReferenceEquals(group, _cachedGroup) && now >= _cachedAt && now - _cachedAt < 5f) return _cachedBonus;

            int mask = 0;
            IEnumerable members = GameBridge.Member(group, "Characters") as IEnumerable;
            if (members != null)
            {
                foreach (object member in members)
                {
                    if (member == null) continue;
                    int role = RoleOf(GameBridge.HealthOf(member));
                    if (role > 0) mask |= 1 << role;
                }
            }
            int distinct = 0;
            for (int i = 1; i < 8; i++) if ((mask & (1 << i)) != 0) distinct++;

            _cachedGroup = group;
            _cachedBonus = SpecMath.SquadBonus(distinct, s);
            _cachedAt = now;
            return _cachedBonus;
        }

        public static string StatsLine()
        {
            return "specialisation | tracked=" + States.Count + " roles=" + _specialisations;
        }

        internal static SpecializationProgress Capture()
        {
            var data = new SpecializationProgress { Specialisations = _specialisations };
            foreach (KeyValuePair<object, SpecState> pair in States)
            {
                SpecState state = pair.Value;
                string id = GameplayPersistence.CharacterId(state.Character);
                if (id == null || !GameplayPersistence.LiveCharacter(state.Character, pair.Key)) continue;
                data.People.Add(new SpecializationProgressEntry
                {
                    Id = id, RangedKills = state.RangedKills, MeleeKills = state.MeleeKills,
                    Hits = state.Hits, Role = state.Role
                });
            }
            return data;
        }

        internal static void Restore(SpecializationProgress data, IDictionary<string, object> people)
        {
            _specialisations = data.Specialisations;
            foreach (SpecializationProgressEntry entry in data.People)
            {
                object character;
                if (!people.TryGetValue(entry.Id, out character)) continue;
                States[GameBridge.HealthOf(character)] = new SpecState
                {
                    Character = character, RangedKills = entry.RangedKills, MeleeKills = entry.MeleeKills,
                    Hits = entry.Hits, Role = entry.Role
                };
            }
            _nextPruneAt = Math.Max(512, States.Count + 256);
            _cachedGroup = null; _cachedBonus = 0f; _cachedAt = -999f;
        }
    }

    public static class SpecPatches
    {
        private const string HarmonyId = "ifz.modpack.specialisation";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static SpecializationSection _s;
        private static bool _subtractHooked;
        private static int _damageDepth;

        public static bool Applied { get { return _applied; } }

        public static int Apply(ModPackConfig cfg)
        {
            if (cfg == null || !cfg.Enabled) { RemoveAll(); return 0; }
            SpecializationSection section = cfg.Specialization;
            if (section == null || !section.Enabled)
            {
                RemoveAll();
                ModPackLog.VerboseInfo("specialisation layer disabled by config");
                return 0;
            }
            RemoveHooks();

            Type handler = ReflectionUtil.FindType("Gameplay.Units.Characters.CharacterFightHandler");
            Type character = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            if (handler == null || character == null)
            {
                ModPackLog.Warn("specialisation layer skipped: Character/CharacterFightHandler not found");
                return 0;
            }

            _s = section;
            int applied = 0;

            MethodInfo getDamage = handler.GetMethod("GetDamage",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (getDamage != null)
            {
                Harmony.Patch(getDamage, null, new HarmonyMethod(
                    typeof(SpecPatches).GetMethod("GetDamagePostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            MethodInfo successful = handler.GetMethod("OnSuccessfulAttack",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (successful != null)
            {
                Harmony.Patch(successful, null, new HarmonyMethod(
                    typeof(SpecPatches).GetMethod("KillPostfix",
                        BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            MethodInfo receiveDamage = character.GetMethod("ReceiveDamage",
                BindingFlags.Public | BindingFlags.Instance);
            if (receiveDamage != null)
            {
                Harmony.Patch(receiveDamage, new HarmonyMethod(
                        typeof(SpecPatches).GetMethod("ReceiveDamagePrefix",
                            BindingFlags.Public | BindingFlags.Static)),
                    null, null, new HarmonyMethod(
                        typeof(SpecPatches).GetMethod("ReceiveDamageFinalizer",
                            BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // The reduction belongs to whoever really loses HP, so it is applied where the
            // native code subtracts it. Without that hook it falls back to the entry point.
            _subtractHooked = false;
            try
            {
                MethodInfo subtractHp = character.GetMethod("SubtractHp",
                    BindingFlags.Public | BindingFlags.Instance);
                if (subtractHp != null && subtractHp.ReturnType == typeof(void)
                    && subtractHp.GetParameters().Length >= 1
                    && subtractHp.GetParameters()[0].ParameterType == typeof(float))
                {
                    Harmony.Patch(subtractHp, new HarmonyMethod(
                        typeof(SpecPatches).GetMethod("SubtractHpPrefix",
                            BindingFlags.Public | BindingFlags.Static)), null);
                    _subtractHooked = true;
                    applied++;
                }
            }
            catch (Exception e) { ModPackLog.Warn("specialisation reduction hook unavailable: " + e.Message); }

            _applied = applied > 0;
            ModPackLog.Info("specialisation layer armed: hooks=" + applied
                            + " kills=" + section.KillsToSpecialise
                            + " hits=" + section.HitsToAnchor
                            + " long=+" + (section.LongRangeBonus * 100f).ToString("0") + "%"
                            + " breacher=+" + (section.BreacherMeleeBonus * 100f).ToString("0") + "%"
                            + " anchor=-" + (section.AnchorIncomingReduction * 100f).ToString("0") + "%"
                            + " squad=+" + (section.SquadSynergyBonus * 100f).ToString("0") + "%/role");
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
            catch (Exception e) { ModPackLog.Warn("specialisation unpatch failed: " + e.Message); }
            _applied = false;
            _subtractHooked = false;
            _s = null;
        }

        public static void ResetSession()
        {
            SpecControl.Reset();
            _damageDepth = 0;
        }

        /// <summary>Role bonus plus squad synergy on the attacker's damage.</summary>
        public static void GetDamagePostfix(object __instance, object weapon, object opponent,
                                            ref float __result)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority
                || __result <= 0f || opponent == null) return;
            try
            {
                object owner = GameBridge.OwnerOf(__instance);
                if (owner == null || !GameBridge.IsPlayer(owner)) return;
                object health = GameBridge.HealthOf(owner);
                bool melee = GameBridge.IsMeleeWeapon(weapon);
                float distance = Distance(__instance, opponent);
                float multiplier = SpecControl.DamageMultiplierFor(health, melee, distance, _s);
                float squad = SpecControl.SquadBonusFor(owner, _s);
                if (squad > 0f) multiplier *= 1f + squad;
                if (Math.Abs(multiplier - 1f) > 0.001f) __result *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("specialisation damage hook: " + e.Message); }
        }

        /// <summary>Credit a kill only when the target is actually dead.</summary>
        public static void KillPostfix(object __instance, object opponent, object weaponToUse)
        {
            if (!_applied || _s == null || !NetPatches.WorldAuthority || opponent == null) return;
            try
            {
                object owner = GameBridge.OwnerOf(__instance);
                if (owner == null || !GameBridge.IsPlayer(owner)) return;
                if (!GameBridge.HasMember(opponent, "Health")) return;
                object targetHealth = GameBridge.HealthOf(opponent);
                if (targetHealth == null || GameBridge.HpOf(targetHealth) > 0f) return;

                object health = GameBridge.HealthOf(owner);
                int role = SpecControl.RecordKill(health, owner, GameBridge.IsMeleeWeapon(weaponToUse), _s);
                Announce(owner, role);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("specialisation kill hook: " + e.Message); }
        }

        /// <summary>
        /// Samples the victim's HP before the native settlement. Armour, immunity and a
        /// protector all end without this character losing HP, so the wound is counted
        /// afterwards from the real difference and the reduction is applied at SubtractHp.
        /// </summary>
        public static void ReceiveDamagePrefix(object __instance, ref float dmg, object attackedWith,
            object[] __args, out object[] __state)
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
                if (!_subtractHooked)
                {
                    float multiplier = SpecControl.IncomingMultiplierFor(health, _s);
                    if (multiplier < 0.999f) dmg *= multiplier;
                }
                float before = GameBridge.HpOf(health);
                _damageDepth++;
                __state = new object[] { health, before };
            }
            catch (Exception e) { ModPackLog.VerboseInfo("specialisation wound hook: " + e.Message); }
        }

        /// <summary>Only real HP loss is a wound; this also ends the SubtractHp window.</summary>
        public static void ReceiveDamageFinalizer(object __instance, object[] __state)
        {
            if (__state == null) return;
            _damageDepth--;
            if (!_applied || _s == null || !NetPatches.WorldAuthority || __instance == null) return;
            try
            {
                object health = __state[0];
                if (!(GameBridge.HpOf(health) < (float)__state[1])) return;
                int role = SpecControl.RecordHit(health, __instance, _s);
                if (role > 0) Announce(__instance, role);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("specialisation wound hook: " + e.Message); }
        }

        /// <summary>
        /// Anchor and Breacher reductions apply to the character that really loses HP:
        /// a protected squad leader hands the hit to its protector, whose own hook decides.
        /// </summary>
        public static void SubtractHpPrefix(object __instance, ref float amount)
        {
            if (_damageDepth <= 0 || !_applied || _s == null || !NetPatches.WorldAuthority
                || __instance == null || amount <= 0f) return;
            try
            {
                if (!GameBridge.IsPlayer(__instance)) return;
                object health = GameBridge.HealthOf(__instance);
                if (health == null) return;
                float multiplier = SpecControl.IncomingMultiplierFor(health, _s);
                if (multiplier < 0.999f) amount *= multiplier;
            }
            catch (Exception e) { ModPackLog.VerboseInfo("specialisation reduction hook: " + e.Message); }
        }

        private static void Announce(object character, int role)
        {
            if (role <= 0) return;
            SpecState st = SpecControl.Get(GameBridge.HealthOf(character));
            string name = "a colonist";
            try
            {
                object n = GameBridge.Member(character, "Name");
                if (n is string && ((string)n).Length > 0) name = (string)n;
            }
            catch (Exception) { }
            ModPackLog.Info(name + " specialised as " + SpecMath.RoleName(role)
                            + (st == null ? "" : " (ranged=" + st.RangedKills + " melee=" + st.MeleeKills
                                                      + " hits=" + st.Hits + ")"));
        }

        private static float Distance(object handler, object opponent)
        {
            try
            {
                object attacker = GameBridge.OwnerOf(handler);
                if (attacker == null || opponent == null) return 0f;
                return Vector3.Distance(PositionOf(attacker), PositionOf(opponent));
            }
            catch (Exception) { return 0f; }
        }

        private static Vector3 PositionOf(object target)
        {
            object pos = GameBridge.Member(target, "Position");
            if (pos is Vector3) return (Vector3)pos;
            object movement = GameBridge.Member(target, "Movement");
            object nested = movement == null ? null : GameBridge.Member(movement, "Position");
            return nested is Vector3 ? (Vector3)nested : new Vector3(0f, 0f, 0f);
        }
    }
}
