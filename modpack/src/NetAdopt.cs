using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B adopts an existing city building - the vanilla "adapt" flow, which
    /// is how anyone gets a house, a clinic or a workshop (there is no build menu
    /// entry for city buildings; BuildingMenuCanvas routes AdoptBuilding to
    /// HandleStartAdaptation).
    ///
    /// Verified model (corpus):
    ///   AdaptController.StartFullAdapt(building, draft)      -> building.StartAdapt(draft)
    ///   Building.StartAdapt(draft) -> SetDraft + StateMachine.ChangeTo(Constructing)
    ///   ConstructingState.Enter -> InitializeBuildWork(_stockroomsController)
    /// So adoption lands on the *same* native construction work as a new site:
    /// vanilla cost, vanilla time, vanilla progress, vanilla completion. The only
    /// things that differ are the purse (B's) and the workers (B's).
    ///
    /// Full adaptation uses native eligibility; larger buildings retain the native
    /// partial and extra-adaptation geometry and work.
    /// </summary>
    public static class NetAdopt
    {
        public sealed class Claim
        {
            public int Handle;
            public object Building;
            public object Work;
            public string DraftId;
            public float X, Z;
            public int Builders;
            /// <summary>Seat that ordered the takeover; the tick only advances its own.</summary>
            public string Owner;
            public bool Extra;
        }

        public sealed class SaveData
        {
            public string Key, Owner, DraftId;
            public float X, Z;
            public bool Extra;
        }

        private static readonly List<Claim> Claims = new List<Claim>();
        private static readonly List<SaveData> PendingClaims = new List<SaveData>();
        private static readonly Dictionary<string, WeakReference> RestoreBuildings = new Dictionary<string, WeakReference>(StringComparer.Ordinal);
        private static readonly HashSet<string> DuplicateRestoreKeys = new HashSet<string>(StringComparer.Ordinal);
        private static bool _restoreIndexed;
        private static bool _restoreLegacyClaims;
        private static readonly Dictionary<string, BuildingOp> Completed = new Dictionary<string, BuildingOp>();
        private static readonly Dictionary<Type, MethodInfo> ExecuteCache =
            new Dictionary<Type, MethodInfo>();

        private static bool _bound;
        private static string _why = "not bound";
        private static int _nextHandle = 1;

        private static Type _buildingType;
        private static PropertyInfo _buildings;        // BuildingsController.Buildings
        private static MethodInfo _isStanding;         // Building.IsStanding()
        private static PropertyInfo _isClaimed;        // Structure.IsClaimedByPlayer
        private static PropertyInfo _canAdapt;         // Building.CanAdapt
        private static PropertyInfo _draft;            // Structure.Draft
        private static PropertyInfo _transform;
        private static PropertyInfo _position;
        private static MethodInfo _markClaimed;        // Structure.MarkAsClaimedByPlayer()
        private static MethodInfo _isDone;
        private static MethodInfo _getId;              // Structure.GetId()
        private static MethodInfo _canBeFullyAdapted;  // AdaptController.CanBeFullyAdapted
        private static MethodInfo _startFullAdapt;     // AdaptController.StartFullAdapt
        private static PropertyInfo _buildWork;
        private static PropertyInfo _progress;

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }
        public static int ClaimCount { get { return Claims.Count; } }

        /// <summary>Why the last peer claim could not be applied (null = applied).</summary>
        public static string LastApplyError { get; private set; }

        /// <summary>How far from B's marker a building may stand (metres).</summary>
        public static float Reach = 90f;

        public static bool Bind()
        {
            _why = "";
            try
            {
                _buildingType = ReflectionUtil.FindType("Gameplay.Buildings.Building");
                Type structure = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                if (_buildingType == null || structure == null)
                {
                    _why = "no Building type";
                    return false;
                }
                Type controller = ReflectionUtil.FindType("Controllers.BuildingsController");
                _buildings = controller == null ? null
                    : controller.GetProperty("Buildings", BindingFlags.Public | BindingFlags.Instance);
                _isStanding = _buildingType.GetMethod("IsStanding",
                    BindingFlags.Public | BindingFlags.Instance);
                _isClaimed = structure.GetProperty("IsClaimedByPlayer",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _markClaimed = structure.GetMethod("MarkAsClaimedByPlayer",
                    BindingFlags.Public | BindingFlags.Instance);
                _canAdapt = _buildingType.GetProperty("CanAdapt",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _draft = structure.GetProperty("Draft",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _buildWork = structure.GetProperty("BuildWork",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _isDone = structure.GetProperty("IsDone",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).GetGetMethod();
                _getId = structure.GetMethod("GetId", BindingFlags.Public | BindingFlags.Instance);

                Type adapt = ReflectionUtil.FindType("Controllers.AdaptController");
                if (adapt != null)
                {
                    _canBeFullyAdapted = adapt.GetMethod("CanBeFullyAdapted",
                        BindingFlags.Public | BindingFlags.Instance);
                    _startFullAdapt = adapt.GetMethod("StartFullAdapt",
                        BindingFlags.Public | BindingFlags.Instance);
                }
                Type work = ReflectionUtil.FindType(
                    "Gameplay.Units.Player.Workers.WorkSystem.WorkBase");
                if (work != null)
                    _progress = work.GetProperty("Progress", BindingFlags.Public | BindingFlags.Instance);

                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform", BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }

                _bound = _buildings != null && _isStanding != null && _canAdapt != null
                         && _startFullAdapt != null && _buildWork != null
                         && _transform != null && _position != null;
                if (!_bound) _why = "adoption spine incomplete";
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
            Claims.Clear();
            ExecuteCache.Clear();
            _nextHandle = 1;
            _why = "unbound";
        }

        public static void Reset()
        {
            Claims.Clear();
            PendingClaims.Clear();
            RestoreBuildings.Clear();
            DuplicateRestoreKeys.Clear();
            _restoreIndexed = false;
            _restoreLegacyClaims = false;
            Completed.Clear();
            _nextHandle = 1;
        }

        // ---------------------------------------------------------------- start

        /// <summary>
        /// Adopt the nearest building the vanilla cursor would accept for this
        /// blueprint. Null = work started; otherwise the refusal in plain words.
        /// </summary>
        public static string Start(string draftId, float x, float z, out int handle)
        {
            handle = 0;
            if (!_bound) return "接管未就绪：" + _why;
            if (!NetTreasury.Native) return "B 的钱包未就绪：" + NetTreasury.Unavailable;

            object draft;
            string draftError;
            object building;
            string findError;
            building = FindTarget(draftId, x, z, out draft, out draftError, out findError);
            if (building == null) return findError ?? draftError ?? "附近没有可接管的建筑";

            try
            {
                // Resolve before mutating: a missing controller used to be discovered
                // after the purse had already been injected, leaving a half-claimed
                // building the protocol knew nothing about.
                object adapt = GameBridge.Resolve("Controllers.AdaptController");
                if (adapt == null) return "接管失败：适配控制器不在场景里";
                if (!NetBuild.AttachPurse(building)) return "接管失败：钱包无法接入";
                if (!NetCoop.BindStructure(building, NetCoop.CurrentOwner)) return "接管失败：无法登记归属";
                _startFullAdapt.Invoke(adapt, new[] { building, draft });

                object work = _buildWork.GetValue(building, null);
                NetBuild.IsolateFromHost(work);

                var claim = new Claim
                {
                    Handle = _nextHandle++,
                    Building = building,
                    Work = work,
                    DraftId = draftId,
                    X = x,
                    Z = z,
                    Owner = NetCoop.CurrentOwner
                };
                Claims.Add(claim);
                handle = claim.Handle;
                ModPackLog.Info("adopting #" + claim.Handle + " " + draftId
                                + " at " + x.ToString("0") + "," + z.ToString("0"));
                return null;
            }
            catch (Exception e)
            {
                return "接管失败：" + e.Message;
            }
        }

        private static object FindTarget(string draftId, float x, float z,
                                         out object draft, out string draftError,
                                         out string findError)
        {
            draft = null;
            draftError = null;
            findError = null;
            try
            {
                Type datasType = ReflectionUtil.FindType("Data.Building.BuildingsDatas");
                PropertyInfo instance = datasType == null ? null
                    : datasType.GetProperty("Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object datas = instance == null ? null : instance.GetValue(null, null);
                MethodInfo byId = datasType == null ? null
                    : datasType.GetMethod("GetPlaceableObjectDraftById",
                        BindingFlags.Public | BindingFlags.Instance);
                draft = datas == null || byId == null ? null : byId.Invoke(datas, new object[] { draftId });
                if (draft == null)
                {
                    draftError = "目录里没有这个建筑";
                    return null;
                }

                object controller = GameBridge.Resolve("Controllers.BuildingsController");
                object adapt = GameBridge.Resolve("Controllers.AdaptController");
                if (controller == null || adapt == null)
                {
                    findError = "场景里没有建筑控制器";
                    return null;
                }
                IEnumerable list = _buildings.GetValue(controller, null) as IEnumerable;
                if (list == null)
                {
                    findError = "建筑列表为空";
                    return null;
                }

                object best = null;
                float bestDistance = Reach * Reach;
                foreach (object item in list)
                {
                    if (item == null) continue;
                    if (!_buildingType.IsInstanceOfType(item)) continue;
                    if (!(bool)_isStanding.Invoke(item, null)) continue;
                    if (_isClaimed != null && (bool)_isClaimed.GetValue(item, null)) continue;
                    if (_canAdapt != null && !(bool)_canAdapt.GetValue(item, null)) continue;
                    bool full = _canBeFullyAdapted == null
                                || (bool)_canBeFullyAdapted.Invoke(adapt, new[] { item });
                    if (!full) continue;                     // partial adapt is a drag flow
                    if (_draft.GetValue(item, null) == null) continue;

                    float bx, bz;
                    if (!PositionOf(item, out bx, out bz)) continue;
                    float dx = bx - x;
                    float dz = bz - z;
                    float distance = dx * dx + dz * dz;
                    if (distance > bestDistance) continue;
                    bestDistance = distance;
                    best = item;
                }
                if (best == null) findError = "附近没有可接管的建筑（或它太大，只能局部改造）";
                return best;
            }
            catch (Exception e)
            {
                findError = "找建筑失败：" + e.Message;
                return null;
            }
        }

        private static bool PositionOf(object building, out float x, out float z)
        {
            x = z = 0f;
            try
            {
                object transform = _transform.GetValue(building, null);
                object v = transform == null ? null : _position.GetValue(transform, null);
                if (v == null) return false;
                UnityEngine.Vector3 p = (UnityEngine.Vector3)v;
                x = p.x;
                z = p.z;
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static void CollectRecoveryAssetOwners(HashSet<string> owners)
        {
            foreach (Claim claim in Claims) if (claim != null) owners.Add(claim.Owner);
            foreach (SaveData claim in PendingClaims) if (claim != null) owners.Add(claim.Owner);
        }

        public static List<SaveData> ExportClaims()
        {
            if (_restoreLegacyClaims) return null;
            var result = new List<SaveData>();
            for (int i = 0; i < PendingClaims.Count; i++) result.Add(Copy(PendingClaims[i]));
            for (int i = 0; i < Claims.Count; i++)
            {
                Claim claim = Claims[i];
                if (!GameBridge.Alive(claim.Building)) continue;
                string key = _getId == null ? null : _getId.Invoke(claim.Building, null) as string;
                if (string.IsNullOrEmpty(key)) continue;
                result.Add(new SaveData { Key = key, Owner = claim.Owner, DraftId = claim.DraftId,
                    X = claim.X, Z = claim.Z, Extra = claim.Extra });
            }
            return result;
        }

        public static void ImportClaims(List<SaveData> records)
        {
            Claims.Clear(); PendingClaims.Clear(); RestoreBuildings.Clear();
            DuplicateRestoreKeys.Clear(); _restoreIndexed = false;
            _restoreLegacyClaims = records == null;
            if (records == null) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < records.Count; i++)
            {
                SaveData record = records[i];
                if (record == null || string.IsNullOrWhiteSpace(record.Key)
                    || string.IsNullOrWhiteSpace(record.Owner) || string.IsNullOrWhiteSpace(record.DraftId)
                    || float.IsNaN(record.X) || float.IsInfinity(record.X)
                    || float.IsNaN(record.Z) || float.IsInfinity(record.Z) || !keys.Add(record.Key))
                    throw new System.IO.InvalidDataException("Invalid native adaptation record");
                PendingClaims.Add(Copy(record));
            }
        }

        private static SaveData Copy(SaveData record)
        {
            return new SaveData { Key = record.Key, Owner = record.Owner, DraftId = record.DraftId,
                X = record.X, Z = record.Z, Extra = record.Extra };
        }

        private static object WorkFor(object building, bool extra)
        {
            return extra ? GameBridge.Member(building, "ExtraAdaptationWork")
                : _buildWork.GetValue(building, null);
        }

        private static void RestorePendingClaims()
        {
            if ((PendingClaims.Count == 0 && !_restoreLegacyClaims) || !WorldReady()) return;
            if (!_restoreIndexed)
            {
                object controller = GameBridge.Resolve("Controllers.BuildingsController");
                IEnumerable buildings = controller == null || _buildings == null ? null
                    : _buildings.GetValue(controller, null) as IEnumerable;
                if (buildings == null || _getId == null) return;
                foreach (object building in buildings)
                {
                    if (!GameBridge.Alive(building)) continue;
                    string key = _getId.Invoke(building, null) as string;
                    if (string.IsNullOrEmpty(key)) continue;
                    if (RestoreBuildings.ContainsKey(key)) DuplicateRestoreKeys.Add(key);
                    else RestoreBuildings[key] = new WeakReference(building);
                }
                _restoreIndexed = true;
            }
            if (_restoreLegacyClaims)
            {
                string host = NetBases.HostSeat ?? "p0";
                foreach (KeyValuePair<string, WeakReference> entry in RestoreBuildings)
                {
                    if (DuplicateRestoreKeys.Contains(entry.Key)) continue;
                    object building = entry.Value.Target;
                    if (!GameBridge.Alive(building)) continue;
                    string owner = NetCoop.StructureOwner(entry.Key);
                    // Native host construction already has its own scheduler and purse.
                    if (string.IsNullOrEmpty(owner) || owner == host || owner == "host") continue;
                    bool extra = object.Equals(GameBridge.Member(building, "IsExtraAdapting"), true);
                    if (!extra && !object.Equals(GameBridge.Member(building, "IsConstructing"), true)) continue;
                    string draft = GameBridge.Member(_draft.GetValue(building, null), "Id") as string;
                    float x, z;
                    if (string.IsNullOrEmpty(draft) || !NetPick.PositionOf(building, out x, out z)) continue;
                    PendingClaims.Add(new SaveData { Key = entry.Key, Owner = owner, DraftId = draft,
                        X = x, Z = z, Extra = extra });
                }
                _restoreLegacyClaims = false;
            }
            for (int i = PendingClaims.Count - 1; i >= 0; i--)
            {
                SaveData record = PendingClaims[i];
                if (DuplicateRestoreKeys.Contains(record.Key)) continue;
                WeakReference reference;
                object building = RestoreBuildings.TryGetValue(record.Key, out reference) ? reference.Target : null;
                if (!GameBridge.Alive(building)) { PendingClaims.RemoveAt(i); continue; }
                string owner = NetCoop.StructureOwner(record.Key);
                if (!string.IsNullOrEmpty(owner) && owner != record.Owner) continue;
                string keep = NetCoop.CurrentOwner;
                try
                {
                    NetCoop.Enter(record.Owner);
                    if (!NetTreasury.Native || !NetCoop.BindStructure(building, record.Owner)) continue;
                    object work = WorkFor(building, record.Extra);
                    if (work == null && !object.Equals(_isDone.Invoke(building, null), true)) continue;
                    if (!NetBuild.AttachPurse(building)) continue;
                    NetBuild.IsolateFromHost(work);
                    Claims.Add(new Claim { Handle = _nextHandle++, Building = building, Work = work,
                        DraftId = record.DraftId, Owner = record.Owner, X = record.X, Z = record.Z, Extra = record.Extra });
                    PendingClaims.RemoveAt(i);
                }
                catch (Exception e) { ModPackLog.Warn("native adaptation restore: " + e.Message); }
                finally { NetCoop.Enter(keep); }
            }
        }

        private static bool WorldReady()
        {
            Type initializer = ReflectionUtil.FindType("ZenjectExtensions.Installers.GameInitializer");
            FieldInfo started = initializer == null ? null : initializer.GetField("IsGameStarted", BindingFlags.Public | BindingFlags.Static);
            if (started == null || !object.Equals(started.GetValue(null), true)) return false;
            Type save = ReflectionUtil.FindType("SaveHandler") ?? ReflectionUtil.FindType("Ifz.SaveHandler");
            PropertyInfo loading = save == null ? null : save.GetProperty("LoadingData", BindingFlags.Public | BindingFlags.Static);
            FieldInfo loadingField = save == null ? null : save.GetField("LoadingData", BindingFlags.Public | BindingFlags.Static);
            return object.Equals(loading == null ? (loadingField == null ? null : loadingField.GetValue(null))
                : loading.GetValue(null, null), false);
        }

        // ----------------------------------------------------------------- tick

        /// <summary>
        /// B's builders work the claims. Finishing one produces the op the peer
        /// needs to flip the same building in its own world.
        /// </summary>
        public static List<BuildingOp> Tick(float dt)
        {
            var finished = new List<BuildingOp>();
            if (!_bound) return finished;
            RestorePendingClaims();
            if (Claims.Count == 0) return finished;
            // One pass for every seat: the old per-seat call filtered other seats' rows but
            // still walked the whole list once per seat, so an 8-seat room scanned it 8x.
            for (int i = Claims.Count - 1; i >= 0; i--)
            {
                Claim claim = Claims[i];
                string keep = NetCoop.CurrentOwner;
                try
                {
                    NetCoop.Enter(claim.Owner);
                    if (claim.Work == null) claim.Work = WorkFor(claim.Building, claim.Extra);
                    if (claim.Work == null || (bool)_isDone.Invoke(claim.Building, null))
                    {
                        if (!Finish(claim)) continue;
                        Claims.RemoveAt(i);
                        string key = _getId == null ? null
                            : _getId.Invoke(claim.Building, null) as string;
                        if (!string.IsNullOrEmpty(key))
                        {
                            float partial, length, rotation; bool horizontal;
                            NetBasesPatches.ReadGeometry(claim.Building, out partial, out horizontal, out length, out rotation);
                            var op = new BuildingOp
                            {
                                Op = BuildingOp.OpAdopted, Key = key, DraftId = claim.DraftId,
                                Partial = partial, Horizontal = horizontal, Length = length, Rotation = rotation
                            };
                            if (Remember(op)) finished.Add(op);
                        }
                        continue;
                    }
                    if (NetPopulation.Authoritative) continue;
                    object[] builders = NetBuild.BuilderSource == null
                        ? null : NetBuild.BuilderSource(claim.X, claim.Z);
                    claim.Builders = builders == null ? 0 : builders.Length;
                    if (claim.Builders == 0) continue;
                    for (int b = 0; b < builders.Length; b++)
                        Execute(claim.Work, builders[b]);
                }
                catch (Exception)
                {
                    Claims.RemoveAt(i);
                }
                finally { NetCoop.Enter(keep); }
            }
            return finished;
        }

        private static bool Finish(Claim claim)
        {
            try
            {
                if (!NetBuild.CompleteOwnedStructure(claim.Building)) return false;
                bool claimed = _isClaimed != null && (bool)_isClaimed.GetValue(claim.Building, null);
                if (!claimed && _markClaimed != null) _markClaimed.Invoke(claim.Building, null);
                if (!NetCoop.TryRegisterCompletedStructure(claim.Building, claim.Owner, NetPatches.WorldAuthority))
                    ModPackLog.Warn("adopt completed but ordinary territory registration was refused: " + claim.DraftId);
                ModPackLog.Info("adopted " + claim.DraftId + " (#" + claim.Handle + ")");
                return true;
            }
            catch (Exception e) { ModPackLog.Warn("adopt finish: " + e.Message); return false; }
        }

        public static List<BuildingOp> CompletedSnapshot()
        {
            var result = new List<BuildingOp>();
            if (!_bound || _buildings == null || _draft == null || _isClaimed == null || _isDone == null) return result;
            object controller = GameBridge.Resolve("Controllers.BuildingsController");
            IEnumerable buildings = controller == null ? null : _buildings.GetValue(controller, null) as IEnumerable;
            if (buildings == null) return result;
            foreach (object building in buildings)
            {
                if (building == null) continue;
                try
                {
                    if (!(bool)_isClaimed.GetValue(building, null) || !(bool)_isDone.Invoke(building, null)) continue;
                    string key = _getId.Invoke(building, null) as string;
                    string draft = GameBridge.Member(_draft.GetValue(building, null), "Id") as string;
                    if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(draft)) continue;
                    if (NetCoop.OwnerOfStructure(building) == null && NetBases.HostSeat != null)
                        NetCoop.BindStructure(building, NetBases.HostSeat);
                    string owner = NetCoop.OwnerOfStructure(building) ?? NetBases.HostSeat;
                    if (!string.IsNullOrEmpty(owner))
                        NetCoop.TryRegisterCompletedStructure(building, owner, true);
                    float partial, length, rotation; bool horizontal;
                    NetBasesPatches.ReadGeometry(building, out partial, out horizontal, out length, out rotation);
                    result.Add(new BuildingOp { Op = BuildingOp.OpAdopted, Key = key, DraftId = draft,
                        Partial = partial, Horizontal = horizontal, Length = length, Rotation = rotation });
                }
                catch (Exception e) { ModPackLog.VerboseInfo("city building snapshot: " + e.Message); }
            }
            return result;
        }

        private static bool Remember(BuildingOp op)
        {
            BuildingOp old;
            bool changed = !Completed.TryGetValue(op.Key, out old) || old.DraftId != op.DraftId
                || Math.Abs(old.Partial-op.Partial) > 0.001f || old.Horizontal != op.Horizontal
                || Math.Abs(old.Length-op.Length) > 0.001f || Math.Abs(old.Rotation-op.Rotation) > 0.001f;
            if (changed) Completed[op.Key] = op;
            return changed;
        }

        public static List<BuildingOp> CompletedChanges()
        {
            var result = new List<BuildingOp>();
            foreach (BuildingOp op in CompletedSnapshot()) if (Remember(op)) result.Add(op);
            return result;
        }

        private static void Execute(object work, object worker)
        {
            if (work == null || worker == null) return;
            Type t = work.GetType();
            MethodInfo execute;
            if (!ExecuteCache.TryGetValue(t, out execute))
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (m.Name != "Execute") continue;
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length != 1) continue;
                    if (!ps[0].ParameterType.IsAssignableFrom(worker.GetType())) continue;
                    execute = m;
                    break;
                }
                ExecuteCache[t] = execute;
            }
            if (execute != null) execute.Invoke(work, new[] { worker });
        }

        // -------------------------------------------------------- partial adapt

        private static bool _partialBound;
        private static FieldInfo _materialField;       // Building.BuildingMaterialChanger
        private static PropertyInfo _partialProp;      // Building.PartialBuildingHandler
        private static MethodInfo _setStyle;           // MaterialChanger.SetAdaptationStyle(enum)
        private static MethodInfo _setProgress;        // MaterialChanger.SetShowingAdaptationProgress
        private static MethodInfo _setCompleted;       // MaterialChanger.SetAdaptationCompleted
        private static MethodInfo _setTarget;          // PartialHandler.SetTargetValue(float)
        private static MethodInfo _startAdapt;         // Building.StartAdapt(draft)
        private static MethodInfo _startExtraAdapt;    // Building.StartExtraAdapt()

        /// <summary>
        /// Resolve the partial-adaptation spine. All of these are the same calls the game
        /// makes in AdaptController.StartFullAdapt / HandleOnDeselect, so replicating them
        /// keeps the site, the cost and the progress native.
        /// </summary>
        private static bool BindPartial()
        {
            if (_partialBound) return _materialField != null;
            _partialBound = true;
            Type building = _buildingType ?? ReflectionUtil.FindType("Gameplay.Buildings.Building");
            if (building == null) return false;
            _materialField = building.GetField("BuildingMaterialChanger",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _partialProp = building.GetProperty("PartialBuildingHandler",
                BindingFlags.Public | BindingFlags.Instance);
            _startAdapt = building.GetMethod("StartAdapt", BindingFlags.Public | BindingFlags.Instance);
            _startExtraAdapt = building.GetMethod("StartExtraAdapt",
                BindingFlags.Public | BindingFlags.Instance);

            Type material = _materialField == null ? null : _materialField.FieldType;
            if (material != null)
            {
                _setStyle = material.GetMethod("SetAdaptationStyle",
                    BindingFlags.Public | BindingFlags.Instance);
                _setProgress = material.GetMethod("SetShowingAdaptationProgress",
                    BindingFlags.Public | BindingFlags.Instance);
                _setCompleted = material.GetMethod("SetAdaptationCompleted",
                    BindingFlags.Public | BindingFlags.Instance);
            }
            Type handler = _partialProp == null ? null : _partialProp.PropertyType;
            if (handler != null)
                _setTarget = handler.GetMethod("SetTargetValue",
                    BindingFlags.Public | BindingFlags.Instance);

            return _materialField != null && _partialProp != null && _setTarget != null
                   && _startAdapt != null && _setStyle != null;
        }

        /// <summary>Is a partial adaptation something this build can carry out?</summary>
        /// <summary>Takeovers a seat still has in flight (diagnostics, regression).</summary>
        public static int PendingFor(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            int n = 0;
            for (int i = 0; i < Claims.Count; i++)
                if (Claims[i] != null && Claims[i].Owner == owner) n++;
            return n;
        }

        public static bool PartialReady { get { return BindPartial(); } }

        /// <summary>
        /// Start the same partial adaptation the guest just dragged, on this machine.
        /// Mirrors AdaptController.StartFullAdapt (BuildingMaterialChanger + SetTargetValue)
        /// and then HandleOnDeselect's commit (StartAdapt / StartExtraAdapt), with the
        /// value the player dragged instead of 1.
        /// </summary>
        public static string StartPartial(string buildingId, string draftId, bool horizontal,
                                          float value, bool extra, float length = 0f, float rotation = 0f)
        {
            if (!_bound) return "接管未就绪：" + _why;
            if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f || value > 1f
                || !NetBasesPatches.ValidGeometry(length, rotation)) return "改造面积或方向无效";
            if (!BindPartial()) return "局部改造接口缺失";
            if (string.IsNullOrEmpty(buildingId)) return "没有目标建筑";
            object building = FindLocalById(buildingId);
            if (building == null) return "本机找不到这栋楼";
            object draft = DraftById(draftId);
            if (draft == null) return "没有这个蓝图";
            string owner = NetCoop.OwnerOfStructure(building);
            if (owner != null && owner != NetCoop.CurrentOwner) return "这栋建筑属于其他玩家";
            PropertyInfo can = building.GetType().GetProperty(extra ? "CanExtraAdapt" : "CanAdapt");
            if (can == null || !(bool)can.GetValue(building, null)) return "这栋建筑当前不能改造";
            if (extra && owner != NetCoop.CurrentOwner) return "只能追加改造自己的建筑";
            for (int i = 0; i < Claims.Count; i++)
                if (ReferenceEquals(Claims[i].Building, building)) return "这栋建筑已经在改造中";
            if (!NetTreasury.Native) return "独立库房尚未就绪";

            if (value < 0.05f) value = 0.05f;
            if (value > 0.99f) value = 0.99f;

            try
            {
                if (!NetCoop.BindStructure(building, NetCoop.CurrentOwner)) return "局部改造无法登记归属";
                if (!NetBuild.AttachPurse(building)) return "无法接入改造使用的库房";
                object material = _materialField.GetValue(building);
                if (material == null) return "没有材质组件";
                ParameterInfo[] styleParams = _setStyle.GetParameters();
                if (styleParams.Length != 1 || !styleParams[0].ParameterType.IsEnum)
                    return "改造样式接口不对";
                object style = Enum.Parse(styleParams[0].ParameterType,
                    horizontal ? "Horizontal" : "Vertical");
                _setStyle.Invoke(material, new[] { style });
                NetBasesPatches.ApplyGeometry(building, length, rotation);
                if (_setProgress != null) _setProgress.Invoke(material, new object[] { true });
                if (_setCompleted != null) _setCompleted.Invoke(material, new object[] { false });

                object handler = _partialProp.GetValue(building, null);
                if (handler == null) return "没有局部改造组件";
                _setTarget.Invoke(handler, new object[] { value });

                if (extra)
                {
                    if (_startExtraAdapt == null) return "这台版本不支持追加改造";
                    _startExtraAdapt.Invoke(building, null);
                }
                else
                {
                    _startAdapt.Invoke(building, new[] { draft });
                }
                object work = extra ? GameBridge.Member(building, "ExtraAdaptationWork")
                    : _buildWork.GetValue(building, null);
                if (work == null) return "原生改造没有创建施工任务";
                NetBuild.IsolateFromHost(work);
                float x, z;
                if (!NetPick.PositionOf(building, out x, out z)) return "无法取得工地位置";
                Claims.Add(new Claim { Handle = _nextHandle++, Building = building, Work = work,
                    DraftId = draftId, Owner = NetCoop.CurrentOwner, X = x, Z = z, Extra = extra });
                ModPackLog.Info("partial adapt: " + draftId + " at " + value.ToString("0.00")
                                + (extra ? " (extra)" : ""));
                return null;
            }
            catch (Exception e)
            {
                return "局部改造失败：" + e.Message;
            }
        }

        // ------------------------------------------------------- peer's side

        /// <summary>
        /// Apply an adoption the peer reported: the local copy of that building is
        /// adapted through the native call, so both screens show the same house.
        /// </summary>
        public static bool ApplyAdopted(string key, string draftId, float partial = 1f,
            bool horizontal = false, float length = 0f, float rotation = 0f)
        {
            LastApplyError = null;
            if (!_bound) { LastApplyError = "接管未就绪：" + _why; return false; }
            if (string.IsNullOrEmpty(key)) { LastApplyError = "没有目标建筑"; return false; }
            object building = FindLocalById(key);
            if (building == null) { LastApplyError = "本机找不到这栋楼"; return false; }
            object draft = DraftById(draftId);
            if (draft == null) { LastApplyError = "没有这个蓝图"; return false; }
            string keep = NetCoop.CurrentOwner;
            try
            {
                string owner = NetCoop.OwnerOfStructure(building) ?? NetBases.HostSeat ?? "p0";
                NetCoop.Enter(owner);
                object purse = NetEconomy.PurseFor(owner);
                if (purse != null) NetEconomy.BindStructure(building, purse);
                else if (NetEconomy.Active != null && NetEconomy.Active())
                { LastApplyError = "建筑主人的库房尚未就绪"; return false; }
                float current, currentLength, currentRotation; bool currentHorizontal;
                NetBasesPatches.ReadGeometry(building, out current, out currentHorizontal,
                    out currentLength, out currentRotation);
                bool matches = (bool)_isDone.Invoke(building, null)
                    && string.Equals(GameBridge.Member(_draft.GetValue(building, null), "Id") as string, draftId,
                        StringComparison.Ordinal)
                    && Math.Abs(current-partial) < 0.001f && currentHorizontal == horizontal
                    && Math.Abs(currentLength-length) < 0.001f && Math.Abs(currentRotation-rotation) < 0.001f;
                if (matches) return true;
                MethodInfo adapt = building.GetType().GetMethod("AdaptImmediately",
                    BindingFlags.Public | BindingFlags.Instance);
                if (adapt == null) return false;
                NetBasesPatches.ApplyGeometry(building, length, rotation);
                ParameterInfo[] ps = adapt.GetParameters();
                object[] args = new object[ps.Length];
                args[0] = draft;
                for (int i = 1; i < ps.Length; i++)
                    args[i] = ps[i].ParameterType.IsValueType
                        ? Activator.CreateInstance(ps[i].ParameterType) : null;
                if (ps.Length > 1) args[1] = Enum.Parse(ps[1].ParameterType, horizontal ? "Horizontal" : "Vertical");
                if (ps.Length > 2) args[2] = partial;
                if (ps.Length > 3) args[3] = true;
                if (ps.Length > 4) args[4] = true;                                    // force
                adapt.Invoke(building, args);
                if (!(bool)_isDone.Invoke(building, null))
                { LastApplyError = "原生建筑改造未完成"; return false; }
                if (purse != null) NetEconomy.BindStructure(building, purse);
                // the guest's own copy must stop offering the same house, exactly like
                // the host's copy does when it finishes the claim
                bool claimed = _isClaimed != null && (bool)_isClaimed.GetValue(building, null);
                if (!claimed && _markClaimed != null) _markClaimed.Invoke(building, null);
                return true;
            }
            catch (Exception e)
            {
                LastApplyError = e.Message;
                ModPackLog.Warn("adopt apply: " + e.Message);
                return false;
            }
            finally { NetCoop.Enter(keep); }
        }

        private static object FindLocalById(string key)
        {
            try
            {
                object controller = GameBridge.Resolve("Controllers.BuildingsController");
                IEnumerable list = controller == null ? null
                    : _buildings.GetValue(controller, null) as IEnumerable;
                if (list == null) return null;
                foreach (object item in list)
                {
                    if (item == null) continue;
                    if (_getId == null) continue;
                    string id = _getId.Invoke(item, null) as string;
                    if (id == key) return item;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static object DraftById(string draftId)
        {
            try
            {
                Type datasType = ReflectionUtil.FindType("Data.Building.BuildingsDatas");
                PropertyInfo instance = datasType.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object datas = instance.GetValue(null, null);
                MethodInfo byId = datasType.GetMethod("GetPlaceableObjectDraftById",
                    BindingFlags.Public | BindingFlags.Instance);
                return datas == null ? null : byId.Invoke(datas, new object[] { draftId });
            }
            catch (Exception) { return null; }
        }

        // --------------------------------------------------------- presentation

        public static string Line()
        {
            if (Claims.Count == 0) return "";
            Claim claim = Claims[0];
            float progress = 0f;
            try
            {
                if (claim.Work != null && _progress != null)
                    progress = Convert.ToSingle(_progress.GetValue(claim.Work, null));
            }
            catch (Exception) { }
            string name = claim.DraftId ?? "";
            if (name.StartsWith("bld_")) name = name.Substring(4);
            return "接管 " + name + " " + (int)Math.Round(progress * 100f) + "%　在场 "
                   + claim.Builders + " 人"
                   + (Claims.Count > 1 ? "　另有 " + (Claims.Count - 1) + " 处" : "");
        }
    }
}
