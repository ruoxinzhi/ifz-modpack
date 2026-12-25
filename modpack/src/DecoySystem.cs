using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Gameplay.Core;
using Gameplay.Units.Enemy;
using Gameplay.Units.Interfaces;
using UnityEngine;

namespace IFZ.ModPack
{
    internal sealed class DecoyGroundTarget : MonoBehaviour, ITargetable
    {
        private readonly OpponentsContainer _opponents = new OpponentsContainer();
        public OpponentsContainer OpponentsContainer { get { return _opponents; } }
        public Vector3 Position { get { return transform.position; } }
        public int OpponentNumber { get { return _opponents.TargetedBy.Count; } }
        public TargetType TargetType { get { return TargetType.Human; } }
        public CharacterDefenceType DefenceType { get { return CharacterDefenceType.Human; } }
        public bool IsWorker { get { return false; } }
        public bool CanBeTargeted(IGroup group) { return true; }
    }

    /// <summary>
    /// Decoy layer: redirect a swarm instead of only out-building it.
    ///
    /// Vanilla hardcodes every swarm member's destination: Swarm.Add(Group) and
    /// Swarm.StartAttackingHq() both call group.TargetHandler.SetTarget(HqController.MainHeadquarter).
    /// There is no way to make a horde walk somewhere else - defence is purely static.
    ///
    /// A map-placed target draws nearby swarms away from the HQ. The selected squad pays its
    /// ammunition upkeep; ending the bait releases every native target assignment.
    ///
    /// Hooks (all verified in the decompiled corpus):
    ///   - Gameplay.Units.Swarms.Swarm.Add(Gameplay.Units.Group)  -> postfix re-targets the new member
    ///   - Gameplay.Units.Swarms.Swarm.StartAttackingHq()        -> prefix redirects the whole swarm
    ///   (StopAttackingHq is left alone: it only clears HQ targets, which we never set.)
    /// </summary>
    [Serializable]
    public class DecoySection
    {
        public bool Enabled = true;
        /// <summary>Meters around the decoy squad in which swarms get re-targeted.</summary>
        public float RadiusMeters = 260f;
        /// <summary>Hours the decoy keeps working before it expires.</summary>
        public float DurationHours = 6f;
        /// <summary>Ammunition burned per hour while the squad keeps making noise.</summary>
        public float AmmoPerHour = 8f;
        /// <summary>Hours after a decoy ends before another can start.</summary>
        public float CooldownHours = 2f;
    }

    public static class DecoyMath
    {
        public static bool WithinRadius(Vector3 a, Vector3 b, float radius)
        {
            if (radius <= 0f) return false;
            return Vector3.Distance(a, b) <= radius;
        }

        public static bool SettlementDue(float now, float hourCursor, float hourSeconds)
        {
            if (hourSeconds <= 0f) return false;
            return now >= hourCursor;
        }
    }

    /// <summary>State machine. Pure where possible so the offline harness can drive it.</summary>
    public static class DecoyControl
    {
        private static object _squad;
        private static object _groundTarget;
        private static Vector3 _position;
        private static string _owner;
        private static float _hoursLeft;
        private static float _paidHoursLeft;
        private static float _hourSeconds;
        private static float _ammoPerHour;
        private static float _lastSample;
        private static bool _hasSample;
        private static float _cooldownRemaining;
        private static int _redirects;
        private static string _stopReason = "";

        public static object Squad { get { return _squad; } }
        internal static object GroundTarget { get { return _groundTarget; } }
        public static Vector3 Position { get { return _position; } }
        internal static string Owner
        { get { return _owner ?? NetCoop.OwnerOfGroup(_squad) ?? GameplayColonies.HostOwner; } }
        public static bool Active { get { return _squad != null; } }
        public static float HoursLeft { get { return _hoursLeft; } }
        public static int Redirects { get { return _redirects; } }
        public static string StopReason { get { return _stopReason; } }
        internal static float CooldownHoursRemaining { get { return _cooldownRemaining / Math.Max(0.01f, GameBridge.HourSeconds); } }

