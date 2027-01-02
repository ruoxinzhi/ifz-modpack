using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace IFZ.ModPack
{
    /// <summary>
    /// Player B's construction sites, on the native rails.
    ///
    /// Verified model (corpus):
    ///   StructuresController&lt;T&gt;.CreateStructure(draft)          // real structure
    ///   ConstructingState.Enter -> InitializeBuildWork(_stockroomsController)
    ///     -> new BuildStructureWork(structure, GetBuildCost(), GetTimeToBuild(),
    ///                               stockroomsController, ...)
    ///   ConstructableWork.Execute(Character worker)              // per-worker step
    ///     -> UpdateConstructionProgress(..) -> ConsumeAllConstructionResources()
    ///
    /// States are created with the structure (StructureStateMachine.AddState(new
    /// BuildingConstructingState(building, .., _stockroomController, ..))), so the
    /// purse is swapped by writing that one field <b>before</b> the machine enters
    /// Constructing. From there the site is a normal vanilla site: vanilla costs,
    /// vanilla build time, vanilla progress, vanilla completion - only the wallet
    /// and the workers are B's.
    ///
    /// A's workers must never be drafted into B's site, so the work is removed from
    /// the host's WorkController assignment list; if that fails we hard-cap its
    /// workers at zero instead and say so in the log.
    /// </summary>
    public static class NetBuild
    {
        private const string TextureRefreshHarmonyId = "ifz.modpack.net-build-texture";
        private static readonly Harmony TextureRefreshHarmony = new Harmony(TextureRefreshHarmonyId);
        public sealed class Site
        {
            public int Handle;              // 1-based wire handle
            public bool Replica;            // drawn for the peer: no builders, no charge
            public string DraftId;
            public string Kind;
            public float X, Z;
            public object Structure;
            public object Work;
            public float LastProgress;
            public int Builders;
            internal bool ReportedFailure;
            /// <summary>Seat that ordered this site; the tick only advances its own.</summary>
            public string Owner;
        }

        private static readonly List<Site> Sites = new List<Site>();
        private static readonly List<int> Retired = new List<int>();
        private static readonly Dictionary<Type, MethodInfo> ExecuteCache =
            new Dictionary<Type, MethodInfo>();

        private static bool _bound;
        private static string _why = "not bound";

        private static PropertyInfo _datasInstance;
        private static MethodInfo _draftById;
        private static Type _structureType;
        private static FieldInfo _stateMachine;          // Structure.StateMachine (a FIELD)
        private static PropertyInfo _buildWork;
        private static PropertyInfo _transform;
        private static PropertyInfo _position;
        private static readonly Dictionary<Type, MethodInfo> AdjustCache =
            new Dictionary<Type, MethodInfo>();
        private static MethodInfo _changeTo;
        private static PropertyInfo _maxWorkers;
        private static PropertyInfo _progress;
        private static PropertyInfo _isDone;
        private static MethodInfo _removeAllWorkers;
        private static Type _constructingState;
        private static Type _stockroomsType;
        private static MethodInfo _setProgress;        // WorkBase.SetProgress(float, bool)
        private static MethodInfo _buildNow;           // Structure.BuildImmediately
        private static readonly Dictionary<string, int> Keys = new Dictionary<string, int>();
        private static readonly HashSet<string> PreviousReplicas = new HashSet<string>(StringComparer.Ordinal);
        private static int _nextHandle = 1;
        private static int _materializationDepth;
        private static int _replicaBatchDepth;
        private static object _pendingTextureManager;
        private static MethodInfo _requestTextureRefresh;
        private static bool _restoreIndexReady;
        private static readonly Dictionary<string, WeakReference> RestoreByKey =
            new Dictionary<string, WeakReference>(StringComparer.Ordinal);
        private static readonly HashSet<string> DuplicateRestoreKeys = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<WeakReference> RestoreCandidates = new List<WeakReference>();

        /// <summary>Nearby B characters (x, z -> characters). Set by the facade.</summary>
        public static Func<float, float, object[]> BuilderSource;

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }
        public static int SiteCount { get { return Sites.Count; } }
        internal static bool Materializing { get { return _materializationDepth > 0; } }

        // ------------------------------------------------------------- binding

        public static bool Bind()
        {
            _why = "";
            try
            {
                Type datas = ReflectionUtil.FindType("Data.Building.BuildingsDatas");
                _structureType = ReflectionUtil.FindType("Gameplay.Rebuilding.Structure");
                _stockroomsType = ReflectionUtil.FindType("Controllers.StockroomsController");
                if (datas == null || _structureType == null || _stockroomsType == null)
                {
                    _why = "structure spine missing";
                    return false;
                }
                _datasInstance = datas.GetProperty("Instance",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _draftById = datas.GetMethod("GetPlaceableObjectDraftById",
                    BindingFlags.Public | BindingFlags.Instance);
                // StateMachine is a public FIELD (Structure.cs:100); GetProperty returned
                // null, so the spine reported "incomplete" and never bound.
                _stateMachine = _structureType.GetField("StateMachine",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _buildWork = _structureType.GetProperty("BuildWork",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                // AdjustToTerrain is declared on PlaceableProductionObject only, so it is
                // resolved from the instance's real type at the call site.

                Type machineType = _stateMachine == null ? null : _stateMachine.FieldType;
                if (machineType != null)
                    foreach (MethodInfo m in machineType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name != "ChangeTo") continue;
                        // ChangeTo(StructureStateType, bool silently = false): two parameters,
                        // and reflection does not honour the default.
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length >= 1 && ps[0].ParameterType.IsEnum) { _changeTo = m; break; }
                    }

                Type workType = ReflectionUtil.FindType(
                    "Gameplay.Units.Player.Workers.WorkSystem.WorkBase");
                if (workType != null)
                {
                    _maxWorkers = workType.GetProperty("MaxWorkers",
                        BindingFlags.Public | BindingFlags.Instance);
                    _progress = workType.GetProperty("Progress",
                        BindingFlags.Public | BindingFlags.Instance);
                    _isDone = workType.GetProperty("IsDone",
                        BindingFlags.Public | BindingFlags.Instance);
                    _removeAllWorkers = workType.GetMethod("RemoveAllWorkers",
                        BindingFlags.Public | BindingFlags.Instance);
                }

                _constructingState = ReflectionUtil.FindType(
                    "Gameplay.Rebuilding.StateMachine.States.ConstructingState");
                _buildNow = _structureType.GetMethod("BuildImmediately",
                    BindingFlags.Public | BindingFlags.Instance);
                if (_progress != null)
                    _setProgress = _progress.DeclaringType.GetMethod("SetProgress",
                        BindingFlags.Public | BindingFlags.Instance);

                Type component = ReflectionUtil.FindType("UnityEngine.Component");
                if (component != null)
                {
                    _transform = component.GetProperty("transform",
                        BindingFlags.Public | BindingFlags.Instance);
                    if (_transform != null)
                        _position = _transform.PropertyType.GetProperty("position",
                            BindingFlags.Public | BindingFlags.Instance);
                }

                _bound = _datasInstance != null && _draftById != null && _changeTo != null
                         && _stateMachine != null && _buildWork != null
                         && _transform != null && _position != null
                         && _progress != null && _isDone != null;
                if (!_bound) _why = "incomplete native site spine";
                else InstallBuildingTextureHook();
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
            RemoveBuildingTextureHook();
            Reset();
            ExecuteCache.Clear();
            _why = "unbound";
        }

        private static void InstallBuildingTextureHook()
        {
            RemoveBuildingTextureHook();
            Type manager = ReflectionUtil.FindType("MapEssentials.OrthographicMapTexturesManager");
            MethodInfo request = manager == null ? null : manager.GetMethod("RequestBuildingsTexture",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (request == null) return;
            try
            {
                TextureRefreshHarmony.Patch(request,
                    new HarmonyMethod(typeof(NetBuild).GetMethod("BuildingTextureRefreshPrefix",
                        BindingFlags.NonPublic | BindingFlags.Static)), null);
                _requestTextureRefresh = request;
            }
            catch (Exception e)
            {
                TextureRefreshHarmony.UnpatchAll(TextureRefreshHarmonyId);
                _requestTextureRefresh = null;
                ModPackLog.VerboseInfo("native building texture batching unavailable: " + e.Message);
            }
        }

        private static void RemoveBuildingTextureHook()
        {
            try { TextureRefreshHarmony.UnpatchAll(TextureRefreshHarmonyId); }
            catch (Exception e) { ModPackLog.VerboseInfo("native building texture unpatch: " + e.Message); }
            _requestTextureRefresh = null;
            _pendingTextureManager = null;
            _replicaBatchDepth = 0;
        }

        internal static void BeginReplicaBatch() { _replicaBatchDepth++; }

        internal static void EndReplicaBatch()
        {
            if (_replicaBatchDepth > 0) _replicaBatchDepth--;
            if (_replicaBatchDepth == 0 && _materializationDepth == 0) FlushReplicaTextureRefresh();
        }

        internal static void FlushReplicaTextureRefresh()
        {
            if (_replicaBatchDepth > 0 || _materializationDepth > 0) return;
            object manager = _pendingTextureManager;
            MethodInfo request = _requestTextureRefresh;
            _pendingTextureManager = null;
            if (manager == null || request == null) return;
            try { request.Invoke(manager, null); }
            catch (Exception e) { ModPackLog.Warn("native building texture refresh: " + ModPackLog.Detail(e)); }
        }

        private static bool BuildingTextureRefreshPrefix(object __instance)
        {
            if (_materializationDepth == 0 && _replicaBatchDepth == 0) return true;
            _pendingTextureManager = __instance;
            return false;
        }

        // --------------------------------------------------------------- sites

        /// <summary>
        /// Place one of B's sites. Null = the site is standing and building;
        /// otherwise the refusal reason (nothing is charged when we refuse).
        /// </summary>
        public static string StartSite(string draftId, string kind, float x, float z,
                                       out int handle, float rotation = 0f, float scaleX = 1f)
        {
            handle = 0;
            if (!NetSync.ValidPlacement(rotation, scaleX)) return "建筑朝向或长度无效";
            if (!_bound) return "原生工地未就绪：" + _why;
            if (!NetTreasury.Native) return "B 的钱包未就绪：" + NetTreasury.Unavailable;
            object structure = null;
            _materializationDepth++;
            try
            {
                object draft;
                string error;
                structure = CreateStructure(draftId, kind, x, z, out draft, out error, rotation);
                if (structure == null) return error;
                object transform = _transform.GetValue(structure, null);
                if (transform == null) throw new InvalidOperationException("没有位置");
                _position.SetValue(transform, NewVector(x, 0f, z), null);
                ApplyPlacement(structure, rotation, scaleX, false);
                AdjustTerrain(structure);
                EnsureStableIdentity(structure);
                InjectPurse(structure);
                if (!NetCoop.BindStructure(structure, NetCoop.CurrentOwner))
                    throw new InvalidOperationException("无法登记建筑归属");
                kind = KindOfDraft(draft) ?? kind;
                PlaceNative(structure, draft, kind);

                object work = _buildWork.GetValue(structure, null);
                if (work == null && !ReadFlag(structure, "IsDone"))
                    throw new InvalidOperationException("原生落地后没有施工任务");
                IsolateWorkers(work);

                var site = new Site
                {
                    Handle = _nextHandle++,
                    DraftId = draftId,
                    Kind = kind,
                    X = x,
                    Z = z,
                    Structure = structure,
                    Work = work,
                    LastProgress = 0f,
                    Owner = NetCoop.CurrentOwner
                };
                Sites.Add(site);
                handle = site.Handle;
                ModPackLog.Info("site #" + site.Handle + " " + draftId + " at "
                                + x.ToString("0") + "," + z.ToString("0")
                                + " (native, B's purse)");
                return null;
            }
            catch (Exception e)
            {
                // The native structure already exists at this point. Leaving it behind
                // produced a building with no site, no job and no refund record - the
                // player saw "开工失败" and the map still grew a house.
                NetCoop.ForgetStructure(StableKey(structure), NetCoop.CurrentOwner);
                TryDestroyStructure(structure);
                return "开工失败：" + e.Message;
            }
            finally { _materializationDepth--; }
        }

        /// <summary>Materialize an older already-paid shadow job through the native placement and completion lifecycle.</summary>
        public static string CompletePaidLegacy(string draftId, string kind, float x, float z,
                                                float rotation = 0f, float scaleX = 1f)
        {
            if (string.IsNullOrEmpty(draftId) || !NetKinds.Placeable(kind)
                || float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z)
                || !NetSync.ValidPlacement(rotation, scaleX)) return "旧施工记录的建筑参数无效";
            if (!NativeWorldReady()) return "原生世界尚未加载完成";
            int handle;
            string error = StartSite(draftId, kind, x, z, out handle, rotation, scaleX);
            if (error != null) return error;
            Site site = Find(handle);
            if (site == null) return "旧施工任务没有生成原生工地";
            try
            {
                if (!ReadFlag(site.Structure, "IsDone"))
                {
                    MethodInfo build = _buildNow ?? site.Structure.GetType().GetMethod("BuildImmediately",
                        BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                    if (build == null) throw new InvalidOperationException("建筑缺少原生完成接口");
                    // Native BuildImmediately clears Cost before its normal completion
                    // event. The legacy job already paid when it entered the queue.
                    build.Invoke(site.Structure, null);
                }
                if (!ReadFlag(site.Structure, "IsDone"))
                    throw new InvalidOperationException("原生建筑没有完成施工");
                if (!CompleteOwnedStructure(site.Structure))
                    throw new InvalidOperationException("无法将完工建筑接入所属玩家的资源系统");
                if (NetPatches.WorldAuthority
                    && !NetCoop.TryRegisterCompletedStructure(site.Structure, site.Owner))
                    ModPackLog.Warn("legacy site completed but ordinary territory registration was refused: " + draftId);
                Sites.Remove(site);
                RemoveHandleKeys(handle);
                return null;
            }
            catch (Exception e)
            {
                Sites.Remove(site);
                RemoveHandleKeys(handle);
                NetCoop.ForgetStructure(StableKey(site.Structure), site.Owner);
                TryDestroyStructure(site.Structure);
                return "旧施工任务完工失败：" + e.GetBaseException().Message;
            }
        }

        /// <summary>
        /// A legacy (non-native) job can never be built when its saved parameters are
        /// unusable or the catalogue no longer knows the blueprint. Callers ask after a
        /// failed attempt so a permanently refused job stops retrying every frame.
        /// Anything the world may still fix (not bound, catalogue not loaded) is viable.
        /// </summary>
        internal static bool LegacyJobViable(string draftId, string kind, float x, float z,
                                             float rotation, float scaleX)
        {
            if (string.IsNullOrEmpty(draftId) || !NetKinds.Placeable(kind)
                || float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z)
                || !NetSync.ValidPlacement(rotation, scaleX)) return false;
            if (!_bound || _datasInstance == null || _draftById == null) return true;
            // A world that is still loading refuses the job for now; its catalogue may not
            // know a blueprint yet, so a miss there says nothing about the job itself.
            if (!NativeWorldReady()) return true;
            try
            {
                object datas = _datasInstance.GetValue(null, null);
                if (datas == null) return true;
                return _draftById.Invoke(datas, new object[] { draftId }) != null;
            }
            catch (Exception) { return true; }
        }

        /// <summary>Best-effort removal of a structure we just created.</summary>
        private static void TryDestroyStructure(object structure)
        {
            if (structure == null) return;
            try
            {
                Type objectType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo destroy = objectType == null ? null
                    : objectType.GetMethod("Destroy", BindingFlags.Public | BindingFlags.Static,
                        null, new[] { objectType }, null);
                if (destroy != null)
                {
                    object gameObject = GameBridge.Member(structure, "gameObject");
                    if (gameObject != null) destroy.Invoke(null, new[] { gameObject });
                    destroy.Invoke(null, new[] { structure });
                }
            }
            catch (Exception) { }
        }

        private static object CreateStructure(string draftId, string kind, float x, float z,
                                              out object draft, out string error, float rotation = 0f)
        {
            draft = null;
            error = null;
            try
            {
                object datas = _datasInstance.GetValue(null, null);
                if (datas == null) { error = "没有建筑目录"; return null; }
                draft = _draftById.Invoke(datas, new object[] { draftId });
                if (draft == null) { error = "目录里没有这个建筑"; return null; }

                if (string.IsNullOrEmpty(kind)) kind = KindOfDraft(draft);
                if (!NetKinds.Placeable(kind))
                {
                    error = "这类建筑在原生菜单里不能落地（城市房屋是接管，不是新建）";
                    return null;
                }

                // Electric poles use the native electric cursor factory. Invoking its
                // private constructor is what attaches the placed provider event and
                // adds the pole to ElectricController.Poles during OnCursorReleased.
                if (kind == NetKinds.Pole)
                {
                    object router = GameBridge.Resolve(
                        "Gameplay.ObjectOnMap.PlaceableObjectsController");
                    object controller = router == null ? null : ReadField(router, "ElectricController");
                    MethodInfo create = controller == null ? null : controller.GetType().GetMethod(
                        "CreateElectricPole", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (create == null || create.GetParameters().Length != 2
                        || create.GetParameters()[1].ParameterType != typeof(bool))
                    { error = "没有可用的原生电线杆工厂"; return null; }
                    object pole = create.Invoke(controller, new[] { draft, (object)false });
                    if (pole == null) { error = "电线杆工厂没有产出"; return null; }
                    return pole;
                }

                // farm / minefield / fisherman / clay pit: the controller owns the
                // registration list, so let it create the structure
                string field = NetKinds.ControllerField(kind);
                if (field != null)
                {
                    object router = GameBridge.Resolve(
                        "Gameplay.ObjectOnMap.PlaceableObjectsController");
                    object controller = router == null ? null : ReadField(router, field);
                    MethodInfo create = StructureFactory(controller == null ? null : controller.GetType());
                    if (create == null) { error = "没有可用的建筑控制器"; return null; }
                    object[] arguments = create.GetParameters().Length == 2
                        ? new[] { draft, (object)false } : new[] { draft };
                    object made = create.Invoke(controller, arguments);
                    if (made == null) { error = "控制器没有产出"; return null; }
                    return made;
                }

                // These controllers attach placement/destruction listeners and assign
                // the blueprint. Their native lists are also what the game serializes.
                if (kind == NetKinds.Tower || kind == NetKinds.Gate)
                {
                    string controllerName = kind == NetKinds.Tower
                        ? "Gameplay.Rebuilding.Towers.TowersController"
                        : "Gameplay.Rebuilding.Gates.GatesController";
                    string methodName = kind == NetKinds.Tower ? "CreateTower" : "CreateGate";
                    object controller = GameBridge.Resolve(controllerName);
                    MethodInfo create = null;
                    if (controller != null)
                        foreach (MethodInfo method in controller.GetType().GetMethods(
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                        {
                            ParameterInfo[] parameters = method.GetParameters();
                            if (method.Name == methodName && parameters.Length == 1
                                && parameters[0].ParameterType.IsInstanceOfType(draft))
                            { create = method; break; }
                        }
                    if (create == null) { error = "没有可用的原生建筑控制器"; return null; }
                    object made = create.Invoke(controller, new[] { draft });
                    if (made == null) { error = "控制器没有产出"; return null; }
                    return made;
                }

                // The wall factory already attaches the native controller listeners.
                string factoryName = NetKinds.Factory(kind);
                object factory = factoryName == null ? null : GameBridge.Resolve(factoryName);
                if (factory == null) { error = "场景里没有对应的建筑工厂"; return null; }
                object prefab = PrefabOf(draft);
                if (prefab == null) { error = "建筑缺少预制体"; return null; }
                MethodInfo make = PickCreate(factory.GetType(), kind);
                if (make == null) { error = "工厂没有可用的 Create"; return null; }
                object[] args = kind == NetKinds.Wall
                    ? new[] { prefab, NewVector(x, 0f, z), NewQuaternion(rotation), (object)false }
                    : new[] { prefab };
                object structure = make.Invoke(factory, args);
                if (structure == null) { error = "工厂没有产出"; return null; }
                return structure;
            }
            catch (Exception e)
            {
                error = "创建失败：" + e.Message;
                return null;
            }
        }

        private static MethodInfo StructureFactory(Type controller)
        {
            if (controller == null) return null;
            MethodInfo single = null;
            foreach (MethodInfo method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (method.Name != "CreateStructure") continue;
                ParameterInfo[] parameters = method.GetParameters();
                if (parameters.Length == 1) single = method;
                if (parameters.Length == 2 && parameters[1].ParameterType == typeof(bool)) return method;
            }
            return single;
        }

        private static MethodInfo PickCreate(Type factoryType, string kind)
        {
            int wanted = kind == NetKinds.Wall ? 4 : 1;
            foreach (MethodInfo m in factoryType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == "Create" && m.GetParameters().Length == wanted)
                    return m;
            return null;
        }

        private static void EnsureStableIdentity(object structure)
        {
            if (!string.IsNullOrEmpty(StableKey(structure))) return;
            MethodInfo set = structure.GetType().GetMethod("SetId", BindingFlags.Public | BindingFlags.Instance,
                null, new[] { typeof(string) }, null);
            if (set == null) throw new InvalidOperationException("建筑缺少可存档编号");
            set.Invoke(structure, new object[] { "ifz_mp_" + Guid.NewGuid().ToString("N") });
            if (string.IsNullOrEmpty(StableKey(structure)))
                throw new InvalidOperationException("建筑编号登记失败");
        }

        private static void PlaceNative(object structure, object draft, string kind)
        {
            if (kind == NetKinds.Wall)
            {
                foreach (MethodInfo method in structure.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    ParameterInfo[] parameters = method.GetParameters();
                    if (method.Name != "StartBuilding" || parameters.Length != 2
                        || !parameters[0].ParameterType.IsInstanceOfType(draft)) continue;
                    method.Invoke(structure, new[] { draft, (object)null });
                    return;
                }
            }
            else
            {
                MethodInfo release = structure.GetType().GetMethod("OnCursorReleased",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(bool) }, null);
                if (release != null) { release.Invoke(structure, new object[] { true }); return; }
            }
            throw new InvalidOperationException("建筑缺少原生落地流程");
        }

        /// <summary>Which buildable kind a draft is (null when vanilla cannot place it).</summary>
        private static string KindOfDraft(object draft)
        {
            try
            {
                PropertyInfo p = draft.GetType().GetProperty("PlaceableObjectType",
                    BindingFlags.Public | BindingFlags.Instance);
                object v = p == null ? null : p.GetValue(draft, null);
                return NetKinds.Of(v == null ? "" : v.ToString());
            }
            catch (Exception) { return null; }
        }

        private static object NewQuaternion(float rotation)
        {
            Type qt = ReflectionUtil.FindType("UnityEngine.Quaternion");
            MethodInfo euler = qt == null ? null : qt.GetMethod("Euler", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(float), typeof(float), typeof(float) }, null);
            if (euler == null) throw new InvalidOperationException("原生建筑朝向接口不可用");
            return euler.Invoke(null, new object[] { 0f, rotation, 0f });
        }

        private static void ApplyPlacement(object structure, float rotation, float scaleX, bool refresh)
        {
            if (!NetSync.ValidPlacement(rotation, scaleX))
                throw new InvalidOperationException("建筑朝向或长度无效");
            object transform = _transform.GetValue(structure, null);
            if (transform == null) throw new InvalidOperationException("建筑位置不可用");
            PropertyInfo turn = transform.GetType().GetProperty("rotation", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo stretch = transform.GetType().GetProperty("localScale", BindingFlags.Public | BindingFlags.Instance);
            if (turn == null || stretch == null) throw new InvalidOperationException("建筑几何接口不可用");
            object scale = stretch.GetValue(transform, null);
            object y = GameBridge.Member(scale, "y"), z = GameBridge.Member(scale, "z");
            if (y == null || z == null) throw new InvalidOperationException("建筑缩放不可用");
            turn.SetValue(transform, NewQuaternion(rotation), null);
            stretch.SetValue(transform, NewVector(scaleX, Convert.ToSingle(y), Convert.ToSingle(z)), null);
            if (!refresh) return;
            AdjustTerrain(structure);
            RefreshPlacement(structure, "UpdateSegment");
            RefreshPlacement(structure, "RefreshIconHolderScale");
            RefreshPlacement(structure, "CacheEntrancePositions");
        }

        private static void RefreshPlacement(object structure, string name)
        {
            MethodInfo refresh = structure.GetType().GetMethod(name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (refresh != null) refresh.Invoke(structure, null);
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

        private static object PrefabOf(object draft)
        {
            try
            {
                PropertyInfo p = draft.GetType().GetProperty("Prefab",
                    BindingFlags.Public | BindingFlags.Instance);
                return p == null ? null : p.GetValue(draft, null);
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// A finished production building keeps the wallet it was handed at the end
        /// of construction: ProductionWork(.., StockroomsController ..) both draws
        /// inputs and buffers output through it (ProductionWork:111/127/218/618).
        /// Swapping the work's field keeps B's factory on B's purse.
        /// </summary>
        private static bool RebindProduction(object structure)
        {
            try
            {
                FieldInfo field = _structureType.GetField("ProductionWork",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field == null) return false;
                object work = field.GetValue(structure);
                if (work == null) return true;
                return NetEconomy.BindConsumer(work, NetTreasury.Purse) > 0;
            }
            catch (Exception e) { ModPackLog.Warn("production rebind: " + e.Message); return false; }
        }

        public static bool CompleteOwnedStructure(object structure)
        {
            object purse = NetTreasury.Purse;
            NetEconomy.BindStructure(structure, purse);
            return RebindProduction(structure) && NetTreasury.AdoptStockroom(structure);
        }

        /// <summary>Point a structure's Constructing state at B's purse (public door
        /// for the adoption flow, which enters the same state).</summary>
        public static bool AttachPurse(object structure)
        {
            try
            {
                InjectPurse(structure);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("attach purse: " + e.Message);
                return false;
            }
        }

        /// <summary>Keep the host's worker assignment off a work B owns.</summary>
        public static void IsolateFromHost(object work)
        {
            IsolateWorkers(work);
        }

        /// <summary>Point the already-built Constructing state at B's purse.</summary>
        private static void InjectPurse(object structure)
        {
            object machine = _stateMachine.GetValue(structure);
            if (machine == null) throw new InvalidOperationException("no state machine");
            object state = FindState(machine);
            if (state == null) throw new InvalidOperationException("no Constructing state");
            if (!NetEconomy.BindStructure(structure, NetTreasury.Purse))
                throw new InvalidOperationException("Structure has no stockrooms dependency");
        }

        private static object FindState(object machine)
        {
            Type t = machine.GetType();
            while (t != null)
            {
                foreach (FieldInfo f in t.GetFields(
                             BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                {
                    IEnumerable bag = null;
                    try { bag = f.GetValue(machine) as IEnumerable; }
                    catch (Exception) { continue; }
                    if (bag == null || bag is string) continue;
                    IDictionary dictionary = bag as IDictionary;
                    foreach (object item in dictionary == null ? bag : dictionary.Values)
                    {
                        if (item == null) continue;
                        if (_constructingState != null
                            && _constructingState.IsAssignableFrom(item.GetType()))
                            return item;
                    }
                }
                t = t.BaseType;
            }
            return null;
        }

        /// <summary>Farms, mines and towers fit the ground; walls and buildings have no such method.</summary>
        private static void AdjustTerrain(object structure)
        {
            if (structure == null) return;
            try
            {
                Type t = structure.GetType();
                MethodInfo m;
                if (!AdjustCache.TryGetValue(t, out m))
                {
                    m = t.GetMethod("AdjustToTerrain", BindingFlags.Public | BindingFlags.Instance);
                    AdjustCache[t] = m;
                }
                if (m != null) m.Invoke(structure, null);
            }
            catch (Exception)
            {
                // a structure that cannot fit the ground is still a valid structure
            }
        }

        private static void ChangeTo(object structure, string stateName)
        {
            object machine = _stateMachine.GetValue(structure);
            object state = Enum.Parse(_changeTo.GetParameters()[0].ParameterType, stateName);
            ParameterInfo[] ps = _changeTo.GetParameters();
            _changeTo.Invoke(machine, ps.Length >= 2
                ? new object[] { state, true } : new object[] { state });
        }

        /// <summary>Keep the host's worker assignment off B's site.</summary>
        private static void IsolateWorkers(object work)
        {
            if (work == null) return;
            if (NetPopulation.Authoritative) return;
            bool detached = DetachFromAssigner(work);
            if (detached) return;
            try
            {
                if (_removeAllWorkers != null) _removeAllWorkers.Invoke(work, null);
                if (_maxWorkers != null) _maxWorkers.SetValue(work, 0, null);
                ModPackLog.Warn("site isolation: hard-capped workers (assigner list unavailable)");
            }
            catch (Exception e) { ModPackLog.Warn("site isolation: " + e.Message); }
        }

        private static bool DetachFromAssigner(object work)
        {
            try
            {
                object assigner = GameBridge.Resolve(
                    "Gameplay.Units.Workers.WorkSystem.WorkController");
                if (assigner == null) return false;
                Type t = assigner.GetType();
                while (t != null)
                {
                    foreach (FieldInfo f in t.GetFields(
                                 BindingFlags.NonPublic | BindingFlags.Instance))
                    {
                        var list = f.GetValue(assigner) as IList;
                        if (list == null) continue;
                        if (!list.Contains(work)) continue;
                        list.Remove(work);
                        return true;
                    }
                    t = t.BaseType;
                }
            }
            catch (Exception) { }
            return false;
        }

        // ---------------------------------------------------------------- tick

        /// <summary>
        /// Let B's nearby builders work the sites through the native per-worker step.
        /// Returns how many sites finished this tick.
        /// </summary>
        public static System.Collections.Generic.List<int> Tick(float dt)
        {
            var finished = new System.Collections.Generic.List<int>();
            if (!_bound || Sites.Count == 0) return finished;
            // One pass over every site, not one pass per seat. The per-seat loop used to
            // let each seat skip other seats' rows, which fixed the *work* (a site advanced
            // once, not N times) but still scanned the whole list N times per frame.
            string fallback = NetCoop.CurrentOwner;
            for (int i = Sites.Count - 1; i >= 0; i--)
            {
                Site site = Sites[i];
                string seat = string.IsNullOrEmpty(site.Owner) ? fallback : site.Owner;
                string keep = NetCoop.CurrentOwner;
                try
                {
                    NetCoop.Enter(seat);
                    if (!GameBridge.Alive(site.Structure) || IsCancelled(site.Structure))
                    {
                        Sites.RemoveAt(i);
                        Retired.Add(site.Handle);
                        RemoveHandleKeys(site.Handle);
                        continue;
                    }
                    if (site.Work == null) site.Work = _buildWork.GetValue(site.Structure, null);
                    if (ReadFlag(site.Structure, "IsDone")
                        || (site.Work != null && (bool)_isDone.GetValue(site.Work, null)))
                    {
                        if (!CompleteOwnedStructure(site.Structure)) continue;
                        if (!NetCoop.TryRegisterCompletedStructure(site.Structure, seat, NetPatches.WorldAuthority))
                            ModPackLog.Warn("site completed but ordinary territory registration was refused: " + site.DraftId);
                        Sites.RemoveAt(i);
                        finished.Add(site.Handle);
                        ModPackLog.Info("site finished: " + site.DraftId);
                        continue;
                    }
                    if (site.Work == null) continue;
                    if (site.Replica) continue;       // the peer's copy: no builders
                    if (NetPopulation.Authoritative) continue;
                    object[] builders = BuilderSource == null ? null : BuilderSource(site.X, site.Z);
                    site.Builders = builders == null ? 0 : builders.Length;
                    if (site.Builders == 0) continue;
                    for (int b = 0; b < builders.Length; b++)
                        Execute(site.Work, builders[b]);
                    site.LastProgress = ProgressOf(site.Work);
                }
                catch (Exception e)
                {
                    // A reflection/worker failure does not mean the player cancelled the
                    // construction. Keep its real job so a later native tick can recover.
                    if (!site.ReportedFailure)
                    {
                        site.ReportedFailure = true;
                        ModPackLog.Warn("native site tick retained for retry: " + site.DraftId + " (" + e.Message + ")");
                    }
                }
                finally { NetCoop.Enter(keep); }
            }
            return finished;
        }

        /// <summary>Cancelled/destroyed sites, separate from successful construction notices.</summary>
        public static List<int> DrainRetired()
        {
            List<int> result = new List<int>(Retired);
            Retired.Clear();
            return result;
        }

        private static bool IsCancelled(object structure)
        {
            if (ReadFlag(structure, "IsRuined") || ReadFlag(structure, "IsDeconstructing")
                || GameBridge.IsDemolishedOrRubble(structure)) return true;
            object machine = _stateMachine == null ? null : _stateMachine.GetValue(structure);
            object state = GameBridge.Member(machine, "CurrentState");
            object type = GameBridge.Member(state, "StateType");
            return type != null && string.Equals(type.ToString(), "Empty", StringComparison.Ordinal);
        }

        private static void RemoveHandleKeys(int handle)
        {
            List<string> remove = null;
            foreach (KeyValuePair<string, int> pair in Keys)
                if (pair.Value == handle)
                {
                    if (remove == null) remove = new List<string>();
                    remove.Add(pair.Key);
                }
            if (remove != null)
                for (int i = 0; i < remove.Count; i++) Keys.Remove(remove[i]);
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

        public static float ProgressOf(object work)
        {
            try { return _progress == null ? 0f : Convert.ToSingle(_progress.GetValue(work, null)); }
            catch (Exception) { return 0f; }
        }

        public static bool IsDone(object work)
        {
            try { return _isDone != null && (bool)_isDone.GetValue(work, null); }
            catch (Exception) { return false; }
        }

        // -------------------------------------------------------- presentation

        /// <summary>Progress of the oldest site, 0..1, or -1 when nothing is building.</summary>
        // -------------------------------------------------------- replicas

        /// <summary>
        /// Draw a structure the peer owns: the same native object, without a charge
        /// and without builders. Its progress is driven by the peer's messages.
        /// </summary>
        public static int SpawnReplica(string draftId, float x, float z, float rotation = 0f, float scaleX = 1f)
        {
            if (!_bound || !NetTreasury.Native || !NetSync.ValidPlacement(rotation, scaleX)) return 0;
            object structure = null;
            _materializationDepth++;
            try
            {
                object draft;
                string error;
                structure = CreateStructure(draftId, null, x, z, out draft, out error, rotation);
                if (structure == null)
                {
                    ModPackLog.Warn("replica: " + error);
                    return 0;
                }
                object transform = _transform.GetValue(structure, null);
                if (transform == null) throw new InvalidOperationException("没有位置");
                _position.SetValue(transform, NewVector(x, 0f, z), null);
                ApplyPlacement(structure, rotation, scaleX, false);
                AdjustTerrain(structure);
                EnsureStableIdentity(structure);
                InjectPurse(structure);
                PlaceNative(structure, draft, KindOfDraft(draft));
                object work = _buildWork.GetValue(structure, null);
                IsolateWorkers(work);
                var site = new Site
                {
                    Handle = _nextHandle++,
                    DraftId = draftId,
                    Kind = KindOfDraft(draft) ?? "",
                    X = x,
                    Z = z,
                    Structure = structure,
                    Work = work,
                    Replica = true,
                    Owner = NetCoop.CurrentOwner
                };
                Sites.Add(site);
                return site.Handle;
            }
            catch (Exception e)
            {
                TryDestroyStructure(structure);
                ModPackLog.Warn("replica: " + e.Message);
                return 0;
            }
            finally
            {
                _materializationDepth--;
                if (_materializationDepth == 0 && _replicaBatchDepth == 0) FlushReplicaTextureRefresh();
            }
        }

        /// <summary>
        /// Take over a structure the guest just placed with the game's own cursor.
        /// It is already standing (the vanilla flow made it), so this only registers it
        /// as a replica: no local builders, no local cost, progress driven by the host.
        /// Returns the handle used for the host's confirmation, or 0 when we cannot.
        /// </summary>
        public static int AdoptLocal(object structure, string draftId, string kind,
                                     float x, float z)
        {
            if (!_bound || structure == null) return 0;
            try
            {
                object work = _buildWork == null ? null : _buildWork.GetValue(structure, null);
                IsolateWorkers(work);
                Site site = new Site
                {
                    Handle = _nextHandle++,
                    DraftId = draftId,
                    Kind = kind ?? "",
                    X = x,
                    Z = z,
                    Structure = structure,
                    Work = work,
                    Replica = true,
                    LastProgress = ProgressOf(work)
                };
                Sites.Add(site);
                return site.Handle;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("adopt local site: " + e.Message);
                return 0;
            }
        }

        public static bool SetReplicaProgress(int handle, float progress)
        {
            Site site = Find(handle);
            if (site == null || !site.Replica || !GameBridge.Alive(site.Structure)) return false;
            if (ReadFlag(site.Structure, "IsDone")) return true;
            try
            {
                site.Work = _buildWork.GetValue(site.Structure, null);
                if (site.Work == null || _setProgress == null) return false;
                progress = Clamp01(progress);
                _setProgress.Invoke(site.Work, new object[] { progress, true });
                // Silent work updates skip the native construction visual callback.
                NetConstructionOrders.RefreshConstructionProgress(site.Structure, progress);
                return true;
            }
            catch (Exception e) { ModPackLog.Warn("replica progress: " + e.Message); return false; }
        }

        public static bool ApplyReplicaGeometry(int handle, float rotation, float scaleX)
        {
            Site site = Find(handle);
            if (site == null || !site.Replica || !GameBridge.Alive(site.Structure)
                || !NetSync.ValidPlacement(rotation, scaleX)) return false;
            try
            {
                ApplyPlacement(site.Structure, rotation, scaleX, true);
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("replica geometry: " + e.Message);
                return false;
            }
        }

        public static bool FinishReplica(int handle)
        {
            Site site = Find(handle);
            if (site == null || !site.Replica || !GameBridge.Alive(site.Structure)) return false;
            if (ReadFlag(site.Structure, "IsDone")) return true;
            try
            {
                MethodInfo build = _buildNow;
                if (build == null)
                    build = _structureType.GetMethod("BuildImmediately",
                        BindingFlags.Public | BindingFlags.Instance);
                if (build == null) return false;
                build.Invoke(site.Structure, null);
                if (site.Work != null) site.LastProgress = ProgressOf(site.Work);
                return ReadFlag(site.Structure, "IsDone");
            }
            catch (Exception e) { ModPackLog.Warn("replica finish: " + e.Message); return false; }
        }

        internal static void BeginReplicaBaseline()
        {
            PreviousReplicas.Clear();
            if (Keys.Count == 0) return;
            var replicas = new HashSet<int>();
            foreach (Site site in Sites) if (site.Replica) replicas.Add(site.Handle);
            foreach (var pair in Keys)
                if (replicas.Contains(pair.Value)) PreviousReplicas.Add(pair.Key);
        }

        internal static void CompleteReplicaBaseline()
        {
            // The baseline is a visibility projection. Retire only local drawings,
            // never the original city buildings or a host-owned construction site.
            foreach (string key in PreviousReplicas)
            {
                int handle;
                if (!Keys.TryGetValue(key, out handle)) continue;
                NetStructureOrders.HideForVision(key);
                DropReplica(handle);
                Keys.Remove(key);
            }
            PreviousReplicas.Clear();
        }

        public static void DropReplica(int handle)
        {
            Site site = Find(handle);
            if (site == null || !site.Replica) return;
            Sites.Remove(site);
            _materializationDepth++;
            try { TryDestroyStructure(site.Structure); }
            finally
            {
                _materializationDepth--;
                if (_materializationDepth == 0 && _replicaBatchDepth == 0) FlushReplicaTextureRefresh();
            }
        }

        private static Site Find(int handle)
        {
            for (int i = 0; i < Sites.Count; i++)
                if (Sites[i].Handle == handle) return Sites[i];
            return null;
        }

        /// <summary>The game serializes this ID; a process-local instance ID cannot survive loading.</summary>
        public static string KeyForHandle(int handle)
        {
            Site site = Find(handle);
            return site == null ? null : StableKey(site.Structure);
        }

        /// <summary>Reconnect a saved job to the work restored by the native game without restarting it.</summary>
        public static bool TryRestoreSite(string key, string owner, string draft, string kind,
                                           float x, float z, out int handle, out bool completed)
        {
            handle = 0;
            completed = false;
            if (!_bound || string.IsNullOrEmpty(owner) || !EnsureRestoreIndex()) return false;
            object structure = null;
            if (!string.IsNullOrEmpty(key))
            {
                if (DuplicateRestoreKeys.Contains(key)) return false;
                WeakReference reference;
                if (RestoreByKey.TryGetValue(key, out reference)) structure = reference.Target;
                if (!GameBridge.Alive(structure))
                {
                    // Native loading is complete and the stable identity no longer exists.
                    // Never replace it with another building that happens to occupy its old position.
                    NetCoop.ForgetStructure(key, owner);
                    completed = true;
                    return true;
                }
            }
            else
            {
                // Older sidecars only kept a blueprint and position. Ambiguous matches stay queued.
                for (int i = 0; i < RestoreCandidates.Count; i++)
                {
                    object candidate = RestoreCandidates[i].Target;
                    if (!GameBridge.Alive(candidate) || !MatchesLegacy(candidate, draft, kind, x, z)) continue;
                    if (structure != null) return false;
                    structure = candidate;
                }
                if (structure == null) return false;
                key = StableKey(structure);
                if (string.IsNullOrEmpty(key) || DuplicateRestoreKeys.Contains(key)) return false;
            }
            string indexedOwner = NetCoop.StructureOwner(key);
            if (!string.IsNullOrEmpty(indexedOwner) && indexedOwner != owner) return false;
            for (int i = 0; i < Sites.Count; i++)
                if (object.ReferenceEquals(Sites[i].Structure, structure))
                {
                    if (Sites[i].Replica || Sites[i].Owner != owner) return false;
                    handle = Sites[i].Handle;
                    return true;
                }

            string keep = NetCoop.CurrentOwner;
            try
            {
                NetCoop.Enter(owner);
                if (!NetTreasury.Native || !NetCoop.BindStructure(structure, owner)) return false;
                if (IsCancelled(structure))
                {
                    NetCoop.ForgetStructure(key, owner);
                    completed = true;
                    return true;
                }
                if (ReadFlag(structure, "IsDone"))
                {
                    if (!CompleteOwnedStructure(structure)) return false;
                    NetCoop.TryRegisterCompletedStructure(structure, owner, NetPatches.WorldAuthority);
                    completed = true;
                    return true;
                }
                object work = _buildWork.GetValue(structure, null);
                if (work == null || !AttachPurse(structure)) return false;
                IsolateWorkers(work);
                Site site = new Site
                {
                    Handle = _nextHandle++, Owner = owner, DraftId = draft, Kind = kind,
                    X = x, Z = z, Structure = structure, Work = work, LastProgress = ProgressOf(work)
                };
                Sites.Add(site);
                handle = site.Handle;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native site restore: " + e.Message);
                return false;
            }
            finally { NetCoop.Enter(keep); }
        }

        private static string StableKey(object structure)
        {
            if (!GameBridge.Alive(structure)) return null;
            return GameBridge.Member(structure, "Id") as string;
        }

        private static bool ReadFlag(object target, string name)
        { return object.Equals(GameBridge.Member(target, name), true); }

        private static bool MatchesLegacy(object structure, string draft, string kind, float x, float z)
        {
            object blueprint = GameBridge.Member(structure, "Draft");
            if (!string.Equals(GameBridge.Member(blueprint, "Id") as string, draft, StringComparison.Ordinal)
                || !string.Equals(KindOfDraft(blueprint), kind, StringComparison.OrdinalIgnoreCase)) return false;
            float sx, sz;
            return NetPick.PositionOf(structure, out sx, out sz)
                && Math.Abs(sx - x) <= 0.1f && Math.Abs(sz - z) <= 0.1f;
        }

        private static bool EnsureRestoreIndex()
        {
            if (!NativeWorldReady()) return false;
            if (_restoreIndexReady) return true;
            try
            {
                Type unity = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo find = unity == null ? null : unity.GetMethod("FindObjectsOfType",
                    BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type), typeof(bool) }, null);
                if (find == null || _structureType == null) return false;
                IEnumerable found = find.Invoke(null, new object[] { _structureType, true }) as IEnumerable;
                if (found == null) return false;
                RestoreByKey.Clear();
                DuplicateRestoreKeys.Clear();
                RestoreCandidates.Clear();
                foreach (object structure in found)
                {
                    if (!GameBridge.Alive(structure)) continue;
                    WeakReference reference = new WeakReference(structure);
                    RestoreCandidates.Add(reference);
                    string id = StableKey(structure);
                    if (string.IsNullOrEmpty(id)) continue;
                    if (RestoreByKey.ContainsKey(id)) DuplicateRestoreKeys.Add(id);
                    else RestoreByKey[id] = reference;
                }
                _restoreIndexReady = true;
                return true;
            }
            catch (Exception e)
            {
                ModPackLog.Warn("native site restore index: " + e.Message);
                return false;
            }
        }

        internal static bool NativeWorldReady()
        {
            Type initializer = ReflectionUtil.FindType("ZenjectExtensions.Installers.GameInitializer");
            Type save = ReflectionUtil.FindType("SaveHandler") ?? ReflectionUtil.FindType("Ifz.SaveHandler");
            return object.Equals(ReadStatic(initializer, "IsGameStarted"), true)
                && object.Equals(ReadStatic(save, "LoadingData"), false);
        }

        private static object ReadStatic(Type type, string name)
        {
            if (type == null) return null;
            PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Static);
            if (property != null) return property.GetValue(null, null);
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.Static);
            return field == null ? null : field.GetValue(null);
        }

        private static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }

        /// <summary>Remember which local object draws a host structure id.</summary>
        public static void MapKey(string key, int handle)
        {
            if (string.IsNullOrEmpty(key) || handle == 0) return;
            Site site = Find(handle);
            if (site != null && site.Replica && GameBridge.Alive(site.Structure))
            {
                if (KeyedHandle(key) == handle && StableKey(site.Structure) == key)
                {
                    PreviousReplicas.Remove(key);
                    return;
                }
                MethodInfo set = site.Structure.GetType().GetMethod("SetId",
                    BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(string) }, null);
                if (set == null) throw new InvalidOperationException("镜像建筑缺少原生编号接口");
                set.Invoke(site.Structure, new object[] { key });
                if (!string.Equals(StableKey(site.Structure), key, StringComparison.Ordinal))
                    throw new InvalidOperationException("镜像建筑编号确认失败");
                RemoveHandleKeys(handle);
            }
            Keys[key] = handle;
            PreviousReplicas.Remove(key);
        }

        public static int KeyedHandle(string key)
        {
            int handle;
            return key != null && Keys.TryGetValue(key, out handle) ? handle : 0;
        }

        internal static int LiveReplica(string key)
        {
            int handle = KeyedHandle(key);
            if (handle == 0) return 0;
            Site site = Find(handle);
            if (site != null && !site.Replica) throw new InvalidOperationException("expected a guest replica");
            if (site != null && GameBridge.Alive(site.Structure)) return handle;
            if (site != null) Sites.Remove(site);
            Keys.Remove(key);
            return 0;
        }

        public static void Unkey(string key)
        {
            if (key != null) Keys.Remove(key);
        }

        /// <summary>Sites a seat still has on the ground (diagnostics, regression).</summary>
        public static int PendingFor(string owner)
        {
            if (string.IsNullOrEmpty(owner)) return 0;
            int n = 0;
            for (int i = 0; i < Sites.Count; i++)
                if (Sites[i] != null && Sites[i].Owner == owner) n++;
            return n;
        }

        public static float HeadProgress()
        {
            if (Sites.Count == 0) return -1f;
            return Math.Max(0f, Math.Min(1f, ProgressOf(Sites[0].Work)));
        }

        public static int BuildersOnSite()
        {
            int n = 0;
            for (int i = 0; i < Sites.Count; i++) n += Sites[i].Builders;
            return n;
        }

        public static string Line()
        {
            if (Sites.Count == 0) return "";
            Site s = Sites[0];
            string draft = s.DraftId ?? "";
            string name = draft.StartsWith("bld_") ? draft.Substring(4) : draft;
            int percent = (int)Math.Round(HeadProgress() * 100f);
            return "工地 " + name + " " + percent + "%　在场 " + s.Builders + " 人"
                   + (Sites.Count > 1 ? "　另有 " + (Sites.Count - 1) + " 处" : "");
        }

        public static void Reset()
        {
            Sites.Clear();
            Retired.Clear();
            Keys.Clear();
            PreviousReplicas.Clear();
            _nextHandle = 1;
            _materializationDepth = 0;
            _replicaBatchDepth = 0;
            _pendingTextureManager = null;
            _restoreIndexReady = false;
            RestoreByKey.Clear();
            DuplicateRestoreKeys.Clear();
            RestoreCandidates.Clear();
        }

        private static object NewVector(float x, float y, float z)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector3");
            return Activator.CreateInstance(vt, x, y, z);
        }
    }
}
