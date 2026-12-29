using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using IFZ.ModPack;
using MapOperator.Runtime.Data;
using MapOperator.Runtime.Geography.Tiles;

internal static class FullAuditPerformanceScaleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly object ReadGate = new object();
    private static readonly List<TaskCompletionSource<byte[]>> HeldReads = new List<TaskCompletionSource<byte[]>>();
    private static bool ReleaseReads;
    private static int StartedReads;

    internal static void Run(Action<string, bool, string> check)
    {
        BoundedTileReads(check);
        DestroyedRenderComponentsAreReleased(check);
        RepathPreservesNativeEffects(check);
        EcoAchievementObservesShortMovement(check);
        MovementRefreshRetainsSimulationCallbacks(check);
    }

    private static Task<byte[]> ReadControlled(object cache, string name, CancellationToken token)
    {
        lock (ReadGate)
        {
            StartedReads++;
            if (ReleaseReads) return Task.FromResult(new byte[] { 1 });
            var ready = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(delegate { ready.TrySetCanceled(token); });
            HeldReads.Add(ready);
            return ready.Task;
        }
    }

    private static void BoundedTileReads(Action<string, bool, string> check)
    {
        LoadSpeedPatches.Apply(new ModPackConfig { LoadSpeed = new LoadSpeedSection {
            Enabled = true, ParallelDiskLoad = true, SkipIntro = false, FastCityPicker = false } });
        FieldInfo diskRead = typeof(LoadSpeedPatches).GetField("_loadFromDisk", Hidden);
        object originalRead = diskRead.GetValue(null);
        var map = new MapData();
        var grid = new TileGridStub();
        for (int i = 0; i < 240; i++)
            grid.Add(new UnityTile { GoogleTile = new GoogleTile("scale-tile-" + i) });
        Task<bool> result = null;
        try
        {
            lock (ReadGate) { HeldReads.Clear(); ReleaseReads = false; StartedReads = 0; }
            diskRead.SetValue(null, typeof(FullAuditPerformanceScaleRegressionTests).GetMethod("ReadControlled", Hidden));
            object task = null;
            bool vanilla = LoadSpeedPatches.LoadFromFilePrefix(map, grid, new CacheParameters(),
                CancellationToken.None, true, null, ref task);
            result = task as Task<bool>;
            int initial;
            lock (ReadGate) initial = StartedReads;
            check("Load scale: a 240-tile map has bounded disk reads and raw tile buffers in flight",
                !vanilla && result != null && !result.IsCompleted && initial >= 2 && initial <= 4,
                "initialReads=" + initial + " tiles=240");
            lock (ReadGate)
            {
                ReleaseReads = true;
                foreach (var ready in HeldReads) ready.SetResult(new byte[] { 1 });
            }
            bool complete = result != null && result.Wait(10000) && result.Result;
            check("Load scale: bounded loading still deserializes and commits every tile",
                complete && map.Added.Count == 240 && StartedReads == 240,
                "complete=" + complete + " added=" + map.Added.Count + " reads=" + StartedReads);

            StartedReads = 0;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                var cancelledMap = new MapData();
                task = null;
                LoadSpeedPatches.LoadFromFilePrefix(cancelledMap, grid, new CacheParameters(),
                    cancelled.Token, true, null, ref task);
                result = task as Task<bool>;
                bool refused = result != null && result.Wait(10000) && !result.Result;
                check("Load scale: cancellation completes as false before scheduling disk work or committing tiles",
                    refused && StartedReads == 0 && cancelledMap.Added.Count == 0,
                    "refused=" + refused + " reads=" + StartedReads + " added=" + cancelledMap.Added.Count);
            }

            StartedReads = 0;
            var failedMap = new MapData();
            MessagePackDataTileSerializer.FailNext = true;
            task = null;
            LoadSpeedPatches.LoadFromFilePrefix(failedMap, grid, new CacheParameters(),
                CancellationToken.None, true, null, ref task);
            result = task as Task<bool>;
            bool failed = result != null && result.Wait(10000) && !result.Result;
            check("Load scale: a corrupt first tile stops after the bounded window and leaves the map uncommitted",
                failed && StartedReads <= 4 && failedMap.Added.Count == 0,
                "failed=" + failed + " reads=" + StartedReads + " added=" + failedMap.Added.Count);

            lock (ReadGate)
            {
                HeldReads.Clear();
                ReleaseReads = false;
                StartedReads = 0;
            }
            var retiredMap = new MapData();
            task = null;
            LoadSpeedPatches.LoadFromFilePrefix(retiredMap, grid, new CacheParameters(),
                CancellationToken.None, true, null, ref task);
            result = task as Task<bool>;
            bool pending = result != null && !result.IsCompleted;
            LoadSpeedPatches.RemoveAll();
            bool retired = result != null && result.Wait(1000) && !result.Result;
            int retiredReads;
            lock (ReadGate)
            {
                ReleaseReads = true;
                retiredReads = StartedReads;
                foreach (var ready in HeldReads) ready.TrySetResult(new byte[] { 1 });
            }
            if (result != null) result.Wait(1000);
            check("Load scale: disabling the module cancels an in-flight map load before it can commit retired tiles",
                pending && retired && retiredReads <= 4 && retiredMap.Added.Count == 0,
                "pending=" + pending + " retired=" + retired + " reads=" + retiredReads
                    + " added=" + retiredMap.Added.Count);
        }
        finally
        {
            lock (ReadGate)
            {
                ReleaseReads = true;
                foreach (var ready in HeldReads) ready.TrySetResult(new byte[] { 1 });
            }
            if (result != null) result.Wait(10000);
            diskRead.SetValue(null, originalRead);
            MessagePackDataTileSerializer.FailNext = false;
            LoadSpeedPatches.RemoveAll();
        }
    }

    private sealed class RenderProbe : UnityEngine.Object
    {
        public bool enabled { get; set; } = true;
    }

    private sealed class WorkProbe
    {
        public bool NoPath;
        public int Refreshes;
        public void OnRepath() { NoPath = false; Refreshes++; }
    }
    private sealed class WorkerProbe
    { public WorkProbe WorkModule { get; } = new WorkProbe(); }
    private sealed class MovementProbe
    {
        private bool _hasCharacterAttached = true;
        private WorkerProbe _character = new WorkerProbe();
        private readonly object _pathFinder = new object();
        public WorkProbe Work { get { return _character.WorkModule; } }
        public int Calculations;
        public void Repath()
        {
            MethodInfo enter = typeof(PerformanceHooks).GetMethod("MovementRepathPrefix", BindingFlags.Public | BindingFlags.Static);
            MethodInfo leave = typeof(PerformanceHooks).GetMethod("MovementRepathFinalizer", BindingFlags.Public | BindingFlags.Static);
            MethodInfo leaf = typeof(PerformanceHooks).GetMethod("PathRepathPrefix", BindingFlags.Public | BindingFlags.Static);
            if (enter == null || leave == null || leaf == null)
            {
                if (PerformanceHooks.RepathDebouncePrefix(this))
                { if (_hasCharacterAttached) _character.WorkModule.OnRepath(); Calculations++; }
                return;
            }
            object[] state = { false }; enter.Invoke(null, state);
            try
            {
                if (_hasCharacterAttached) _character.WorkModule.OnRepath();
                if ((bool)leaf.Invoke(null, new object[] { _pathFinder })) Calculations++;
            }
            finally { leave.Invoke(null, new object[] { state[0], null }); }
        }
    }

    private static void RepathPreservesNativeEffects(Action<string, bool, string> check)
    {
        float originalTime = Controllers.Time.TimeController.GameplayTime;
        try
        {
            PerformanceHooks.Apply(new PerformanceSection { Enabled = true, LegacyTuning = true, MinRepathIntervalGts = 2f });
            var movement = new MovementProbe();
            Controllers.Time.TimeController.GameplayTime = 100f; movement.Repath();
            movement.Work.NoPath = true;
            Controllers.Time.TimeController.GameplayTime = 100.2f; movement.Repath();
            check("Repath safety: suppressing redundant A-star work still clears native rejected work positions",
                !movement.Work.NoPath && movement.Work.Refreshes == 2 && movement.Calculations == 1,
                "blocked=" + movement.Work.NoPath + " refreshes=" + movement.Work.Refreshes + " calculations=" + movement.Calculations);

            MethodInfo enter = typeof(PerformanceHooks).GetMethod("ForcedRepathPrefix", BindingFlags.Public | BindingFlags.Static);
            MethodInfo leave = typeof(PerformanceHooks).GetMethod("ForcedRepathFinalizer", BindingFlags.Public | BindingFlags.Static);
            bool wired = HarmonyLib.Harmony.Active.Contains("ifz.modpack.path|Gameplay.Units.Movements.RepathModifier.OnGraphsPostUpdate|True|False")
                && HarmonyLib.Harmony.Active.Contains("ifz.modpack.path|Gameplay.Units.Movements.GroupRepathModifier.OnGraphsPostUpdate|True|False")
                && HarmonyLib.Harmony.Active.Contains("ifz.modpack.path|Gameplay.Units.Group.HandleShowGroupCharacters|True|False")
                && HarmonyLib.Harmony.Active.Contains("ifz.modpack.path|Gameplay.Units.Movements.Paths.PathFinder.Repath|True|False")
                && typeof(PerformanceHooks).GetMethod("MovementRepathPrefix", BindingFlags.Public | BindingFlags.Static).ReturnType == typeof(void);
            bool forced = false, unwind = false;
            if (enter != null && leave != null)
            {
                object[] state = { false }; enter.Invoke(null, state);
                movement.Work.NoPath = true; movement.Repath();
                forced = !movement.Work.NoPath && movement.Calculations == 2;
                var failure = new InvalidOperationException("native force-scope fixture");
                object preserved = leave.Invoke(null, new object[] { state[0], failure });
                movement.Repath();
                unwind = ReferenceEquals(preserved, failure) && movement.Calculations == 2 && movement.Work.Refreshes == 4;
            }
            check("Repath safety: graph changes and newly shown groups bypass debounce through installed native scopes",
                wired && forced, "wired=" + wired + " forced=" + forced);
            check("Repath safety: a failed forced callback releases its scope and retains the native exception",
                unwind, "unwound=" + unwind);

            MethodInfo path = typeof(PerformanceHooks).GetMethod("PathRepathPrefix", BindingFlags.Public | BindingFlags.Static);
            bool unrelated = false, released = false;
            if (path != null)
            {
                object finder = new object();
                unrelated = (bool)path.Invoke(null, new[] { finder }) && (bool)path.Invoke(null, new[] { finder });
                MethodInfo movementEnter = typeof(PerformanceHooks).GetMethod("MovementRepathPrefix");
                MethodInfo movementLeave = typeof(PerformanceHooks).GetMethod("MovementRepathFinalizer");
                object[] state = { false }; movementEnter.Invoke(null, state);
                bool first = (bool)path.Invoke(null, new[] { finder });
                bool duplicate = !(bool)path.Invoke(null, new[] { finder });
                var failure = new InvalidOperationException("movement scope fixture");
                object preserved = movementLeave.Invoke(null, new object[] { state[0], failure });
                released = first && duplicate && ReferenceEquals(preserved, failure) && (bool)path.Invoke(null, new[] { finder });
            }
            check("Repath safety: direct group and order path requests retain native behavior outside Movement.Repath",
                unrelated, "nativeRequests=" + unrelated);
            check("Repath safety: a failed movement callback releases its leaf-only scope",
                released, "released=" + released);
        }
        finally
        {
            PerformanceHooks.RemoveAll();
            Controllers.Time.TimeController.GameplayTime = originalTime;
        }
    }

    private static void EcoAchievementObservesShortMovement(Action<string, bool, string> check)
    {
        int savedFrame = UnityEngine.Time.frameCount;
        try
        {
            var trigger = new Achievements.EcoAchievementTrigger();
            MethodInfo update = trigger.GetType().GetMethod("CustomUpdate");
            PerformanceHooks.Apply(new PerformanceSection { Enabled = true, LegacyTuning = true, FrameSkips = new List<FrameSkipRule> {
                new FrameSkipRule { Type = trigger.GetType().FullName, Method = update.Name, Interval = 4, Priority = 1 } } });
            for (int frame = 0; frame < 8; frame++)
            {
                UnityEngine.Time.frameCount = frame;
                trigger.VehicleMoving = frame == 1;
                if (PerformanceHooks.FrameSkipPrefix(update, trigger)) trigger.CustomUpdate();
            }
            check("Achievement safety: a short vehicle movement still resets native ecological progress under an old config",
                trigger.AchievedDays == 0, "days=" + trigger.AchievedDays + " calls=" + trigger.Calls);
        }
        finally { PerformanceHooks.RemoveAll(); UnityEngine.Time.frameCount = savedFrame; }
    }

    private static void MovementRefreshRetainsSimulationCallbacks(Action<string, bool, string> check)
    {
        int savedFrame = UnityEngine.Time.frameCount;
        float savedTime = UnityEngine.Time.time;
        try
        {
            var refresh = new Gameplay.Units.Movements.OnMoveValueUpdate();
            MethodInfo method = refresh.GetType().GetMethod("CustomUpdate");
            bool outsideMap = false;
            int nodeRefreshes = 0;
            refresh.OnPositionChanged.Add(() => { outsideMap = refresh.Position.x > 4f; nodeRefreshes++; });
            PerformanceHooks.Apply(new PerformanceSection { Enabled = true, LegacyTuning = true, FrameSkips = new List<FrameSkipRule> {
                new FrameSkipRule { Type = refresh.GetType().FullName, Method = method.Name, Interval = 3, Priority = 2 } } });
            UnityEngine.Time.frameCount = 0; UnityEngine.Time.time = 4f;
            if (PerformanceHooks.FrameSkipPrefix(method, refresh)) refresh.CustomUpdate();
            refresh.Position = new UnityEngine.Vector3(5f, 0f, 0f);
            UnityEngine.Time.frameCount = 1; UnityEngine.Time.time = 4.05f;
            if (PerformanceHooks.FrameSkipPrefix(method, refresh)) refresh.CustomUpdate();
            check("Movement safety: a native significant move refreshes expedition and navigation state on its own update",
                outsideMap && nodeRefreshes == 2, "outsideMap=" + outsideMap + " nativeRefreshes=" + nodeRefreshes);
        }
        finally { PerformanceHooks.RemoveAll(); UnityEngine.Time.frameCount = savedFrame; UnityEngine.Time.time = savedTime; }
    }

    private static void DestroyedRenderComponentsAreReleased(Action<string, bool, string> check)
    {
        float oldTime = UnityEngine.Time.time;
        UnityEngine.Object[] original;
        bool hadOriginal = UnityEngine.Object.Registry.TryGetValue(typeof(RenderProbe), out original);
        PerformanceEngine.Restore();
        var settings = new PerformanceSection { Enabled = true, LegacyTuning = true, TargetFrameRate = 0,
            DisableHeavyPostProcessing = true, HeavyComponentRescanSeconds = 1,
            DisableComponents = new List<string> { typeof(RenderProbe).FullName }, CharacterUpdateDivider = 0 };
        try
        {
            UnityEngine.Time.time = 1f;
            var first = new RenderProbe();
            UnityEngine.Object.Registry[typeof(RenderProbe)] = new UnityEngine.Object[] { first };
            PerformanceEngine.Apply(settings, false);
            bool disabled = !first.enabled;
            UnityEngine.Object.Destroy(first);
            UnityEngine.Object.Registry[typeof(RenderProbe)] = new UnityEngine.Object[0];
            UnityEngine.Time.time = 3f;
            PerformanceEngine.Tick(settings);
            IDictionary retained = (IDictionary)typeof(PerformanceEngine).GetField("Disabled", Hidden).GetValue(null);
            check("Render lifetime: periodic rescan releases engine-destroyed components without requiring config reload",
                disabled && retained.Count == 0, "disabled=" + disabled + " retainedDestroyed=" + retained.Count);
            var second = new RenderProbe();
            UnityEngine.Object.Registry[typeof(RenderProbe)] = new UnityEngine.Object[] { second };
            UnityEngine.Time.time = 5f;
            PerformanceEngine.Tick(settings);
            PerformanceEngine.Restore();
            check("Render lifetime: pruning old scenes preserves restoration of live components",
                second.enabled && retained.Count == 0, "liveRestored=" + second.enabled);
        }
        finally
        {
            PerformanceEngine.Restore();
            UnityEngine.Time.time = oldTime;
            if (hadOriginal) UnityEngine.Object.Registry[typeof(RenderProbe)] = original;
            else UnityEngine.Object.Registry.Remove(typeof(RenderProbe));
        }
    }
}