        // A rewind changes the clock origin, never the time still owed. Sample even
        // while inactive so the cooldown cannot stay anchored to an older save.
        // A non-positive sample means "the gameplay clock is not readable yet" - anchoring
        // to it would turn the first real reading into hours of imaginary elapsed time.
        private static float SampleClock(float now)
        {
            if (now <= 0f) return 0f;
            float elapsed = _hasSample && now > _lastSample ? now - _lastSample : 0f;
            _lastSample = now;
            _hasSample = true;
            _cooldownRemaining = Mathf.Max(0f, _cooldownRemaining - elapsed);
            return elapsed;
        }

        /// <summary>
        /// Prepay at most one hour, then prepay each remaining segment at its boundary.
        /// A final fractional hour is charged proportionally; expiry never charges again.
        /// The optional payer lets the offline harness drive the same state machine.
        /// </summary>
        public static string TryStart(object squad, DecoySection s, float now, float ammoStock,
            Func<float, bool> consumeAmmo = null)
        {
            object position = GameBridge.Member(squad, "Position");
            return TryStartAt(squad, position is Vector3 ? (Vector3)position : Vector3.zero,
                NetCoop.OwnerOfGroup(squad) ?? GameplayColonies.LocalOwner,
                s, now, ammoStock, consumeAmmo);
        }

        internal static string TryStartAt(object squad, Vector3 position, string owner, DecoySection s,
            float now, float ammoStock, Func<float, bool> consumeAmmo = null)
        {
            if (s == null || !s.Enabled) return "诱饵未启用";
            if (squad == null) return "未选择小队";
            if (Active) return "已有一个诱饵在运作";
            if (!Finite(position.x) || !Finite(position.y) || !Finite(position.z)) return "诱饵位置无效";
            SampleClock(now);
            if (_cooldownRemaining > 0f) return "诱饵冷却中";
            if (s.DurationHours <= 0f || float.IsNaN(s.DurationHours)
                || float.IsInfinity(s.DurationHours)) return "诱饵时长无效";
            if (float.IsNaN(s.AmmoPerHour) || float.IsInfinity(s.AmmoPerHour)) return "弹药消耗无效";

            float firstHours = Mathf.Min(1f, s.DurationHours);
            if (s.AmmoPerHour > 0f
                && (float.IsNaN(ammoStock) || ammoStock < s.AmmoPerHour * firstHours)) return "弹药不足";
            float affordable = s.AmmoPerHour > 0f ? ammoStock / s.AmmoPerHour : s.DurationHours;
            float hours = Mathf.Min(s.DurationHours, affordable);
            if (hours <= 0f || float.IsNaN(hours)) return "弹药不足";
            if (s.AmmoPerHour > 0f && consumeAmmo != null
                && !consumeAmmo(s.AmmoPerHour * firstHours)) return "弹药不足";

            _squad = squad;
            _position = position;
            _owner = owner;
            _hoursLeft = hours;
            _paidHoursLeft = firstHours;
            _hourSeconds = GameBridge.HourSeconds;
            if (_hourSeconds <= 0f) _hourSeconds = 60f;
            _ammoPerHour = Mathf.Max(0f, s.AmmoPerHour);
            _redirects = 0;
            _stopReason = "";
            return null;
        }

        internal static void AttachGroundTarget(object target)
        { _groundTarget = target; }

        /// <summary>Advance paid segments, check squad death and charge only future time.</summary>
        public static string Tick(DecoySection s, float now, bool squadAlive,
            Func<float, bool> consumeAmmo)
        {
            return Tick(s, now, squadAlive, true, consumeAmmo);
        }

        internal static string Tick(DecoySection s, float now, Func<float, bool> consumeAmmo)
        {
            return Tick(s, now, true, false, consumeAmmo);
        }

