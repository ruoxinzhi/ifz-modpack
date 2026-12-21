using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>One structure as the host sees it, reduced to what a peer must draw.</summary>
    public sealed class WorldBuilding
    {
        public string Key;        // host-side structure id, stable for the session
        public string DraftId;
        public float X, Z;
        public float Rotation;
        public float ScaleX = 1f;
        public float Progress;    // 0..1 while building
        internal float? LastSentProgress;
        public bool Done;
    }

    /// <summary>One wire-level change for the peer's copy of the world.</summary>
    public sealed class BuildingOp
    {
        public const byte OpCreate = 0;    // draftId + position + state
        public const byte OpProgress = 1;  // 0..1
        public const byte OpComplete = 2;  // finished: run the native completion
        public const byte OpRemove = 3;    // gone
        public const byte OpAdopted = 4;   // an existing city building was claimed

        public byte Op;
        public string Key;
        public string DraftId;
        public float X, Z;
        public float Progress;
        public bool Done;
        public float Partial = 1f;
        public bool Horizontal;
        public float Length, Rotation;
        public float ScaleX = 1f;
    }

    /// <summary>
    /// Building visibility: the host keeps a snapshot of every placeable in the
    /// world and ships the *differences* to its peer, so the far screen shows the
    /// same walls, towers and farms rising in the same places.
    ///
    /// The scan uses only public surfaces that the corpus proves exist:
    /// PlaceableObjectsController.FarmlandsController/TowersController/... (each an
    /// IObjectsContainer) -> .Objects -> Structure.GetId() / .Draft / .IsDone /
    /// transform.position / .BuildWork.Progress.
    /// The diff itself is pure and asserted offline; the reflection is a thin shell.
    /// </summary>
    public static class NetSync
    {
        /// <summary>Cap per message so one frame cannot produce an oversized payload.</summary>
        public static int MaxOpsPerMessage = 48;

        /// <summary>Progress must move at least this much to be worth a message.</summary>
        public static float ProgressEpsilon = 0.02f;

        private static readonly string[] ControllerFields =
        {
            "FarmlandsController", "MinefieldController", "FishermanStructureController",
            "ClayPitStructureController", "TowersController", "WallsController",
            "GatesController", "SolarFarmsController", "WindTurbinesController", "ElectricController"
        };

        private static Type _structureType;
        private static PropertyInfo _objects;
        private static PropertyInfo _draft;
        private static PropertyInfo _draftId;
        private static MethodInfo _getId;
        private static PropertyInfo _isDone;
        private static PropertyInfo _buildWork;
        private static PropertyInfo _workProgress;
        private static PropertyInfo _transform;
        private static PropertyInfo _position;
        private static bool _bound;
        private static string _why = "not bound";

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }

        // Some native dependencies are ready later than others. Rotate the retry
        // budget so one unavailable ID cannot block the rest of a large baseline.
        internal static List<T> PendingBatch<T>(Dictionary<string, T> pending, int budget, ref int cursor)
        {
            int count = pending.Count, take = Math.Min(count, Math.Max(1, budget));
            var batch = new List<T>(take);
            if (count == 0) { cursor = 0; return batch; }
            int start = cursor % count, index = 0;
            foreach (T value in pending.Values)
                if (index++ >= start) { batch.Add(value); if (batch.Count == take) break; }
            if (batch.Count < take)
                foreach (T value in pending.Values) { batch.Add(value); if (batch.Count == take) break; }
            cursor = (start + take) % count;
            return batch;
        }

        public static bool Bind()
        {
            _why = "";
            try
            {
                _structureType = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                // The interface lives in Gameplay.ObjectsSearching; the ObjectOnMap name never
                // matched any build, which left structure sync unbound on every version.
                Type objectsContainer = (ReflectionUtil.FindType("Gameplay.ObjectsSearching.IObjectsContainer")
                    ?? ReflectionUtil.FindType("Gameplay.ObjectOnMap.IObjectsContainer"));
                if (_structureType == null) { _why = "no Structure"; return false; }
                _objects = objectsContainer == null ? null
                    : objectsContainer.GetProperty("Objects", BindingFlags.Public | BindingFlags.Instance);
                _draft = _structureType.GetProperty("Draft",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _getId = _structureType.GetMethod("GetId",
                    BindingFlags.Public | BindingFlags.Instance);
                _isDone = _structureType.GetProperty("IsDone",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _buildWork = _structureType.GetProperty("BuildWork",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                Type workType = ReflectionUtil.FindType(
                    "Gameplay.Units.Player.Workers.WorkSystem.WorkBase");
                if (workType != null)
                    _workProgress = workType.GetProperty("Progress",
                        BindingFlags.Public | BindingFlags.Instance);
                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform", BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }
                _bound = _objects != null && _draft != null && _getId != null
                         && _isDone != null && _transform != null && _position != null;
                if (!_bound) _why = "structure spine incomplete";
                return _bound;
            }
            catch (Exception e)
            {
                _why = e.Message;
                return false;
            }
        }

        public static void Unbind()
        {
            _bound = false;
            _why = "unbound";
        }

        // --------------------------------------------------------------- scan

        /// <summary>Every placeable in the world right now (host side).</summary>
        public static List<WorldBuilding> Scan()
        {
            var result = new List<WorldBuilding>();
            foreach (WorldBuilding record in ScanStream()) if (record != null) result.Add(record);
            return result;
        }

        /// <summary>Null entries yield the main thread even when no native item is usable.</summary>
        public static IEnumerable<WorldBuilding> ScanStream()
        {
            if (!_bound) yield break;
            object router = GameBridge.Resolve("Gameplay.ObjectOnMap.PlaceableObjectsController");
            if (router == null) yield break;
            int examined = 0;
            for (int i = 0; i < ControllerFields.Length; i++)
            {
                object controller = ReadField(router, ControllerFields[i]);
                if (controller == null) continue;
                foreach (object item in CaptureFrom(controller))
                {
                    if (item != null && _structureType.IsAssignableFrom(item.GetType()))
                    {
                        WorldBuilding record = Describe(item);
                        if (record != null) yield return record;
                    }
                    if (++examined == 128) { examined = 0; yield return null; }
                }
            }
        }

        private static object[] CaptureFrom(object controller)
        {
            IEnumerable objects = null;
            try { objects = _objects.GetValue(controller, null) as IEnumerable; }
            catch (Exception) { }
            // GatesController is the native placeable exception: it exposes Gates,
            // but does not implement IObjectsContainer.
            if (objects == null) objects = GameBridge.Member(controller, "Gates") as IEnumerable;
            if (objects == null) objects = GameBridge.Member(controller, "Poles") as IEnumerable;
            if (objects == null) return new object[0];
            // Native lists can change between generated frames. Capture their references
            // once; reflection and serialization remain bounded by ScanStream steps.
            ICollection collection = objects as ICollection;
            if (collection != null)
            {
                var snapshot = new object[collection.Count]; collection.CopyTo(snapshot, 0); return snapshot;
            }
            var captured = new List<object>();
            foreach (object item in objects) captured.Add(item);
            return captured.ToArray();
        }

        private static WorldBuilding Describe(object structure)
        {
            try
            {
                string key = _getId.Invoke(structure, null) as string;
                object draft = _draft.GetValue(structure, null);
                if (draft == null) return null;
                if (_draftId == null)
                    _draftId = draft.GetType().GetProperty("Id", BindingFlags.Public | BindingFlags.Instance);
                string draftId = _draftId == null ? null : _draftId.GetValue(draft, null) as string;
                if (string.IsNullOrEmpty(draftId)) return null;

                object transform = _transform.GetValue(structure, null);
                object vector = transform == null ? null : _position.GetValue(transform, null);
                if (vector == null) return null;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)vector;
                float rotation, scaleX;
                if (!ReadPlacement(structure, out rotation, out scaleX)) return null;

                if (string.IsNullOrEmpty(key))
                    key = draftId + "@" + ((int)Math.Round(p.x)) + "," + ((int)Math.Round(p.z));

                bool done = (bool)_isDone.GetValue(structure, null);
                float progress = 0f;
                if (!done && _buildWork != null && _workProgress != null)
                {
                    object work = _buildWork.GetValue(structure, null);
                    if (work != null) progress = Convert.ToSingle(_workProgress.GetValue(work, null));
                }
                return new WorldBuilding
                {
                    Key = key,
                    DraftId = draftId,
                    X = p.x,
                    Z = p.z,
                    Rotation = rotation,
                    ScaleX = scaleX,
                    Progress = progress,
                    Done = done
                };
            }
            catch (Exception) { return null; }
        }

        public static bool ValidPlacement(float rotation, float scaleX)
        {
            return !float.IsNaN(rotation) && !float.IsInfinity(rotation)
                && !float.IsNaN(scaleX) && !float.IsInfinity(scaleX)
                && scaleX > 0f && scaleX <= 1000f;
        }

        /// <summary>Walls use their native X scale for the length of the final segment.</summary>
        public static bool ReadPlacement(object structure, out float rotation, out float scaleX)
        {
            rotation = 0f;
            scaleX = 1f;
            try
            {
                object transform = GameBridge.Member(structure, "transform");
                if (transform == null) return false;
                object euler = GameBridge.Member(transform, "eulerAngles")
                    ?? GameBridge.Member(GameBridge.Member(transform, "rotation"), "eulerAngles");
                object scale = GameBridge.Member(transform, "localScale");
                object yaw = GameBridge.Member(euler, "y");
                object x = GameBridge.Member(scale, "x");
                if (yaw == null || x == null) return false;
                rotation = Convert.ToSingle(yaw);
                scaleX = Convert.ToSingle(x);
                return ValidPlacement(rotation, scaleX);
            }
            catch (Exception) { return false; }
        }

        private static object ReadField(object target, string name)
        {
            try
            {
                FieldInfo f = target.GetType().GetField(name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return f == null ? null : f.GetValue(target);
            }
            catch (Exception) { return null; }
        }

        // --------------------------------------------------------------- diff

        /// <summary>
        /// What the peer has to change to match <paramref name="after"/>. Pure:
        /// no Unity, no reflection, fully asserted offline.
        /// </summary>
        public static List<BuildingOp> Diff(List<WorldBuilding> before, List<WorldBuilding> after)
        {
            List<BuildingOp> dropped;
            return Diff(before, after, out dropped);
        }

        /// <summary>
        /// Same diff, but tells the caller which operations the per-message cap forced
        /// out. Dropping them silently used to be permanent: the caller advanced its
        /// baseline immediately, so a truncated removal never came back and the guest
        /// kept a building the host had already demolished.
        /// </summary>
        public static List<BuildingOp> Diff(List<WorldBuilding> before, List<WorldBuilding> after,
                                           out List<BuildingOp> dropped)
        { return Diff(before, after, out dropped, false); }

        internal static List<BuildingOp> Diff(List<WorldBuilding> before, List<WorldBuilding> after,
                                              out List<BuildingOp> dropped, bool keepUnsentProgress)
        {
            dropped = null;
            var ops = new List<BuildingOp>();
            Dictionary<string, WorldBuilding> old = Index(before);
            Dictionary<string, WorldBuilding> now = Index(after);

            foreach (KeyValuePair<string, WorldBuilding> kv in now)
            {
                WorldBuilding next = kv.Value;
                WorldBuilding prev;
                if (!old.TryGetValue(kv.Key, out prev))
                {
                    ops.Add(new BuildingOp
                    {
                        Op = BuildingOp.OpCreate,
                        Key = next.Key,
                        DraftId = next.DraftId,
                        X = next.X,
                        Z = next.Z,
                        Rotation = next.Rotation,
                        ScaleX = next.ScaleX,
                        Progress = next.Progress,
                        Done = next.Done
                    });
                    continue;
                }
                if (!prev.Done && next.Done)
                {
                    ops.Add(new BuildingOp { Op = BuildingOp.OpComplete, Key = next.Key });
                    continue;
                }
                if (prev.Done || next.Done) continue;
                float lastSent = keepUnsentProgress ? prev.LastSentProgress ?? prev.Progress : prev.Progress;
                if (Math.Abs(lastSent - next.Progress) < ProgressEpsilon)
                {
                    // Keep actual progress available for newly visible buildings.
                    if (keepUnsentProgress) next.LastSentProgress = lastSent;
                    continue;
                }
                ops.Add(new BuildingOp
                {
                    Op = BuildingOp.OpProgress,
                    Key = next.Key,
                    Progress = next.Progress
                });
            }

            foreach (KeyValuePair<string, WorldBuilding> kv in old)
                if (!now.ContainsKey(kv.Key))
                    ops.Add(new BuildingOp { Op = BuildingOp.OpRemove, Key = kv.Key });

            if (ops.Count <= MaxOpsPerMessage) return ops;
            // Order by consequence before cutting: a lost removal is a ghost building
            // forever, a lost completion leaves a finished site looking unfinished, and a
            // lost progress tick is merely stale until the next change.
            var ordered = new List<BuildingOp>(ops.Count);
            for (int pass = 0; pass < 4; pass++)
            {
                byte want = pass == 0 ? BuildingOp.OpRemove
                          : pass == 1 ? BuildingOp.OpComplete
                          : pass == 2 ? BuildingOp.OpCreate
                          : BuildingOp.OpProgress;
                for (int i = 0; i < ops.Count; i++)
                    if (ops[i].Op == want) ordered.Add(ops[i]);
            }
            // Any op kind not covered above (Adopted) still has to go out.
            for (int i = 0; i < ops.Count; i++)
            {
                byte k = ops[i].Op;
                if (k != BuildingOp.OpRemove && k != BuildingOp.OpComplete
                    && k != BuildingOp.OpCreate && k != BuildingOp.OpProgress)
                    ordered.Add(ops[i]);
            }
            if (ordered.Count <= MaxOpsPerMessage) return ordered;
            dropped = new List<BuildingOp>(
                ordered.GetRange(MaxOpsPerMessage, ordered.Count - MaxOpsPerMessage));
            ordered.RemoveRange(MaxOpsPerMessage, ordered.Count - MaxOpsPerMessage);
            return ordered;
        }

        public static Dictionary<string, WorldBuilding> Index(List<WorldBuilding> list)
        {
            var map = new Dictionary<string, WorldBuilding>();
            if (list == null) return map;
            for (int i = 0; i < list.Count; i++)
            {
                WorldBuilding item = list[i];
                if (item == null || string.IsNullOrEmpty(item.Key)) continue;
                map[item.Key] = item;
            }
            return map;
        }
    }
}
