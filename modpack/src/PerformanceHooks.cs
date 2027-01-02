using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Install equivalent native algorithms on supported game builds. Cadence changes
    /// below are only for players who explicitly opt into the old tuning profile.
    ///
    /// The game drives ~22 controllers from a single GameManager.Update() every frame, and
    /// every character does its own CustomUpdate. Many of those methods are pure presentation,
    /// polling, or queues guarded by an ABSOLUTE game-time difference. Running them every frame
    /// buys nothing, so this hook lets each instance run at least N frames apart - and FrameBudget can
    /// stretch N further when the machine is struggling.
    ///
    /// HARD RULE: a target must tolerate missing updates, without owning per-frame results
    /// or counters. Pure presentation is not enough if its timers accumulate frame deltas.
    /// A method that ACCUMULATES Time.deltaTime must never be
    /// listed here: skipping those frames slows down game time instead of saving CPU.
    /// EventsLimiter, ImmigrantsSpawner, LawsController, MoodController and TimeController
    /// were all rejected for exactly that reason.
    ///
    /// Targets are resolved by name and skipped individually if a game update renames them.
    /// </summary>
    public static class PerformanceHooks
    {
        private const string HarmonyId = "ifz.modpack.perf";
        private const string PathHarmonyId = "ifz.modpack.path";
        private static readonly Harmony Harmony = new Harmony(HarmonyId);
        private static readonly Harmony PathHarmony = new Harmony(PathHarmonyId);

        private sealed class ThrottleEntry
        {
            public int Interval;
            public int Priority;
            public string Label;
            public long Skipped;
            public ConditionalWeakTable<object, FrameCadence> Instances =
                new ConditionalWeakTable<object, FrameCadence>();
            public FrameCadence Static = new FrameCadence();
        }

        private sealed class FrameCadence
        {
            public bool Started;
            public int LastObservedFrame;
            public int LastRunFrame;
        }

        private sealed class RepathCadence
        {
            public float LastTime;
        }

        private static readonly Dictionary<MethodBase, ThrottleEntry> Intervals =
            new Dictionary<MethodBase, ThrottleEntry>();
        private static readonly ConditionalWeakTable<object, FrameCadence>.CreateValueCallback FrameCadenceFactory =
            NewFrameCadence;

        // Limit only PathFinder calls nested in Movement.Repath. The outer native method
        // must still reopen rejected work positions, even when its A* request is redundant.
        private static ConditionalWeakTable<object, RepathCadence> LastRepath =
            new ConditionalWeakTable<object, RepathCadence>();
        [ThreadStatic] private static int _movementRepathDepth;
        [ThreadStatic] private static int _forcedRepathDepth;
        private static float _minRepathInterval;
        private static long _skipped;
        private static long _ran;
        private static long _repathsSuppressed;

        private static readonly HashSet<MethodBase> FrameTargets = new HashSet<MethodBase>();
        private static readonly HashSet<MethodBase> PathTargets = new HashSet<MethodBase>();
#if !IFZ_OFFLINE_HARNESS
        private static readonly NativeRewrite[] Native = { MeshBatchOptimization.Hook,
            OutlinePassOptimization.Hook, DistanceCheckOptimization.Hook, TargetSortOptimization.Hook };
#endif

        public static int AppliedCount { get { return FrameTargets.Count; } }
        public static int OptimizationCount
        {
            get
            {
                int count = 0;
#if !IFZ_OFFLINE_HARNESS
                foreach (var hook in Native) if (hook.Target != null) count++;
#endif
                return count;
            }
        }
        public static int PathHookCount { get { return PathTargets.Count == 0 ? 0 : 1; } }
        public static long SkippedCalls { get { return _skipped; } }
        public static long RunCalls { get { return _ran; } }
        public static long RepathsSuppressed { get { return _repathsSuppressed; } }

        /// <summary>Fixed-interval predicate, kept for deterministic tests (no budget scaling).</summary>
        public static bool ShouldRun(int interval, int frame)
        {
            if (interval <= 1) return true;
            return frame % interval == 0;
        }

        /// <summary>Stateless budget predicate for callers that already control their own cadence.</summary>
        public static bool ShouldRun(int interval, int priority, int frame)
        {
            return FrameBudget.ShouldRun(interval, priority, frame);
        }

        public static int Apply(PerformanceSection section)
        {
            RemoveAll();
            if (section == null || !section.Enabled) return 0;
            FrameBudget.Configure(section);

            // Each hook owns its own version check, conflict detection and rollback.
            MeshBatchOptimization.Apply(Harmony);
            OutlinePassOptimization.Apply(Harmony);
            DistanceCheckOptimization.Apply(Harmony);
            TargetSortOptimization.Apply(Harmony);
            if (!section.UseLegacyTuning) return 0;

            MethodInfo prefix = typeof(PerformanceHooks).GetMethod(
                "FrameSkipPrefix", BindingFlags.Public | BindingFlags.Static);
            int applied = 0;
            if (section.FrameSkips != null)
            {
                foreach (FrameSkipRule rule in section.FrameSkips)
                {
                    if (rule == null || rule.Interval <= 1) continue;
                    Type type = ReflectionUtil.FindType(rule.Type);
                    if (type == null)
                    {
                        ModPackLog.Warn("frame skip skipped, type not found: " + rule.Type);
                        continue;
                    }
                    MethodInfo method = ReflectionUtil.FindMethod(type, rule.Method);
                    if (method == null)
                    {
                        ModPackLog.Warn("frame skip skipped, method not found: " + rule.Type + "." + rule.Method);
                        continue;
                    }
                    string requiredCadence = NativeCadenceRequirement(method);
                    if (requiredCadence != null)
                    {
                        ModPackLog.Warn("frame skip rejected: " + method.DeclaringType.FullName
                            + "." + method.Name + " requires " + requiredCadence);
                        continue;
                    }
                    // Never reactivate a prefix that could not be removed on the last reload.
                    if (FrameTargets.Contains(method) && !Intervals.ContainsKey(method)) continue;
                    Intervals[method] = new ThrottleEntry
                    {
                        Interval = rule.Interval,
                        Priority = Mathf.Clamp(rule.Priority, 0, 2),
                        Label = type.Name + "." + rule.Method,
                    };
                    if (!FrameTargets.Add(method)) continue;
                    Harmony.Patch(method, new HarmonyMethod(prefix), null);
                    applied++;
                    ModPackLog.VerboseInfo("frame skip " + rule.Interval + "x p" + rule.Priority
                                           + " -> " + rule.Type + "." + rule.Method);
                }
            }
            if (applied > 0) ModPackLog.Info("frame-budget hooks applied: " + applied
                                             + " | adaptive=" + section.AdaptiveFrameBudget);

            ApplyPathThrottle(section);
            return applied;
        }

        private static string NativeCadenceRequirement(MethodInfo method)
        {
            // Check resolved methods so pre-upgrade player configs cannot restore these hooks.
            // Fog results expire at the next job; achievement counters belong to one frame.
            if (method.DeclaringType == null) return null;
            string owner = method.DeclaringType.FullName;
            if (method.Name == "CustomUpdate")
            {
                if (owner == "Gameplay.FogOfWar.FogOfWarDetectable")
                    return "every native fog-result handshake";
                if (owner == "Gameplay.Vehicles.MachineGunHandler")
                    return "native delta-time accumulation for turret targeting and attacks";
                if (owner == "Achievements.AchievementsManager")
                    return "native per-frame achievement counters";
                if (owner == "Achievements.EcoAchievementTrigger")
                    return "native observation of transient vehicle movement";
                if (owner == "Gameplay.Units.Movements.OnMoveValueUpdate")
                    return "native navigation, expedition and character ground-state callbacks";
            }
            if (method.Name == "Update"
                && (owner == "Controllers.Birds.BirdsController"
                    || owner == "UI.Effects.BlipCanvas" || owner == "Analytics.AnalyticsSender"))
                return "native delta-time accumulation";
            return null;
        }

        private static void ApplyPathThrottle(PerformanceSection section)
        {
            if (PathTargets.Count != 0) return;
            _minRepathInterval = Mathf.Max(0f, section.MinRepathIntervalGts);
            if (_minRepathInterval <= 0f) return;
            Type movement = ReflectionUtil.FindType("Gameplay.Units.Movements.Movement");
            MethodInfo repath = movement == null ? null
                : movement.GetMethod("Repath", BindingFlags.Public | BindingFlags.Instance,
                                     null, Type.EmptyTypes, null);
            Type finder = ReflectionUtil.FindType("Gameplay.Units.Movements.Paths.PathFinder");
            MethodInfo request = finder == null ? null : finder.GetMethod("Repath",
                BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(Vector3) }, null);
            Type workerGraph = ReflectionUtil.FindType("Gameplay.Units.Movements.RepathModifier");
            Type groupGraph = ReflectionUtil.FindType("Gameplay.Units.Movements.GroupRepathModifier");
            Type group = ReflectionUtil.FindType("Gameplay.Units.Group");
            MethodInfo workerUpdate = workerGraph == null ? null : workerGraph.GetMethod("OnGraphsPostUpdate", Type.EmptyTypes);
            MethodInfo groupUpdate = groupGraph == null ? null : groupGraph.GetMethod("OnGraphsPostUpdate", Type.EmptyTypes);
            MethodInfo shown = group == null ? null : ReflectionUtil.FindMethod(group, "HandleShowGroupCharacters");
            if (repath == null || repath.ReturnType != typeof(void) || request == null || request.ReturnType != typeof(void)
                || workerUpdate == null || groupUpdate == null || shown == null)
            {
                ModPackLog.Warn("repath debounce skipped: native path request or forced refresh boundaries unavailable");
                _minRepathInterval = 0f;
                return;
            }
            try
            {
                BindingFlags hooks = BindingFlags.Public | BindingFlags.Static;
                var enter = new HarmonyMethod(typeof(PerformanceHooks).GetMethod("MovementRepathPrefix", hooks));
                var leave = new HarmonyMethod(typeof(PerformanceHooks).GetMethod("MovementRepathFinalizer", hooks));
                var force = new HarmonyMethod(typeof(PerformanceHooks).GetMethod("ForcedRepathPrefix", hooks));
                var release = new HarmonyMethod(typeof(PerformanceHooks).GetMethod("ForcedRepathFinalizer", hooks));
                PathTargets.Add(repath);
                PathHarmony.Patch(repath, enter, null, null, leave);
                PathTargets.Add(request);
                PathHarmony.Patch(request, new HarmonyMethod(typeof(PerformanceHooks).GetMethod("PathRepathPrefix", hooks)), null);
                foreach (MethodInfo boundary in new[] { workerUpdate, groupUpdate, shown })
                {
                    PathTargets.Add(boundary);
                    PathHarmony.Patch(boundary, force, null, null, release);
                }
                ModPackLog.Info("repath debounce armed: minGameSeconds=" + _minRepathInterval.ToString("0.0"));
            }
            catch (Exception e)
            {
                _minRepathInterval = 0f;
                RemoveTargets(PathHarmony, PathTargets);
                ModPackLog.Warn("repath debounce skipped: " + e.Message);
            }
        }

        public static void RemoveAll()
        {
            // Rebuilding any individual method may run third-party code and fail.
            // Disarm every layer first, independently of Harmony's registration state.
            Intervals.Clear();
            _minRepathInterval = 0f;
#if !IFZ_OFFLINE_HARNESS
            foreach (var hook in Native) hook.Enabled = false;
            foreach (var hook in Native) hook.Remove();
#endif
            RemoveTargets(Harmony, FrameTargets);
            RemoveTargets(PathHarmony, PathTargets);
            ResetSession();
            FrameBudget.Configure(null);
        }

        internal static void RemoveTargets(Harmony owner, HashSet<MethodBase> targets)
        {
#if IFZ_OFFLINE_HARNESS
            owner.UnpatchAll(owner.Id);
            targets.Clear();
#else
            if (targets.Count == 0) return;
            // Frame prefixes and native transpilers share an owner but not a lifecycle.
            var kind = owner == Harmony ? HarmonyPatchType.Prefix : HarmonyPatchType.All;
            foreach (var target in new List<MethodBase>(targets))
            {
                if (owner == Harmony && Intervals.ContainsKey(target)) continue;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        if (Registered(owner, target)) owner.Unpatch(target, kind, owner.Id);
                        if (!Registered(owner, target)) { targets.Remove(target); break; }
                    }
                    catch (Exception e) { ModPackLog.Warn(owner.Id + " cleanup failed: " + target + " | " + e.Message); }
                }
            }