        private static string Tick(DecoySection s, float now, bool squadAlive, bool trackSquad,
            Func<float, bool> consumeAmmo)
        {
            float elapsed = SampleClock(now);
            if (s == null || !Active) return null;
            if (trackSquad && !squadAlive) { Stop("小队已溃散", now, s); return _stopReason; }

            while (Active && elapsed > 0f)
            {
                float segmentSeconds = Mathf.Min(_paidHoursLeft, _hoursLeft) * _hourSeconds;
                float advanced = Mathf.Min(elapsed, segmentSeconds);
                float hours = advanced / _hourSeconds;
                elapsed -= advanced;
                _hoursLeft = Mathf.Max(0f, _hoursLeft - hours);
                _paidHoursLeft = Mathf.Max(0f, _paidHoursLeft - hours);
                if (_hoursLeft <= 0.000001f)
                {
                    Stop("诱饵到期", now, s);
                    return _stopReason;
                }
                if (_paidHoursLeft <= 0.000001f)
                {
                    float nextHours = Mathf.Min(1f, _hoursLeft);
                    if (_ammoPerHour > 0f && consumeAmmo != null
                        && !consumeAmmo(_ammoPerHour * nextHours))
                    {
                        Stop("弹药耗尽", now, s);
                        return _stopReason;
                    }
                    _paidHoursLeft = nextHours;
                }
            }
            return null;
        }

        public static void Stop(string reason, float now, DecoySection s)
        {
            if (!Active) return;
            DecoyPatches.ReleaseTargets();
            SampleClock(now);
            _stopReason = reason;
            _cooldownRemaining = Mathf.Max(0f, s != null ? s.CooldownHours : 0f) * GameBridge.HourSeconds;
            _squad = null;
            _groundTarget = null;
            _owner = null;
            _position = Vector3.zero;
            _hoursLeft = _paidHoursLeft = 0f;
        }

        /// <summary>The decoy target if the given position is inside the radius, else null.</summary>
        public static object TargetFor(Vector3 from, Vector3 squadPos, DecoySection s)
        {
            if (s == null || !Active || _squad == null) return null;
            if (!DecoyMath.WithinRadius(from, squadPos, s.RadiusMeters)) return null;
            return _groundTarget ?? _squad;
        }

        public static void OnRedirected()
        {
            if (Active) _redirects++;
        }

        internal static DecoyProgress Capture(float now)
        {
            SampleClock(now);
            float hourSeconds = _hourSeconds > 0f ? _hourSeconds : GameBridge.HourSeconds;
            if (hourSeconds <= 0f) hourSeconds = 60f;
            var progress = new DecoyProgress
            {
                Active = Active,
                CooldownHours = _cooldownRemaining / hourSeconds,
                HourSeconds = hourSeconds
            };
            if (!Active) return progress;

            progress.Owner = _owner;
            progress.X = _position.x;
            progress.Y = _position.y;
            progress.Z = _position.z;
            progress.HoursLeft = _hoursLeft;
            progress.PaidHoursLeft = _paidHoursLeft;
            progress.AmmoPerHour = _ammoPerHour;
            progress.Redirects = _redirects;
            progress.SquadId = GameBridge.Member(_squad, "Id") as string;
            progress.MemberIds = SquadMemberIds(_squad);
            return progress;
        }

        internal static object ResolveSavedSquad(DecoyProgress saved,
            Dictionary<string, object> people)
        {
            return saved == null ? null
                : GameplayPersistence.ResolveSavedSquad(saved.SquadId, saved.MemberIds, people);
        }

        internal static void Restore(DecoyProgress saved, object squad, float now)
        {
            float hourSeconds = saved.HourSeconds > 0f ? saved.HourSeconds : GameBridge.HourSeconds;
            if (hourSeconds <= 0f) hourSeconds = 60f;
            _hourSeconds = hourSeconds;
            _cooldownRemaining = saved.CooldownHours * hourSeconds;
            _lastSample = now > 0f ? now : 0f;
            _hasSample = now > 0f;
            if (!saved.Active) return;

            _squad = squad;
            _owner = saved.Owner;
            _position = new Vector3(saved.X, saved.Y, saved.Z);
            _hoursLeft = saved.HoursLeft;
            _paidHoursLeft = saved.PaidHoursLeft;
            _ammoPerHour = saved.AmmoPerHour;
            _redirects = saved.Redirects;
            _stopReason = "";
        }

        private static string[] SquadMemberIds(object squad)
        {
            var ids = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable members = GameBridge.Member(squad, "Characters") as IEnumerable;
            if (members != null)
            {
                foreach (object person in members)
                {
                    string id = GameplayPersistence.CharacterId(person);
                    if (id != null && seen.Add(id)) ids.Add(id);
                }
            }
            return ids.ToArray();
        }