namespace Gameplay.Units.Movements
{
    public sealed class RepathModifier { public void OnGraphsPostUpdate() { } }
    public sealed class GroupRepathModifier { public void OnGraphsPostUpdate() { } }
    public sealed class OnMoveValueUpdate
    {
        public UnityEngine.Vector3 Position;
        private UnityEngine.Vector3 _lastUpdatePosition;
        private float _lastRefresh;
        public readonly List<Action> OnPositionChanged = new List<Action>();
        public void CustomUpdate()
        {
            float dx = _lastUpdatePosition.x - Position.x, dz = _lastUpdatePosition.z - Position.z;
            if (dx * dx + dz * dz <= 10f && UnityEngine.Time.time - _lastRefresh <= 3f) return;
            _lastRefresh = UnityEngine.Time.time; _lastUpdatePosition = Position;
            foreach (Action callback in OnPositionChanged) callback?.Invoke();
        }
    }
}

namespace Gameplay.Units.Movements.Paths
{
    public sealed class PathFinder { public void Repath(UnityEngine.Vector3 from) { } }
}

namespace Achievements
{
    public sealed class EcoAchievementTrigger
    {
        public int AchievedDays = 5;
        public bool VehicleMoving;
        public int Calls;
        public void CustomUpdate() { Calls++; if (AchievedDays > 0 && VehicleMoving) AchievedDays = 0; }
    }
}
