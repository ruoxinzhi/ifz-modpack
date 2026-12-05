using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// NPC AI refinement layer.
    ///
    /// The vanilla game already has a solid AI (OPSIVE behaviour trees + target appetite +
    /// a hand-written worker priority chain). This layer does NOT replace it. It adds three
    /// small, testable decision rules on top of real consumers found in the 0.26.10.21 corpus:
    ///
    ///   1. Soldiers return fire at the enemy actually shooting them, not merely the nearest
    ///      one. Hook: Characters.OpponentSelector.SelectTarget (called every frame from
    ///      IdleState.Execute -> the vanilla auto-fire path).
    ///   2. A horde finishes off the wounded instead of spreading damage evenly. Hook:
    ///      Enemy.TargetSelector.GetTargetAppetite (public, the core target-scoring function).
    ///   3. Workers flee a real, close threat instead of abandoning work for any distant
    ///      enemy merely inside view range. Hook: Character.IsVisibleByEnemiesThatCanAttack
    ///      (its only consumer is WorkerBehaviour.RunAwayFromEnemy).
    ///
    /// Every rule is a pure function so it can be asserted offline, and every hook fails
    /// open (any reflection miss leaves vanilla behaviour untouched). Each sub-rule has its
    /// own switch; the whole section defaults on but is safe to disable from config.
    /// </summary>
    [Serializable]
    public class NpcAiSection
    {
        public bool Enabled = false;

        /// <summary>Soldiers prioritise an enemy that is targeting them over a nearer neutral one.</summary>
        public bool ReturnFire = true;
        /// <summary>How much closer the nearest target must be before we ignore the attacker. 0.15 = attacker wins unless 15% farther.</summary>
        public float ReturnFireDistanceTolerance = 0.15f;

        /// <summary>Swarms weight wounded targets higher so damage focuses instead of spreading.</summary>
        public bool FinishWounded = true;
        /// <summary>Peak appetite multiplier at 0 hp. Capped so a nearly-dead target cannot dominate forever.</summary>
        public float WoundedAppetiteBonus = 0.60f;
        /// <summary>Hp fraction at or above which no bonus applies (full health = no focus).</summary>
        public float WoundedFullHealthThreshold = 0.95f;

        /// <summary>Workers flee only threats inside the close-danger range, not anything in view.</summary>
        public bool ThreatGradedFlee = true;
        /// <summary>A threat this many collision radii away still counts as immediate danger.</summary>
        public float CloseThreatRadiusFactor = 3.0f;
    }

    /// <summary>Pure decision helpers. No Unity state, no reflection - fully unit-testable.</summary>
    public static class NpcAiMath
    {
        /// <summary>
        /// Should the soldier override the vanilla nearest-target pick with an attacker?
        /// The attacker wins when it is within a tolerance band of the current target's distance.
        /// Returns false when there is no attacker or it is meaningfully farther away.
        /// </summary>
        public static bool PreferThreat(bool attackerExists, float attackerDist, float currentDist,
                                        float tolerance)
        {
            if (!attackerExists) return false;
            if (tolerance < 0f) tolerance = 0f;
            if (attackerDist < 0f) attackerDist = 0f;
            if (currentDist < 0f) currentDist = 0f;
            // Attacker must be no farther than current * (1 + tolerance); a tiny absolute
            // epsilon keeps equal distances on the "switch to attacker" side.
            return attackerDist <= currentDist * (1f + tolerance) + 0.001f;
        }

        /// <summary>
        /// Appetite multiplier for a wounded target. 1.0 at full health, rising to
        /// (1 + bonus) as hp -> 0. Clamped to [1, 1+bonus] so bad health values never
        /// produce a negative or runaway appetite.
        /// </summary>
        public static float WoundedAppetite(float baseAppetite, float hp, float maxHp,
                                            float bonus, float fullThreshold)
        {
            if (bonus < 0f) bonus = 0f;
            if (maxHp <= 0f) return baseAppetite;
            if (fullThreshold < 0f) fullThreshold = 0f;
            if (fullThreshold > 1f) fullThreshold = 1f;
            float ratio = hp / maxHp;
            if (ratio < 0f) ratio = 0f;
            if (ratio > 1f) ratio = 1f;
            if (ratio >= fullThreshold) return baseAppetite;
            // t=0 at the full threshold, t=1 at zero hp.
            float span = fullThreshold > 0f ? fullThreshold : 1f;
            float t = (fullThreshold - ratio) / span;
            float mult = 1f + bonus * t;
            if (mult < 1f) mult = 1f;
            float upper = 1f + bonus;
            if (mult > upper) mult = upper;
            return baseAppetite * mult;
        }

        /// <summary>
        /// Worker flee gate. A visible threat only forces a retreat when it is genuinely
        /// close (distance <= radius * factor) or no distance information is available
        /// (unknown distance fails safe to the vanilla "flee" answer).
        /// </summary>
        public static bool ShouldFlee(bool vanillaVisible, float threatDist, float radius,
                                      float factor)
        {
            if (!vanillaVisible) return false;
            if (factor < 0f) factor = 0f;
            if (threatDist < 0f) return true;   // unknown distance: keep vanilla behaviour
            float limit = radius * factor;
            if (limit <= 0f) return true;        // no usable radius: keep vanilla behaviour
            return threatDist <= limit;
        }
    }

    /// <summary>
    /// Harmony layer. Every hook resolves its members by the concrete type name from the
    /// decompiled corpus and fails open on any miss. Method shapes were verified against
    /// 0.26.10.21; see the class summary for the exact consumers.
    /// </summary>
    public static class NpcAiPatches
    {
        private const string HarmonyId = "ifz.modpack.npcai";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static NpcAiSection _s;

        private static Type _selectorType;
        private static Type _targetSelectorType;
        private static Type _characterType;
        private static FieldInfo _characterField;  // OpponentSelector._character (private field)
        private static MethodInfo _getPosition;    // Character.Position property getter
        private static MethodInfo _isThreat;       // Character.IsAThreat(Group)
        private static MethodInfo _canAttack;      // OpponentSelector.CanAttack(ICharacter)

        public static bool Applied { get { return _applied; } }
        public static int HookCount { get; private set; }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            NpcAiSection s = cfg.NpcAi;
            if (s == null || !s.Enabled)
            {
                ModPackLog.VerboseInfo("npc ai layer disabled by config");
                return 0;
            }
            _s = s;

            _selectorType = ReflectionUtil.FindType("Gameplay.Units.Characters.OpponentSelector");
            _targetSelectorType = ReflectionUtil.FindType("Gameplay.Units.Enemy.TargetSelector");
            _characterType = ReflectionUtil.FindType("Gameplay.Units.Characters.Character");
            Type groupType = ReflectionUtil.FindType("Gameplay.Units.Group");
            if (_characterType != null && groupType != null) _isThreat = _characterType.GetMethod("IsAThreat",
                BindingFlags.Public | BindingFlags.Instance, null, new[] { groupType }, null);

            int applied = 0;

            // Rule 1: soldier return-fire. postfix the public SelectTarget so we can swap the
            // result; LastAttackedBy belongs to the selector's owning character.
            if (s.ReturnFire && _selectorType != null && _characterType != null)
            {
                _characterField = _selectorType.GetField("_character",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                _getPosition = CharacterPositionGetter(_characterType);
                Type iCharacterType = ReflectionUtil.FindType("Gameplay.Units.Virtual.ICharacter");
                if (iCharacterType != null) _canAttack = _selectorType.GetMethod("CanAttack",
                    BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { iCharacterType }, null);
                MethodInfo select = _selectorType.GetMethod("SelectTarget",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_characterField != null && _getPosition != null && _isThreat != null
                    && _canAttack != null && select != null)
                {
                    Harmony.Patch(select, null, new HarmonyMethod(typeof(NpcAiPatches)
                        .GetMethod("SelectTargetPostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
            }

            // Rule 2: horde focuses the wounded. GetTargetAppetite is public; postfix can
            // multiply __result using the target's Health via the ITargetable object argument.
            if (s.FinishWounded && _targetSelectorType != null)
            {
                MethodInfo appetite = _targetSelectorType.GetMethod("GetTargetAppetite",
                    BindingFlags.Public | BindingFlags.Instance);
                if (appetite != null)
                {
                    Harmony.Patch(appetite, null, new HarmonyMethod(typeof(NpcAiPatches)
                        .GetMethod("AppetitePostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
            }

            // Rule 3: graded worker flee. IsVisibleByEnemiesThatCanAttack is public; postfix
            // downgrades "visible" to "close" using the worker's CollisionDetector radius.
            if (s.ThreatGradedFlee && _characterType != null)
            {
                MethodInfo visible = _characterType.GetMethod("IsVisibleByEnemiesThatCanAttack",
                    BindingFlags.Public | BindingFlags.Instance);
                if (visible != null)
                {
                    Harmony.Patch(visible, null, new HarmonyMethod(typeof(NpcAiPatches)
                        .GetMethod("VisiblePostfix", BindingFlags.Public | BindingFlags.Static)));
                    applied++;
                }
            }

            HookCount = applied;
            _applied = applied > 0;
            ModPackLog.Info("npc ai layer armed | hooks=" + applied
                            + " returnFire=" + s.ReturnFire
                            + " finishWounded=" + s.FinishWounded
                            + " gradedFlee=" + s.ThreatGradedFlee);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("npc ai unpatch failed: " + e.Message); }
            _applied = false;
            HookCount = 0;
            _s = null;
            _selectorType = null;
            _targetSelectorType = null;
            _characterType = null;
            _characterField = null;
            _getPosition = null;
            _isThreat = null;
            _canAttack = null;
        }

        // ---- hooks ------------------------------------------------------------

        /// <summary>
        /// Rule 1: if the vanilla pick is a target other than the one attacking us, and an
        /// attacker exists within the tolerance band, swap to the attacker. Any reflection
        /// miss leaves __result untouched.
        /// </summary>
        public static void SelectTargetPostfix(object __instance, ref object __result)
        {
            if (_s == null || !NetPatches.WorldAuthority || !_s.ReturnFire || __result == null) return;
            try
            {
                object self = _characterField == null ? null : _characterField.GetValue(__instance);
                if (!GameBridge.Alive(self) || !object.Equals(GameBridge.Member(self, "IsSoldier"), true)
                    || !GameplayPersistence.LiveCharacter(self, GameBridge.HealthOf(self))) return;
                object attacker = GameBridge.Member(self, "LastAttackedBy");
                if (attacker == null || ReferenceEquals(attacker, __result)) return;
                if (!GameplayPersistence.LiveCharacter(attacker, GameBridge.HealthOf(attacker))) return;
                object group = GameBridge.Member(attacker, "IGroup");
                if (!GameBridge.Alive(group) || _isThreat == null || _canAttack == null
                    || !object.Equals(_isThreat.Invoke(self, new[] { group }), true)
                    || !object.Equals(_canAttack.Invoke(__instance, new[] { attacker }), true)) return;

                object position = _getPosition == null ? null : _getPosition.Invoke(self, null);
                if (!(position is Vector3)) return;
                Vector3 selfPos = (Vector3)position;
                float currentDist = DistanceTo(selfPos, __result);
                float attackerDist = DistanceTo(selfPos, attacker);
                if (currentDist < 0f || attackerDist < 0f) return;

                bool prefer = NpcAiMath.PreferThreat(true, attackerDist, currentDist,
                    _s.ReturnFireDistanceTolerance);
                if (prefer) __result = attacker;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("npc ai return-fire hook failed: " + e.Message);
            }
        }

        /// <summary>
        /// Rule 2: multiply the vanilla appetite by the wounded-target factor. The target is
        /// the first argument of GetTargetAppetite(ITargetable, bool).
        /// </summary>
        public static void AppetitePostfix(object __instance, object[] __args, ref float __result)
        {
            if (_s == null || !NetPatches.WorldAuthority || !_s.FinishWounded) return;
            if (__args == null || __args.Length < 1 || __args[0] == null) return;
            // float.MinValue is the "not targetable" sentinel - never revive it.
            if (__result <= float.MinValue + 1f) return;
            try
            {
                object health = HealthOfTarget(__args[0]);
                if (health == null) return;
                float hp = ReadFloat(health, "Hp");
                float maxHp = ReadFloat(health, "MaxHp");
                float weighted = NpcAiMath.WoundedAppetite(__result, hp, maxHp,
                    _s.WoundedAppetiteBonus, _s.WoundedFullHealthThreshold);
                if (weighted > __result) __result = weighted;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("npc ai finish-wounded hook failed: " + e.Message);
            }
        }

        /// <summary>
        /// Rule 3: the vanilla answer is true for any visible threat. Downgrade it to false
        /// when the nearest visible threat is beyond close range, so workers keep working.
        /// </summary>
        public static void VisiblePostfix(object __instance, ref bool __result)
        {
            if (_s == null || !NetPatches.WorldAuthority || !_s.ThreatGradedFlee || !__result) return;
            try
            {
                float radius = CollisionRadiusOf(__instance);
                float nearest = NearestThreatDistance(__instance);
                bool flee = NpcAiMath.ShouldFlee(true, nearest, radius,
                    _s.CloseThreatRadiusFactor);
                if (!flee) __result = false;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("npc ai graded-flee hook failed: " + e.Message);
            }
        }

        // ---- helpers ----------------------------------------------------------

        private static MethodInfo CharacterPositionGetter(Type characterType)
        {
            return characterType == null ? null : characterType.GetProperty("Position",
                BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod();
        }

        /// <summary>Distance from a position to any ITargetable-like object that exposes Position.</summary>
        private static float DistanceTo(Vector3 from, object target)
        {
            if (target == null) return -1f;
            object pos = GameBridge.Member(target, "Position");
            if (!(pos is Vector3)) return -1f;
            return Vector3.Distance(from, (Vector3)pos);
        }

        /// <summary>Read Health from a target: Structure and Character both expose a public Health property.</summary>
        private static object HealthOfTarget(object target)
        {
            if (target == null) return null;
            Type t = target.GetType();
            PropertyInfo prop = t.GetProperty("Health", BindingFlags.Public | BindingFlags.Instance);
            if (prop != null) return prop.GetValue(target, null);
            FieldInfo field = t.GetField("Health", BindingFlags.Public | BindingFlags.Instance);
            return field == null ? null : field.GetValue(target);
        }

        private static float ReadFloat(object owner, string member)
        {
            if (owner == null) return 0f;
            Type t = owner.GetType();
            PropertyInfo p = t.GetProperty(member, BindingFlags.Public | BindingFlags.Instance);
            if (p != null)
            {
                try { return Convert.ToSingle(p.GetValue(owner, null)); }
                catch (Exception) { return 0f; }
            }
            FieldInfo f = t.GetField(member, BindingFlags.Public | BindingFlags.Instance);
            if (f != null)
            {
                try { return Convert.ToSingle(f.GetValue(owner)); }
                catch (Exception) { return 0f; }
            }
            return 0f;
        }

        /// <summary>Character.CollisionDetector.Radius, read by instance type to survive subclasses.</summary>
        private static float CollisionRadiusOf(object character)
        {
            if (character == null) return 0f;
            object detector = GameBridge.Member(character, "CollisionDetector");
            if (detector == null) return 0f;
            Type t = detector.GetType();
            PropertyInfo p = t.GetProperty("Radius", BindingFlags.Public | BindingFlags.Instance);
            if (p == null) return 0f;
            try { return Convert.ToSingle(p.GetValue(detector, null)); }
            catch (Exception) { return 0f; }
        }

        /// <summary>Nearest visible group distance; -1 when unknown (fail-safe keeps vanilla flee).</summary>
        private static float NearestThreatDistance(object character)
        {
            if (character == null || _isThreat == null) return -1f;
            object self = GameBridge.Member(character, "Position");
            if (!(self is Vector3 selfPos)) return -1f;
            object groups = GameBridge.Member(character, "VisibleByGroups");
            System.Collections.IEnumerable list = groups as System.Collections.IEnumerable;
            if (list == null) return -1f;
            float best = -1f;
            try
            {
                foreach (object g in list)
                {
                    if (!GameBridge.Alive(g)) continue;
                    MethodInfo isEmpty = GameBridge.Method(g.GetType(), "IsEmpty");
                    if (isEmpty == null) return -1f;
                    if (object.Equals(isEmpty.Invoke(g, null), true)
                        || !object.Equals(_isThreat.Invoke(character, new[] { g }), true)) continue;
                    object pos = GameBridge.Member(g, "Position");
                    if (!(pos is Vector3)) return -1f;
                    float d = Vector3.Distance(selfPos, (Vector3)pos);
                    if (best < 0f || d < best) best = d;
                }
            }
            catch (Exception) { return -1f; }
            return best;
        }
    }
}