        public static string StatusLine()
        {
            if (!Active) return "";
            return "诱饵还撑 " + _hoursLeft.ToString("0.0") + " 小时，已经引走 " + _redirects + " 波";
        }

        public static void Reset()
        {
            DecoyPatches.ReleaseTargets();
            _squad = null;
            _groundTarget = null;
            _owner = null;
            _position = Vector3.zero;
            _hoursLeft = _paidHoursLeft = 0f;
            _hourSeconds = _ammoPerHour = 0f;
            _lastSample = 0f;
            _hasSample = false;
            _cooldownRemaining = 0f;
            _redirects = 0;
            _stopReason = "";
        }

        private static bool Finite(float value)
        { return !float.IsNaN(value) && !float.IsInfinity(value); }
    }

    public static class DecoyPatches
    {
        private const string HarmonyId = "ifz.modpack.decoy";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static bool _applied;
        private static DecoySection _s;

        private static FieldInfo _groupsField;
        private static MethodInfo _setTarget;
        private static MethodInfo _isEmpty;
        private static PropertyInfo _groupPosition;
        private static PropertyInfo _targetHandlerProp;
        private static PropertyInfo _handlerTargetProp;
        private static FieldInfo _absoluteTargetField;
        private static object _groundTarget;
        internal static Func<Vector3, object> GroundTargetFactory;
        internal static Action<object> GroundTargetDestroyer;
        internal static Action<object, Vector3> GroundTargetMover;
        private static readonly Dictionary<object, object> AssignedTargets = new Dictionary<object, object>();
        private static readonly Dictionary<object, float> GroundMoveAt = new Dictionary<object, float>();

        public static bool Applied { get { return _applied; } }
        internal static DecoySection Settings { get { return _s; } }

        internal static bool CanUse(DecoySection section)
        {
            return _applied && _s != null && _s.Enabled
                && ReferenceEquals(section, _s) && NetPatches.WorldAuthority;
        }

        public static void ResetSession()
        {
            DecoyControl.Reset();
            ModPackHud.SetDecoyLine("");
        }

        internal static bool Restore(DecoyProgress saved,
            Dictionary<string, object> people, float now, DecoySection settings)
        {
            ResetSession();
            if (saved == null) return true;
            object squad = null;
            object target = null;
            if (saved.Active)
            {
                if (!CanUse(settings)) return false;
                squad = DecoyControl.ResolveSavedSquad(saved, people);
                if (squad == null)
                {
                    ModPackLog.Warn("saved decoy squad could not be restored");
                    return false;
                }
                target = CreateGroundTarget(new Vector3(saved.X, saved.Y, saved.Z));
                if (target == null)
                {
                    ModPackLog.Warn("saved decoy target could not be restored");
                    return false;
                }
            }
            DecoyControl.Restore(saved, squad, now);
            if (saved.Active)
            {
                _groundTarget = target;
                DecoyControl.AttachGroundTarget(target);
            }
            return true;
        }

