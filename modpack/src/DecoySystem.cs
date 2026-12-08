using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Decoy layer: redirect a swarm instead of only out-building it.
    ///
    /// Vanilla hardcodes every swarm member's destination: Swarm.Add(Group) and
    /// Swarm.StartAttackingHq() both call group.TargetHandler.SetTarget(HqController.MainHeadquarter).
    /// There is no way to make a horde walk somewhere else - defence is purely static.
    ///
    /// This layer adds one player verb: pick a squad in the native Mod actions menu to make it a
    /// decoy. While it lasts, swarms inside the decoy radius chase the squad instead of the HQ.
    /// The cost is real (ammunition per hour, and the squad is genuinely attackable - if it
    /// dies the decoy dies with it), so this is a tactical trade, not a buff: pull the horde
    /// onto an NPC hideout, buy the walls one more night, or lose a squad trying.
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
        internal static string Owner { get { return NetCoop.OwnerOfGroup(_squad) ?? GameplayColonies.HostOwner; } }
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
            if (s == null || !s.Enabled) return "诱饵未启用";
            if (squad == null) return "未选择小队";
            if (Active) return "已有一个诱饵在运作";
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
            _hoursLeft = hours;
            _paidHoursLeft = firstHours;
            _hourSeconds = GameBridge.HourSeconds;
            if (_hourSeconds <= 0f) _hourSeconds = 60f;
            _ammoPerHour = Mathf.Max(0f, s.AmmoPerHour);
            _redirects = 0;
            _stopReason = "";
            return null;
        }

        /// <summary>Advance paid segments, check squad death and charge only future time.</summary>
        public static string Tick(DecoySection s, float now, bool squadAlive,
            Func<float, bool> consumeAmmo)
        {
            float elapsed = SampleClock(now);
            if (s == null || !Active) return null;
            if (!squadAlive) { Stop("小队已溃散", now, s); return _stopReason; }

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
            _hoursLeft = _paidHoursLeft = 0f;
        }

        /// <summary>The decoy target if the given position is inside the radius, else null.</summary>
        public static object TargetFor(Vector3 from, Vector3 squadPos, DecoySection s)
        {
            if (s == null || !Active || _squad == null) return null;
            if (!DecoyMath.WithinRadius(from, squadPos, s.RadiusMeters)) return null;
            return _squad;
        }

        public static void OnRedirected()
        {
            if (Active) _redirects++;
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
            _hoursLeft = _paidHoursLeft = 0f;
            _hourSeconds = _ammoPerHour = 0f;
            _lastSample = 0f;
            _hasSample = false;
            _cooldownRemaining = 0f;
            _redirects = 0;
            _stopReason = "";
        }
    }

    /// <summary>
    /// The decoy verb is a button on the HUD, not a hotkey: the player selects a squad,
    /// and the button appears next to the HUD with the same name as the feature.
    /// </summary>

    public static class DecoyInput
    {
        private static PropertyInfo _selectedSquads;

        public static void Init(Type squadsController)
        {
            _selectedSquads = squadsController == null
                ? null
                : squadsController.GetProperty("SelectedSquads",
                    BindingFlags.Public | BindingFlags.Instance);
        }

        private static DecoySection _section;
        private static Action _startAction, _stopAction;
        private static object _actionSquad;
        private static bool _actionStops;
        private static int _generation;

        public static void ResetSession()
        {
            _section = null;
            _startAction = _stopAction = null;
            _actionSquad = null;
            _actionStops = false;
            unchecked { _generation++; }
            ModPackHud.HideAction();
        }

        /// <summary>
        /// Keeps the clickable verb in sync with what the player can do right now:
        /// a squad is selected -> 布诱饵, a decoy is running -> 撤销诱饵, otherwise no button.
        /// </summary>
        public static void Poll(DecoySection s)
        {
            if (!DecoyPatches.CanUse(s)) { ResetSession(); return; }
            _section = s;
            try
            {
                bool stopping = DecoyControl.Active;
                object squad = stopping ? DecoyControl.Squad : FirstSelectedSquad();
                if (squad == null || NetPatches.SessionActive && NetCoop.OwnerOfGroup(squad) != GameplayColonies.LocalOwner)
                {
                    if (_actionSquad != null) unchecked { _generation++; }
                    _actionSquad = null; _startAction = _stopAction = null;
                    ModPackHud.HideAction();
                    return;
                }
                if (!ReferenceEquals(_actionSquad, squad) || _actionStops != stopping
                    || (stopping ? _stopAction : _startAction) == null)
                {
                    unchecked { _generation++; }
                    _actionSquad = squad; _actionStops = stopping;
                    int generation = _generation;
                    Action action = delegate
                    {
                        if (generation != _generation || !DecoyPatches.CanUse(s)) return;
                        if (stopping)
                        {
                            if (DecoyControl.Active && ReferenceEquals(DecoyControl.Squad, squad)) Execute(squad);
                            return;
                        }
                        if (DecoyControl.Active) return;
                        object selected = FirstSelectedSquad();
                        if (selected != null && !ReferenceEquals(selected, squad)) return;
                        Execute(selected);
                    };
                    _startAction = stopping ? null : action;
                    _stopAction = stopping ? action : null;
                }
                ModPackHud.SetAction(stopping ? "撤销诱饵" : "布诱饵", stopping ? _stopAction : _startAction);
            }
            catch (Exception)
            {
                ModPackHud.HideAction();
            }
        }

        /// <summary>Click handler: toggle the decoy on the selected squad.</summary>
        public static string Use()
        {
            return _section == null ? null : ToggleNow(_section);
        }

        public static string ToggleNow(DecoySection s)
        {
            if (!DecoyPatches.CanUse(s)) return "操作已失效，请重新打开 Mod 操作。";
            return Execute(DecoyControl.Active ? DecoyControl.Squad : FirstSelectedSquad());
        }

        private static string Execute(object squad)
        {
            string owner = NetPatches.SessionActive ? NetPatches.CurrentSeat : GameplayColonies.LocalOwner;
            string refusal = GameplayPresentation.ExecuteSquad(owner, squad, 0);
            return refusal ?? GameplayPresentation.LastActionResult;
        }

        private static object FirstSelectedSquad()
        {
            if (_selectedSquads == null) return null;
            object controller = GameBridge.Resolve("Gameplay.Units.SquadsController");
            if (controller == null) return null;
            object list = _selectedSquads.GetValue(controller, null);
            IEnumerable enumerable = list as IEnumerable;
            if (enumerable == null) return null;
            foreach (object squad in enumerable) return squad;
            return null;
        }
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
        private static readonly Dictionary<object, object> AssignedTargets = new Dictionary<object, object>();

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
            DecoyInput.ResetSession();
            ModPackHud.SetDecoyLine("");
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
            Type squads = ReflectionUtil.FindType("Gameplay.Units.SquadsController");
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
            DecoyInput.Init(squads);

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
            _isEmpty = null;
            _groupPosition = null;
            _targetHandlerProp = null;
            _handlerTargetProp = null;
            _absoluteTargetField = null;
        }

        /// <summary>Per-frame: input, hourly burn, expiry, HUD line.</summary>
        public static void Tick()
        {
            if (_s == null || !_s.Enabled) return;
            try
            {
                DecoyInput.Poll(_s);
                string toggle = null;
                if (toggle != null) ModPackLog.Info(toggle);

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
                Vector3 squadPos = PositionOfSquad();
                if (DecoyControl.TargetFor(PositionOfGroup(group), squadPos, _s) == null) return;
                if (SetTarget(group, DecoyControl.Squad)) DecoyControl.OnRedirected();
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
                Vector3 squadPos = PositionOfSquad();
                object target = DecoyControl.TargetFor(swarmPos, squadPos, _s);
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

        // ---- helpers ----------------------------------------------------------

        private static bool SetTarget(object group, object target)
        {
            if (_setTarget == null || _targetHandlerProp == null || group == null) return false;
            object handler = _targetHandlerProp.GetValue(group, null);
            if (handler == null) return false;
            object result = _setTarget.Invoke(handler, new object[] { target, false, true });
            AssignedTargets[handler] = target;
            return true;
        }

        internal static void ReleaseTargets()
        {
            if (AssignedTargets.Count == 0) return;
            var assignments = new List<KeyValuePair<object, object>>(AssignedTargets);
            AssignedTargets.Clear();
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

        private static Vector3 PositionOfSquad()
        {
            object squad = DecoyControl.Squad;
            if (squad == null || _groupPosition == null) return Vector3.zero;
            object pos = _groupPosition.GetValue(squad, null);
            return pos is Vector3 ? (Vector3)pos : Vector3.zero;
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