#endif
        }

#if !IFZ_OFFLINE_HARNESS
        private static bool Registered(Harmony owner, MethodBase target)
        {
            var info = Harmony.GetPatchInfo(target);
            if (info == null) return false;
            if (owner != Harmony) return info.Owners.Contains(owner.Id);
            foreach (var patch in info.Prefixes) if (patch.owner == owner.Id) return true;
            return false;
        }
#endif

        // Also retry any inert registration left behind after a failed teardown.
        internal static void RevalidateAtWorldStart()
        {
#if !IFZ_OFFLINE_HARNESS
            foreach (var hook in Native) hook.Revalidate();
            if (FrameTargets.Count != Intervals.Count) RemoveTargets(Harmony, FrameTargets);
            if (_minRepathInterval <= 0f) RemoveTargets(PathHarmony, PathTargets);
            PerformanceEngine.RetryDisplayCleanup();
#endif
        }

        public static void ResetSession()
        {
            foreach (ThrottleEntry entry in Intervals.Values)
            {
                entry.Instances = new ConditionalWeakTable<object, FrameCadence>();
                entry.Static = new FrameCadence();
            }
            LastRepath = new ConditionalWeakTable<object, RepathCadence>();
            _movementRepathDepth = 0;
            _forcedRepathDepth = 0;
        }

        public static void MovementRepathPrefix(out bool __state)
        {
            __state = true;
            _movementRepathDepth++;
        }

        public static Exception MovementRepathFinalizer(bool __state, Exception __exception)
        {
            if (__state && _movementRepathDepth > 0) _movementRepathDepth--;
            return __exception;
        }

        public static void ForcedRepathPrefix(out bool __state)
        {
            __state = true;
            _forcedRepathDepth++;
        }

        public static Exception ForcedRepathFinalizer(bool __state, Exception __exception)
        {
            if (__state && _forcedRepathDepth > 0) _forcedRepathDepth--;
            return __exception;
        }

        public static bool PathRepathPrefix(object __instance)
        {
            return _movementRepathDepth == 0 || RepathDebouncePrefix(__instance);
        }

        private static FrameCadence NewFrameCadence(object instance) { return new FrameCadence(); }

        /// <summary>Harmony bool prefix: returning false skips this instance until its next interval.</summary>
        public static bool FrameSkipPrefix(MethodBase __originalMethod, object __instance)
        {
            ThrottleEntry entry;
            if (!Intervals.TryGetValue(__originalMethod, out entry)) return true;
            FrameCadence cadence = __instance == null ? entry.Static
                : entry.Instances.GetValue(__instance, FrameCadenceFactory);
            int frame = Time.frameCount;
            int interval = FrameBudget.EffectiveInterval(entry.Interval, entry.Priority);
            // Native characters already call some targets only on their fixed update slot.
            // A global frame modulo can permanently reject those slots; measure from each run.
            bool run = !cadence.Started || frame < cadence.LastObservedFrame
                || (long)frame - cadence.LastRunFrame >= interval;
            cadence.LastObservedFrame = frame;
            if (run)
            {
                cadence.Started = true;
                cadence.LastRunFrame = frame;
                _ran++;
                return true;
            }
            entry.Skipped++;
            _skipped++;
            return false;
        }

        /// <summary>
        /// Debounce A* repath requests. Uses absolute GameplayTime so a frame skip never changes
        /// gameplay timing, and re-anchors on a save load (F-008 pattern).
        /// </summary>
        public static bool RepathDebouncePrefix(object __instance)
        {
            if (_minRepathInterval <= 0f || __instance == null) return true;
            float now = GameBridge.Now;
            // 0 is GameBridge's "clock unknown" sentinel. Suppressing on it would pin the
            // cadence at 0 and reject every later A* request for the life of the session.
            if (now <= 0f) return true;
            RepathCadence cadence;
            if (!LastRepath.TryGetValue(__instance, out cadence))
            {
                LastRepath.Add(__instance, new RepathCadence { LastTime = now });
                return true;
            }
            if (_forcedRepathDepth > 0) { cadence.LastTime = now; return true; }
            if (now < cadence.LastTime) { cadence.LastTime = now; return true; }
            if (now - cadence.LastTime < _minRepathInterval)
            {
                _repathsSuppressed++;
                return false;
            }
            cadence.LastTime = now;
            return true;
        }

        public static string StatsLine()
        {
            return "perf hooks | layers=" + AppliedCount + " path=" + PathHookCount
                   + " nativeOptimizations=" + OptimizationCount
                   + " skipped=" + _skipped + " ran=" + _ran
                   + " repathSuppressed=" + _repathsSuppressed
                   + " | " + FrameBudget.StatsLine();
        }
    }
}