        public static int Apply(ModPackConfig cfg)
        {
            RemoveAll();
            if (cfg == null || !cfg.Enabled) return 0;
            DecoySection section = cfg.Decoy;
            if (section == null || !section.Enabled)
            {
                ModPackLog.VerboseInfo("decoy layer disabled by config");
                return 0;
            }

            _s = section;
            Type swarm = ReflectionUtil.FindType("Gameplay.Units.Swarms.Swarm");
            Type group = ReflectionUtil.FindType("Gameplay.Units.Group");
            Type handler = ReflectionUtil.FindType("Gameplay.Units.Enemy.TargetHandler");
            if (swarm == null || group == null || handler == null)
            {
                ModPackLog.Warn("decoy layer skipped: Swarm/Group/TargetHandler not found");
                return 0;
            }

            _groupsField = swarm.GetField("_groups", BindingFlags.NonPublic | BindingFlags.Instance);
            _setTarget = handler.GetMethod("SetTarget", BindingFlags.Public | BindingFlags.Instance);
            _isEmpty = group.GetMethod("IsEmpty", BindingFlags.Public | BindingFlags.Instance);
            _groupPosition = group.GetProperty("Position", BindingFlags.Public | BindingFlags.Instance);
            _targetHandlerProp = group.GetProperty("TargetHandler", BindingFlags.Public | BindingFlags.Instance);
            _handlerTargetProp = handler.GetProperty("Target", BindingFlags.Public | BindingFlags.Instance);
            _absoluteTargetField = handler.GetField("_absoluteTarget", BindingFlags.NonPublic | BindingFlags.Instance);
            if (_setTarget == null || _targetHandlerProp == null || _handlerTargetProp == null || _absoluteTargetField == null)
            {
                ModPackLog.Warn("decoy layer skipped: target assignment cannot be safely restored");
                return 0;
            }
            int applied = 0;

            // 1. a horde member joins: vanilla aims it at the HQ, we may re-aim at the decoy.
            MethodInfo add = swarm.GetMethod("Add", BindingFlags.Public | BindingFlags.Instance,
                null, new Type[] { group }, null);
            if (add != null)
            {
                Harmony.Patch(add, null, new HarmonyMethod(typeof(DecoyPatches)
                    .GetMethod("AddPostfix", BindingFlags.Public | BindingFlags.Static)));
                applied++;
            }

            // 2. the periodic re-target to the HQ: redirect the whole swarm to the decoy instead.
            MethodInfo start = swarm.GetMethod("StartAttackingHq",
                BindingFlags.Public | BindingFlags.Instance);
            if (start != null)
            {
                Harmony.Patch(start, new HarmonyMethod(typeof(DecoyPatches)
                    .GetMethod("StartPrefix", BindingFlags.Public | BindingFlags.Static)), null);
                applied++;
            }

            Type attackTarget = ReflectionUtil.FindType("Gameplay.Units.AI.Tasks.AttackBehavior.AttackTarget");
            MethodInfo attackUpdate = attackTarget == null ? null : attackTarget.GetMethod("OnUpdate",
                BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (attackUpdate != null)
            {
                MethodInfo prefix = typeof(DecoyPatches).GetMethod("GroundTargetAttackPrefix",
                    BindingFlags.Public | BindingFlags.Static).MakeGenericMethod(attackUpdate.ReturnType);
                Harmony.Patch(attackUpdate, new HarmonyMethod(prefix), null, null, null);
                applied++;
            }

            _applied = applied > 0;
            ModPackLog.Info("decoy layer armed | hooks=" + applied
                            + " radius=" + section.RadiusMeters + "m"
                            + " hours=" + section.DurationHours
                            + " ammo/h=" + section.AmmoPerHour);
            return applied;
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("decoy unpatch failed: " + e.Message); }
            ResetSession();
            _applied = false;
            _s = null;
            _groupsField = null;
            _setTarget = null;
            _groupPosition = null;
            _targetHandlerProp = null;
            _handlerTargetProp = null;
            _absoluteTargetField = null;
            _groundTarget = null;
            GroundTargetFactory = null;
            GroundTargetDestroyer = null;
            GroundTargetMover = null;
        }

        /// <summary>Per-frame: input, hourly burn, expiry, HUD line.</summary>
        public static void Tick()
        {
            if (_s == null || !_s.Enabled) return;
            try
            {
                DecoyControl.Tick(_s, GameBridge.Now, SquadAlive(),
                    delegate (float amount) { return GameplayColonies.Consume(DecoyControl.Owner, "res_ammo", amount); });

                ModPackHud.SetDecoyLine(DecoyControl.StatusLine());
            }
            catch (Exception e)
            {
                ModPackLog.Warn("decoy tick failed: " + e.Message);
            }
        }

        // ---- hooks ----------------------------------------------------------------

        public static void AddPostfix(object group)
        {
            if (_s == null || !NetPatches.WorldAuthority || group == null || !DecoyControl.Active) return;
            if (DecoyControl.Squad == group) return;   // never point the horde at its own bait
            try
            {
                object target = DecoyControl.TargetFor(PositionOfGroup(group), DecoyControl.Position, _s);
                if (target == null) return;
                if (SetTarget(group, target)) DecoyControl.OnRedirected();
            }
            catch (Exception e)
            {
                ModPackLog.Warn("decoy add hook failed: " + e.Message);
            }
        }

