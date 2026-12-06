using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// Code-level performance work, as opposed to config fields.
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
        private static bool _pathApplied;
        private static long _skipped;
        private static long _ran;
        private static long _repathsSuppressed;

        public static int AppliedCount { get { return Intervals.Count; } }
        public static int PathHookCount { get { return _pathApplied ? 1 : 0; } }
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
                    Intervals[method] = new ThrottleEntry
                    {
                        Interval = rule.Interval,
                        Priority = Mathf.Clamp(rule.Priority, 0, 2),
                        Label = type.Name + "." + rule.Method,
                    };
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
                PathHarmony.Patch(repath, enter, null, null, leave);
                PathHarmony.Patch(request, new HarmonyMethod(typeof(PerformanceHooks).GetMethod("PathRepathPrefix", hooks)), null);
                foreach (MethodInfo boundary in new[] { workerUpdate, groupUpdate, shown })
                    PathHarmony.Patch(boundary, force, null, null, release);
                _pathApplied = true;
                ModPackLog.Info("repath debounce armed: minGameSeconds=" + _minRepathInterval.ToString("0.0"));
            }
            catch (Exception e)
            {
                PathHarmony.UnpatchAll(PathHarmonyId);
                _minRepathInterval = 0f;
                ModPackLog.Warn("repath debounce skipped: " + e.Message);
            }
        }

        public static void RemoveAll()
        {
            try { Harmony.UnpatchAll(HarmonyId); }
            catch (Exception e) { ModPackLog.Warn("perf-hook unpatch failed: " + e.Message); }
            try { PathHarmony.UnpatchAll(PathHarmonyId); }
            catch (Exception e) { ModPackLog.Warn("path-hook unpatch failed: " + e.Message); }
            Intervals.Clear();
            ResetSession();
            _pathApplied = false;
            _minRepathInterval = 0f;
            FrameBudget.Reset();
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
            return "perf hooks | layers=" + Intervals.Count + " path=" + PathHookCount
                   + " skipped=" + _skipped + " ran=" + _ran
                   + " repathSuppressed=" + _repathsSuppressed
                   + " | " + FrameBudget.StatsLine();
        }
    }
}
