using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

internal static class FullAuditAreaWorkRegressionTests
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static Type Bridge { get { return typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetAreaWorks"); } }
    private static readonly List<NetMessage> Sent = new List<NetMessage>();
    private static readonly List<NetMessage> Published = new List<NetMessage>();
    private static bool Guest;
    private static int WorldReads;
    private static object Call(string method, params object[] args)
    { MethodInfo m = Bridge == null ? null : Bridge.GetMethod(method, Static); return m == null ? null : m.Invoke(null, args); }
    private static void Set(string field, object value)
    { FieldInfo f = Bridge == null ? null : Bridge.GetField(field, Static); if (f != null) f.SetValue(null, value); }
    private static void Submit(object intent)
    { object message = Call("EncodeIntent", intent, (ushort)45601); if (message is NetMessage) Sent.Add((NetMessage)message); }
    private static bool Prefix(object controller, object[] arguments, out object state)
    {
        MethodInfo method = Bridge == null ? null : Bridge.GetMethod("CreatePrefix", Static);
        object[] args = { controller, arguments, null, null };
        bool run = method == null || (bool)method.Invoke(null, args); state = args[3]; return run;
    }
    private enum ResourceID { None, res_wood, res_metal, res_bricks }
    private enum WorkStatus { NoResources, InProgress, Completed }
    private sealed class TypeData
    { public string Name; public ResourceID ResourceID; }
    private sealed class Types
    {
        public readonly List<TypeData> All = new List<TypeData>();
        public TypeData GetType(ResourceID resource)
        { return All.Find(t => t.ResourceID == resource && t.Name != "PlantTree"); }
    }
    private sealed class Resident
    { public string Id; public Vector3 Position; public bool IsTired; }
    private sealed class Draft { public string PrefabName = "test-tree"; public NativePrefab Prefab = new NativePrefab(); }
    private sealed class NativePrefab
    {
        public string name = "test-tree";
        public object GetComponent(Type type) { var value=new TreeLike();value.gameObject.name=name;return value; }
    }
    private sealed class DraftList { public readonly List<Draft> Elements=new List<Draft>{new Draft()}; }
    private sealed class TreeSet { public readonly DraftList Trees=new DraftList(); }
    private sealed class TreeConfigs { public readonly TreeSet DeciduousTreeSet=new TreeSet(); }
    private sealed class Purse { }
    private sealed class EconomyConfig { public int MaxAutoAssignWorkers = 4; }
    private sealed class NativeGameConfig { public float maxAreaWorkDiameter = 80f, maxAreaTreePlantingDiameter = 80f; }
    private sealed class NativePlantConfig { public int MaxObjectsInOneCursor = 1000; }
    private sealed class NativeAssignSignal{public Area Work;public int Amount;public bool Manual;public NativeAssignSignal(Area work,int amount,bool manual){Work=work;Amount=amount;Manual=manual;}}
    private sealed class NativePrioritySignal{public Area Work;public int Priority;public bool All;public NativePrioritySignal(Area work,int priority,bool all){Work=work;Priority=priority;All=all;}}
    private sealed class NativeWorkController
    {
        public int AssignCalls;public bool Manual,GlobalPriority;
        public void AssignWorkers(NativeAssignSignal signal){AssignCalls++;Manual=signal.Manual;int added=0;foreach(Resident person in Controller.Available)if(NetPopulation.OwnerOf(person)==Call("OwnerOfWork",signal.Work) as string&&added<signal.Amount&&signal.Work.AddWorker(person))added++;}
        public void OnPriorityChange(NativePrioritySignal signal){GlobalPriority|=signal.All;signal.Work.Priority=signal.Priority;}
    }
    private sealed class NativeKeys{public bool IsShifPressed;}
    private sealed class NativePanel
    {
        public Area _work;public readonly NativeKeys _gameKeysController=new NativeKeys();public bool _isAlarm;
        public void Add(){}public void Remove(){}public void AddMaxWorkers(){}public void RemoveAllWorkers(){}
        public void IncreaseMaxWorkers(){}public void DecreaseMaxWorkers(){}public void OnPriorityPressed(int priority,bool left){}
    }
    private sealed class NativeAreaPanel
    {
        public Area _areaWork;
        public void Cancel()
        {object allowed=Call("CancelUiPrefix",this);if(!(allowed is bool)||((bool)allowed))_areaWork.DeleteWork();}
    }
    private sealed class MapPoint { public long ID; public string Payload; public Dictionary<string,string> Tags = new Dictionary<string,string>(); }
    private sealed class NativeMap{public readonly NativeMapData Data=new NativeMapData();}
    private sealed class NativeMapData{public readonly List<MapPoint> Points=new List<MapPoint>();}
    private sealed class NativeFactory
    {
        public Gatherable Create(MapPoint point, Vector3 position, Gatherable prefab)
        {
            Gatherable result = prefab is TreeLike ? new TreeLike { Id = point.ID } : new Gatherable { Id=point.ID }; result.transform.position=position;
            result.Work = new Child { GatherableObject=result }; Objects.GatherableObjects[result.Id]=result;
            Controller._map.Data.Points.Add(point);
            Call("MapCreatedPostfix", result, new object[]{ point, position, prefab }); return result;
        }
    }
    private class Gatherable : MonoBehaviour
    {
        public long Id; public bool GatheringDisable, IsDestroyed, IsInAreaWork;
        public Child Work; public Area AreaWork; public int GatherEvents, ResourcesSpawned;
        public bool IsGatheringBlocked { get { return GatheringDisable || IsInAreaWork; } }
        public Child GetWork() { return Work; }
        public void Select() { }
        public void Deselect() { }
        public void RemoveMe() { IsDestroyed = true; UnityEngine.Object.Destroy(this); }
        public void RemoveFromMapData() { IsDestroyed = true; }
        public void Dispose() { IsDestroyed = true; UnityEngine.Object.Destroy(this); }
    }
    private sealed class GrowthInfo
    {
        public static int SerializationChecks;
        public long ID; public int ChoppingDay; public bool IgnoreRegrowthDayilyLimit,IsBeingReplanted;
        public Vector3 StartPosition,StartLocalScale,CurrentLocalScale; public Quaternion StartRotation;
        public bool ShouldSerializeStartPosition(){SerializationChecks++;return false;}
        public bool ShouldSerializeStartLocalScale(){SerializationChecks++;return false;}
        public bool ShouldSerializeCurrentLocalScale(){SerializationChecks++;return false;}
        public bool ShouldSerializeStartRotation(){SerializationChecks++;return false;}
    }
    private sealed class TreeLike : Gatherable
    {
        public Vector3 StartPosition,StartLocalScale; public Quaternion StartRotation;
        public Vector3 CurrentLocalScale { get { WorldReads++;return transform.localScale; } }
        public readonly Draft TreeDraft=new Draft();
        public void SetStartValues(Quaternion rotation,Vector3 position,Vector3 scale,bool ignore)
        {StartRotation=rotation;StartPosition=position;StartLocalScale=scale;}
        public void SetCurrentLocalScale(Vector3 scale){transform.localScale=scale;}
        public void LoadCurrentState(GrowthInfo info){SetStartValues(info.StartRotation,info.StartPosition,info.StartLocalScale,true);SetCurrentLocalScale(info.CurrentLocalScale);}
        public void SetPosition(Vector3 point){transform.position=point;}
        public void SetRotation(float angle){transform.rotation=Quaternion.Euler(0,angle,0);}
        public Child OnCursorReleased(bool place){return place?new PlantChild(this):null;}
    }
    private sealed class NativeRegrowth
    {
        public readonly Dictionary<long,GrowthInfo> _growingTreeInfos=new Dictionary<long,GrowthInfo>();
        public int Created;
        public void CreateRegatherable(MapPoint point,Gatherable prefab,Vector3 position,Quaternion rotation,Vector3 scale)
        {
            TreeLike tree=(TreeLike)new NativeFactory().Create(point,position,prefab);Created++;
            tree.GatheringDisable=true;
            tree.SetStartValues(rotation,position,scale,true);tree.SetCurrentLocalScale(new Vector3(scale.x*.3f,scale.y*.3f,scale.z*.3f));
            _growingTreeInfos[point.ID]=new GrowthInfo{ID=point.ID,StartPosition=position,StartRotation=rotation,StartLocalScale=scale,CurrentLocalScale=tree.CurrentLocalScale};
        }
    }
    private class Child
    {
        private Purse _stockroomsController;
        private readonly NativeChildData _data=new NativeChildData();
        private Vector3 _position;
        private float _timeGathering,_timeToGather=10f;
        public Gatherable GatherableObject; public Area ParentWork;
        public int MaxWorkers = 2; public float Progress; public bool IsDone,IsGatheringDone;public Vector3 DetachedPosition;
        public ResourceID ResourceToDrop = ResourceID.res_wood;
        public object GetRelatedStructure() { return null; }
        public Vector3 GetPosition() { return GatherableObject==null?(DetachedPosition.x==0?_position:DetachedPosition):GatherableObject.transform.position; }
        public IDictionary GetProfit() { return new Dictionary<ResourceID, float> { { ResourceToDrop, 8f } }; }
        public void SetProgress(float progress, bool silent = false) { Progress = progress; }
        public void GatheringDone(bool instantiateResources)
        { IsGatheringDone=true;GatherableObject.GatherEvents++; if (instantiateResources) GatherableObject.ResourcesSpawned++; GatherableObject.Dispose();if(_timeGathering<_timeToGather)MarkDone(); }
        public void DeleteWork() { IsDone = true; }
        public void MarkDone(){IsDone=true;if(ParentWork!=null)ParentWork.RemoveWork(this);}
        public void SetDone(){MarkDone();}
    }
    private sealed class NativeChildData{public int MaxWorkers=2;public float TimeToGather=10;}
    private sealed class NativeChildFactory{public Child Create(NativeChildData data){return new Child{MaxWorkers=data.MaxWorkers,IsGatheringDone=true};}}
    private sealed class PlantChild:Child
    {
        public readonly TreeLike GhostTree; private Draft _treeDraft; private string _treeType="deciduous";
        public PlantChild(TreeLike tree){GhostTree=tree;GatherableObject=tree;_treeDraft=tree.TreeDraft;}
        public new void DeleteWork(){IsDone=true;GhostTree.RemoveMe();}
    }
    private sealed class Area
    {
        private Purse _stockroomsController;
        public readonly List<Child> Works = new List<Child>();
        private readonly List<Resident> _workers = new List<Resident>();
        private int _maxWorkers, _initialMaxWorkers, _priority = 3;
        public TypeData AreaWorkType; public bool IsDone; private int _completedWorks;
        public int CompletedWorks { get { return _completedWorks; } }
        public int InitialMaxWorkers { get { return _initialMaxWorkers; } }
        public int MaxWorkers { get { return _maxWorkers; } set { _maxWorkers = value; } }
        public int Priority { get { return _priority; } set { _priority = value; } }
        public IReadOnlyList<Resident> Workers { get { return _workers; } }
        public float Progress { get; private set; }
        public readonly Dictionary<ResourceID, float> _profit = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _startingProfit = new Dictionary<ResourceID, float>();
        public event Action<Resident> OnWorkerAdded, OnWorkerRemoved;
        public event Action<int, Area> OnMaxWorkerChange;
        public event Action<Area,int> OnWorkersCountChange;
        public event Action OnPriorityChanged, OnWorkerRested;
        public event Action<Area> OnProfitChanged;
        public IReadOnlyDictionary<ResourceID, float> Profit { get { return _profit; } }
        public IReadOnlyDictionary<ResourceID, float> StartingProfit { get { return _startingProfit; } }
        public object GetRelatedStructure() { return null; }
        public Vector3 GetPosition() { return Works.Count == 0 ? Vector3.zero : Works[0].GetPosition(); }
        public void Initialize(List<Child> works, int maximum, bool assign)
        {
            Call("InitializePrefix", this);
            foreach (Child child in works)
            { Works.Add(child); child.ParentWork = this; if(child.GatherableObject!=null){child.GatherableObject.AreaWork = this; child.GatherableObject.IsInAreaWork = true;} _maxWorkers += child.MaxWorkers; }
            _initialMaxWorkers = _maxWorkers;
            _profit[ResourceID.res_wood] = works.Count * 8f; _startingProfit[ResourceID.res_wood] = works.Count * 8f;
            if (assign)
                foreach (Resident person in Controller.Available)
                {
                    if (_workers.Count >= maximum) break;
                    string owner = Call("OwnerOfWork", this) as string ?? NetBases.HostSeat;
                    if (NetPopulation.OwnerOf(person) == owner) _workers.Add(person);
                }
        }
        public void RemoveAllWorkers() { _workers.Clear(); }
        public void RemoveWork(Child child)
        {
            if(!Works.Contains(child))return;_completedWorks++;
            int remove=Math.Max(0,child.MaxWorkers-(_initialMaxWorkers-MaxWorkers));
            _initialMaxWorkers-=child.MaxWorkers;if(remove>0)MaxWorkers-=remove;Works.Remove(child);
        }
        public void RemoveWorker() { if (_workers.Count > 0) _workers.RemoveAt(0); }
        public void RemoveWorker(Resident person){_workers.Remove(person);}
        public bool AddWorker(Resident person){if(_workers.Contains(person)||_workers.Count>=MaxWorkers)return false;_workers.Add(person);return true;}
        public int GetTiredWorkersCount()
        {
            object[] args={this,0};MethodInfo hook=Bridge.GetMethod("TiredCountPrefix",Static);
            if(hook!=null&&!(bool)hook.Invoke(null,args))return (int)args[1];
            int n = 0; foreach (Resident p in _workers) if (p.IsTired) n++; return n;
        }
        public void SetProgress(float progress, bool silent = false) { Progress = progress; }
        public void DeleteWork()
        {
            object answer = Call("CancelPrefix", this); if (answer is bool && !(bool)answer) return;
            IsDone = true; RemoveAllWorkers();
            foreach (Child c in Works) if(c.GatherableObject!=null){ c.GatherableObject.IsInAreaWork = false; c.GatherableObject.AreaWork = null; }
            Controller._areaWorks.Remove(this);
        }
    }
    private sealed class AreaController
    {
        public readonly TreeConfigs _treesConfig=new TreeConfigs();
        public readonly NativeMap _map=new NativeMap();
        public readonly CountingAreaList _areaWorks = new CountingAreaList();
        public readonly List<Resident> Available = new List<Resident>();
        public readonly Types AreaWorkTypesContainer = new Types();
        public int Created;
        public bool FailInitialize;
        public readonly IconPool _iconsPool=new IconPool();
        public readonly List<TreeLike> Ghosts=new List<TreeLike>();
        public TreeLike CreateTree(Draft draft,string type){var tree=new TreeLike();Ghosts.Add(tree);return tree;}
        public Area CreateAreaWork(TypeData type, List<Child> works, int maximum, bool assignWorkers)
        {
            object state; if (!Prefix(this, new object[] { type, works, maximum, assignWorkers }, out state)) return null;
            Exception failure=null;try
            {
                var area = new Area { AreaWorkType = type };var icon=new NativeIcon();_iconsPool.Live.Add(icon);
                Call("CreateIconPrefix",icon,new object[]{type,area,this});
                area.Initialize(works, maximum, assignWorkers);
                if(FailInitialize)throw new InvalidOperationException("native initialization failed");
                Created++; _areaWorks.Add(area); Call("CreatePostfix", area, state); return area;
            }
            catch(Exception error){failure=error;throw;}
            finally { Call("CreateFinalizer", failure, state); }
        }
    }
    private sealed class NativeIcon{public bool _isInPool;}
    private sealed class IconPool
    {public readonly List<NativeIcon> Live=new List<NativeIcon>();public void Despawn(NativeIcon icon){icon._isInPool=true;Live.Remove(icon);}}
    private sealed class CountingAreaList : IEnumerable<Area>, IEnumerable
    {
        private readonly List<Area> _items = new List<Area>();
        public int Enumerations;
        public int Count { get { return _items.Count; } }
        public Area this[int index] { get { return _items[index]; } }
        public void Add(Area item) { _items.Add(item); }
        public bool Remove(Area item) { return _items.Remove(item); }
        public bool Contains(Area item) { return _items.Contains(item); }
        public void Clear() { _items.Clear(); }
        public IEnumerator<Area> GetEnumerator()
        { Enumerations++; return _items.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator()
        { Enumerations++; return _items.GetEnumerator(); }
    }
    private sealed class Container
    { public readonly Dictionary<long, Gatherable> GatherableObjects = new Dictionary<long, Gatherable>(); }
    private static AreaController Controller;
    private static Container Objects;
    private static NativeRegrowth Regrowth;
    private static void Configure()
    {
        typeof(GameBridge).GetField("_stockrooms",Static).SetValue(null,new Purse());
        Set("Active", (Func<bool>)(() => true)); Set("GuestMode", (Func<bool>)(() => Guest));
        Set("CanSend", (Func<bool>)(() => true)); Set("MySeat", (Func<string>)(() => "p1"));
        FieldInfo submit = Bridge == null ? null : Bridge.GetField("Submit", Static);
        if (submit != null) submit.SetValue(null, Delegate.CreateDelegate(submit.FieldType, typeof(FullAuditAreaWorkRegressionTests).GetMethod("Submit", Static)));
        Set("Publish", (Action<NetMessage>)(message => Published.Add(message)));
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        types["Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController"] = typeof(AreaController);
        types["Controllers.GatherableObjectContainer"] = typeof(Container);
        types["Gameplay.GameResources.ResourceID"] = typeof(ResourceID);
        types["Gameplay.Units.Workers.AreaWork"] = typeof(Area);
        types["Gameplay.EconomyConfig"] = typeof(EconomyConfig);
        types["Game.GameConfig"] = typeof(NativeGameConfig);
        types["RegenerableObjectsConfig"] = typeof(NativePlantConfig);
        types["Gameplay.Units.Workers.WorkSystem.WorkController"]=typeof(NativeWorkController);
        types["Gameplay.Units.Workers.WorkSystem.Works.GatherResourcesWork+Factory"]=typeof(NativeChildFactory);
        types["Gameplay.ObjectOnMap.Tree"] = typeof(TreeLike);
        types["Controllers.GatherableObjectsFactory"] = typeof(NativeFactory);
        types["RegatherableObjectsController"] = typeof(NativeRegrowth);
        typeof(ReflectionUtil).GetField("_assemblyCount", Static).SetValue(null, AppDomain.CurrentDomain.GetAssemblies().Length);
        IDictionary instances = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
        IDictionary at = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
        instances[typeof(AreaController)] = Controller; at[typeof(AreaController)] = Time.unscaledTime;
        instances[typeof(Container)] = Objects; at[typeof(Container)] = Time.unscaledTime;
        instances[typeof(EconomyConfig)] = new EconomyConfig(); at[typeof(EconomyConfig)] = Time.unscaledTime;
        instances[typeof(NativeGameConfig)] = new NativeGameConfig();at[typeof(NativeGameConfig)]=Time.unscaledTime;
        instances[typeof(NativePlantConfig)] = new NativePlantConfig();at[typeof(NativePlantConfig)]=Time.unscaledTime;
        instances[typeof(NativeWorkController)]=new NativeWorkController();at[typeof(NativeWorkController)]=Time.unscaledTime;
        instances[typeof(NativeChildFactory)]=new NativeChildFactory();at[typeof(NativeChildFactory)]=Time.unscaledTime;
        if(Regrowth==null)Regrowth=new NativeRegrowth();instances[typeof(NativeRegrowth)]=Regrowth;at[typeof(NativeRegrowth)]=Time.unscaledTime;
    }
    private static Gatherable Object(long id, float x, ResourceID resource = ResourceID.res_wood)
    {
        var value = new Gatherable { Id = id }; value.transform.position = new Vector3(x, 0, 12);
        value.Work = new Child { GatherableObject = value, ResourceToDrop = resource };
        Objects.GatherableObjects.Add(id, value); return value;
    }
    private static List<NetMessage> Baseline()
    { var list = new List<NetMessage>(); IEnumerable stream = Call("Baseline") as IEnumerable; if (stream != null) foreach (object m in stream) if (m is NetMessage) list.Add((NetMessage)m); return list; }
    private static string Execute(NetMessage message)
    { Configure(); return message == null ? "no command" : Call("ExecutePayload", message.Payload) as string ?? (Bridge == null ? "no authority bridge" : null); }

    internal static void Run(Action<string, bool, string> check)
    {
        var oldFields = new Dictionary<FieldInfo, object>();
        FieldInfo nativePurse=typeof(GameBridge).GetField("_stockrooms",Static);oldFields[nativePurse]=nativePurse.GetValue(null);
        foreach (Type t in new[] { typeof(NetPopulation), typeof(NetWorkOrders) })
            foreach (FieldInfo f in t.GetFields(Static)) if (!f.IsLiteral && !f.IsInitOnly) oldFields[f] = f.GetValue(null);
        if(Bridge!=null)foreach(FieldInfo f in Bridge.GetFields(Static))if(!f.IsLiteral&&!f.IsInitOnly)oldFields[f]=f.GetValue(null);
        IDictionary types = (IDictionary)typeof(ReflectionUtil).GetField("Resolved", Static).GetValue(null);
        IDictionary resolved = (IDictionary)typeof(GameBridge).GetField("Resolved", Static).GetValue(null);
        IDictionary at = (IDictionary)typeof(GameBridge).GetField("ResolvedAt", Static).GetValue(null);
        var oldTypes = Copy(types); var oldResolved = Copy(resolved); var oldAt = Copy(at);
        object oldCount = typeof(ReflectionUtil).GetField("_assemblyCount", Static).GetValue(null);
        IDictionary purses = (IDictionary)typeof(NetTreasury).GetField("Purses", Static).GetValue(null);
        var oldPurses = Copy(purses);
        string keep = NetCoop.CurrentOwner; var oldPopulation = NetPopulation.Export();
        try
        {
            Call("Reset"); NetPopulation.Reset(); Sent.Clear(); Published.Clear(); Guest = true;
            Controller = new AreaController(); Objects = new Container();
            Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(seat, true); seatType.GetField("Controller").SetValue(seat, new Purse()); purses["p1"] = seat;purses["p0"]=seat;
            var wood = new TypeData { Name = "wood", ResourceID = ResourceID.res_wood };
            Controller.AreaWorkTypesContainer.All.Add(wood);
            Controller.AreaWorkTypesContainer.All.Add(new TypeData { Name = "all", ResourceID = ResourceID.None });
            Configure();
            NetPopulation.Active = () => true; NetPopulation.GuestMode = () => Guest;
            NetCoop.Enter("p1");
            var a = Object(7001, 20); var b = Object(7002, 25);
            var host = new Resident { Id = "area-host", Position = a.transform.position };
            var own = new Resident { Id = "area-guest", Position = a.transform.position };
            NetPopulation.Bind(host, "p0"); NetPopulation.Bind(own, "p1"); Controller.Available.Add(host); Controller.Available.Add(own);
            Controller.CreateAreaWork(wood, new List<Child> { a.Work, b.Work }, 4, true);
            check("Native area: guest native creation submits one intent without mutating its shadow world",
                Sent.Count == 1 && Controller.Created == 0 && !a.IsInAreaWork && !b.IsInAreaWork,
                "sent=" + Sent.Count + " localCreated=" + Controller.Created);
            NetMessage create = Sent.Count > 0 ? Sent[0] : null;
            Guest = false; string error = Execute(create);
            Area area = Controller._areaWorks.Count == 0 ? null : Controller._areaWorks[0];
            check("Native area: host reconstructs native work using its own stable map objects",
                error == null && area != null && area.Works.Count == 2 && a.IsInAreaWork && b.IsInAreaWork, error ?? "host works=" + Controller._areaWorks.Count);
            check("Native area: ownership exists before native automatic workforce assignment",
                area != null && area.Workers.Count == 1 && ReferenceEquals(area.Workers[0], own)
                    && Call("OwnerOfWork", area) as string == "p1" && Call("OwnerOfWork", a.Work) as string == "p1",
                "owner=" + (area == null ? "missing" : Call("OwnerOfWork", area)));
            int before = Controller.Created; error = Execute(create);
            check("Native area: already occupied gatherables cannot create a second native task",
                error != null && Controller.Created == before, error ?? "duplicate accepted");
            var snapshots = Baseline();
            check("Native area: initial state includes a complete native task and resident roster",
                snapshots.Exists(m=>m.Payload.Length>30&&m.Payload[0]==1), "packets=" + snapshots.Count);
            if (area != null) area.DeleteWork();
            Call("Tick");
            NetMessage retirement = Published.Count > 0 ? Published[Published.Count-1] : null;
            check("Native area: native cancellation retires state without harvesting its map objects",
                area != null && area.IsDone && a.GatherEvents == 0 && b.GatherEvents == 0 && !a.IsInAreaWork
                    && Published.Count > 0, "published=" + Published.Count + " harvest=" + a.GatherEvents);
            Call("Reset"); Sent.Clear(); Published.Clear(); Controller = new AreaController();
            Controller.AreaWorkTypesContainer.All.Add(wood); Controller.AreaWorkTypesContainer.All.Add(new TypeData { Name = "all", ResourceID = ResourceID.None });
            Objects = new Container(); a = Object(7001, 20); b = Object(7002, 25); Guest = true; Configure();
            foreach (NetMessage message in snapshots) Call("Receive", message.Payload); Call("ApplyPending");
            Area mirror = Controller._areaWorks.Count == 0 ? null : Controller._areaWorks[0];
            check("Native area: authoritative task rebuilds the native guest icon and information model",
                mirror != null && mirror.Works.Count == 2 && a.IsInAreaWork && Call("OwnerOfWork", mirror) as string == "p1",
                "mirrored=" + Controller._areaWorks.Count);
            if (mirror != null) mirror.DeleteWork();
            check("Native area: guest cancel sends intent and retains native task until host confirmation",
                mirror != null && !mirror.IsDone && Controller._areaWorks.Contains(mirror) && Sent.Count == 1,
                "sent=" + Sent.Count + " alive=" + (mirror != null && !mirror.IsDone));
            bool malformedRejected = false; int tasks = Controller._areaWorks.Count;
            try { Call("Receive", new byte[] { 1, 255, 255, 255 }); } catch (TargetInvocationException) { malformedRejected = true; }
            check("Native area: malformed state is rejected without replacing native task state",
                malformedRejected && Controller._areaWorks.Count == tasks, "rejected=" + malformedRejected);
            if (retirement != null) { Call("Receive", retirement.Payload); Call("ApplyPending"); }
            check("Native area: host retirement removes the native guest task and child ownership",
                mirror != null && mirror.IsDone && Controller._areaWorks.Count == 0 && Call("OwnerOfWork", a.Work) == null,
                "remaining=" + Controller._areaWorks.Count + " childOwner=" + Call("OwnerOfWork", a.Work));
            foreach (NetMessage message in snapshots) Call("Receive", message.Payload); Call("ApplyPending");
            check("Native area: an older snapshot cannot resurrect an explicitly retired task",
                Controller._areaWorks.Count == 0, "remaining=" + Controller._areaWorks.Count);
            Call("Reset");
            check("Native area: room reset discards task ownership and pending commands",
                mirror == null ? Bridge != null : Call("OwnerOfWork", mirror) == null, "oldOwner=" + (mirror == null ? "none" : Call("OwnerOfWork", mirror)));
            NativeLoadedTask(check, wood, snapshots);
            WorldGather(check);
            PlantFlow(check);
            WorldScale(check);
            StableWorldSnapshot(check);
            BaselineWorldDeltas(check);
            TaskSnapshotScale(check);
            BaselineCreationDuringJoin(check, wood);
            FailureAndPersistence(check);
            LateWorldAndRegrowth(check);
            PanelRefresh(check,wood);
            CreationBoundaries(check,wood);
            ReconnectLifecycle(check,wood);
            PartialCompletion(check,wood);
            PreRoomWorld(check);
            SavedRoster(check,wood);
            WorkforceControls(check,wood);
            CancellationControls(check,wood);
            LateHaulingTask(check,wood);
        }
        finally
        {
            Call("Reset"); NetPopulation.Reset(); NetPopulation.Import(oldPopulation); NetCoop.Enter(keep);
            foreach (var field in oldFields) field.Key.SetValue(null, field.Value);
            Restore(types, oldTypes); Restore(resolved, oldResolved); Restore(at, oldAt);
            Restore(purses, oldPurses);
            typeof(ReflectionUtil).GetField("_assemblyCount", Static).SetValue(null, oldCount);
        }
    }
    private static byte[] UiState(int maximum,int priority,int tired,int people,float profit,bool includePerson=true)
    {
        var writer=new NetWriter().U8(1).Text("ui-task").Text("p1").I32(1).Bool(false).Text("wood").Text("res_wood")
            .I32(maximum).I32(2).U8((byte)priority).U16((ushort)tired).I32(0).F32(.25f)
            .U16(1).Bool(false).Text("21001").Text("").Text("").F32(20).F32(0).F32(12).F32(0).F32(.25f).Bool(false).Text("")
            .U16((ushort)people);
        if(people>0)writer.Text(includePerson?"ui-person":"late-person");
        return writer.U16(1).Text("res_wood").F32(profit).U16(1).Text("res_wood").F32(8).Build();
    }
    private static void PanelRefresh(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();
        Controller.AreaWorkTypesContainer.All.Add(wood);Object(21001,20);
        IDictionary index=(IDictionary)typeof(NetUnits).GetField("Index",Static).GetValue(null);var keep=Copy(index);
        FieldInfo bound=typeof(NetUnits).GetField("_bound",Static);object oldBound=bound.GetValue(null);
        try
        {
            bound.SetValue(null,true);index["ui-person"]=new Resident{Id="ui-person",IsTired=false};
            Call("Receive",UiState(2,3,0,0,8));Call("ApplyPending");Area job=Controller._areaWorks[0];
            int count=-1,max=-1,tired=-1,priority=-1;float profit=-1;
            job.OnWorkerAdded+=p=>count=job.Workers.Count;job.OnWorkerRemoved+=p=>count=job.Workers.Count;
            job.OnMaxWorkerChange+=(old,work)=>max=work.MaxWorkers;job.OnPriorityChanged+=()=>priority=job.Priority;
            job.OnWorkerRested+=()=>tired=job.GetTiredWorkersCount();job.OnProfitChanged+=work=>profit=work.Profit[ResourceID.res_wood];
            Call("Receive",UiState(1,6,1,1,3));Call("ApplyPending");
            check("Native area: mirrored changes refresh native worker, limit, priority, fatigue and profit subscribers",
                count==1&&max==1&&priority==6&&tired==1&&profit==3,"count="+count+" max="+max+" priority="+priority+" tired="+tired+" profit="+profit);
            Call("Receive",UiState(1,6,0,0,3));Call("ApplyPending");
            check("Native area: worker removal and recovery refresh the open native panel",count==0&&tired==0,"count="+count+" tired="+tired);
        }finally{Restore(index,keep);bound.SetValue(null,oldBound);}
    }
    private static void CreationBoundaries(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Sent.Clear();
        Controller.AreaWorkTypesContainer.All.Add(wood);var a=Object(22001,0);var b=Object(22002,81);
        Controller.CreateAreaWork(wood,new List<Child>{a.Work,b.Work},1,true);Guest=false;string error=Execute(Sent[0]);
        check("Native area: host rejects gathered objects spanning beyond the native selection diameter",error!=null&&Controller.Created==0,error??"accepted");
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Sent.Clear();
        var plant=new TypeData{Name="PlantTree",ResourceID=ResourceID.None};Controller.AreaWorkTypesContainer.All.Add(plant);
        Controller.CreateAreaWork(plant,new List<Child>{new PlantChild(new TreeLike()),new PlantChild(new TreeLike{transform={position=new Vector3(5,0,0)}})},1,true);
        Guest=false;Configure();IDictionary instances=(IDictionary)typeof(GameBridge).GetField("Resolved",Static).GetValue(null);
        ((NativePlantConfig)instances[typeof(NativePlantConfig)]).MaxObjectsInOneCursor=1;error=Call("ExecutePayload",Sent[0].Payload) as string;
        check("Native area: host enforces the native planting cursor object cap before creating ghosts",error!=null&&Controller.Created==0&&Controller.Ghosts.Count==0,error??"accepted");
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Sent.Clear();Controller.AreaWorkTypesContainer.All.Add(plant);
        Controller.CreateAreaWork(plant,new List<Child>{new PlantChild(new TreeLike())},1,true);Guest=false;Controller.FailInitialize=true;error=Execute(Sent[0]);
        bool removed=true;foreach(TreeLike ghost in Controller.Ghosts)removed&=ghost.IsDestroyed;
        check("Native area: native initialization failure releases previews, icon pool entries and task ownership",
            error!=null&&Controller._areaWorks.Count==0&&Controller._iconsPool.Live.Count==0&&removed,"error="+error+" icons="+Controller._iconsPool.Live.Count+" cleaned="+removed);
    }
    private static void ReconnectLifecycle(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        var map=Object(23001,20);Area host=Controller.CreateAreaWork(wood,new List<Child>{map.Work},0,false);
        Call("MapRemovedPostfix",Object(23002,25));Call("ResetTransport");var owners=new HashSet<string>();Call("CollectRecoveryAssetOwners",owners);
        check("Native area: transport reset retains host tasks, world changes and recovery ownership",
            Call("OwnerOfWork",host) as string=="p1"&&Baseline().Count>=2&&owners.Contains("p1"),"owner="+Call("OwnerOfWork",host)+" retainedOwners="+owners.Count);
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);Object(21001,20);
        Call("Receive",UiState(2,3,0,0,8));Call("ApplyPending");Area stale=Controller._areaWorks[0];Call("ResetTransport");
        Call("Receive",new byte[]{3});Call("Receive",new byte[]{4});Call("ApplyPending");
        check("Native area: reconnect baseline removes tasks absent from the authoritative world",
            stale.IsDone&&Controller._areaWorks.Count==0&&Call("OwnerOfWork",stale)==null,"remaining="+Controller._areaWorks.Count);
        Set("Active",(Func<bool>)(()=>false));Area nativeStale=Controller.CreateAreaWork(wood,new List<Child>{Object(23003,28).Work},0,false);
        Set("Active",(Func<bool>)(()=>true));Call("Receive",new byte[]{3});Call("Receive",new byte[]{4});Call("ApplyPending");
        check("Native area: complete reconnect baseline also removes unmatched native-save tasks",nativeStale.IsDone&&Controller._areaWorks.Count==0,"remaining="+Controller._areaWorks.Count);
    }
    private static void PartialCompletion(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        var a=Object(24001,20);var b=Object(24002,25);Area host=Controller.CreateAreaWork(wood,new List<Child>{a.Work,b.Work},0,false);var first=Baseline();
        a.Work.Progress=.5f;a.Work.IsGatheringDone=true;a.Dispose();Call("GatheringPostfix",a.Work,new object[]{true});host.MaxWorkers=1;var second=Baseline();
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);a=Object(24001,20);b=Object(24002,25);
        foreach(NetMessage state in first)Call("Receive",state.Payload);Call("ApplyPending");Area mirror=Controller._areaWorks[0];
        foreach(NetMessage state in second)Call("Receive",state.Payload);Call("ApplyPending");
        check("Native area: harvested child identity remains usable while remaining work still updates",
            a.IsDestroyed&&Math.Abs(a.Work.Progress-.5f)<.01f&&mirror.MaxWorkers==1&&mirror.Works.Count==2,"progress="+a.Work.Progress+" max="+mirror.MaxWorkers+" children="+mirror.Works.Count);
        Guest=false;Call("Reset");Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        a=Object(24003,20);b=Object(24004,25);host=Controller.CreateAreaWork(wood,new List<Child>{a.Work,b.Work},0,false);a.Work.Progress=.5f;a.Work.IsGatheringDone=true;Call("GatheringPostfix",a.Work,new object[]{true});
        a.Work.DetachedPosition=a.Work.GetPosition();a.Work.GatherableObject=null;object saved=Call("Export");Call("Reset");Call("Import",saved);
        Call("Restore");
        check("Native area: saving an active harvested subwork preserves task ownership and its remaining native work",
            Call("OwnerOfWork",host) as string=="p1"&&Controller.Created==1,"owner="+Call("OwnerOfWork",host));
        first=Baseline();a.Work.Progress=.75f;second=Baseline();
        bool reused=Controller.Created==1&&Controller._areaWorks.Count==1&&ReferenceEquals(Controller._areaWorks[0],host);
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);Object(24004,25);
        foreach(NetMessage state in first)Call("Receive",state.Payload);Call("ApplyPending");
        foreach(NetMessage state in second)Call("Receive",state.Payload);Call("ApplyPending");
        Area restoredMirror=Controller._areaWorks.Count==0?null:Controller._areaWorks[0];
        check("Native area: restored harvested work continues sampling native hauling progress without duplicating the task",
            reused&&restoredMirror!=null&&Controller.Created==1&&restoredMirror.Works.Count==2&&Math.Abs(restoredMirror.Works[0].Progress-.75f)<.01f,
            "reused="+reused+" created="+Controller.Created+" progress="+(restoredMirror==null||restoredMirror.Works.Count==0?-1:restoredMirror.Works[0].Progress));
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();
        var plant=new TypeData{Name="PlantTree",ResourceID=ResourceID.None};Controller.AreaWorkTypesContainer.All.Add(plant);
        var ghostA=new TreeLike();var ghostB=new TreeLike();ghostB.transform.position=new Vector3(5,0,0);
        host=Controller.CreateAreaWork(plant,new List<Child>{new PlantChild(ghostA),new PlantChild(ghostB)},0,false);host.MaxWorkers=2;first=Baseline();
        host.Works[0].Progress=1;host.RemoveWork(host.Works[0]);ghostA.IsDestroyed=true;second=Baseline();
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(plant);
        foreach(NetMessage state in first)Call("Receive",state.Payload);Call("ApplyPending");mirror=Controller._areaWorks[0];var guestGhost=((PlantChild)mirror.Works[0]).GhostTree;
        int visibleInitial=mirror.InitialMaxWorkers;mirror.OnMaxWorkerChange+=(old,target)=>visibleInitial=target.InitialMaxWorkers;
        foreach(NetMessage state in second)Call("Receive",state.Payload);Call("ApplyPending");
        check("Native area: completing one planting child removes only its preview while the area stays active",
            guestGhost.IsDestroyed&&mirror.Works.Count==1&&!mirror.IsDone,"removed="+guestGhost.IsDestroyed+" children="+mirror.Works.Count);
        check("Native area: native child completion preserves authoritative completed count and workforce limits",
            mirror.CompletedWorks==1&&mirror.InitialMaxWorkers==2&&mirror.MaxWorkers==2&&visibleInitial==2,
            "completed="+mirror.CompletedWorks+" initial="+mirror.InitialMaxWorkers+" maximum="+mirror.MaxWorkers+" visibleInitial="+visibleInitial);
    }
    private static void PreRoomWorld(Action<string,bool,string> check)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Regrowth=new NativeRegrowth();Configure();
        Set("Active",(Func<bool>)(()=>false));var point=new MapPoint{ID=25001};point.Tags["prefab"]="test-tree";
        var native=(TreeLike)new NativeFactory().Create(point,new Vector3(18,0,11),new TreeLike());
        native.SetStartValues(Quaternion.Euler(0,14,0),new Vector3(18,0,11),new Vector3(2,4,2),true);native.SetCurrentLocalScale(new Vector3(1,2,1));
        Set("Active",(Func<bool>)(()=>true));var snapshots=Baseline();
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Regrowth=new NativeRegrowth();Configure();var stale=Object(25002,22);
        foreach(NetMessage state in snapshots)Call("Receive",state.Payload);Call("ApplyPending");Gatherable grown;Objects.GatherableObjects.TryGetValue(25001,out grown);
        check("Native area: opening a room snapshots pre-existing native trees and removes map objects already absent on the host",
            grown is TreeLike&&Math.Abs(((TreeLike)grown).CurrentLocalScale.y-2)<.01f&&stale.IsDestroyed,"tree="+(grown!=null)+" staleRemoved="+stale.IsDestroyed);
        check("Native area: a mature mirrored tree retains the host's gathering availability",grown!=null&&!grown.GatheringDisable,"blocked="+(grown==null?"missing":grown.GatheringDisable.ToString()));
        var late=Object(25003,24);Call("MapAddedPostfix",late,true);
        check("Native area: late-generated objects absent from the complete host map remain removed",late.IsDestroyed,"removed="+late.IsDestroyed);
    }
    private static void SavedRoster(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        var own=new Resident{Id="restored-own"};var wrong=new Resident{Id="restored-host"};NetPopulation.Bind(own,"p1");NetPopulation.Bind(wrong,"p0");
        Area native=Controller.CreateAreaWork(wood,new List<Child>{Object(26001,20).Work},0,false);native.AddWorker(own);object saved=Call("Export");
        native.RemoveAllWorkers();native.AddWorker(wrong);
        IDictionary index=(IDictionary)typeof(NetUnits).GetField("Index",Static).GetValue(null);var keep=Copy(index);FieldInfo bound=typeof(NetUnits).GetField("_bound",Static);object old=bound.GetValue(null);
        try
        {
            index[own.Id]=own;bound.SetValue(null,true);Call("Reset");Call("Import",saved);Call("Restore");
            check("Native area: sidecar ownership restoration replaces workers loaded before their seat ownership was available",
                native.Workers.Count==1&&ReferenceEquals(native.Workers[0],own)&&Call("OwnerOfWork",native) as string=="p1","workers="+native.Workers.Count+" first="+(native.Workers.Count==0?"none":native.Workers[0].Id));
        }finally{Restore(index,keep);bound.SetValue(null,old);}
    }
    private static void WorkforceControls(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        var ownA=new Resident{Id="control-a"};var ownB=new Resident{Id="control-b"};var host=new Resident{Id="control-host"};
        NetPopulation.Bind(ownA,"p1");NetPopulation.Bind(ownB,"p1");NetPopulation.Bind(host,"p0");Controller.Available.Add(host);Controller.Available.Add(ownA);Controller.Available.Add(ownB);
        Area work=Controller.CreateAreaWork(wood,new List<Child>{Object(27001,20).Work},0,false);Area other=Controller.CreateAreaWork(wood,new List<Child>{Object(27002,25).Work},0,false);
        IDictionary purses=(IDictionary)typeof(NetTreasury).GetField("Purses",Static).GetValue(null);purses["p0"]=purses["p1"];
        Set("MySeat",(Func<string>)(()=>"p0"));Area foreign=Controller.CreateAreaWork(wood,new List<Child>{Object(27003,28).Work},0,false);Set("MySeat",(Func<string>)(()=>"p1"));
        var panel=new NativePanel{_work=work};panel._gameKeysController.IsShifPressed=true;
        Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("Add"),new object[0]);
        check("Native area: native worker controls retain Shift amount and only allocate the owning seat's residents",work.Workers.Count==2&&!work.Workers.Contains(host),"workers="+work.Workers.Count);
        panel._gameKeysController.IsShifPressed=false;Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("Remove"),new object[0]);
        Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("DecreaseMaxWorkers"),new object[0]);
        bool reduced=work.Workers.Count==1&&work.MaxWorkers==1;Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("IncreaseMaxWorkers"),new object[0]);
        Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("AddMaxWorkers"),new object[0]);
        check("Native area: native removal, workforce limits and fill apply to the same authoritative task",reduced&&work.MaxWorkers==2&&work.Workers.Count==2,"max="+work.MaxWorkers+" workers="+work.Workers.Count);
        panel._gameKeysController.IsShifPressed=true;panel._isAlarm=true;Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("OnPriorityPressed"),new object[]{2,true});
        check("Native area: Shift alarm priority changes all matching owned tasks without changing another seat",work.Priority==7&&other.Priority==7&&foreign.Priority==3,"priorities="+work.Priority+","+other.Priority+","+foreign.Priority);
        Guest=true;Sent.Clear();Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("RemoveAllWorkers"),new object[0]);
        check("Native area: guest workforce edits submit intent and await host state",Sent.Count==1&&work.Workers.Count==2,"sent="+Sent.Count+" workers="+work.Workers.Count);
        panel._work=foreign;Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("Add"),new object[0]);
        check("Native area: native controls refuse workforce edits for a different seat",Sent.Count==1&&foreign.Workers.Count==0,"sent="+Sent.Count);

        Guest=false; panel._work=work;
        FieldInfo saveConfig=typeof(GameplayPersistence).GetField("_config",Static);object previousConfig=saveConfig.GetValue(null);
        try
        {
            saveConfig.SetValue(null,new ModPackConfig{Enabled=true});GameplayPersistence.NativeSavePrefix();
            int workersBefore=work.Workers.Count,createdBefore=Controller.Created,tasksBefore=Controller._areaWorks.Count;
            var panelRoute=new NativeAreaPanel{_areaWork=work};panelRoute.Cancel();
            Call("WorkforcePrefix",panel,typeof(NativePanel).GetMethod("RemoveAllWorkers"),new object[0]);
            Gatherable createTarget=Object(27004,31);Area blockedCreate=Controller.CreateAreaWork(wood,new List<Child>{createTarget.Work},0,false);
            check("Native area: an in-flight save rejects native area creation, cancellation and workforce mutations",
                GameplayPersistence.NativeSaveInProgress&&blockedCreate==null&&work.Workers.Count==workersBefore
                    &&!work.IsDone&&Controller.Created==createdBefore&&Controller._areaWorks.Count==tasksBefore
                    &&!createTarget.IsInAreaWork,
                "saveActive="+GameplayPersistence.NativeSaveInProgress+" workers="+work.Workers.Count+" tasks="+Controller._areaWorks.Count);
            GameplayPersistence.NativeSavedPostfix(false,null);
        }
        finally
        {
            if(GameplayPersistence.NativeSaveInProgress)GameplayPersistence.NativeSavedPostfix(false,null);
            saveConfig.SetValue(null,previousConfig);
        }
    }
    private static void CancellationControls(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);NetCoop.Enter("p1");
        Area own=Controller.CreateAreaWork(wood,new List<Child>{Object(29001,20).Work},0,false);
        IDictionary purses=(IDictionary)typeof(NetTreasury).GetField("Purses",Static).GetValue(null);purses["p0"]=purses["p1"];
        Set("MySeat",(Func<string>)(()=>"p0"));Area foreign=Controller.CreateAreaWork(wood,new List<Child>{Object(29002,25).Work},0,false);Set("MySeat",(Func<string>)(()=>"p1"));
        var panel=new NativeAreaPanel{_areaWork=foreign};panel.Cancel();
        check("Native area: host native panel refuses cancellation of another seat's task",
            !foreign.IsDone&&Controller._areaWorks.Count==2,"cancelled="+foreign.IsDone+" tasks="+Controller._areaWorks.Count);
        panel._areaWork=own;panel.Cancel();
        check("Native area: host native panel still cancels its own task",own.IsDone&&!Controller._areaWorks.Contains(own),"cancelled="+own.IsDone);
        Guest=true;Sent.Clear();Set("MySeat",(Func<string>)(()=>"p0"));panel._areaWork=foreign;panel.Cancel();
        Guest=false;NetCoop.Enter("p0");string error=Execute(Sent.Count==0?null:Sent[0]);NetCoop.Enter("p1");
        check("Native area: host authority executes the owning remote seat's cancellation without a local panel gate",
            error==null&&foreign.IsDone,"sent="+Sent.Count+" error="+error);
        Set("Active",(Func<bool>)(()=>false));Area unknown=Controller.CreateAreaWork(wood,new List<Child>{Object(29003,28).Work},0,false);
        Set("Active",(Func<bool>)(()=>true));Guest=true;Sent.Clear();panel._areaWork=unknown;panel.Cancel();
        check("Native area: guest native panel awaits authority before cancelling an untracked native-save task",
            !unknown.IsDone&&Sent.Count==0,"cancelled="+unknown.IsDone+" sent="+Sent.Count);
    }
    private static void LateHaulingTask(Action<string,bool,string> check,TypeData wood)
    {
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        Set("Active",(Func<bool>)(()=>false));Area preRoom=Controller.CreateAreaWork(wood,new List<Child>{Object(28001,20).Work},0,false);Set("Active",(Func<bool>)(()=>true));
        var snapshots=Baseline();
        check("Native area: opening a room adopts existing single-player native area tasks",snapshots.Exists(m=>m.Payload[0]==1)&&Call("OwnerOfWork",preRoom)!=null,"owner="+Call("OwnerOfWork",preRoom));
        Call("Reset");Guest=false;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);var map=Object(28002,20);
        Area native=Controller.CreateAreaWork(wood,new List<Child>{map.Work},0,false);map.Work.Progress=.5f;map.Work.IsGatheringDone=true;map.Dispose();Call("GatheringPostfix",map.Work,new object[]{true});snapshots=Baseline();
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Configure();Controller.AreaWorkTypesContainer.All.Add(wood);
        foreach(NetMessage state in snapshots)Call("Receive",state.Payload);Call("ApplyPending");
        Area mirror=Controller._areaWorks.Count==0?null:Controller._areaWorks[0];
        check("Native area: late join reconstructs an active native hauling task after its map object was harvested",
            mirror!=null&&mirror.Works.Count==1&&Math.Abs(mirror.Works[0].Progress-.5f)<.01f,"tasks="+Controller._areaWorks.Count);
    }
    private static void LateWorldAndRegrowth(Action<string,bool,string> check)
    {
        Call("Reset");Guest=false;Objects=new Container();Controller=new AreaController();Regrowth=new NativeRegrowth();Configure();
        var source=Object(19901,27);Call("GatheringPostfix",source.Work,new object[]{true});List<NetMessage> snapshots=Baseline();
        Call("Reset");Guest=true;Objects=new Container();Configure();
        foreach(NetMessage message in snapshots)Call("Receive",message.Payload);Call("ApplyPending");
        var late=Object(19901,27);Call("MapAddedPostfix",late,true);
        check("Native area: a late-loaded map object still obeys the host's earlier harvest removal",
            late.IsDestroyed&&late.ResourcesSpawned==0,"destroyed="+late.IsDestroyed+" crates="+late.ResourcesSpawned);
        Call("Reset");Guest=false;Objects=new Container();Configure();source=Object(19902,31);
        Call("MapRemovedPostfix",source);snapshots=Baseline();
        Call("Reset");Guest=true;Objects=new Container();Configure();late=Object(19902,31);
        foreach(NetMessage message in snapshots)Call("Receive",message.Payload);Call("ApplyPending");
        check("Native area: native direct map removals also retire the guest's old sapling",
            late.IsDestroyed,"destroyed="+late.IsDestroyed);
        Call("Reset");Guest=false;Objects=new Container();Controller=new AreaController();Configure();
        var prefab=new TreeLike();prefab.gameObject.name="test-tree(Clone)";var point=new MapPoint{ID=19903};point.Tags["prefab"]="test-tree";bool completed=true;
        try{new NativeFactory().Create(point,new Vector3(12,0,18),prefab);}catch(TargetInvocationException){completed=false;}
        check("Native area: native regrowth copies resolve their original point blueprint without breaking creation",
            completed&&Objects.GatherableObjects.ContainsKey(19903)&&Baseline().Exists(m=>m.Payload[0]==2),"completed="+completed);
    }
    private static void FailureAndPersistence(Action<string,bool,string> check)
    {
        Call("Reset");Guest=true;Controller=new AreaController();Objects=new Container();Regrowth=new NativeRegrowth();Configure();
        WorkStatus status=WorkStatus.NoResources;bool allowed=true;MethodInfo simulation=Bridge==null?null:Bridge.GetMethod("ExecutePrefix",Static);
        if(simulation!=null){object[] args={status};allowed=(bool)simulation.MakeGenericMethod(typeof(WorkStatus)).Invoke(null,args);status=(WorkStatus)args[0];}
        check("Native area: guest native work remains in progress without executing resource or planting logic",
            !allowed&&status==WorkStatus.InProgress,"allowed="+allowed+" status="+status);
        var planting=new TypeData{Name="PlantTree",ResourceID=ResourceID.None};Controller.AreaWorkTypesContainer.All.Add(planting);
        Sent.Clear();var preview=new TreeLike();preview.transform.position=new Vector3(58,0,17);
        Controller.CreateAreaWork(planting,new List<Child>{new PlantChild(preview)},1,true);
        Guest=false;Configure();
        IDictionary types=(IDictionary)typeof(ReflectionUtil).GetField("Resolved",Static).GetValue(null);types["Gameplay.EconomyConfig"]=null;types["JutsuGamesConfig.Runtime.Configs"]=null;
        string failure=Sent.Count==0?"no command":Call("ExecutePayload",Sent[0].Payload) as string;
        bool ghostsClean=true;foreach(TreeLike ghost in Controller.Ghosts)ghostsClean&=ghost.IsDestroyed;
        check("Native area: missing native workforce configuration leaves no orphan planting previews or work",
            failure!=null&&Controller.Created==0&&ghostsClean,"error="+failure+" ghosts="+Controller.Ghosts.Count+" cleaned="+ghostsClean);
        Configure();Call("Reset");Controller=new AreaController();Objects=new Container();Configure();
        var wood=new TypeData{Name="wood",ResourceID=ResourceID.res_wood};Controller.AreaWorkTypesContainer.All.Add(wood);
        var map=Object(17001,33);Area job=Controller.CreateAreaWork(wood,new List<Child>{map.Work},0,false);
        object saved=Call("Export");string json=Newtonsoft.Json.JsonConvert.SerializeObject(saved);
        object reloaded=saved==null?null:Newtonsoft.Json.JsonConvert.DeserializeObject(json,saved.GetType());
        Call("Reset");Call("Import",reloaded);Call("Restore");
        check("Native area: save roundtrip reattaches stable ownership to the loaded native job without granting another task",
            Controller.Created==1&&Call("OwnerOfWork",job) as string=="p1","created="+Controller.Created+" owner="+Call("OwnerOfWork",job));
        IList bad=reloaded as IList;if(bad!=null&&bad.Count>0)bad.Add(bad[0]);bool rejected=false;
        try{Call("Import",reloaded);}catch(TargetInvocationException){rejected=true;}
        check("Native area: invalid task save import does not erase currently attached ownership",
            rejected&&Call("OwnerOfWork",job) as string=="p1","rejected="+rejected+" owner="+Call("OwnerOfWork",job));
    }
    private static void WorldScale(Action<string,bool,string> check)
    {
        Call("Reset");Guest=false;Objects=new Container();Controller=new AreaController();Regrowth=new NativeRegrowth();Configure();Published.Clear();
        var factory=new NativeFactory();var prefab=new TreeLike();prefab.gameObject.name="test-tree";
        for(int i=0;i<100;i++){var point=new MapPoint{ID=18000+i};point.Tags["prefab"]="test-tree";factory.Create(point,new Vector3(i,0,0),prefab);}
        WorldReads=0;Call("Tick");
        check("Native area: one map sampling tick has a fixed native-object and publish budget",
            WorldReads<=32&&Published.Count<=32&&Published.Count>0,"nativeReads="+WorldReads+" published="+Published.Count);
    }
    private static void BaselineWorldDeltas(Action<string,bool,string> check)
    {
        float oldTime = Time.unscaledTime;
        void Poll()
        {
            Time.unscaledTime += .26f;
            RefreshFixtureResolveCache();
            NetAreaWorks.Tick();
        }
        try
        {
            NetAreaWorks.Reset(); Guest=false; Objects=new Container(); Controller=new AreaController();
            Regrowth=new NativeRegrowth(); Configure(); Published.Clear();
            NetAreaWorks.ImportWorld(Enumerable.Range(41000,96).Select(id =>
                new NetAreaWorks.WorldData { MapId=id.ToString(), Removed=true }).ToList());
            int saved = 0;
            foreach (var frame in NetAreaWorks.Baseline())
            {
                if (frame.Payload[0] != 2 || ++saved != 1) continue;
                NetAreaWorks.MapRemovedPostfix(Object(42001, 9));
                Poll();
            }
            check("Native area: a live removal reaches guests immediately during a long restored map baseline",
                saved == 96 && Published.Count == 1 && WorldId(Published[0]) == "42001",
                "saved="+saved+" live="+Published.Count);
            Published.Clear();
            for (int i=0; i<4; i++) Poll();
            check("Native area: restored map records are sent in the baseline only",
                Published.Count == 0, "replayed="+Published.Count);
            NetAreaWorks.ResetTransport(); Published.Clear(); Poll();
            int reopened = Baseline().Count(m => m.Payload[0] == 2);
            Poll();
            check("Native area: reopening a room keeps its map without replaying unchanged history as live traffic",
                reopened == 97 && Published.Count == 0, "baseline="+reopened+" live="+Published.Count);

            NetAreaWorks.Reset(); Published.Clear(); Objects=new Container(); Controller=new AreaController(); Configure();
            var factory = new NativeFactory(); var prefab = new TreeLike(); prefab.gameObject.name="test-tree";
            var point = new MapPoint { ID=43001 }; point.Tags["prefab"]="test-tree";
            NetAreaWorks.Active = () => false;
            factory.Create(point, new Vector3(7,0,8), prefab);
            NetAreaWorks.Active = () => true;
            var growth = new GrowthInfo { ID=43001, ChoppingDay=12 };
            Regrowth._growingTreeInfos[43001] = growth;
            var first = Baseline(); Poll();
            check("Native area: discovering an existing native tree does not also enqueue a live copy",
                first.Any(m => m.Payload[0] == 2 && WorldId(m) == "43001") && Published.Count == 0,
                "live="+Published.Count);
            Published.Clear();
            growth.ChoppingDay=13;
            var fresh = new MapPoint { ID=43002 }; fresh.Tags["prefab"]="test-tree";
            factory.Create(fresh, new Vector3(13,0,21), prefab);
            var second = Baseline(); Poll(); Poll();
            var changed = Published.FirstOrDefault(m => WorldId(m) == "43001");
            int day = 0;
            if (changed != null)
            {
                var reader = new NetReader(changed.Payload);
                reader.U8();reader.Text();reader.Bool();reader.Bool();reader.Text();reader.Text();
                day = Newtonsoft.Json.JsonConvert.DeserializeObject<GrowthInfo>(reader.Text()).ChoppingDay;
            }
            check("Native area: another guest's baseline cannot consume pending growth or new trees for existing guests",
                second.Count(m => m.Payload[0] == 2) == 2 && day == 13 && Published.Count == 2
                    && Published.Any(m => WorldId(m) == "43002"), "live="+Published.Count+" growthDay="+day);
        }
        finally { Time.unscaledTime = oldTime; }
    }

    private static string WorldId(NetMessage message)
    {
        var reader = new NetReader(message.Payload);
        return reader.U8() == 2 ? reader.Text() : null;
    }

    private static void StableWorldSnapshot(Action<string,bool,string> check)
    {
        Call("Reset");Guest=false;Objects=new Container();Controller=new AreaController();Regrowth=new NativeRegrowth();Configure();Published.Clear();
        var point=new MapPoint{ID=28001,Payload=new string('x',24576)};point.Tags["prefab"]="test-tree";
        var prefab=new TreeLike();prefab.gameObject.name="test-tree";
        var tree=new NativeFactory().Create(point,new Vector3(9,0,12),prefab) as TreeLike;
        tree.SetStartValues(Quaternion.Euler(0,15,0),tree.transform.position,new Vector3(2,3,2),true);
        tree.SetCurrentLocalScale(new Vector3(.5f,.75f,.5f));
        var growth=new GrowthInfo{ID=28001,ChoppingDay=12,StartPosition=tree.StartPosition,StartRotation=tree.StartRotation,
            StartLocalScale=tree.StartLocalScale,CurrentLocalScale=tree.CurrentLocalScale};
        Regrowth._growingTreeInfos[28001]=growth;GrowthInfo.SerializationChecks=0;
        RefreshFixtureResolveCache();Call("Tick");int firstSamplePublishes=Published.Count;
        Time.unscaledTime+=.26f;RefreshFixtureResolveCache();Call("Tick");int baselinePublishes=Published.Count;int initialSerializationChecks=GrowthInfo.SerializationChecks;
        var pollAllocations=new long[4];var pollPublishes=new int[4];
        for(int i=0;i<4;i++)
        {Time.unscaledTime+=.26f;RefreshFixtureResolveCache();long before=GC.GetAllocatedBytesForCurrentThread();Call("Tick");pollAllocations[i]=GC.GetAllocatedBytesForCurrentThread()-before;pollPublishes[i]=Published.Count;}
        long steadyAllocations=pollAllocations.Sum();
        check("Native area scale: stable map snapshots avoid rebuilding large wire payloads",
            firstSamplePublishes>0&&baselinePublishes<=firstSamplePublishes+1&&Published.Count==baselinePublishes&&steadyAllocations<130000,
            "firstSamplePublishes="+firstSamplePublishes+" settledPublishes="+baselinePublishes+" afterStablePolls="+Published.Count+" polls=4 allocatedBytes="+steadyAllocations
            +" pollBytes="+string.Join(",",pollAllocations)+" pollPublishes="+string.Join(",",pollPublishes));
        check("Native area scale: unchanged regrowth state is not serialized on every map sample",
            initialSerializationChecks>0&&GrowthInfo.SerializationChecks==initialSerializationChecks,
            "initialSerializationChecks="+initialSerializationChecks+" afterStablePolls="+GrowthInfo.SerializationChecks);
        WeakReference lastPayload=DropPublishedPayload();GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
        check("Native area memory: a published large map payload is collectible after synchronous send",
            !lastPayload.IsAlive,"retainedPayload="+lastPayload.IsAlive);
        IDictionary world=(IDictionary)Bridge.GetField("World",Static).GetValue(null);
        object data=world["28001"];FieldInfo growthJson=data.GetType().GetField("GrowthJson",BindingFlags.Instance|BindingFlags.Public);
        string previousGrowth=growthJson.GetValue(data) as string;
        growth.CurrentLocalScale=new Vector3(.6f,.8f,.6f);tree.SetCurrentLocalScale(growth.CurrentLocalScale);
        Call("CaptureGrowth",data,growth);
        string updatedGrowth=growthJson.GetValue(data) as string;
        NetMessage updated=Call("EncodeWorld",data) as NetMessage;
        data.GetType().GetField("CurrentX",BindingFlags.Instance|BindingFlags.Public).SetValue(data,tree.CurrentLocalScale.x);
        data.GetType().GetField("CurrentY",BindingFlags.Instance|BindingFlags.Public).SetValue(data,tree.CurrentLocalScale.y);
        data.GetType().GetField("CurrentZ",BindingFlags.Instance|BindingFlags.Public).SetValue(data,tree.CurrentLocalScale.z);
        updated=Call("EncodeWorld",data) as NetMessage;
        Vector3[] wireScale=null;
        if(updated!=null)
        {
            var reader=new NetReader(updated.Payload);reader.U8();reader.Text();reader.Bool();reader.Bool();reader.Text();reader.Text();reader.Text();
            for(int i=0;i<10;i++)reader.F32();
            wireScale=new[]{new Vector3(reader.F32(),0,0),new Vector3(reader.F32(),0,0),new Vector3(reader.F32(),0,0)};
        }
        check("Native area: changed regrowth state is reserialized and its exact scale reaches the wire",
            updated!=null&&GrowthInfo.SerializationChecks>initialSerializationChecks&&updated.Payload.Length>0
                &&Math.Abs(wireScale[0].x-.6f)<.001f&&Math.Abs(wireScale[1].x-.8f)<.001f&&Math.Abs(wireScale[2].x-.6f)<.001f,
            "encoded="+(updated!=null)+" serializationChecks="+GrowthInfo.SerializationChecks+" wireBytes="+(updated==null?0:updated.Payload.Length)
                +" previousGrowthReused="+string.Equals(previousGrowth,updatedGrowth,StringComparison.Ordinal));
    }
    private static void RefreshFixtureResolveCache()
    {
        IDictionary types=(IDictionary)typeof(ReflectionUtil).GetField("Resolved",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
        IDictionary resolved=(IDictionary)typeof(GameBridge).GetField("Resolved",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
        IDictionary at=(IDictionary)typeof(GameBridge).GetField("ResolvedAt",BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
        types["Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController"]=typeof(AreaController);
        types["Controllers.GatherableObjectContainer"]=typeof(Container);
        types["RegatherableObjectsController"]=typeof(NativeRegrowth);
        typeof(ReflectionUtil).GetField("_assemblyCount",BindingFlags.NonPublic|BindingFlags.Static)
            .SetValue(null,AppDomain.CurrentDomain.GetAssemblies().Length);
        resolved[typeof(AreaController)]=Controller;resolved[typeof(Container)]=Objects;resolved[typeof(NativeRegrowth)]=Regrowth;
        at[typeof(AreaController)]=at[typeof(Container)]=at[typeof(NativeRegrowth)]=Time.unscaledTime;
    }
    private static WeakReference DropPublishedPayload()
    {
        byte[] payload=Published[Published.Count-1].Payload;var reference=new WeakReference(payload);
        Published.Clear();payload=null;return reference;
    }
    private static void TaskSnapshotScale(Action<string,bool,string> check)
    {
        Call("Reset"); Guest=false; Objects=new Container(); Controller=new AreaController(); Configure();
        var wood=new TypeData{Name="wood",ResourceID=ResourceID.res_wood}; Controller.AreaWorkTypesContainer.All.Add(wood);
        for(int i=0;i<24;i++)
        {
            Controller.CreateAreaWork(wood,new List<Child>{Object(27000+i,20+i).Work},0,false);
            Call("Track",Controller._areaWorks[i],"p1",null);
        }
        IDictionary tasks=(IDictionary)Bridge.GetField("Tasks",Static).GetValue(null);
        int tracked=tasks.Count;
        Controller._areaWorks.Enumerations=0;
        IEnumerable baseline=Call("Baseline") as IEnumerable;
        if(baseline!=null)foreach(object message in baseline) { }
        check("Native area scale: one host sample enumerates the native work list once for all tasks",
            tracked==24&&Controller._areaWorks.Enumerations<=1,
            "nativeTasks="+Controller._areaWorks.Count+" trackedTasks="+tracked+" nativeListEnumerations="+Controller._areaWorks.Enumerations);
    }
    private static void BaselineCreationDuringJoin(Action<string, bool, string> check, TypeData wood)
    {
        float oldTime = Time.unscaledTime;
        try
        {
            Call("Reset"); Guest = false; Published.Clear();
            Controller = new AreaController(); Objects = new Container(); Configure();
            Controller.AreaWorkTypesContainer.All.Add(wood);
            Controller.CreateAreaWork(wood, new List<Child> { Object(28001, 20).Work }, 0, false);
            var newObject = Object(28002, 25);
            var initial = new List<NetMessage>();
            Area created;
            using (var stream = ((IEnumerable<NetMessage>)Call("Baseline")).GetEnumerator())
            {
                bool began = stream.MoveNext() && stream.Current.Payload[0] == 3;
                if (began) initial.Add(stream.Current);
                created = Controller.CreateAreaWork(wood, new List<Child> { newObject.Work }, 0, false);
                while (stream.MoveNext()) initial.Add(stream.Current);
            }
            Time.unscaledTime += .3f; RefreshFixtureResolveCache(); Call("Tick");
            initial.AddRange(Published);
            created.MaxWorkers = 1; created.Priority = 6; Published.Clear();
            Time.unscaledTime += .3f; RefreshFixtureResolveCache(); Call("Tick");
            var update = new List<NetMessage>(Published);

            Call("Reset"); Guest = true;
            Controller = new AreaController(); Objects = new Container(); Configure();
            Controller.AreaWorkTypesContainer.All.Add(wood);
            Object(28001, 20); var mirroredObject = Object(28002, 25);
            // A paced baseline can cross native update frames before deferred deltas arrive.
            foreach (NetMessage message in initial) { Call("Receive", message.Payload); Call("ApplyPending"); }
            Area mirror = mirroredObject.AreaWork;
            check("Native area join: creating a task during baseline does not retire the guest's live work",
                Controller._areaWorks.Count == 2 && mirror != null && !mirror.IsDone && mirroredObject.IsInAreaWork,
                "nativeTasks=" + Controller._areaWorks.Count + " newTask=" + (mirror != null));
            foreach (NetMessage message in update) { Call("Receive", message.Payload); Call("ApplyPending"); }
            check("Native area join: the task created during baseline keeps receiving workforce updates",
                mirror != null && !mirror.IsDone && mirror.MaxWorkers == 1 && mirror.Priority == 6,
                "newTask=" + (mirror != null) + " updates=" + update.Count);
        }
        finally { Time.unscaledTime = oldTime; }
    }
    private static void PlantFlow(Action<string,bool,string> check)
    {
        Call("Reset");Controller=new AreaController();Objects=new Container();Regrowth=new NativeRegrowth();
        var planting=new TypeData{Name="PlantTree",ResourceID=ResourceID.None};Controller.AreaWorkTypesContainer.All.Add(planting);
        Guest=true;Configure();Sent.Clear();var preview=new TreeLike();preview.transform.position=new Vector3(62,0,24);
        Controller.CreateAreaWork(planting,new List<Child>{new PlantChild(preview)},1,true);
        check("Native area: planting forwards the native blueprint and removes the guest-only ghost preview",
            Sent.Count==1&&preview.IsDestroyed&&Controller.Created==0,"sent="+Sent.Count+" ghostRemoved="+preview.IsDestroyed);
        Guest=false;string error=Execute(Sent.Count>0?Sent[0]:null);
        Area job=Controller._areaWorks.Count>0?Controller._areaWorks[0]:null;
        check("Native area: host builds the native planting task at the requested validated position",
            error==null&&job!=null&&job.Works.Count==1&&job.Works[0] is PlantChild
                &&Math.Abs(job.Works[0].GetPosition().x-62)<.01f,error??"native task="+(job!=null));
        var point=new MapPoint{ID=8801};point.Tags["prefab"]="test-tree";
        var prefab=new TreeLike();prefab.gameObject.name="test-tree";
        Regrowth.CreateRegatherable(point,prefab,new Vector3(62,0,24),Quaternion.Euler(0,33,0),new Vector3(2,3,2));
        if(job!=null){job.Works[0].Progress=1f;job.IsDone=true;Controller._areaWorks.Remove(job);}
        var snapshots=Baseline();Call("Reset");Guest=true;Controller=new AreaController();Controller.AreaWorkTypesContainer.All.Add(planting);
        Objects=new Container();Regrowth=new NativeRegrowth();Configure();
        foreach(NetMessage snapshot in snapshots)Call("Receive",snapshot.Payload);Call("ApplyPending");
        Gatherable map;Objects.GatherableObjects.TryGetValue(8801,out map);TreeLike tree=map as TreeLike;
        check("Native area: host-grown tree uses the same map identity and native growth presentation on the guest",
            tree!=null&&Regrowth.Created==1&&Math.Abs(tree.CurrentLocalScale.y-.9f)<.01f
                &&Math.Abs(tree.StartLocalScale.y-3f)<.01f&&Regrowth._growingTreeInfos.ContainsKey(8801),
            "created="+Regrowth.Created+" tree="+(tree!=null));
        foreach(NetMessage snapshot in snapshots)Call("Receive",snapshot.Payload);Call("ApplyPending");
        check("Native area: replayed planting state never creates a second tree",Regrowth.Created==1,"created="+Regrowth.Created);
        check("Native area: guests cannot independently roll regrowth or daily growth transitions",
            Equals(Call("WorldSimulationPrefix"),false),"guest native growth allowed="+Call("WorldSimulationPrefix"));
    }
    private static void WorldGather(Action<string,bool,string> check)
    {
        Call("Reset"); Objects=new Container(); Configure(); var source=Object(9901,70); Guest=false; Published.Clear();
        Call("GatheringPostfix", source.Work, new object[]{ true }); Call("Tick");
        List<NetMessage> changed=Baseline();
        Guest=true; Call("Reset"); Objects=new Container(); Configure(); var target=Object(9901,70);
        foreach(NetMessage message in changed) Call("Receive",message.Payload); Call("ApplyPending");
        check("Native area: host harvesting removes the guest map object without rolling duplicate resource crates",
            target.IsDestroyed && target.GatherEvents==1 && target.ResourcesSpawned==0,
            "destroyed="+target.IsDestroyed+" events="+target.GatherEvents+" crates="+target.ResourcesSpawned);
        foreach(NetMessage message in changed) Call("Receive",message.Payload); Call("ApplyPending");
        check("Native area: replayed map harvest state has exactly one visible native completion effect",target.GatherEvents==1,"events="+target.GatherEvents);
    }
    private static void NativeLoadedTask(Action<string,bool,string> check, TypeData type, List<NetMessage> snapshots)
    {
        Call("Reset"); Controller = new AreaController(); Controller.AreaWorkTypesContainer.All.Add(type);
        Objects = new Container(); var a = Object(7001,20); var b = Object(7002,25); Configure();
        Set("Active", (Func<bool>)(() => false));
        Area loaded = Controller.CreateAreaWork(type,new List<Child>{a.Work,b.Work},0,false);
        Set("Active", (Func<bool>)(() => true));
        foreach(NetMessage snapshot in snapshots) Call("Receive",snapshot.Payload); Call("ApplyPending");
        check("Native area: joining reuses work loaded by the native save instead of duplicating icons",
            Controller.Created==1 && Controller._areaWorks.Count==1 && ReferenceEquals(Controller._areaWorks[0],loaded)
                && Call("OwnerOfWork",loaded) as string=="p1",
            "created="+Controller.Created+" tasks="+Controller._areaWorks.Count);
    }
    private static List<DictionaryEntry> Copy(IDictionary source)
    { var result = new List<DictionaryEntry>(); foreach (DictionaryEntry item in source) result.Add(item); return result; }
    private static void Restore(IDictionary target, List<DictionaryEntry> source)
    { target.Clear(); foreach (DictionaryEntry item in source) target[item.Key] = item.Value; }
}