        /// <summary>Return false to skip the vanilla HQ re-target while the decoy holds this swarm.</summary>
        public static bool StartPrefix(object __instance)
        {
            if (_s == null || !NetPatches.WorldAuthority
                || __instance == null || !DecoyControl.Active) return true;
            try
            {
                Vector3 swarmPos = PositionOfSwarm(__instance);
                object target = DecoyControl.TargetFor(swarmPos, DecoyControl.Position, _s);
                if (target == null) return true;   // outside the radius: vanilla behaviour

                IEnumerable groups = _groupsField == null
                    ? null
                    : _groupsField.GetValue(__instance) as IEnumerable;
                if (groups == null) return true;

                int redirected = 0;
                foreach (object g in groups)
                {
                    if (SetTarget(g, target)) redirected++;
                }
                if (redirected > 0) DecoyControl.OnRedirected();
                return false;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("decoy start hook failed: " + e.Message);
                return true;   // never block the game's own re-target on a failure
            }
        }

        internal static string TryStartAt(object squad, string owner, Vector3 position,
            DecoySection settings, float now, float ammo,
            Func<float, bool> consumeAmmo)
        {
            if (!CanUse(settings)) return "诱饵当前不可用。";
            if (!GameplayPlacementMap.Contains(position)) return "诱饵位置超出地图范围。";
            if (DecoyControl.Active) return "已有一个诱饵在运作。";
            object target = CreateGroundTarget(position);
            if (target == null) return "无法在地图上创建诱饵目标。";
            string refusal = DecoyControl.TryStartAt(squad, position, owner, settings, now, ammo, consumeAmmo);
            if (refusal != null)
            {
                DestroyGroundTarget(target);
                return refusal;
            }
            _groundTarget = target;
            DecoyControl.AttachGroundTarget(target);
            return null;
        }

        private static object CreateGroundTarget(Vector3 position)
        {
            if (GroundTargetFactory != null) return GroundTargetFactory(position);
            GameObject go = null;
            try
            {
                go = new GameObject("IFZ.ModPack.Decoy");
                MethodInfo addComponent = go.GetType().GetMethod("AddComponent", new[] { typeof(Type) });
                if (addComponent == null) return null;
                object target = addComponent.Invoke(go, new object[] { typeof(DecoyGroundTarget) });
                if (target == null) throw new InvalidOperationException("decoy target component is unavailable");
                object transform = GameBridge.Member(go, "transform");
                PropertyInfo worldPosition = transform == null ? null : transform.GetType().GetProperty("position");
                if (worldPosition == null) throw new MissingMemberException("GameObject.transform.position");
                worldPosition.SetValue(transform, position, null);
                return target;
            }
            catch (Exception e)
            {
                if (go != null) UnityEngine.Object.Destroy(go);
                ModPackLog.Warn("decoy ground target create: " + ModPackLog.Detail(e));
                return null;
            }
        }

        private static void DestroyGroundTarget(object target)
        {
            if (target == null) return;
            try
            {
                if (GroundTargetDestroyer != null) { GroundTargetDestroyer(target); return; }
                object go = GameBridge.Member(target, "gameObject");
                if (go is UnityEngine.Object) UnityEngine.Object.Destroy((UnityEngine.Object)go);
            }
            catch (Exception e) { ModPackLog.VerboseInfo("decoy target cleanup: " + ModPackLog.Detail(e)); }
        }

        public static bool GroundTargetAttackPrefix<T>(object __instance, ref T __result)
        {
            object result;
            if (!RedirectGroundAttack(__instance, out result)) return true;
            if (!(result is T)) return true;
            __result = (T)result;
            return false;
        }

        internal static bool RedirectGroundAttack(object action, out object result)
        {
            result = null;
            if (!NetPatches.WorldAuthority || _groundTarget == null || !DecoyControl.Active) return false;
            object groupBehaviour = GameBridge.Member(action, "GroupBehaviour");
            object group = GameBridge.Member(groupBehaviour, "Value");
            object handler = GameBridge.Member(group, "TargetHandler");
            if (!ReferenceEquals(GameBridge.Member(handler, "Target"), _groundTarget)) return false;
            try
            {
                float lastMove;
                if (!GroundMoveAt.TryGetValue(handler, out lastMove)
                    || Time.unscaledTime - lastMove >= 1f)
                {
                    if (!MoveGroupToGroundTarget(group)) return false;
                    GroundMoveAt[handler] = Time.unscaledTime;
                }
                Type status = ReflectionUtil.FindType("BehaviorDesigner.Runtime.Tasks.TaskStatus");
                if (status == null || !status.IsEnum) return false;
                result = Enum.Parse(status, "Running");
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("decoy ground target movement: " + ModPackLog.Detail(e));
                return false;
            }
        }

