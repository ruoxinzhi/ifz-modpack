using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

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
            /// <summary>Seat that ordered this site; the tick only advances its own.</summary>
            public string Owner;
        }

        private static readonly List<Site> Sites = new List<Site>();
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
        private static int _nextHandle = 1;

        /// <summary>Nearby B characters (x, z -> characters). Set by the facade.</summary>
        public static Func<float, float, object[]> BuilderSource;

        public static bool Bound { get { return _bound; } }
        public static string Unavailable { get { return _why; } }
        public static int SiteCount { get { return Sites.Count; } }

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
            Sites.Clear();
            ExecuteCache.Clear();
            _nextHandle = 1;
            _why = "unbound";
        }

        // --------------------------------------------------------------- sites

        /// <summary>
        /// Place one of B's sites. Null = the site is standing and building;
        /// otherwise the refusal reason (nothing is charged when we refuse).
        /// </summary>
        public static string StartSite(string draftId, string kind, float x, float z,
                                       out int handle)
        {
            handle = 0;
            if (!_bound) return "原生工地未就绪：" + _why;
            if (!NetTreasury.Native) return "B 的钱包未就绪：" + NetTreasury.Unavailable;
            object draft;
            string error;
            object structure = CreateStructure(draftId, kind, x, z, out draft, out error);
            if (structure == null) return error;

            try
            {
                object transform = _transform.GetValue(structure, null);
                if (transform == null) return "没有位置";
                _position.SetValue(transform, NewVector(x, 0f, z), null);
                AdjustTerrain(structure);

                InjectPurse(structure);
                ChangeTo(structure, "Constructing");

                object work = _buildWork.GetValue(structure, null);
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
                TryDestroyStructure(structure);
                return "开工失败：" + e.Message;
            }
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
                if (destroy != null) destroy.Invoke(null, new[] { structure });
            }
            catch (Exception) { }
        }

        private static object CreateStructure(string draftId, string kind, float x, float z,
                                              out object draft, out string error)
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

                // farm / minefield / fisherman / clay pit: the controller owns the
                // registration list, so let it create the structure
                string field = NetKinds.ControllerField(kind);
                if (field != null)
                {
                    object router = GameBridge.Resolve(
                        "Gameplay.ObjectOnMap.PlaceableObjectsController");
                    object controller = router == null ? null : ReadField(router, field);
                    MethodInfo create = controller == null ? null
                        : controller.GetType().GetMethod("CreateStructure",
                            BindingFlags.Public | BindingFlags.Instance);
                    if (create == null) { error = "没有可用的建筑控制器"; return null; }
                    object made = create.Invoke(controller, new[] { draft });
                    if (made == null) { error = "控制器没有产出"; return null; }
                    return made;
                }

                // tower / wall / gate: the custom factories the controllers hold
                string factoryName = NetKinds.Factory(kind);
                object factory = factoryName == null ? null : GameBridge.Resolve(factoryName);
                if (factory == null) { error = "场景里没有对应的建筑工厂"; return null; }
                object prefab = PrefabOf(draft);
                if (prefab == null) { error = "建筑缺少预制体"; return null; }
                MethodInfo make = PickCreate(factory.GetType(), kind);
                if (make == null) { error = "工厂没有可用的 Create"; return null; }
                object[] args = kind == NetKinds.Wall
                    ? new[] { prefab, NewVector(x, 0f, z), NewQuaternion(), (object)false }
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

        private static MethodInfo PickCreate(Type factoryType, string kind)
        {
            int wanted = kind == NetKinds.Wall ? 4 : 1;
            foreach (MethodInfo m in factoryType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                if (m.Name == "Create" && m.GetParameters().Length == wanted)
                    return m;
            return null;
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

        private static object NewQuaternion()
        {
            try
            {
                Type qt = ReflectionUtil.FindType("UnityEngine.Quaternion");
                if (qt == null) return null;
                PropertyInfo id = qt.GetProperty("identity",
                    BindingFlags.Public | BindingFlags.Static);
                if (id != null) return id.GetValue(null, null);
                return Activator.CreateInstance(qt, 0f, 0f, 0f, 1f);
            }
            catch (Exception) { return null; }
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
        private static void RebindProduction(object structure)
        {
            try
            {
                PropertyInfo prop = _structureType.GetProperty("ProductionWork",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object work = prop == null ? null : prop.GetValue(structure, null);
                if (work == null) return;
                Type t = work.GetType();
                while (t != null)
                {
                    foreach (FieldInfo f in t.GetFields(
                                 BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (f.FieldType != _stockroomsType) continue;
                        f.SetValue(work, NetTreasury.Purse);
                    }
                    t = t.BaseType;
                }
            }
            catch (Exception e) { ModPackLog.Warn("production rebind: " + e.Message); }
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
            bool wrote = false;
            Type t = state.GetType();
            while (t != null)
            {
                foreach (FieldInfo f in t.GetFields(
                             BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance))
                {
                    if (f.FieldType != _stockroomsType) continue;
                    f.SetValue(state, NetTreasury.Purse);
                    wrote = true;
                }
                t = t.BaseType;
            }
            if (!wrote) throw new InvalidOperationException("Constructing state has no purse field");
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
                    foreach (object item in bag)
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
                try
                {
                    if (site.Work == null) site.Work = _buildWork.GetValue(site.Structure, null);
                    if (site.Work == null)
                    {
                        Sites.RemoveAt(i);
                        continue;
                    }
                    if ((bool)_isDone.GetValue(site.Work, null))
                    {
                        RebindProduction(site.Structure);
                        // The stockroom joins the purse of the seat that ordered the build,
                        // so switch purses for this one call and put the previous seat back:
                        // the caller may be inside a seat context of its own.
                        string prev = NetTreasury.CurrentOwner;
                        NetTreasury.Enter(seat);
                        try { NetTreasury.AdoptStockroom(site.Structure); }
                        finally { NetTreasury.Enter(prev); }
                        Sites.RemoveAt(i);
                        finished.Add(site.Handle);
                        ModPackLog.Info("site finished: " + site.DraftId);
                        continue;
                    }
                    if (site.Replica) continue;       // the peer's copy: no builders
                    object[] builders = BuilderSource == null ? null : BuilderSource(site.X, site.Z);
                    site.Builders = builders == null ? 0 : builders.Length;
                    if (site.Builders == 0) continue;
                    for (int b = 0; b < builders.Length; b++)
                        Execute(site.Work, builders[b]);
                    site.LastProgress = ProgressOf(site.Work);
                }
                catch (Exception)
                {
                    // the structure was destroyed under us: drop the site quietly
                    Sites.RemoveAt(i);
                }
            }
            return finished;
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
        public static int SpawnReplica(string draftId, float x, float z)
        {
            if (!_bound || !NetTreasury.Native) return 0;
            object draft;
            string error;
            object structure = CreateStructure(draftId, null, x, z, out draft, out error);
            if (structure == null)
            {
                ModPackLog.Warn("replica: " + error);
                return 0;
            }
            try
            {
                object transform = _transform.GetValue(structure, null);
                if (transform != null) _position.SetValue(transform, NewVector(x, 0f, z), null);
                AdjustTerrain(structure);
                InjectPurse(structure);
                ChangeTo(structure, "Constructing");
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
                ModPackLog.Warn("replica: " + e.Message);
                return 0;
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

        public static void SetReplicaProgress(int handle, float progress)
        {
            Site site = Find(handle);
            if (site == null || site.Work == null) return;
            try
            {
                MethodInfo set = _setProgress;
                if (set != null) set.Invoke(site.Work, new object[] { Clamp01(progress), true });
            }
            catch (Exception) { }
        }

        public static void FinishReplica(int handle)
        {
            Site site = Find(handle);
            if (site == null) return;
            try
            {
                MethodInfo build = _buildNow;
                if (build == null)
                    build = _structureType.GetMethod("BuildImmediately",
                        BindingFlags.Public | BindingFlags.Instance);
                if (build != null) build.Invoke(site.Structure, null);
                if (site.Work != null) site.LastProgress = ProgressOf(site.Work);
            }
            catch (Exception e) { ModPackLog.Warn("replica finish: " + e.Message); }
        }

        public static void DropReplica(int handle)
        {
            Site site = Find(handle);
            if (site == null) return;
            Sites.Remove(site);
            try
            {
                Type objectType = ReflectionUtil.FindType("UnityEngine.Object");
                MethodInfo destroy = objectType == null ? null
                    : objectType.GetMethod("Destroy", BindingFlags.Public | BindingFlags.Static,
                        null, new[] { objectType }, null);
                if (destroy != null) destroy.Invoke(null, new[] { site.Structure });
            }
            catch (Exception e) { ModPackLog.Warn("replica drop: " + e.Message); }
        }

        private static Site Find(int handle)
        {
            for (int i = 0; i < Sites.Count; i++)
                if (Sites[i].Handle == handle) return Sites[i];
            return null;
        }

        private static float Clamp01(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }

        /// <summary>Remember which local object draws a host structure id.</summary>
        public static void MapKey(string key, int handle)
        {
            if (!string.IsNullOrEmpty(key) && handle != 0) Keys[key] = handle;
        }

        public static int KeyedHandle(string key)
        {
            int handle;
            return key != null && Keys.TryGetValue(key, out handle) ? handle : 0;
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
            string name = s.DraftId.StartsWith("bld_") ? s.DraftId.Substring(4) : s.DraftId;
            int percent = (int)Math.Round(HeadProgress() * 100f);
            return "工地 " + name + " " + percent + "%　在场 " + s.Builders + " 人"
                   + (Sites.Count > 1 ? "　另有 " + (Sites.Count - 1) + " 处" : "");
        }

        public static void Reset()
        {
            Sites.Clear();
            Keys.Clear();
            _nextHandle = 1;
        }

        private static object NewVector(float x, float y, float z)
        {
            Type vt = ReflectionUtil.FindType("UnityEngine.Vector3");
            return Activator.CreateInstance(vt, x, y, z);
        }
    }
}
