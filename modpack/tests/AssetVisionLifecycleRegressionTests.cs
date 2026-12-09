using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;
using UnityEngine;

// Exercise the real codecs, mirror consumers and host session transport.
internal static class FullAuditAssetVisionRegressionTests
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static Type Asset { get { return typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetAssetVision"); } }
    private static Type Vision { get { return typeof(NetCmd).Assembly.GetType("IFZ.ModPack.NetVision"); } }
    private static object Call(Type type, string name, params object[] arguments)
    {
        if (type == null) return null;
        foreach (MethodInfo method in type.GetMethods(Static))
            if (method.Name == name && method.GetParameters().Length == arguments.Length)
                return method.Invoke(null, arguments);
        return null;
    }
    private static void Field(object owner, string name, object value)
    { owner.GetType().GetField(name, All).SetValue(owner, value); }
    private static object Member(object owner, string name)
    { return GameBridge.Member(owner, name); }
    private static object New(Type type, params object[] arguments)
    { return Activator.CreateInstance(type, All, null, arguments, null); }
    private static void StaticField(Type type, string name, object value)
    { type.GetField(name, Static).SetValue(null, value); }
    private static IDictionary Dictionary(Type type, string field)
    { return (IDictionary)type.GetField(field, Static).GetValue(null); }
    private static bool Nonzero(IDictionary amounts)
    { foreach (DictionaryEntry amount in amounts) if (Convert.ToDouble(amount.Value) != 0d) return true; return false; }
    private static NetMessage Filter(string owner, NetMessage message)
    { return Asset == null ? message : Call(Asset, "FilterFor", owner, message) as NetMessage; }
    private static void Sight(byte action, byte channel)
    { Call(Asset, "ReceiveSight", new NetMessage(34, new NetWriter().U8(action).U8(channel).Build())); }
    private static void Hide(byte channel, string key)
    { Call(Asset, "ReceiveSight", new NetMessage(34, new NetWriter().U8(1).U16(1).U8(channel).Text(key).Build())); }
    private static void TickAssets()
    { Time.unscaledTime += .3f; Call(Asset, "Tick"); }
    private static NetMessage EncodeArea(string key, bool retired = false)
    {
        Type type = typeof(NetAreaWorks).GetNestedType("State", All); object state = New(type);
        Field(state, "Key", key); Field(state, "Owner", "p2"); Field(state, "Generation", 7); Field(state, "Retired", retired);
        Field(state, "Type", "wood"); Field(state, "Resource", "res_wood"); Field(state, "Maximum", 2); Field(state, "Initial", 2); Field(state, "Priority", 3); Field(state, "Progress", .4f);
        ((IList)Member(state, "Items")).Add(new NetAreaWorks.Item { MapId = "99123", X = 20f, Z = 12f, Progress = .4f });
        ((IList)Member(state, "People")).Add("asset-worker");
        ((IDictionary)Member(state, "Profit")).Add("res_wood", 12f); ((IDictionary)Member(state, "StartingProfit")).Add("res_wood", 24f);
        return Call(typeof(NetAreaWorks), "Encode", state) as NetMessage;
    }
    private static string FirstKey(NetMessage message)
    {
        if (message == null || message.Type < 30 || message.Type > 32 || message.Payload.Length == 0) return null; var reader = new NetReader(message.Payload);
        if (reader.U8() != 1) return null;
        if (message.Type == 32 && reader.U8() == 0) return null;
        return reader.Text();
    }

    public static void Run(Action<string, bool, string> check)
    {
        using (var state = new SavedState())
        {
            AreaLifecycle(check);
            ConstructionLifecycle(check);
            VehicleLifecycle(check);
            HostLifecycle(check);
        }
    }

    // This small native shape includes the real deletion effects absent from the
    // older area fixture: worker release, collected-resource totals, icon pool and panel.
    private enum ResourceID { None, res_wood, res_metal }
    private sealed class Person { public string Id = "asset-worker"; public int NativeUnassigns; public void Unassign() { NativeUnassigns++; } }
    private sealed class Kind { public string Name = "wood"; public ResourceID ResourceID = ResourceID.res_wood; }
    private sealed class Kinds { public readonly List<Kind> All = new List<Kind> { new Kind() }; public Kind GetType(ResourceID resource) { return All.Find(k => k.ResourceID == resource); } }
    private sealed class MapObject : MonoBehaviour
    {
        public long Id = 99123; public bool IsDestroyed, IsInAreaWork; public AreaWork AreaWork; public Child Work; public int GatherCalls;
        public Child GetWork() { return Work; }
    }
    private sealed class Child
    {
        public MapObject GatherableObject; public AreaWork ParentWork; public float Progress; public int MaxWorkers = 2; public bool IsDone, IsGatheringDone;
        private readonly List<Person> _workers = new List<Person>();
        private readonly HashSet<object> _workersWorking = new HashSet<object>();
        public ResourceID ResourceToDrop = ResourceID.res_wood;
        public Vector3 GetPosition() { return GatherableObject.transform.position; }
        public object GetRelatedStructure() { return null; }
        public void SetProgress(float progress, bool silent) { Progress = progress; }
        public void DeleteWork() { foreach (Person person in _workers) person.Unassign(); _workers.Clear(); }
        public void GatheringDone(bool spawn) { GatherableObject.GatherCalls++; GatherableObject.IsDestroyed = true; }
        public void MarkDone() { IsDone = true; }
    }
    private sealed class Display { public bool activeSelf = true; public void SetActive(bool value) { activeSelf = value; } }
    private sealed class Icon { public bool _isInPool; public readonly Display gameObject = new Display(); }
    private sealed class Panel
    {
        public object WorkBase, Structure, _displayedWork;
        public bool Closed, IsSecond;
        public Panels Controller;
        public void ClosePanel()
        {
            Closed = true; WorkBase = null; _displayedWork = null;
            if (Controller != null) Controller.ClearCurrentPanel(IsSecond);
        }
    }
    private sealed class Panels
    {
        private object _primary, _secondary;
        public object CurrentDisplayedPanel
        { get { return _primary; } set { _primary = value; BindPanel(value, false); } }
        public object CurrentSecondDisplayedPanel
        { get { return _secondary; } set { _secondary = value; BindPanel(value, true); } }
        private void BindPanel(object value, bool secondary)
        { var panel = value as Panel; if (panel != null) { panel.Controller = this; panel.IsSecond = secondary; } }
        public void CloseCurrentPanel(object panel)
        {
            if (CurrentDisplayedPanel != null && ReferenceEquals(CurrentDisplayedPanel, panel))
            {
                ((Panel)CurrentDisplayedPanel).ClosePanel(); CurrentDisplayedPanel = null;
                if (CurrentSecondDisplayedPanel != null)
                { ((Panel)CurrentSecondDisplayedPanel).ClosePanel(); CurrentSecondDisplayedPanel = null; }
            }
            if (CurrentSecondDisplayedPanel != null && ReferenceEquals(CurrentSecondDisplayedPanel, panel))
            { ((Panel)CurrentSecondDisplayedPanel).ClosePanel(); CurrentSecondDisplayedPanel = null; }
        }
        public void ClearCurrentPanel(bool isSecond)
        { if (isSecond) CurrentSecondDisplayedPanel = null; else CurrentDisplayedPanel = null; }
    }
    private sealed class WorkerCounter
    {
        public object _work;
        private void UpdateWorkersCounter() { }
    }
    private sealed class IconPool
    {
        public readonly List<Icon> Live = new List<Icon>();
        public void Despawn(Icon icon) { icon._isInPool = true; icon.gameObject.SetActive(false); Live.Remove(icon); }
    }
    private sealed class AreaWork
    {
        private readonly Controller _controller;
        public readonly List<Child> Works = new List<Child>();
        private readonly List<Person> _workers = new List<Person>();
        private readonly HashSet<object> _workersWorking = new HashSet<object>();
        private int _maxWorkers, _initialMaxWorkers, _priority = 3, _completedWorks;
        private readonly Dictionary<ResourceID, float> _profit = new Dictionary<ResourceID, float>();
        private readonly Dictionary<ResourceID, float> _startingProfit = new Dictionary<ResourceID, float>();
        public Kind AreaWorkType; public Icon AreaWorkIcon; public bool IsDone; public float Progress;
        public IReadOnlyList<Person> Workers { get { return _workers; } }
        public IReadOnlyDictionary<ResourceID, float> Profit { get { return _profit; } }
        public IReadOnlyDictionary<ResourceID, float> StartingProfit { get { return _startingProfit; } }
        public int MaxWorkers { get { return _maxWorkers; } } public int InitialMaxWorkers { get { return _initialMaxWorkers; } } public int Priority { get { return _priority; } } public int CompletedWorks { get { return _completedWorks; } }
        public event Action<AreaWork> OnDeleted;
        public event Action<Person> OnWorkerAdded, OnWorkerRemoved;
        public event Action<int, AreaWork> OnMaxWorkerChange;
        public event Action<AreaWork, int> OnWorkersCountChange;
        public event Action OnPriorityChanged, OnWorkerRested;
        public event Action<AreaWork> OnProfitChanged;
        public AreaWork(Controller controller) { _controller = controller; }
        public void Initialize(List<Child> children, int maximum, bool assign)
        {
            NetAreaWorks.InitializePrefix(this); Works.AddRange(children);
            foreach (Child child in children) { child.ParentWork = this; child.GatherableObject.AreaWork = this; child.GatherableObject.IsInAreaWork = true; _maxWorkers += child.MaxWorkers; }
            _initialMaxWorkers = _maxWorkers; _startingProfit[ResourceID.res_wood] = 24f; _profit[ResourceID.res_wood] = 12f;
        }
        public void SetProgress(float progress, bool silent) { Progress = progress; }
        public int GetTiredWorkersCount() { return 0; }
        public object GetRelatedStructure() { return null; }
        public Vector3 GetPosition() { return Works[0].GetPosition(); }
        public void DeleteWork()
        {
            foreach (Child child in Works) child.DeleteWork();
            foreach (Person person in _workers) person.Unassign(); _workers.Clear();
            if (OnDeleted != null) OnDeleted(this);
            foreach (Child child in Works) { child.GatherableObject.IsInAreaWork = false; child.GatherableObject.AreaWork = null; }
            Works.Clear(); IsDone = true;
        }
    }
    private sealed class Controller
    {
        public readonly List<AreaWork> _areaWorks = new List<AreaWork>();
        public readonly Kinds AreaWorkTypesContainer = new Kinds();
        public readonly IconPool _iconsPool = new IconPool(); public readonly Panels Panels = new Panels();
        public float GatheredResources;
        public AreaWork CreateAreaWork(Kind kind, List<Child> children, int maximum, bool assign)
        {
            var work = new AreaWork(this) { AreaWorkType = kind, AreaWorkIcon = new Icon() };
            work.Initialize(children, maximum, assign); _iconsPool.Live.Add(work.AreaWorkIcon); _areaWorks.Add(work); work.OnDeleted += RemoveAreaWork; return work;
        }
        private void RemoveAreaWork(AreaWork work)
        {
            foreach (float profit in work.StartingProfit.Values) GatheredResources += profit;
            _iconsPool.Despawn(work.AreaWorkIcon); _areaWorks.Remove(work);
        }
    }
    private sealed class Objects { public readonly Dictionary<long, MapObject> GatherableObjects = new Dictionary<long, MapObject>(); }
    private static void Bind(string name, Type type, object instance)
    {
        Dictionary(typeof(ReflectionUtil), "Resolved")[name] = type;
        StaticField(typeof(ReflectionUtil), "_assemblyCount", AppDomain.CurrentDomain.GetAssemblies().Length);
        if (instance != null) { Dictionary(typeof(GameBridge), "Resolved")[type] = instance; Dictionary(typeof(GameBridge), "ResolvedAt")[type] = Time.unscaledTime; }
    }
    private static void ResetModules()
    {
        Call(Asset, "Reset"); NetConstructionOrders.Reset(); NetVehicleRepairs.Reset(); NetAreaWorks.Reset(); NetStructureOrders.Reset(); NetWorkOrders.Reset();
        NetCoop.Reset(); NetBases.Reset(); NetPopulation.Reset();
    }
    private static void AreaLifecycle(Action<string, bool, string> check)
    {
        ResetModules(); var controller = new Controller(); var objects = new Objects(); var person = new Person();
        var map = new MapObject(); map.transform.position = new Vector3(20f, 0f, 12f); map.Work = new Child { GatherableObject = map }; objects.GatherableObjects[map.Id] = map;
        Bind("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController", typeof(Controller), controller);
        Bind("Controllers.GatherableObjectContainer", typeof(Objects), objects); Bind("Gameplay.GameResources.ResourceID", typeof(ResourceID), null);
        Bind("Controllers.InfoPanelController", typeof(Panels), controller.Panels);
        NetAreaWorks.Active = () => true; NetAreaWorks.GuestMode = () => true; NetAreaWorks.MySeat = () => "p1";
        StaticField(typeof(NetUnits), "_bound", true); Dictionary(typeof(NetUnits), "Index")[person.Id] = person;
        NetMessage packet = EncodeArea("asset-area"); NetAreaWorks.Receive(packet.Payload); NetAreaWorks.ApplyPending();
        AreaWork work = controller._areaWorks.Count == 0 ? null : controller._areaWorks[0];
        check("Asset vision area: authentic state creates a native task with progress, workers and profit",
            work != null && work.Progress == .4f && work.Workers.Count == 1 && work.Profit[ResourceID.res_wood] == 12f,
            "native tasks=" + controller._areaWorks.Count);
        if (work == null) return;
        var panel = new Panel { WorkBase = work }; var unrelated = new Panel { WorkBase = new object() };
        controller.Panels.CurrentDisplayedPanel = panel; controller.Panels.CurrentSecondDisplayedPanel = unrelated;
        bool malformedRejected = false;
        try { Call(Asset, "ReceiveSight", new NetMessage(34, new NetWriter().U8(1).U16(2).U8(30).Text("asset-area").U8(99).Text("invalid").Build())); }
        catch (TargetInvocationException error) { malformedRejected = error.InnerException is InvalidOperationException; }
        check("Asset vision boundary: a malformed withdrawal batch cannot partially delete an earlier valid native task",
            malformedRejected && controller._areaWorks.Count == 1 && !panel.Closed,
            "rejected=" + malformedRejected + " tasks=" + controller._areaWorks.Count);
        Hide(30, "asset-area"); bool hidden = controller._areaWorks.Count == 0;
        check("Asset vision area: revocation removes the icon and closes only its native panel",
            hidden && !work.AreaWorkIcon.gameObject.activeSelf && panel.Closed && !unrelated.Closed
                && controller.Panels.CurrentDisplayedPanel == null && ReferenceEquals(controller.Panels.CurrentSecondDisplayedPanel, unrelated),
            "tasks=" + controller._areaWorks.Count + " icons=" + controller._iconsPool.Live.Count + " closed=" + panel.Closed);
        check("Asset vision area: hiding a task cannot collect resources, gather its map objects or unassign actual workers",
            hidden && controller.GatheredResources == 0f && person.NativeUnassigns == 0 && !map.IsDestroyed && map.GatherCalls == 0,
            "gathered=" + controller.GatheredResources + " unassigned=" + person.NativeUnassigns + " map gathers=" + map.GatherCalls);
        NetAreaWorks.Receive(packet.Payload); NetAreaWorks.ApplyPending();
        check("Asset vision area: the same generation becomes visible again without a permanent retirement",
            hidden && controller._areaWorks.Count == 1 && controller._areaWorks[0].Workers.Count == 1 && controller._areaWorks[0].Progress == .4f,
            "same generation=7 tasks=" + controller._areaWorks.Count);
        var primary = new Panel { WorkBase = new object() }; var secondary = new Panel { WorkBase = controller._areaWorks[0] };
        controller.Panels.CurrentDisplayedPanel = primary; controller.Panels.CurrentSecondDisplayedPanel = secondary;
        Sight(2, 30); Sight(3, 30); NetAreaWorks.ApplyPending(); bool absent = controller._areaWorks.Count == 0;
        check("Asset vision area: a hidden secondary task does not close or detach an unrelated primary panel",
            absent && secondary.Closed && !primary.Closed && ReferenceEquals(controller.Panels.CurrentDisplayedPanel, primary)
                && controller.Panels.CurrentSecondDisplayedPanel == null,
            "primary closed=" + primary.Closed + " secondary closed=" + secondary.Closed);
        NetAreaWorks.Receive(packet.Payload); NetAreaWorks.ApplyPending();
        check("Asset vision area: absence from a scoped baseline hides then permits the same generation to return",
            absent && controller._areaWorks.Count == 1 && controller.GatheredResources == 0f,
            "absent=" + absent + " tasks=" + controller._areaWorks.Count + " gathered=" + controller.GatheredResources);
        Call(Asset, "Reset");
        check("Asset vision area: leaving the guest room removes task mirrors without collecting or unassigning",
            controller._areaWorks.Count == 0 && controller._iconsPool.Live.Count == 0 && controller.GatheredResources == 0f && person.NativeUnassigns == 0,
            "tasks=" + controller._areaWorks.Count + " gathered=" + controller.GatheredResources);
        NetAreaWorks.Receive(packet.Payload); NetAreaWorks.ApplyPending();
        NetAreaWorks.Receive(new byte[] { 3 }); NetAreaWorks.Receive(new byte[] { 4 }); NetAreaWorks.ApplyPending();
        bool authoritativeMissing = controller._areaWorks.Count == 0; NetAreaWorks.Receive(packet.Payload); NetAreaWorks.ApplyPending();
        check("Asset vision area: an unscoped authoritative baseline retains permanent removal semantics",
            authoritativeMissing && controller._areaWorks.Count == 0,
            "authoritative absence=" + authoritativeMissing + " tasks=" + controller._areaWorks.Count);
    }

    private static List<NetMessage> ConstructionBaseline()
    { var result = new List<NetMessage>(); foreach (NetMessage message in NetConstructionOrders.BaselineStream()) if (message != null) result.Add(message); return result; }
    private sealed class ConstructionObject
    {
        public readonly FullAuditConstructionRegressionTests.Building Native;
        public readonly Panels InfoPanelController = new Panels();
        public ConstructionObject(string key) { Native = new FullAuditConstructionRegressionTests.Building { Id = key, CleanupOnExit = true }; }
        public string GetId() { return Native.GetId(); }
        public Transform transform { get { return Native.transform; } }
        public FullAuditConstructionRegressionTests.Draft Draft { get { return Native.Draft; } }
        public FullAuditConstructionRegressionTests.Machine StateMachine { get { return Native.StateMachine; } }
        public FullAuditConstructionRegressionTests.Partial PartialBuildingHandler { get { return Native.PartialBuildingHandler; } }
        public FullAuditConstructionRegressionTests.Material BuildingMaterialChanger { get { return Native.BuildingMaterialChanger; } }
        public FullAuditConstructionRegressionTests.Work BuildWork { get { return Native.BuildWork; } }
        public FullAuditConstructionRegressionTests.Work ExtraAdaptationWork { get { return Native.ExtraAdaptationWork; } }
        public FullAuditConstructionRegressionTests.Work CurrentWork { get { return Native.CurrentWork; } }
        public FullAuditConstructionRegressionTests.Health Health { get { return Native.Health; } }
        public FullAuditConstructionRegressionTests.Scavenge ScavengeWork { get { return Native.ScavengeWork; } }
        public FullAuditConstructionRegressionTests.Store ResourcesContainer { get { return Native.ResourcesContainer; } }
        public FullAuditConstructionRegressionTests.Store DropResourcesContainer { get { return Native.DropResourcesContainer; } }
        public string Id { get { return Native.Id; } }
        public bool IsClaimedByPlayer { get { return Native.IsClaimedByPlayer; } }
        public bool IsNpcStructure { get { return false; } }
        public bool IsConstructing { get { return Native.IsConstructing; } }
        public bool IsExtraAdapting { get { return Native.IsExtraAdapting; } }
        public bool IsAbandoned { get { return Native.IsAbandoned; } }
        public bool IsDone { get { return Native.IsDone; } }
        public int Refunded { get { return Native.Refunded; } }
        public void SetDraft(FullAuditConstructionRegressionTests.Draft draft) { Native.SetDraft(draft); }
        public void ShowProperInfoPanel() { }
        public void MarkAsClaimedByPlayer() { }
        public void MarkAsUnclaimedByPlayer() { }
        public void InitializeScavengeWork(List<object> resources) { Native.InitializeScavengeWork(resources); }
    }
    private static void ConstructionLifecycle(Action<string, bool, string> check)
    {
        ResetModules(); bool guest = false; NetConstructionOrders.Active = () => true; NetConstructionOrders.GuestMode = () => guest;
        NetWorkOrders.Active = () => true; NetWorkOrders.GuestMode = () => guest;
        NetStructureOrders.Active = () => true; NetStructureOrders.GuestMode = () => guest;
        var source = new FullAuditConstructionRegressionTests.Building { Id = "asset-city" }; source.Start(false);
        source.BuildWork.ProgressValue = .4f; source.BuildWork.Cost[FullAuditConstructionRegressionTests.Resource.res_wood] = 6;
        source.BuildWork.TotalCost[FullAuditConstructionRegressionTests.Resource.res_wood] = 10; source.BuildWork.UsedResources[FullAuditConstructionRegressionTests.Resource.res_wood] = 4;
        source.ResourcesContainer._resources[FullAuditConstructionRegressionTests.Resource.res_wood] = 3f;
        source.ResourcesContainer._lr[FullAuditConstructionRegressionTests.Resource.res_wood] = 1;
        source.ResourcesContainer._usedCapacity = 3;
        var worker = new Person { Id = "asset-construction-worker" }; ((IList)Member(source.BuildWork, "_workers")).Add(worker);
        StaticField(typeof(NetUnits), "_bound", true); Dictionary(typeof(NetUnits), "Index")[worker.Id] = worker;
        NetCoop.BindStructure(source, "p2"); var candidates = new List<object> { source }; NetConstructionOrders.Snapshot = () => candidates;
        NetStructureOrders.Snapshot = () => candidates;
        List<NetMessage> baseline = ConstructionBaseline(); NetMessage packet = baseline.Find(m => m.Payload[0] == 1);
        List<NetMessage> workforce = NetStructureOrders.Baseline();
        var local = new ConstructionObject(source.Id); candidates = new List<object> { local }; guest = true;
        foreach (NetMessage message in baseline) NetConstructionOrders.Receive(message);
        float used = 0f, total = 0f; NetConstructionOrders.CostPresentationPrefix(local, FullAuditConstructionRegressionTests.Resource.res_wood, ref used, ref total);
        check("Asset vision construction: authentic state drives the native progress and material presentation",
            local.IsConstructing && local.CurrentWork != null && local.CurrentWork.ProgressValue == .4f && local.CurrentWork.Workers.Count == 1 && used == 7f && total == 10f,
            "progress=" + (local.CurrentWork == null ? -1f : local.CurrentWork.ProgressValue) + " materials=" + used + "/" + total);
        if (local.CurrentWork == null || packet == null) return;
        var resident = new FullAuditConstructionRegressionTests.Resident(); object actualWork = new object(); resident.WorkModule.CurrentWork = actualWork;
        var work = local.CurrentWork; ((IList)Member(work, "_workers")).Add(resident); ((HashSet<object>)Member(work, "_workersWorking")).Add(resident);
        var panel = new Panel { Structure = local, _displayedWork = work }; var unrelated = new Panel { Structure = new object() };
        local.InfoPanelController.CurrentDisplayedPanel = panel; local.InfoPanelController.CurrentSecondDisplayedPanel = unrelated;
        // The real session dispatches these ordered channels before its end-of-frame
        // pending-state pumps: the older structure workforce must lose to withdrawal.
        foreach (NetMessage message in workforce) NetStructureOrders.Receive(message);
        Hide(32, local.Id); used = 1f; total = 2f; NetConstructionOrders.CostPresentationPrefix(local, FullAuditConstructionRegressionTests.Resource.res_wood, ref used, ref total);
        bool hidden = used == 1f && total == 2f && work.Workers.Count == 0;
        check("Asset vision construction: revocation clears private material and worker display without changing physical phase",
            hidden && !Nonzero(work.Cost) && !Nonzero(work.TotalCost) && !Nonzero(work.UsedResources)
                && !Nonzero(local.ResourcesContainer.Resources) && !Nonzero(local.ResourcesContainer.LockedResources)
                && local.IsConstructing && work.CancelCalls == 0 && local.Refunded == 0 && resident.WorkModule.UnassignCalls == 0 && ReferenceEquals(resident.WorkModule.CurrentWork, actualWork),
            "materials=" + used + "/" + total + " workers=" + work.Workers.Count + " cancel=" + work.CancelCalls + " refunds=" + local.Refunded);
        check("Asset vision construction: revocation closes the matching native panel and preserves an unrelated panel",
            panel.Closed && !unrelated.Closed && local.InfoPanelController.CurrentDisplayedPanel == null
                && ReferenceEquals(local.InfoPanelController.CurrentSecondDisplayedPanel, unrelated), "matching=" + panel.Closed + " unrelated=" + unrelated.Closed);
        NetStructureOrders.ApplyPending();
        check("Asset vision construction: an older queued structure channel cannot restore workers after ordered withdrawal",
            work.Workers.Count == 0 && local.IsConstructing && resident.WorkModule.UnassignCalls == 0
                && ReferenceEquals(resident.WorkModule.CurrentWork, actualWork),
            "workers after pending structure state=" + work.Workers.Count + " native unassigns=" + resident.WorkModule.UnassignCalls);
        NetWorkOrders.PanelPostfix(new WorkerCounter { _work = work });
        check("Asset vision construction: refreshing the original native worker counter cannot resurrect a hidden roster",
            work.Workers.Count == 0, "workers after refresh=" + work.Workers.Count);
        work.ProgressValue = .1f; NetConstructionOrders.Receive(packet); NetConstructionOrders.ApplyPending(); used = total = 0f;
        NetConstructionOrders.CostPresentationPrefix(local, FullAuditConstructionRegressionTests.Resource.res_wood, ref used, ref total);
        check("Asset vision construction: the same revision restores the authoritative progress and material display",
            hidden && local.CurrentWork != null && local.CurrentWork.ProgressValue == .4f && used == 7f && total == 10f
                && local.ResourcesContainer._resources[FullAuditConstructionRegressionTests.Resource.res_wood] == 3f
                && local.ResourcesContainer._lr[FullAuditConstructionRegressionTests.Resource.res_wood] == 1,
            "same packet materials=" + used + "/" + total + " progress=" + (local.CurrentWork == null ? -1f : local.CurrentWork.ProgressValue));
        foreach (NetMessage message in workforce) NetStructureOrders.Receive(message);
        NetStructureOrders.ApplyPending();
        NetWorkOrders.PanelPostfix(new WorkerCounter { _work = local.CurrentWork });
        check("Asset vision construction: the same structure workforce can return after a temporary withdrawal",
            local.CurrentWork.Workers.Count == 1 && ReferenceEquals(local.CurrentWork.Workers[0], worker)
                && local.IsConstructing && work.CancelCalls == 0 && local.Refunded == 0,
            "workers after authoritative reveal=" + local.CurrentWork.Workers.Count);
        var primary = new Panel { Structure = new object() }; var secondary = new Panel { Structure = local, _displayedWork = local.CurrentWork };
        local.InfoPanelController.CurrentDisplayedPanel = primary; local.InfoPanelController.CurrentSecondDisplayedPanel = secondary;
        Sight(2, 32); Sight(3, 32); used = 1f; total = 2f; NetConstructionOrders.CostPresentationPrefix(local, FullAuditConstructionRegressionTests.Resource.res_wood, ref used, ref total);
        check("Asset vision construction: scoped absence clears presentation without cancelling native construction",
            used == 1f && total == 2f && local.IsConstructing && work.CancelCalls == 0 && local.Refunded == 0,
            "phase constructing=" + local.IsConstructing + " material presentation=" + used + "/" + total);
        check("Asset vision construction: hiding a secondary construction panel retains the unrelated primary selection",
            secondary.Closed && !primary.Closed && ReferenceEquals(local.InfoPanelController.CurrentDisplayedPanel, primary)
                && local.InfoPanelController.CurrentSecondDisplayedPanel == null,
            "primary closed=" + primary.Closed + " secondary closed=" + secondary.Closed);
        NetConstructionOrders.Receive(packet); NetConstructionOrders.ApplyPending(); Call(Asset, "Reset"); used = 1f; total = 2f;
        NetConstructionOrders.CostPresentationPrefix(local, FullAuditConstructionRegressionTests.Resource.res_wood, ref used, ref total);
        check("Asset vision construction: leaving the guest room clears ledgers without changing native construction or resident work",
            used == 1f && total == 2f && local.IsConstructing && local.Refunded == 0 && work.CancelCalls == 0
                && resident.WorkModule.UnassignCalls == 0 && ReferenceEquals(resident.WorkModule.CurrentWork, actualWork),
            "phase constructing=" + local.IsConstructing + " material presentation=" + used + "/" + total);
    }

    private static void VehicleLifecycle(Action<string, bool, string> check)
    {
        ResetModules(); Type fixture = typeof(FullAuditVehicleRepairRegressionTests);
        Type vehicleType = fixture.GetNestedType("Vehicle", All), controllerType = fixture.GetNestedType("NativeController", All), snapshotType = fixture.GetNestedType("NativeVehicleSnapshot", All);
        var vehicles = new List<object>(); object controller = New(controllerType, vehicles), source = New(vehicleType); Field(source, "Id", "asset-car");
        vehicleType.GetMethod("InitRepairWork", All).Invoke(source, new object[] { false }); object sourceWork = Member(source, "RepairWork");
        sourceWork.GetType().GetMethod("SetProgress").Invoke(sourceWork, new object[] { .4f, false });
        object person = New(fixture.GetNestedType("Person", All)); Field(person, "Id", "asset-mechanic"); sourceWork.GetType().GetMethod("SeedWorker").Invoke(sourceWork, new[] { person });
        ((IList)Member(Member(sourceWork, "ResourcesContainer"), "Resources")).Add("repair-crate"); ((IList)Member(Member(source, "Trunk"), "Resources")).Add("cargo-crate");
        WarmVehicleJson(snapshotType, source);
        vehicles.Add(source); Bind("Controllers.VehiclesController", controllerType, controller); Bind("VehicleSerialized", snapshotType, null); Bind("Gameplay.GameResources.ResourceID", fixture.GetNestedType("ResourceID", All), null);
        bool guest = false; NetVehicleRepairs.Active = () => true; NetVehicleRepairs.GuestMode = () => guest; NetVehicleRepairs.Snapshot = () => vehicles;
        NetVehicleRepairs.ImportOwners(new Dictionary<string, string> { { "asset-car", "p2" } });
        NetMessage packet = Call(typeof(NetVehicleRepairs), "Pack", Call(typeof(NetVehicleRepairs), "Describe", source)) as NetMessage;
        Bind("Controllers.VehiclesController", controllerType, controller); Bind("VehicleSerialized", snapshotType, null); Bind("Gameplay.GameResources.ResourceID", fixture.GetNestedType("ResourceID", All), null);
        object replica = New(vehicleType); Field(replica, "Id", "asset-car"); vehicles.Clear(); vehicles.Add(replica); guest = true;
        StaticField(typeof(NetUnits), "_bound", true); Dictionary(typeof(NetUnits), "Index")["asset-mechanic"] = person;
        NetVehicleRepairs.Receive(packet); object displayed = Member(replica, "RepairWork");
        check("Asset vision vehicle: ownerless repair mirrors the host's worker and native resources",
            displayed != null && ((IList)Member(displayed, "Workers")).Count == 1 && ((IList)Member(Member(displayed, "ResourcesContainer"), "Resources")).Count == 1,
            "repair=" + (displayed != null));
        Hide(31, "asset-car"); bool hidden = !GameBridge.Alive(replica);
        check("Asset vision vehicle: revocation safely retires the native vehicle and repair display",
            hidden && displayed != null && ((IList)Member(displayed, "Workers")).Count == 0 && Convert.ToInt32(Member(person, "NativeUnassigns")) == 0,
            "vehicle alive=" + GameBridge.Alive(replica) + " worker unassigns=" + Member(person, "NativeUnassigns"));
        NetVehicleRepairs.Receive(packet); object returned = null; foreach (object item in vehicles) if (GameBridge.Alive(item) && Equals(Member(item, "Id"), "asset-car")) returned = item;
        check("Asset vision vehicle: the same repair generation can recreate its native mirror",
            hidden && returned != null && Member(returned, "RepairWork") != null && ((IList)Member(Member(returned, "RepairWork"), "Workers")).Count == 1,
            "returned=" + (returned != null));
        Sight(2, 31); Sight(3, 31);
        bool scopedHidden = returned != null && !GameBridge.Alive(returned);
        NetVehicleRepairs.Receive(packet); bool restored = false;
        foreach (object item in vehicles) if (GameBridge.Alive(item) && Equals(Member(item, "Id"), "asset-car")) restored = true;
        check("Asset vision vehicle: scoped absence permits the same repair generation to reappear",
            scopedHidden && restored && Convert.ToInt32(Member(person, "NativeUnassigns")) == 0,
            "hidden=" + scopedHidden + " restored=" + restored);
        Call(Asset, "Reset"); bool resetAlive = false;
        foreach (object item in vehicles) if (GameBridge.Alive(item)) resetAlive = true;
        check("Asset vision vehicle: leaving the guest room destroys only local mirrors and preserves actual worker assignments",
            !resetAlive && Convert.ToInt32(Member(person, "NativeUnassigns")) == 0,
            "any vehicle alive=" + resetAlive + " worker unassigns=" + Member(person, "NativeUnassigns"));
        NetVehicleRepairs.Receive(packet);
        NetVehicleRepairs.Receive(new NetMessage(31, new byte[] { 0 })); NetVehicleRepairs.Receive(new NetMessage(31, new byte[] { 2 }));
        bool anyAlive = false; foreach (object item in vehicles) if (GameBridge.Alive(item)) anyAlive = true;
        check("Asset vision vehicle: an unscoped authoritative baseline removes absent native vehicles",
            !anyAlive, "any native vehicle alive=" + anyAlive);
    }
    private static void WarmVehicleJson(Type snapshotType, object source)
    {
        string json = Newtonsoft.Json.JsonConvert.SerializeObject(New(snapshotType, source));
        Newtonsoft.Json.JsonConvert.DeserializeObject(json, snapshotType); Newtonsoft.Json.Linq.JObject.Parse(json); Newtonsoft.Json.Linq.JArray.Parse("[]");
    }

    private sealed class Link : INetLink
    {
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>(); public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Connected { get { return true; } } public bool HasPendingMessages { get { return Incoming.Count > 0; } } public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped { add { } remove { } } public void Send(NetMessage message) { Sent.Add(message); }
        public bool TryReceive(out NetMessage message) { message = Incoming.Count == 0 ? null : Incoming.Dequeue(); return message != null; }
        public void Tick(float dt) { } public void OnPong(ushort id) { } public void Dispose() { }
    }
    private sealed class Eye { public bool DetectionEnabled { get { return true; } } }
    private static bool SentState(Link link, byte channel, string key)
    { return link.Sent.Exists(message => message.Type == channel && FirstKey(message) == key); }
    private static bool Withdrawn(Link link, byte channel, string key)
    {
        foreach (NetMessage message in link.Sent)
        {
            if (message.Type != 34 || message.Payload.Length == 0) continue;
            var reader = new NetReader(message.Payload); if (reader.U8() != 1) continue;
            int count = reader.U16();
            for (int i = 0; i < count; i++) { byte itemChannel = reader.U8(); string itemKey = reader.Text(); if (itemChannel == channel && itemKey == key) return true; }
        }
        return false;
    }
    private static object AddSensor(List<object> roots, float x, float z)
    {
        if (Vision == null) return null; Type type = Vision.GetNestedType("Sensor", All); object sensor = New(type), eye = new Eye(), source = new object(); roots.Add(eye); roots.Add(source);
        Field(sensor, "Eye", new WeakReference(eye)); Field(sensor, "Source", new WeakReference(source));
        Call(Vision, "IndexSensor", sensor, "p1", new Vector3(x, 0f, z), 50f); return sensor;
    }
    private static void HostLifecycle(Action<string, bool, string> check)
    {
        ResetModules(); NetRoom.Reset(); NetPeerRegistry.Reset(); NetPact.Reset(); Call(Vision, "RemoveAll");
        if (Vision != null) { StaticField(Vision, "_observer", (Func<string>)(() => "p0")); StaticField(Vision, "_active", (Func<bool>)(() => true)); StaticField(Vision, "_hosting", (Func<bool>)(() => true)); }
        NetPeerRegistry.Join("host", "asset-host"); NetPeerRegistry.Join("observer", "asset-observer"); NetPeerRegistry.Join("owner", "asset-owner");
        var link = new Link(); var session = new NetSession(NetRole.Host, "1.3.6"); session.SeatFor = delegate { return "p1"; }; session.AuthenticatedSeatFor = delegate { return "p1"; };
        SignedHandshake.AutoHostOn(session, link, 0); link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion).Text("1.3.6").Text("observer").Text("").Text("").Text("asset-observer-key").Build())); session.Tick(.01f); NetRoom.Add("p1", session);
        session.OnWorldReady = () => session.BeginBaseline(new[] { new NetMessage(NetMsg.BaselineReady, new byte[0]) });
        var city = new FullAuditConstructionRegressionTests.Building { Id = "asset-host-city" }; city.transform.position = new Vector3(5000f, 0f, 5000f); city.Start(false);
        NetCoop.BindStructure(city, "p2"); NetCoop.RegisterControlledStructure(city.Id, "p2", 5000f, 5000f, city);
        NetConstructionOrders.Active = () => true; NetConstructionOrders.GuestMode = () => false; NetConstructionOrders.Snapshot = () => new List<object> { city };
        NetWorkOrders.Active = () => true; NetWorkOrders.GuestMode = () => false;
        NetMessage cityPacket = ConstructionBaseline().Find(m => m.Payload[0] == 1);
        check("Asset vision host: hidden construction cannot disclose material and worker state", cityPacket != null && Filter("p1", cityPacket) == null, "source registered by real baseline");
        Type vehicleFixture = typeof(FullAuditVehicleRepairRegressionTests), vehicleType = vehicleFixture.GetNestedType("Vehicle", All), vehicleSnapshot = vehicleFixture.GetNestedType("NativeVehicleSnapshot", All), vehicleControllerType = vehicleFixture.GetNestedType("NativeController", All);
        object car = New(vehicleType); Field(car, "Id", "asset-host-car"); ((Transform)Member(car, "transform")).position = new Vector3(5000f, 0f, 5000f); vehicleType.GetMethod("InitRepairWork", All).Invoke(car, new object[] { false });
        var cars = new List<object> { car }; object vehicleController = New(vehicleControllerType, cars); WarmVehicleJson(vehicleSnapshot, car);
        Bind("Controllers.VehiclesController", vehicleControllerType, vehicleController); Bind("VehicleSerialized", vehicleSnapshot, null); Bind("Gameplay.GameResources.ResourceID", vehicleFixture.GetNestedType("ResourceID", All), null);
        NetVehicleRepairs.Active = () => true; NetVehicleRepairs.GuestMode = () => false; NetVehicleRepairs.Snapshot = () => cars; NetVehicleRepairs.ImportOwners(new Dictionary<string, string> { { "asset-host-car", "p2" } });
        NetMessage carPacket = null; foreach (NetMessage state in NetVehicleRepairs.BaselineStream()) if (state != null && state.Payload[0] == 1) carPacket = state;
        var carReader = carPacket == null ? null : new NetReader(carPacket.Payload);
        string carOwner = null; int carHandle = -1;
        if (carReader != null) { carReader.U8(); carReader.Text(); carOwner = carReader.Text(); carHandle = carReader.I32(); }
        check("Asset vision host: an unseen ownerless repair cannot disclose native vehicle or repair data", carPacket != null && carOwner == "p2" && carHandle == 0 && Filter("p1", carPacket) == null, "stable owner=" + carOwner + " current group handle=" + carHandle);
        var areaController = new Controller(); var objects = new Objects(); var map = new MapObject(); map.transform.position = new Vector3(20f, 0f, 12f); map.Work = new Child { GatherableObject = map }; objects.GatherableObjects[map.Id] = map;
        Bind("Gameplay.Units.Workers.WorkSystem.AreaWorkSystem.AreaWorkController", typeof(Controller), areaController); Bind("Controllers.GatherableObjectContainer", typeof(Objects), objects); Bind("Gameplay.GameResources.ResourceID", typeof(ResourceID), null);
        NetAreaWorks.Active = () => true; NetAreaWorks.GuestMode = () => false; NetAreaWorks.MySeat = () => "p2"; NetAreaWorks.Publish = NetRoom.Broadcast;
        AreaWork hostWork = areaController.CreateAreaWork(areaController.AreaWorkTypesContainer.All[0], new List<Child> { map.Work }, 0, false);
        Call(typeof(NetAreaWorks), "Track", hostWork, "p2", new NetAreaWorks.SaveData { Key = "asset-host-area", Owner = "p2", Generation = 7 });
        object areaRecord = Call(typeof(NetAreaWorks), "ForWork", hostWork); Call(typeof(NetAreaWorks), "Capture", areaRecord);
        NetMessage packet = Call(typeof(NetAreaWorks), "Encode", Member(areaRecord, "State")) as NetMessage; NetMessage hidden = Filter("p1", packet);
        check("Asset vision host: a hidden foreign task cannot disclose its task, resource or worker state", hidden == null, "message key=" + FirstKey(hidden));
        var roots = new List<object>(); object sensor = AddSensor(roots, 20f, 12f); link.Sent.Clear(); TickAssets();
        check("Asset vision host: unsynchronized sessions receive no early static-asset reveal", !link.Sent.Exists(m => FirstKey(m) == "asset-host-area"), "synchronized=" + session.WorldSynchronized);
        link.Incoming.Enqueue(new NetMessage(NetMsg.WorldReady, new byte[0])); session.Tick(0f); link.Sent.Clear(); TickAssets();
        check("Asset vision host: a stationary task is revealed after the real world baseline completes", session.WorldSynchronized && link.Sent.Exists(m => m.Type == 30 && FirstKey(m) == "asset-host-area"), "synchronized=" + session.WorldSynchronized + " sent=" + link.Sent.Count);
        check("Asset vision host: revealing a nearby task cannot disclose a distant vehicle or construction",
            !SentState(link, 31, "asset-host-car") && !SentState(link, 32, "asset-host-city"), "sent=" + link.Sent.Count);
        if (sensor != null) Call(Vision, "IndexSensor", sensor, "p1", new Vector3(5000f, 0f, 5000f), 50f); link.Sent.Clear(); TickAssets(); int revoked = link.Sent.FindAll(m => m.Type == 34 && m.Payload.Length > 0 && m.Payload[0] == 1).Count;
        check("Asset vision host: stationary vehicles and construction reveal without a new domain update",
            SentState(link, 31, "asset-host-car") && SentState(link, 32, "asset-host-city"), "sent=" + link.Sent.Count);
        TickAssets(); check("Asset vision host: losing sight sends exactly one visibility revocation", Withdrawn(link, 30, "asset-host-area") && revoked == 1 && link.Sent.FindAll(m => m.Type == 34 && m.Payload[0] == 1).Count == 1, "revocations=" + revoked);
        if (sensor != null) Call(Vision, "IndexSensor", sensor, "p1", new Vector3(10000f, 0f, 10000f), 50f); link.Sent.Clear(); TickAssets();
        check("Asset vision host: foreign repair and construction are withdrawn after their location leaves sight",
            Withdrawn(link, 31, "asset-host-car") && Withdrawn(link, 32, "asset-host-city"), "sent=" + link.Sent.Count);
        NetPact.TryOfferAlliance("p1", "p2"); NetPact.TryAcceptAlliance("p2", "p1"); link.Sent.Clear(); TickAssets();
        check("Asset vision host: an accepted alliance reveals all three unchanged asset channels without new domain updates",
            SentState(link, 30, "asset-host-area") && SentState(link, 31, "asset-host-car") && SentState(link, 32, "asset-host-city"), "sent=" + link.Sent.Count);
        NetPact.LeaveAlliance("p1"); link.Sent.Clear(); TickAssets();
        check("Asset vision host: leaving the alliance withdraws all three asset channels again",
            Withdrawn(link, 30, "asset-host-area") && Withdrawn(link, 31, "asset-host-car") && Withdrawn(link, 32, "asset-host-city"), "sent=" + link.Sent.Count);
        link.Sent.Clear(); hostWork.DeleteWork(); Call(typeof(NetAreaWorks), "Tick"); TickAssets();
        // The authoritative tick publishes through the real room transport. Filtering
        // the same terminal a second time would be incorrect: Include removes its
        // cached entry after the first delivery, so the test must inspect the wire.
        NetMessage terminal = link.Sent.Find(message => message.Type == 30 && FirstKey(message) == "asset-host-area");
        check("Asset vision host: a known hidden task still receives its real terminal state after a visibility cleanup tick", terminal != null && FirstKey(terminal) == "asset-host-area", "terminal=" + (terminal != null));
        NetMessage vehicleTerminal = Filter("p1", new NetMessage(31, new NetWriter().U8(3).Text("asset-host-car").Build()));
        check("Asset vision host: a known hidden vehicle still receives the real native removal",
            vehicleTerminal != null && vehicleTerminal.Type == 31 && vehicleTerminal.Payload[0] == 3,
            "terminal=" + (vehicleTerminal != null));
        city.CurrentWork.CancelWork(); NetMessage constructionTerminal = null;
        foreach (NetMessage state in ConstructionBaseline()) if (state.Payload[0] == 1) constructionTerminal = Filter("p1", state);
        check("Asset vision host: a known hidden construction still receives its actual terminal phase",
            constructionTerminal != null && FirstKey(constructionTerminal) == "asset-host-city", "terminal=" + (constructionTerminal != null));
        NetPact.TryOfferAlliance("p1", "p2"); NetPact.TryAcceptAlliance("p2", "p1");
        check("Asset vision host: a delayed live task packet cannot recreate an already retired authoritative task",
            Filter("p1", packet) == null, "retired task key=asset-host-area");
        check("Asset vision host: a delayed live construction packet cannot restore an already finished authoritative job",
            Filter("p1", cityPacket) == null, "finished construction key=asset-host-city");
        check("Asset vision host: a never-seen terminal cannot disclose a foreign task", Filter("p1", EncodeArea("never-seen-area", true)) == null, "never delivered to this recipient");
        var world = new NetMessage(30, new NetWriter().U8(2).Text("99123").Bool(true).Bool(false).Text("").Text("").Text("").F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).F32(0).Build());
        var manifest = new NetMessage(30, new NetWriter().U8(5).U16(1).Text("99123").Build());
        check("Asset vision host: world removals and map manifests remain shared", Filter("p1", world) != null && Filter("p1", manifest) != null, "subtypes=2,5");
        bool markers = true; foreach (byte channel in new byte[] { 30, 31, 32 })
        { NetMessage begin = Filter("p1", new NetMessage(channel, new[] { channel == 30 ? (byte)3 : (byte)0 })), end = Filter("p1", new NetMessage(channel, new[] { channel == 30 ? (byte)4 : (byte)2 })); markers &= begin != null && end != null && begin.Type == 34 && end.Type == 34 && begin.Payload[0] == 2 && end.Payload[0] == 3 && begin.Payload[1] == channel && end.Payload[1] == channel; }
        check("Asset vision host: each scoped baseline keeps a complete channel-specific begin and end", markers, "channels=30,31,32");
        Call(Asset, "Reset"); link.Sent.Clear(); NetPact.TryOfferAlliance("p1", "p2"); NetPact.TryAcceptAlliance("p2", "p1"); TickAssets();
        check("Asset vision host: resetting the room cannot reveal an old world's cached task", !link.Sent.Exists(m => FirstKey(m) == "asset-host-area"), "sent=" + link.Sent.Count);
        city.Start(false); var freshChild = new Child { GatherableObject = map }; map.Work = freshChild;
        AreaWork retained = areaController.CreateAreaWork(areaController.AreaWorkTypesContainer.All[0], new List<Child> { freshChild }, 0, false);
        Call(Asset, "Reset");
        check("Asset vision host: resetting scouting retains authoritative tasks, vehicles and native construction",
            areaController._areaWorks.Contains(retained) && !retained.IsDone && GameBridge.Alive(car) && city.IsConstructing,
            "tasks=" + areaController._areaWorks.Count + " car alive=" + GameBridge.Alive(car) + " construction=" + city.IsConstructing);
        session.Dispose(); NetRoom.Reset();
    }

    private sealed class SavedState : IDisposable
    {
        private readonly List<Action> _restore = new List<Action>();
        internal SavedState()
        {
            var types = new List<Type> { typeof(NetConstructionOrders), typeof(NetVehicleRepairs), typeof(NetAreaWorks), typeof(NetStructureOrders), typeof(NetWorkOrders), typeof(NetCoop), typeof(NetBases), typeof(NetPopulation), typeof(NetUnits), typeof(NetPeerRegistry), typeof(NetPact), typeof(NetRoom), typeof(GameBridge), typeof(ReflectionUtil), typeof(Time) };
            if (Asset != null) types.Add(Asset); if (Vision != null) types.Add(Vision);
            foreach (Type type in types) foreach (FieldInfo field in type.GetFields(Static))
            {
                if (field.IsLiteral) continue; object value = field.GetValue(null);
                if (!field.IsInitOnly) _restore.Add(() => field.SetValue(null, value));
                IDictionary dictionary = value as IDictionary;
                if (dictionary != null) { var items = new List<DictionaryEntry>(); foreach (DictionaryEntry item in dictionary) items.Add(item); _restore.Add(() => { dictionary.Clear(); foreach (DictionaryEntry item in items) dictionary.Add(item.Key, item.Value); }); continue; }
                IList list = value as IList;
                if (list != null && !list.IsFixedSize) { var items = new List<object>(); foreach (object item in list) items.Add(item); _restore.Add(() => { list.Clear(); foreach (object item in items) list.Add(item); }); continue; }
                if (value != null && value.GetType().IsGenericType && value.GetType().GetGenericTypeDefinition() == typeof(HashSet<>))
                { var items = new List<object>(); foreach (object item in (IEnumerable)value) items.Add(item); _restore.Add(() => { value.GetType().GetMethod("Clear").Invoke(value, null); foreach (object item in items) value.GetType().GetMethod("Add").Invoke(value, new[] { item }); }); }
            }
        }
        public void Dispose() { for (int i = _restore.Count - 1; i >= 0; i--) _restore[i](); }
    }
}