        // ---- helpers ----------------------------------------------------------

        private static bool SetTarget(object group, object target)
        {
            if (_setTarget == null || _targetHandlerProp == null || group == null) return false;
            object handler = _targetHandlerProp.GetValue(group, null);
            if (handler == null) return false;
            bool changed = !ReferenceEquals(_handlerTargetProp.GetValue(handler, null), target);
            float lastMove;
            bool moveGround = ReferenceEquals(target, _groundTarget)
                && (changed || !GroundMoveAt.TryGetValue(handler, out lastMove)
                    || Time.unscaledTime - lastMove >= 1f);
            if (moveGround)
            {
                if (!MoveGroupToGroundTarget(group)) return false;
                GroundMoveAt[handler] = Time.unscaledTime;
            }
            if (!changed) return true;
            _setTarget.Invoke(handler, new object[] { target, false, true });
            AssignedTargets[handler] = target;
            return true;
        }

        private static bool MoveGroupToGroundTarget(object group)
        {
            try
            {
                if (GroundTargetMover != null)
                {
                    GroundTargetMover(group, DecoyControl.Position);
                    return true;
                }
                MethodInfo move = group.GetType().GetMethod("MoveTo",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Vector3) }, null);
                if (move == null) return false;
                move.Invoke(group, new object[] { DecoyControl.Position });
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.VerboseInfo("decoy ground order: " + ModPackLog.Detail(e));
                return false;
            }
        }

        internal static void ReleaseTargets()
        {
            var assignments = new List<KeyValuePair<object, object>>(AssignedTargets);
            AssignedTargets.Clear();
            GroundMoveAt.Clear();
            foreach (KeyValuePair<object, object> assignment in assignments)
            {
                try
                {
                    object handler = assignment.Key;
                    if (_absoluteTargetField == null || !ReferenceEquals(_absoluteTargetField.GetValue(handler), assignment.Value))
                        continue;
                    if (_handlerTargetProp != null && ReferenceEquals(_handlerTargetProp.GetValue(handler, null), assignment.Value))
                        _setTarget.Invoke(handler, new object[] { null, false, true });
                    else
                        // A native temporary opponent may mask the permanent decoy.
                        // Remove only our fallback so ending that fight cannot revive it.
                        _absoluteTargetField.SetValue(handler, null);
                }
                catch (Exception e) { ModPackLog.VerboseInfo("decoy target release: " + e.Message); }
            }
            object target = _groundTarget;
            _groundTarget = null;
            DestroyGroundTarget(target);
        }

        private static bool SquadAlive()
        {
            object squad = DecoyControl.Squad;
            if (squad == null) return false;
            // Membership and Unity native lifetime can change without changing this
            // managed reference. Cache metadata, never the mutable alive result.
            bool alive = true;
            if (_isEmpty != null)
            {
                try
                {
                    object empty = _isEmpty.Invoke(squad, null);
                    if (empty is bool && (bool)empty) alive = false;
                }
                catch (Exception) { /* fall through to the null check */ }
            }
            if (alive) alive = GameBridge.Alive(squad);
            return alive;
        }

        private static Vector3 PositionOfGroup(object group)
        {
            if (group == null || _groupPosition == null) return Vector3.zero;
            object pos = _groupPosition.GetValue(group, null);
            return pos is Vector3 ? (Vector3)pos : Vector3.zero;
        }

        private static Vector3 PositionOfSwarm(object swarm)
        {
            if (swarm == null) return Vector3.zero;
            object transform = GameBridge.Member(swarm, "transform");
            object pos = transform == null ? null : GameBridge.Member(transform, "position");
            return pos is Vector3 ? (Vector3)pos : Vector3.zero;
        }
    }
}
