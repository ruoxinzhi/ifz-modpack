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
            internal string Key;
            internal NativeMutation Before;
            internal bool ReportedFailure;
            internal bool Recovering;
            internal int RecoveryAttempts;
            internal float RetryAt;
        }

        public sealed class SaveData
        {
            public string Key, Owner, DraftId;
            public float X, Z;
            public bool Extra;
            public RecoveryData Recovery;
        }

        public sealed class RecoveryData
        {
            public string State, DraftId, Owner, Style;
            public bool Claimed, Done, RestoreState;
            public float? Target, Partial, Length, Rotation, Volume;
            public int? Capacity;
        }

        private static readonly List<Claim> Claims = new List<Claim>();
        private static readonly List<SaveData> PendingClaims = new List<SaveData>();
        private static readonly Dictionary<string, WeakReference> RestoreBuildings = new Dictionary<string, WeakReference>(StringComparer.Ordinal);
        private static readonly HashSet<string> DuplicateRestoreKeys = new HashSet<string>(StringComparer.Ordinal);
        private static bool _restoreIndexed;
        private static bool _restoreLegacyClaims;
        private static readonly Dictionary<string, BuildingOp> Completed = new Dictionary<string, BuildingOp>();
        private static readonly List<BuildingOp> CompletedOnce = new List<BuildingOp>();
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
            Reset();
            ExecuteCache.Clear();
            _nextHandle = 1;
            _why = "unbound";
        }

        public static void Reset()
        {
            for (int i = 0; i < Claims.Count; i++) if (Claims[i].Recovering) HideRecovery(Claims[i]);
            Claims.Clear();
            PendingClaims.Clear();
            RestoreBuildings.Clear();
            DuplicateRestoreKeys.Clear();
            _restoreIndexed = false;
            _restoreLegacyClaims = false;
            Completed.Clear();
            CompletedOnce.Clear();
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

            NativeMutation before = null;
            try
            {
                // Resolve before mutating: a missing controller used to be discovered
                // after the purse had already been injected, leaving a half-claimed
                // building the protocol knew nothing about.
                object adapt = GameBridge.Resolve("Controllers.AdaptController");
                if (adapt == null) return "接管失败：适配控制器不在场景里";
                before = new NativeMutation(building, NetCoop.CurrentOwner);
                if (!NetBuild.AttachPurse(building)) throw new InvalidOperationException("钱包无法接入");
                if (!NetCoop.BindStructure(building, NetCoop.CurrentOwner)) throw new InvalidOperationException("无法登记归属");
                _startFullAdapt.Invoke(adapt, new[] { building, draft });
                handle = TrackStarted(building, draftId, x, z, false, before);
                if (handle == 0) throw new InvalidOperationException("原生改造没有创建有效施工任务");
                return null;
            }
            catch (Exception e)
            {
                // Native presentation callbacks run after the work was created. A live
                // native job is committed work, even if deselection or logging then failed.
                if (before != null && handle == 0)
                {
                    try { handle = TrackStarted(building, draftId, x, z, false, before); }
                    catch (Exception status) { ModPackLog.Warn("adopt start status: " + Detail(status)); }
                    if (handle != 0)
                    { ModPackLog.Warn("adopt started; native completion callback failed: " + Detail(e)); return null; }
                }
                return StartFailure(before, "接管失败：", e, draftId, x, z, false);
            }
        }

        private static int TrackStarted(object building, string draftId, float x, float z, bool extra, NativeMutation before)
        {
            object work = WorkFor(building, extra);
            if (work == null || !(ReadFlag(building, extra ? "IsExtraAdapting" : "IsConstructing")
                || ReadFlag(building, "IsDone") && ReadFlag(work, "IsDone"))) return 0;
            for (int i = 0; i < Claims.Count; i++)
                if (ReferenceEquals(Claims[i].Building, building)) return Claims[i].Handle;
            NetBuild.IsolateFromHost(work);
            var claim = new Claim { Handle = _nextHandle++, Building = building, Work = work, DraftId = draftId,
                X = x, Z = z, Extra = extra, Owner = NetCoop.CurrentOwner, Before = before,
                Key = before == null ? NetHeadquarters.Key(building) : before.Key };
            Claims.Add(claim);
            ModPackLog.Info("adopting #" + claim.Handle + " " + draftId + " at " + x.ToString("0") + "," + z.ToString("0"));
            return claim.Handle;
        }

        internal static string StartFailure(NativeMutation before, string prefix, Exception error,
            string draftId, float x, float z, bool extra)
        {
            if (before != null)
                try { before.Restore(); }
                catch (Exception rollback)
                {
                    ModPackLog.Warn("adoption rollback failed: " + Detail(rollback));
                    RetainRecovery(before, draftId, x, z, extra);
                    return prefix + Detail(error) + "；原建筑恢复暂未完成，已保留恢复任务";
                }
            return prefix + Detail(error);
        }

        private static void RetainRecovery(NativeMutation before, string draftId, float x, float z, bool extra)
        {
            for (int i = 0; i < Claims.Count; i++)
                if (ReferenceEquals(Claims[i].Building, before.Building)) return;
            Claims.Add(new Claim { Handle = _nextHandle++, Building = before.Building, Owner = before.Owner,
                Key = before.Key, DraftId = draftId, X = x, Z = z, Extra = extra, Before = before, Recovering = true });
            NetCoop.MarkDirty();
        }

        private static string RecoveryAction(Claim claim) { return "adoption_recovery_" + claim.Handle; }
        private static void HideRecovery(Claim claim) { RecoveryTaskRegistry.Remove(RecoveryAction(claim)); }
        private static void ShowRecovery(Claim claim)
        {
            const string message = "这栋建筑的改造恢复暂未完成，进度已经保留，可点击重试恢复。";
            ModPackHud.SetStatus(message, 20f);
            RecoveryTaskRegistry.Register(RecoveryAction(claim), "重试建筑恢复",
                "重试恢复已保留的建筑原生状态；恢复成功后会移除这条任务。", delegate
            {
                if (!Claims.Contains(claim)) return;
                claim.RecoveryAttempts = 0; claim.RetryAt = 0f; claim.ReportedFailure = false;
                HideRecovery(claim);
            });
        }

        private static string Detail(Exception error)
        { return (error is TargetInvocationException && error.InnerException != null ? error.InnerException : error).Message; }

        private static bool ReadFlag(object target, string name)
        {
            if (target == null) return false;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            PropertyInfo property = target.GetType().GetProperty(name, flags);
            return property != null && object.Equals(property.GetValue(target, null), true);
        }

        // A city building is an existing world object. A failed claim must restore its
        // native state/dependencies, rather than destroying it like a new placed prefab.
        internal sealed class NativeMutation
        {
            private const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            private readonly object _building, _machine, _state, _draft, _handler, _material;
            private readonly string _owner, _previousOwner;
            private readonly bool _claimed, _done;
            private readonly RecoveryData _recovery;
            private readonly FieldInfo _volumeField;
            private readonly object _volume, _storage, _capacity;
            private bool _restoreState;
            private readonly List<object[]> _bindings = new List<object[]>();
            private readonly object _target, _partial, _style, _length, _rotation;
            internal readonly string Key;
            internal object Building { get { return _building; } }
            internal string Owner { get { return _owner; } }

            internal NativeMutation(object building, string owner) : this(building, owner, null) { }

            internal NativeMutation(object building, string owner, RecoveryData recovery)
            {
                _building = building; _owner = owner; Key = NetHeadquarters.Key(building);
                _recovery = recovery;
                _previousOwner = recovery == null ? NetCoop.OwnerOfStructure(building) : recovery.Owner;
                _machine = GameBridge.Member(building, "StateMachine");
                _state = GameBridge.Member(GameBridge.Member(_machine, "CurrentState"), "StateType");
                _draft = GameBridge.Member(building, "Draft");
                _claimed = ReadFlag(building, "IsClaimedByPlayer"); _done = ReadFlag(building, "IsDone");
                _handler = GameBridge.Member(building, "PartialBuildingHandler");
                _material = GameBridge.Member(building, "BuildingMaterialChanger");
                _target = GameBridge.Member(_handler, "TargetValue");
                _partial = GameBridge.Member(_handler, "CurrentPartialValue");
                _style = GameBridge.Member(_handler, "AdaptationStyle");
                _length = GameBridge.Member(_handler, "Lenght"); _rotation = GameBridge.Member(_handler, "Rotation");
                for (Type type = building.GetType(); type != null && _volumeField == null; type = type.BaseType)
                    _volumeField = type.GetField("_volume", Fields | BindingFlags.DeclaredOnly);
                _volume = _volumeField == null ? null : _volumeField.GetValue(building);
                _storage = GameBridge.Member(building, "StructureResourceContainer");
                _capacity = GameBridge.Member(_storage, "Capacity");
                if (recovery != null)
                {
                    if (_state == null) throw new InvalidOperationException("原生建筑状态尚未就绪");
                    _state = _state.GetType().IsEnum ? Enum.Parse(_state.GetType(), recovery.State) : (object)recovery.State;
                    _draft = string.Equals(GameBridge.Member(_draft, "Id") as string, recovery.DraftId, StringComparison.Ordinal)
                        ? _draft : string.IsNullOrEmpty(recovery.DraftId) ? null : DraftById(recovery.DraftId);
                    _claimed = recovery.Claimed; _done = recovery.Done;
                    _target = recovery.Target.HasValue ? (object)recovery.Target.Value : null;
                    _partial = recovery.Partial.HasValue ? (object)recovery.Partial.Value : null;
                    _length = recovery.Length.HasValue ? (object)recovery.Length.Value : null;
                    _rotation = recovery.Rotation.HasValue ? (object)recovery.Rotation.Value : null;
                    _volume = recovery.Volume.HasValue ? (object)recovery.Volume.Value : null;
                    _capacity = recovery.Capacity.HasValue ? (object)recovery.Capacity.Value : null;
                    _restoreState = recovery.RestoreState;
                    if (_style != null && _style.GetType().IsEnum && !string.IsNullOrEmpty(recovery.Style))
                        _style = Enum.Parse(_style.GetType(), recovery.Style);
                    return;
                }
                object purse = NetTreasury.Purse;
                if (purse == null) throw new InvalidOperationException("独立库房尚未就绪");
                CaptureConsumer(building, purse.GetType());
                object states = GameBridge.Member(_machine, "_structureStates");
                IDictionary dictionary = states as IDictionary;
                IEnumerable values = dictionary == null ? states as IEnumerable : dictionary.Values;
                if (values != null) foreach (object state in values) CaptureConsumer(state, purse.GetType());
                foreach (string member in new[] { "ProductionWork", "BuildWork", "ExtraAdaptationWork",
                    "RepairWork", "DefenseWork", "CollectingWork", "ForesterWork", "SawmillWork",
                    "ResearchWork", "ForecastWork", "HandymanWork", "CurrentWork" })
                    CaptureConsumer(GameBridge.Member(building, member), purse.GetType());
            }

            private void CaptureConsumer(object consumer, Type purseType)
            {
                CaptureFields(consumer, purseType);
                foreach (string name in new[] { "_resourcesDispatcher", "ResourcesDispatcher" })
                    CaptureFields(GameBridge.Member(consumer, name), purseType);
            }
            private void CaptureFields(object target, Type purseType)
            {
                if (target == null) return;
                for (Type type = target.GetType(); type != null && type != typeof(object); type = type.BaseType)
                    foreach (FieldInfo field in type.GetFields(Fields | BindingFlags.DeclaredOnly))
                    {
                        if (field.FieldType != purseType) continue;
                        bool present = false;
                        for (int i = 0; i < _bindings.Count; i++)
                            if (ReferenceEquals(_bindings[i][0], target) && Equals(_bindings[i][1], field)) { present = true; break; }
                        if (!present) _bindings.Add(new object[] { target, field, field.GetValue(target) });
                    }
            }

            internal void Restore()
            {
                if (!GameBridge.Alive(_building))
                { if (_previousOwner == null) NetCoop.ForgetStructure(Key, _owner); return; }
                object restoredPurse = null;
                if (_recovery != null)
                {
                    restoredPurse = _previousOwner == null ? GameBridge.Stockrooms() : NetEconomy.PurseFor(_previousOwner);
                    if (restoredPurse == null) throw new InvalidOperationException("原有库房尚未就绪，暂不能恢复建筑");
                }
                object current = GameBridge.Member(GameBridge.Member(_machine, "CurrentState"), "StateType");
                if (_volume != null && _volumeField != null) _volumeField.SetValue(_building, _volume);
                if (_state != null && (_restoreState || !Equals(_state, current)))
                {
                    MethodInfo change = _machine.GetType().GetMethod("ChangeTo", Fields, null,
                        new[] { _state.GetType(), typeof(bool) }, null);
                    if (change == null) throw new MissingMethodException("原生建筑状态恢复接口缺失");
                    _restoreState = true;
                    change.Invoke(_machine, new[] { _state, (object)false });
                    _restoreState = false;
                }
                if (_draft != null && !ReferenceEquals(_draft, GameBridge.Member(_building, "Draft")))
                {
                    MethodInfo setDraft = _building.GetType().GetMethod("SetDraft", Fields);
                    if (setDraft == null) throw new MissingMethodException("原生建筑蓝图恢复接口缺失");
                    setDraft.Invoke(_building, new[] { _draft });
                }
                if (_capacity != null)
                {
                    MethodInfo setCapacity = _storage.GetType().GetMethod("SetCapacity", Fields, null,
                        new[] { typeof(int), typeof(bool) }, null);
                    if (setCapacity == null) throw new MissingMethodException("原生建筑容量恢复接口缺失");
                    if (object.Equals(setCapacity.Invoke(_storage, new[] { _capacity, (object)false }), false))
                        throw new InvalidOperationException("原有建筑容量暂不能恢复");
                }
                foreach (object[] binding in _bindings) ((FieldInfo)binding[1]).SetValue(binding[0], binding[2]);
                if (restoredPurse != null && !NetEconomy.BindStructure(_building, restoredPurse))
                    throw new InvalidOperationException("未能恢复原有建筑库房");
                RestoreValue(_handler, "SetTargetValue", _target);
                RestoreValue(_handler, "SetCurrentPartialValue", _partial);
                RestoreValue(_material, "SetAdaptationStyle", _style);
                RestoreValue(_material, "SetLength", _length); RestoreValue(_material, "SetRotation", _rotation);
                RestoreValue(_material, "SetAdaptationValue", _partial);
                RestoreValue(_material, "SetShowingAdaptationProgress", false);
                RestoreValue(_material, "SetAdaptationCompleted", _done);
                if (_claimed != ReadFlag(_building, "IsClaimedByPlayer"))
                {
                    MethodInfo mark = _building.GetType().GetMethod(_claimed ? "MarkAsClaimedByPlayer" : "MarkAsUnclaimedByPlayer", Fields);
                    if (mark == null) throw new MissingMethodException("原生建筑认领状态恢复接口缺失");
                    mark.Invoke(_building, null);
                }
                if (_previousOwner == null) NetCoop.ForgetStructure(Key, _owner);
            }
            internal RecoveryData Export()
            {
                if (_recovery != null)
                {
                    RecoveryData saved = CopyRecovery(_recovery); saved.RestoreState = _restoreState; return saved;
                }
                return new RecoveryData { State = _state == null ? null : _state.ToString(),
                    DraftId = GameBridge.Member(_draft, "Id") as string, Owner = _previousOwner,
                    Claimed = _claimed, Done = _done, Style = _style == null ? null : _style.ToString(),
                    Target = AsFloat(_target), Partial = AsFloat(_partial), Length = AsFloat(_length), Rotation = AsFloat(_rotation),
                    Volume = AsFloat(_volume), Capacity = _capacity == null ? (int?)null : Convert.ToInt32(_capacity),
                    RestoreState = _restoreState };
            }
            private static float? AsFloat(object value) { return value == null ? (float?)null : Convert.ToSingle(value); }
            private static void RestoreValue(object target, string methodName, object value)
            {
                if (target == null || value == null) return;
                MethodInfo method = target.GetType().GetMethod(methodName, Fields, null, new[] { value.GetType() }, null);
                if (method != null) method.Invoke(target, new[] { value });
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
                var reserved = new HashSet<object>();
                for (int i = 0; i < Claims.Count; i++) reserved.Add(Claims[i].Building);
                foreach (object item in list)
                {
                    if (item == null) continue;
                    if (reserved.Contains(item)) continue;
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

        internal static bool RecoveryPending(string key, string owner, string draftId)
        {
            foreach (Claim claim in Claims)
                if (claim.Recovering && (claim.Key == key || claim.Owner == owner && claim.DraftId == draftId)) return true;
            foreach (SaveData claim in PendingClaims)
                if (claim.Recovery != null && (claim.Key == key || claim.Owner == owner && claim.DraftId == draftId)) return true;
            return false;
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
                    X = claim.X, Z = claim.Z, Extra = claim.Extra,
                    Recovery = claim.Recovering && claim.Before != null ? claim.Before.Export() : null });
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
                    || float.IsNaN(record.Z) || float.IsInfinity(record.Z) || !ValidRecovery(record.Recovery) || !keys.Add(record.Key))
                    throw new System.IO.InvalidDataException("Invalid native adaptation record");
                PendingClaims.Add(Copy(record));
            }
        }

        private static SaveData Copy(SaveData record)
        {
            return new SaveData { Key = record.Key, Owner = record.Owner, DraftId = record.DraftId,
                X = record.X, Z = record.Z, Extra = record.Extra, Recovery = CopyRecovery(record.Recovery) };
        }

        private static RecoveryData CopyRecovery(RecoveryData recovery)
        {
            return recovery == null ? null : new RecoveryData { State = recovery.State, DraftId = recovery.DraftId,
                Owner = recovery.Owner, Style = recovery.Style, Claimed = recovery.Claimed, Done = recovery.Done,
                Target = recovery.Target, Partial = recovery.Partial, Length = recovery.Length, Rotation = recovery.Rotation,
                Volume = recovery.Volume, Capacity = recovery.Capacity, RestoreState = recovery.RestoreState };
        }

        private static bool ValidRecovery(RecoveryData recovery)
        {
            if (recovery == null) return true;
            if (recovery.State != "Abandoned" && recovery.State != "Completed") return false;
            if (recovery.Style != null && recovery.Style != "Horizontal" && recovery.Style != "Vertical") return false;
            foreach (float? value in new[] { recovery.Target, recovery.Partial, recovery.Length, recovery.Rotation, recovery.Volume })
                if (value.HasValue && (float.IsNaN(value.Value) || float.IsInfinity(value.Value))) return false;
            return (!recovery.Target.HasValue || recovery.Target.Value >= 0f && recovery.Target.Value <= 1f)
                && (!recovery.Partial.HasValue || recovery.Partial.Value >= 0f && recovery.Partial.Value <= 1f)
                && (!recovery.Volume.HasValue || recovery.Volume.Value >= 0f)
                && (!recovery.Capacity.HasValue || recovery.Capacity.Value >= 0)
                && NetBasesPatches.ValidGeometry(recovery.Length ?? 0f, recovery.Rotation ?? 0f);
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
                    if (record.Recovery != null)
                    {
                        Claims.Add(new Claim { Handle = _nextHandle++, Building = building, Key = record.Key,
                            Owner = record.Owner, DraftId = record.DraftId, X = record.X, Z = record.Z, Extra = record.Extra,
                            Recovering = true, Before = new NativeMutation(building, record.Owner, record.Recovery) });
                        PendingClaims.RemoveAt(i);
                        continue;
                    }
                    if (!NetTreasury.Native || !NetCoop.BindStructure(building, record.Owner)) continue;
                    object work = WorkFor(building, record.Extra);
                    if (work == null && !object.Equals(_isDone.Invoke(building, null), true)) continue;
                    if (!NetBuild.AttachPurse(building)) continue;
                    NetBuild.IsolateFromHost(work);
                    Claims.Add(new Claim { Handle = _nextHandle++, Building = building, Work = work,
                        DraftId = record.DraftId, Owner = record.Owner, X = record.X, Z = record.Z, Extra = record.Extra, Key = record.Key });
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
                    if (claim.Recovering)
                    {
                        if (claim.RecoveryAttempts >= 10 || UnityEngine.Time.unscaledTime < claim.RetryAt) continue;
                        claim.Before.Restore(); HideRecovery(claim); Claims.RemoveAt(i); NetCoop.MarkDirty();
                        continue;
                    }
                    if (!GameBridge.Alive(claim.Building))
                    {
                        Retire(claim, true); Claims.RemoveAt(i); continue;
                    }
                    string assigned = NetCoop.OwnerOfStructure(claim.Building);
                    if (assigned != null && assigned != claim.Owner) { Claims.RemoveAt(i); continue; }
                    if (claim.Work == null) claim.Work = WorkFor(claim.Building, claim.Extra);
                    bool done = (bool)_isDone.Invoke(claim.Building, null);
                    bool active = ReadFlag(claim.Building, claim.Extra ? "IsExtraAdapting" : "IsConstructing");
                    if (!done && !active || done && claim.Extra && claim.Work != null && !ReadFlag(claim.Work, "IsDone"))
                    {
                        Retire(claim, !claim.Extra); Claims.RemoveAt(i); continue;
                    }
                    if (done)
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
                    if (claim.Work == null) continue;
                    if (NetPopulation.Authoritative) continue;
                    object[] builders = NetBuild.BuilderSource == null
                        ? null : NetBuild.BuilderSource(claim.X, claim.Z);
                    claim.Builders = builders == null ? 0 : builders.Length;
                    if (claim.Builders == 0) continue;
                    for (int b = 0; b < builders.Length; b++)
                        Execute(claim.Work, builders[b]);
                }
                catch (Exception e)
                {
                    if (claim.Recovering)
                    {
                        claim.RecoveryAttempts++; claim.RetryAt = UnityEngine.Time.unscaledTime + 1f;
                        if (claim.RecoveryAttempts == 10) ShowRecovery(claim);
                    }
                    if (!claim.ReportedFailure)
                    {
                        claim.ReportedFailure = true;
                        ModPackLog.Warn("native adaptation tick retained for retry: " + claim.DraftId + " (" + Detail(e) + ")");
                    }
                }
                finally { NetCoop.Enter(keep); }
            }
            return finished;
        }

        private static void Retire(Claim claim, bool restoreUnclaimed)
        {
            if (restoreUnclaimed && claim.Before != null) claim.Before.Restore();
            else if (restoreUnclaimed)
            {
                string key = claim.Key;
                if (string.IsNullOrEmpty(key) && GameBridge.Alive(claim.Building)) key = NetHeadquarters.Key(claim.Building);
                NetCoop.ForgetStructure(key, claim.Owner);
                if (GameBridge.Alive(claim.Building))
                {
                    object original = GameBridge.Stockrooms();
                    if (original != null && !NetEconomy.BindStructure(claim.Building, original))
                        throw new InvalidOperationException("取消接管后未能恢复原生库房");
                }
            }
            ModPackLog.Info("native adaptation retired: " + claim.DraftId);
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
            foreach (BuildingOp op in CompletedStream()) if (op != null) result.Add(op);
            return result;
        }

        public static List<BuildingOp> CompletedForKeys(HashSet<string> keys)
        {
            var result = new List<BuildingOp>();
            if (keys == null || keys.Count == 0) return result;
            foreach (string key in keys)
            {
                BuildingOp op;
                if (Completed.TryGetValue(key, out op) && op != null) result.Add(op);
            }
            return result;
        }

        public static IEnumerable<BuildingOp> CompletedStream()
        {
            if (!_bound || _buildings == null || _draft == null || _isClaimed == null || _isDone == null) yield break;
            object controller = GameBridge.Resolve("Controllers.BuildingsController");
            // BuildingsController maintains the completed city subset on native state
            // transitions. Don't reflect over every empty OSM building twice a second.
            IEnumerable buildings = controller == null ? null :
                (GameBridge.Member(controller, "AdaptedBuildings") ?? _buildings.GetValue(controller, null)) as IEnumerable;
            if (buildings == null) yield break;
            // Native controllers can change their list between generated frames.
            var snapshot = new List<object>(); foreach (object building in buildings) snapshot.Add(building);
            int visited = 0;
            foreach (object building in snapshot)
            {
                BuildingOp op = DescribeCompleted(building); if (op != null) yield return op;
                if (++visited == 128) { visited = 0; yield return null; }
            }
        }

        private static BuildingOp DescribeCompleted(object building)
        {
            if (!GameBridge.Alive(building)) return null;
            try
            {
                if (!(bool)_isClaimed.GetValue(building, null) || !(bool)_isDone.Invoke(building, null)) return null;
                string key = _getId.Invoke(building, null) as string;
                string draft = GameBridge.Member(_draft.GetValue(building, null), "Id") as string;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(draft)) return null;
                if (NetCoop.OwnerOfStructure(building) == null && NetBases.HostSeat != null)
                    NetCoop.BindStructure(building, NetBases.HostSeat);
                string owner = NetCoop.OwnerOfStructure(building) ?? NetBases.HostSeat;
                if (!string.IsNullOrEmpty(owner)) NetCoop.TryRegisterCompletedStructure(building, owner, true);
                float partial, length, rotation; bool horizontal;
                NetBasesPatches.ReadGeometry(building, out partial, out horizontal, out length, out rotation);
                return new BuildingOp { Op = BuildingOp.OpAdopted, Key = key, DraftId = draft,
                    Partial = partial, Horizontal = horizontal, Length = length, Rotation = rotation };
            }
            catch (Exception e) { ModPackLog.VerboseInfo("city building snapshot: " + e.Message); return null; }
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

        internal static void RememberRetired(object building, string draftId)
        {
            if (!NetPatches.WorldAuthority || !_bound || _getId == null || !GameBridge.Alive(building)) return;
            try
            {
                string key = _getId.Invoke(building, null) as string;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(draftId)) return;
                float partial, length, rotation; bool horizontal;
                NetBasesPatches.ReadGeometry(building, out partial, out horizontal, out length, out rotation);
                var op = new BuildingOp { Op = BuildingOp.OpAdopted, Key = key, DraftId = draftId,
                    Partial = partial, Horizontal = horizontal, Length = length, Rotation = rotation };
                if (Remember(op)) CompletedOnce.Add(op);
            }
            catch (Exception e) { ModPackLog.Warn("retired HQ snapshot: " + e.GetBaseException().Message); }
        }

        public static List<BuildingOp> CompletedChanges()
        {
            var result = new List<BuildingOp>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (BuildingOp op in CompletedSnapshot())
                if (seen.Add(op.Key) && Remember(op)) result.Add(op);
            foreach (BuildingOp op in CompletedOnce)
                if (seen.Add(op.Key)) result.Add(op);
            CompletedOnce.Clear();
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
            if (_partialBound) return HasPartialBindings();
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

            return HasPartialBindings();
        }

        private static bool HasPartialBindings()
        { return _materialField != null && _partialProp != null && _setTarget != null && _startAdapt != null && _setStyle != null; }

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

            NativeMutation before = null;
            float x = 0f, z = 0f;
            try
            {
                if (extra && _startExtraAdapt == null) return "这台版本不支持追加改造";
                object material = _materialField.GetValue(building);
                if (material == null) return "没有材质组件";
                object handler = _partialProp.GetValue(building, null);
                if (handler == null) return "没有局部改造组件";
                object adapt = GameBridge.Resolve("Controllers.AdaptController");
                object config = GameBridge.Member(adapt, "_adaptConfig");
                if (config == null) return "原生改造规则尚未就绪，请稍后重试";
                if (extra)
                {
                    if (!string.Equals(GameBridge.Member(GameBridge.Member(building, "Draft"), "Id") as string,
                        draftId, StringComparison.Ordinal)) return "建筑用途已经变化，请重新选择追加改造";
                    object currentValue = GameBridge.Member(handler, "CurrentPartialValue");
                    object nativeMinimum = GameBridge.Member(config, "MinimalRatioDiffForExtraAdapt");
                    if (currentValue == null || nativeMinimum == null) return "原生追加改造规则尚未就绪";
                    float current = Convert.ToSingle(currentValue), minimum = Convert.ToSingle(nativeMinimum);
                    if (float.IsNaN(current) || float.IsInfinity(current) || current < 0f || current > 1f
                        || float.IsNaN(minimum) || float.IsInfinity(minimum) || minimum < 0f || minimum > 1f)
                        return "原生追加改造面积状态无效";
                    // Native work derives both price and duration from this difference.
                    // The cursor's threshold must also hold at the host command boundary.
                    if (value - current <= minimum) return "追加改造面积不足，请选择更大的改造范围";
                }
                else
                {
                    object nativeMinimum = GameBridge.Member(config, "MinVolumeForPartialAdapt");
                    object nativeVolume = GameBridge.Member(building, "Volume");
                    if (nativeMinimum == null || nativeVolume == null) return "原生改造体积规则尚未就绪";
                    float minimum = Convert.ToSingle(nativeMinimum), volume = Convert.ToSingle(nativeVolume);
                    if (float.IsNaN(minimum) || float.IsInfinity(minimum) || minimum < 0f
                        || float.IsNaN(volume) || float.IsInfinity(volume) || volume <= 0f)
                        return "原生改造体积状态无效";
                    if (value < minimum / volume) return "改造范围小于原生允许的最小面积";
                }
                if (!NetPick.PositionOf(building, out x, out z)) return "无法取得工地位置";
                ParameterInfo[] styleParams = _setStyle.GetParameters();
                if (styleParams.Length != 1 || !styleParams[0].ParameterType.IsEnum)
                    return "改造样式接口不对";
                object style = Enum.Parse(styleParams[0].ParameterType,
                    horizontal ? "Horizontal" : "Vertical");
                before = new NativeMutation(building, NetCoop.CurrentOwner);
                if (!NetCoop.BindStructure(building, NetCoop.CurrentOwner)) throw new InvalidOperationException("局部改造无法登记归属");
                if (!NetBuild.AttachPurse(building)) throw new InvalidOperationException("无法接入改造使用的库房");
                _setStyle.Invoke(material, new[] { style });
                NetBasesPatches.ApplyGeometry(building, length, rotation);
                if (_setProgress != null) _setProgress.Invoke(material, new object[] { true });
                if (_setCompleted != null) _setCompleted.Invoke(material, new object[] { false });

                _setTarget.Invoke(handler, new object[] { value });

                if (extra)
                {
                    _startExtraAdapt.Invoke(building, null);
                }
                else
                {
                    _startAdapt.Invoke(building, new[] { draft });
                }
                if (TrackStarted(building, draftId, x, z, extra, before) == 0)
                    throw new InvalidOperationException("原生改造没有创建有效施工任务");
                ModPackLog.Info("partial adapt: " + draftId + " at " + value.ToString("0.00")
                                + (extra ? " (extra)" : ""));
                return null;
            }
            catch (Exception e)
            {
                if (before != null)
                {
                    try
                    {
                        if (TrackStarted(building, draftId, x, z, extra, before) != 0)
                        { ModPackLog.Warn("partial adapt started; native completion callback failed: " + Detail(e)); return null; }
                    }
                    catch (Exception status) { ModPackLog.Warn("partial adapt start status: " + Detail(status)); }
                }
                return StartFailure(before, "局部改造失败：", e, draftId, x, z, extra);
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
                if (draftId == "bld_warehouse" && Equals(GameBridge.Member(building, "IsHq"), true))
                {
                    NetBasesPatches.RetireHeadquarters(building, draft, owner);
                    return true;
                }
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
                if (controller == null || _getId == null) return null;
                var indexed = GameBridge.Member(controller, "BuildingsToId") as IDictionary;
                long osmId;
                if (indexed != null && long.TryParse(key, out osmId))
                {
                    object building = indexed[osmId];
                    return GameBridge.Alive(building) && (_getId.Invoke(building, null) as string) == key
                        ? building : null;
                }
                IEnumerable list = _buildings.GetValue(controller, null) as IEnumerable;
                if (list == null) return null;
                foreach (object item in list)
                {
                    if (!GameBridge.Alive(item)) continue;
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
            if (claim.Recovering) return "改造尚未开始，正在恢复原建筑";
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
