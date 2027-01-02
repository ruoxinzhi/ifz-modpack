using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeFixRegressionTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    private static object Call(string method, params object[] args)
    { return typeof(NetPatches).GetMethod(method, Private).Invoke(null, args); }

    internal sealed class Link : INetLink
    {
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>();
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return Incoming.Count > 0; } }
        public float RttMs { get { return 0; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { if (message != null) Sent.Add(message); }
        public bool TryReceive(out NetMessage message)
        { message = Incoming.Count == 0 ? null : Incoming.Dequeue(); return message != null; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
    }

    public static void Run(Action<string, bool, string> check)
    {
        LegacyProtocol(check);
        MapIdentity(check);
        HostHeadquartersGeometry(check);
        SelectionCleanup(check);
        ResourceGraph(check);
        PartialLifecycle(check);
        HostPurse(check);
        NativePurseFailure(check);
        StockroomTransfer(check);
    }

    private static void LegacyProtocol(Action<string, bool, string> check)
    {
        var link = new Link();
        using (var host = new NetSession(NetRole.Host, "IFZ.ModPack 1.3.5"))
        {
            int seated = 0;
            host.SeatFor = (name, identity) => { seated++; return "p1"; };
            host.HostOn(link, 42);
            link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                .I32(1).Text("IFZ.ModPack 1.3.5").Text("legacy").Build()));
            host.Tick(0.01f);
            check("原生修复：旧1.3.5协议不能占座或进入缺基地表的会话",
                host.Phase == NetPhase.Dropped && seated == 0,
                "mod显示版本相同也必须拒绝不兼容协议");
        }
        string version = (string)Call("ModVersion");
        string build = typeof(ModPackInfo).Assembly.ManifestModule.ModuleVersionId.ToString("N");
        var mixed = new Link();
        using (var host = new NetSession(NetRole.Host, version))
        {
            int seated = 0; host.SeatFor = (name, identity) => { seated++; return "p1"; };
            host.HostOn(mixed, 42);
            mixed.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                .Text(version.Replace(build, new string('0', 32))).Text("other-build").Build()));
            host.Tick(0.01f);
            check("原生修复：同为1.3.5和同协议的不同候选也在占座前拒绝",
                seated == 0 && host.Phase == NetPhase.Dropped,
                "修复候选保留版本号时必须同时协商实际构建标识");
        }
    }

    private sealed class Coordinates
    {
        public int Tx { get { return 1234; } }
        public int Ty { get { return 5678; } }
        public int Zoom { get { return 15; } }
    }

    private static void MapIdentity(Action<string, bool, string> check)
    {
        object coordinate = MapEssentials.Map.Coordinate;
        int padding = ZenjectExtensions.Installers.GameInitializer.Padding;
        int expedition = ZenjectExtensions.Installers.GameInitializer.ExpeditionSize;
        try
        {
            MapEssentials.Map.Coordinate = new Coordinates();
            ZenjectExtensions.Installers.GameInitializer.Padding = 0;
            ZenjectExtensions.Installers.GameInitializer.ExpeditionSize = 9;
            int small = (int)Call("MapFingerprint");
            ZenjectExtensions.Installers.GameInitializer.Padding = 1;
            int large = (int)Call("MapFingerprint");
            ZenjectExtensions.Installers.GameInitializer.ExpeditionSize = 15;
            int extended = (int)Call("MapFingerprint");
            check("原生修复：同城不同地图大小或远征范围不能冒充同一个世界",
                small != 0 && large != small && extended != large,
                "坐标相同仍须核对padding与expeditionSize");
            var link = new Link();
            using (var guest = new NetSession(NetRole.Client, "native-fix"))
            {
                int loads = 0;
                guest.OnCityInfo += () => loads++;
                guest.JoinOn(link, small);
                SignedHandshake.Welcome(guest, link.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(large).Text("host").I32(1234).I32(5678).I32(15)
                    .Text("p1").I32(1).I32(9).Build()));
                guest.Tick(0.01f);
                check("原生修复：已有异图也协商房主地图并请求切图",
                    guest.Active && loads == 1 && guest.OfferedFingerprint == large
                        && guest.OfferedPadding == 1,
                    "不能在自动切图前先按旧地图拒绝");
            }
            var sameLink = new Link();
            using (var same = new NetSession(NetRole.Client, "native-fix"))
            {
                int loads = 0, snapshots = 0;
                same.OnCityInfo += () => loads++;
                same.OnSnapshot += message => snapshots++;
                same.JoinOn(sameLink, large);
                SignedHandshake.Welcome(same, sameLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(large).Text("host").I32(1234).I32(5678).I32(15).Text("p1").I32(1).I32(9).Build()));
                sameLink.Incoming.Enqueue(new NetMessage(NetMsg.Snapshot, new byte[0]));
                same.Tick(0.01f);
                check("原生修复：同城单机局也重新准备权威世界，加载时不应用世界包",
                    loads == 1 && snapshots == 0,
                    "同城不等于同存档；不能把单机基地和人物混进房间");
                same.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
                sameLink.Incoming.Enqueue(new NetMessage(NetMsg.Snapshot, new byte[0]));
                same.Tick(0.01f);
                check("原生修复：客机WorldReady后才开放原生世界包", snapshots == 1,
                    "加载期跳过的数据由房主就绪基线补齐");
                var reload = new Link();
                same.JoinOn(reload, 0);
                check("原生修复：会话重新连接时清除上次城市协商状态", !same.CityOffered
                    && same.OfferedFingerprint == 0 && string.IsNullOrEmpty(same.MyOwner),
                    "旧地图和旧席位不能被下一次握手复用");
            }
        }
        finally
        {
            MapEssentials.Map.Coordinate = coordinate;
            ZenjectExtensions.Installers.GameInitializer.Padding = padding;
            ZenjectExtensions.Installers.GameInitializer.ExpeditionSize = expedition;
        }
    }

    private enum Style { Vertical, Horizontal }
    private sealed class Partial
    {
        public float CurrentPartialValue { get; set; } = 0.35f;
        public Style AdaptationStyle { get; set; } = Style.Horizontal;
        public float Lenght { get; set; } = 28f;
        public float Rotation { get; set; } = 90f;
    }
    private sealed class Headquarters
    {
        public string GetId() { return "host-partial-hq"; }
        public Partial PartialBuildingHandler { get; } = new Partial();
        public UnityEngine.Vector3 Position { get { return new UnityEngine.Vector3(10, 0, 20); } }
    }
    private static class HqSource { public static object Current { get; set; } }

    private static void HostHeadquartersGeometry(Action<string, bool, string> check)
    {
        var hqProperty = typeof(NetHost).GetField("_hqProperty2", Private);
        var seat = typeof(NetPatches).GetField("_mySeat", Private);
        object previous = hqProperty.GetValue(null), previousSeat = seat.GetValue(null);
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        var saved = NetBases.Export();
        try
        {
            NetBases.Reset();
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Controllers.HqController)] = new Controllers.HqController { MainHq = new Headquarters() };
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache();
            hqProperty.SetValue(null, typeof(Controllers.HqController).GetProperty("MainHq"));
            seat.SetValue(null, "p0");
            Call("RegisterHostBase");
            var record = NetBases.Of("p0");
            check("原生修复：房主的局部总部按实际比例和方向广播",
                record != null && Math.Abs(record.Partial - 0.35f) < 0.001f && record.Horizontal
                    && Convert.ToSingle(GameBridge.Member(record, "Length")) == 28f
                    && Convert.ToSingle(GameBridge.Member(record, "Rotation")) == 90f,
                "不能把原生横向35%总部同步为整栋竖向总部");
        }
        finally
        {
            hqProperty.SetValue(null, previous); seat.SetValue(null, previousSeat); NetBases.Import(saved);
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            GameBridge.ClearResolveCache();
        }
    }

    private enum Layer { LabelsGroup }
    private sealed class Layers
    {
        public bool Labels;
        public void SetGroupLayerStatus(Layer layer, bool status, bool manual = false) { Labels = status; }
    }
    private sealed class Picker
    {
        public bool IsSelecting { get; private set; }
        public bool IsShowPopup { get; private set; }
        public Layers _viewLayersController = new Layers();
        public void HandleOnMapGenerated(object proposed)
        {
            _viewLayersController.Labels = true;
            Cameras.GameCamera.Active.VolumetricFogPosT.enabled = false;
        }
        public void HandleGameStarted(object proposed) { IsSelecting = true; }
    }
    private static void SelectionCleanup(Action<string, bool, string> check)
    {
        var controller = typeof(NetHeadquarters).GetField("_controller", Private);
        var oldGuest = NetHeadquarters.GuestMode;
        var oldSeat = NetHeadquarters.MySeat;
        try
        {
            NetHeadquarters.Reset(); NetBases.Reset();
            var picker = new Picker();
            Cameras.GameCamera.Active.VolumetricFogPosT.enabled = true;
            NetHeadquarters.GuestMode = () => true;
            NetHeadquarters.MySeat = () => "p1";
            controller.SetValue(null, picker);
            NetHeadquarters.WorldReady(); NetHeadquarters.RosterReceived();
            bool started = NetHeadquarters.BeginSelection();
            NetHeadquarters.Reset();
            check("原生修复：选总部时离房恢复雾效和标签层",
                started && Cameras.GameCamera.Active.VolumetricFogPosT.enabled
                    && !picker._viewLayersController.Labels && !picker.IsSelecting,
                "原生HandleOnMapGenerated的显示副作用必须全部清理");
        }
        finally
        { NetHeadquarters.Reset(); NetHeadquarters.GuestMode = oldGuest; NetHeadquarters.MySeat = oldSeat; }
    }

    internal sealed class Container
    {
        public int Wood = 20;
        public bool Spend(int amount) { if (Wood < amount) return false; Wood -= amount; return true; }
    }
    internal sealed class Rooms
    {
        public Container Container { get; } = new Container();
        public void Register(object building) { }
    }
    private class State
    {
        private readonly Rooms _stockroomsController;
        public State(Rooms rooms) { _stockroomsController = rooms; }
        public bool Spend() { return _stockroomsController.Container.Spend(1); }
    }
    private sealed class Constructing : State { public Constructing(Rooms rooms) : base(rooms) { } }
    private sealed class ExtraAdapting : State { public ExtraAdapting(Rooms rooms) : base(rooms) { } }
    private sealed class Machine
    {
        private readonly Dictionary<int, State> _structureStates;
        public readonly Constructing Constructing;
        public readonly ExtraAdapting Extra;
        public Machine(Rooms rooms)
        {
            Constructing = new Constructing(rooms); Extra = new ExtraAdapting(rooms);
            _structureStates = new Dictionary<int, State> { { 1, Constructing }, { 2, Extra } };
        }
    }
    private sealed class Dispatcher
    {
        private readonly Rooms _stockroomsController;
        public Dispatcher(Rooms rooms) { _stockroomsController = rooms; }
        public bool Spend() { return _stockroomsController.Container.Spend(1); }
    }
    private sealed class Production
    {
        private readonly Rooms _stockroomsController;
        private readonly Dispatcher _resourcesDispatcher;
        public Production(Rooms rooms)
        { _stockroomsController = rooms; _resourcesDispatcher = new Dispatcher(rooms); }
        public bool Produce() { return _stockroomsController.Container.Spend(1) && _resourcesDispatcher.Spend(); }
    }
    private class ResourceStructure
    {
        private readonly Rooms _stockroomsController;
        public readonly Machine StateMachine;
        public Production ProductionWork;
        public ResourceStructure(Rooms rooms)
        { _stockroomsController = rooms; StateMachine = new Machine(rooms); ProductionWork = new Production(rooms); }
        public Container ResourcesContainer { get { return _stockroomsController.Container; } }
    }

    private static void ResourceGraph(Action<string, bool, string> check)
    {
        var fields = new Dictionary<FieldInfo, object>();
        Action<Type, string, object> set = (type, name, value) =>
        { var field = type.GetField(name, Private); fields[field] = field.GetValue(null); field.SetValue(null, value); };
        var purses = (System.Collections.IDictionary)typeof(NetTreasury).GetField("Purses", Private).GetValue(null);
        object previous = purses["p1"];
        string oldOwner = NetCoop.CurrentOwner;
        try
        {
            var host = new Rooms(); var guest = new Rooms();
            Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(seat, true);
            seatType.GetField("Controller").SetValue(seat, guest);
            purses["p1"] = seat; NetCoop.Enter("p1");
            set(typeof(NetBuild), "_structureType", typeof(ResourceStructure));
            set(typeof(NetBuild), "_stockroomsType", typeof(Rooms));
            set(typeof(NetBuild), "_stateMachine", typeof(ResourceStructure).GetField("StateMachine"));
            set(typeof(NetBuild), "_constructingState", typeof(Constructing));
            var building = new ResourceStructure(host);
            bool attached = NetBuild.AttachPurse(building);
            bool construction = building.StateMachine.Constructing.Spend();
            bool extra = building.StateMachine.Extra.Spend();
            bool production = building.ProductionWork.Produce();
            bool stock = building.ResourcesContainer.Spend(1);
            check("原生修复：字典状态机和生产物流全部从建筑主人的容器扣款",
                attached && construction && extra && production && stock
                    && host.Container.Wood == 20 && guest.Container.Wood == 15,
                "原生结构为Dictionary<state,state>，仓库/工地/追加改造/生产及dispatcher须一致");
        }
        finally
        {
            foreach (var item in fields) item.Key.SetValue(null, item.Value);
            if (previous == null) purses.Remove("p1"); else purses["p1"] = previous;
            NetCoop.Enter(oldOwner);
        }
    }

    private sealed class Material
    {
        public Style Style;
        public void SetAdaptationStyle(Style style) { Style = style; }
        public void SetShowingAdaptationProgress(bool showing) { }
        public void SetAdaptationCompleted(bool completed) { }
    }
    private sealed class PartialHandler
    {
        public float TargetValue;
        public float CurrentPartialValue { get; set; }
        public Style AdaptationStyle { get; set; }
        public void SetTargetValue(float value) { TargetValue = value; }
    }
    private sealed class PartialBuilding : ResourceStructure
    {
        public PartialBuilding(Rooms rooms) : base(rooms) { }
        internal Material BuildingMaterialChanger = new Material();
        public PartialHandler PartialBuildingHandler { get; } = new PartialHandler();
        public float Volume { get; } = 1000f;
        public bool IsDone { get; set; }
        // Native Structure exposes these from its state machine; the adoption bridge
        // requires a real active state as well as a non-null work reference.
        public bool IsConstructing { get { return !IsDone && BuildWork != null && ExtraAdaptationWork == null; } }
        public bool IsExtraAdapting { get { return !IsDone && ExtraAdaptationWork != null; } }
        public bool CanAdapt { get { return !IsDone; } }
        public bool CanExtraAdapt { get { return IsDone; } }
        public bool IsClaimedByPlayer { get; set; }
        public object BuildWork { get; private set; }
        public object ExtraAdaptationWork { get; private set; }
        public Blueprint Draft { get; } = new Blueprint();
        public int AdaptCalls;
        public void AdaptImmediately(object draft, Style style, float partial, bool silent, bool force)
        { AdaptCalls++; PartialBuildingHandler.CurrentPartialValue = partial;
            PartialBuildingHandler.AdaptationStyle = style; IsDone = true; }
        public string GetId() { return "partial-native-lifecycle"; }
        public UnityEngine.Vector3 Position { get { return new UnityEngine.Vector3(10, 0, 20); } }
        public void StartAdapt(object draft) { BuildWork = new object(); }
        public void StartExtraAdapt() { ExtraAdaptationWork = new object(); IsDone = false; }
        public void MarkAsPlayerClaimed() { IsClaimedByPlayer = true; }
    }
    private sealed class Blueprint { public string Id { get { return "factory"; } } }

    private static void PartialLifecycle(Action<string, bool, string> check)
    {
        var old = new Dictionary<FieldInfo, object>();
        Action<Type, string, object> set = (type, name, value) =>
        { var field = type.GetField(name, Private); old[field] = field.GetValue(null); field.SetValue(null, value); };
        var purses = (System.Collections.IDictionary)typeof(NetTreasury).GetField("Purses", Private).GetValue(null);
        object previousPurse = purses["p1"];
        UnityEngine.Object[] oldScenes;
        UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        string owner = NetCoop.CurrentOwner;
        var building = new PartialBuilding(new Rooms());
        try
        {
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { building } };
            scene.Container.Values[typeof(Controllers.AdaptController)] = new Controllers.AdaptController();
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache();
            var seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(seat, true);
            seatType.GetField("Controller").SetValue(seat, new Rooms());
            purses["p1"] = seat; NetCoop.Enter("p1");
            set(typeof(NetTreasury), "_tryAddStockroom", typeof(Rooms).GetMethod("Register"));
            set(typeof(NetBuild), "_stateMachine", typeof(ResourceStructure).GetField("StateMachine"));
            set(typeof(NetBuild), "_structureType", typeof(ResourceStructure));
            set(typeof(NetBuild), "_constructingState", typeof(Constructing));
            set(typeof(NetBuild), "_removeAllWorkers", null); set(typeof(NetBuild), "_maxWorkers", null);
            set(typeof(NetAdopt), "_bound", true); set(typeof(NetAdopt), "_partialBound", false);
            set(typeof(NetAdopt), "_buildingType", typeof(PartialBuilding));
            set(typeof(NetAdopt), "_buildings", typeof(Controllers.BuildingsController).GetProperty("Buildings"));
            set(typeof(NetAdopt), "_getId", typeof(PartialBuilding).GetMethod("GetId"));
            set(typeof(NetAdopt), "_isDone", typeof(PartialBuilding).GetProperty("IsDone").GetGetMethod());
            set(typeof(NetAdopt), "_isClaimed", typeof(PartialBuilding).GetProperty("IsClaimedByPlayer"));
            set(typeof(NetAdopt), "_markClaimed", typeof(PartialBuilding).GetMethod("MarkAsPlayerClaimed"));
            set(typeof(NetAdopt), "_buildWork", typeof(PartialBuilding).GetProperty("BuildWork"));
            set(typeof(NetAdopt), "_draft", typeof(PartialBuilding).GetProperty("Draft"));
            foreach (string name in new[] { "_materialField", "_partialProp", "_setStyle", "_setProgress",
                "_setCompleted", "_setTarget", "_startAdapt", "_startExtraAdapt" })
            {
                var field = typeof(NetAdopt).GetField(name, Private);
                old[field] = field.GetValue(null);
            }
            string result = NetAdopt.StartPartial(building.GetId(), "factory", true, 0.4f, false);
            check("原生改造：局部改造进入可完成的玩家任务生命周期",
                result == null && NetAdopt.PendingFor("p1") == 1 && building.BuildWork != null,
                result ?? "开工后必须可追踪，不能只改材质并报成功");
            building.IsDone = true;
            building.PartialBuildingHandler.CurrentPartialValue = 0.4f;
            building.PartialBuildingHandler.AdaptationStyle = Style.Horizontal;
            var finished = NetAdopt.Tick(0.1f);
            check("原生改造：局部改造完工会广播且不会永久残留任务",
                finished.Count == 1 && finished[0].Key == building.GetId() && NetAdopt.PendingFor("p1") == 0,
                "完工需走资源接管和权威建筑消息");
            var copied = NetCmd.DecBuildings(NetCmd.EncBuildings(finished).Payload);
            check("原生改造：改造消息保留局部面积和方向",
                copied.Count == 1 && Convert.ToSingle(GameBridge.Member(copied[0], "Partial")) == 0.4f
                    && Convert.ToBoolean(GameBridge.Member(copied[0], "Horizontal")),
                "不能让远端把局部楼覆盖成整栋");
            set(typeof(NetPatches), "_syncSeeded", false);
            var link = new Link();
            using (var client = new NetSession(NetRole.Client, "baseline"))
            {
                client.JoinOn(link, 0);
                NetSession previousRoom = NetRoom.SessionOf("p1");
                NetRoom.Add("p1", client);
                Call("SendBuildingBaseline", client);
                bool delivered = false;
                foreach (NetMessage message in link.Sent)
                    if (message.Type == NetMsg.Buildings)
                        foreach (var op in NetCmd.DecBuildings(message.Payload))
                            delivered |= op.Key == building.GetId() && op.Op == BuildingOp.OpAdopted;
                check("原生改造：晚加入基线包含已经接管的城市建筑", delivered,
                    "不能只补发独立放置物而丢掉已改造楼房");
                NetRoom.Remove("p1");
                if (previousRoom != null) NetRoom.Add("p1", previousRoom);
            }
            string malformed = NetAdopt.StartPartial(building.GetId(), "factory", true, float.NaN, true);
            check("原生改造：非有限面积在触碰原生状态前拒绝", malformed != null
                && !float.IsNaN(building.PartialBuildingHandler.TargetValue),
                "NaN不能穿透面积比较进入原生改造");
            object ownContainer = building.ResourcesContainer;
            NetCoop.Enter("p0");
            bool mirrored = NetAdopt.ApplyAdopted(building.GetId(), "factory", 0.4f, true);
            check("原生改造：重复基线不重置已完工建筑且按建筑主人绑定库存",
                mirrored && building.AdaptCalls == 0 && ReferenceEquals(building.ResourcesContainer, ownContainer)
                    && NetCoop.CurrentOwner == "p0",
                "镜像不能使用当前默认席位的钱包或反复重建生产任务");
        }
        finally
        {
            NetAdopt.Reset(); foreach (var item in old) item.Key.SetValue(null, item.Value);
            if (previousPurse == null) purses.Remove("p1"); else purses["p1"] = previousPurse;
            if (oldScenes == null) UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            else UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            NetCoop.Enter(owner); GameBridge.ClearResolveCache();
        }
    }
    private sealed class DraftSource
    {
        public static DraftSource Instance { get; } = new DraftSource();
        public object GetPlaceableObjectDraftById(string id) { return new object(); }
    }

    private static void HostPurse(Action<string, bool, string> check)
    {
        var peers = NetPeerRegistry.Snapshot();
        string owner = NetCoop.CurrentOwner;
        var purseField = typeof(NetTreasury).GetField("Purses", Private);
        var purses = (System.Collections.IDictionary)purseField.GetValue(null);
        var existing = new Dictionary<object, object>();
        foreach (System.Collections.DictionaryEntry entry in purses) existing[entry.Key] = entry.Value;
        var saved = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        { var field = typeof(NetTreasury).GetField(name, Private); saved[field] = field.GetValue(null); field.SetValue(null, value); };
        var stockrooms = typeof(GameBridge).GetField("_stockrooms", Private);
        object oldStockrooms = stockrooms.GetValue(null);
        var oldActive = NetPopulation.Active; var oldGuest = NetPopulation.GuestMode;
        try
        {
            purses.Clear(); NetPeerRegistry.Reset(); NetPeerRegistry.Join("host", "host-purse-fixture");
            var host = new Controllers.StockroomsController();
            host.Container.Resources[Gameplay.GameResources.ResourceID.res_wood] = 77;
            GameBridge.CaptureStockrooms(host);
            set("_typesResolved", false);
            set("_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            set("_getQuantity", host.Container.GetType().GetMethod("GetResourceQuantity"));
            set("_tryRemove", host.Container.GetType().GetMethod("TryRemoveResource"));
            NetCoop.Enter("p0");
            float shown = NetTreasury.Get("res_wood");
            bool paid = NetTreasury.TrySpend("res_wood", 5);
            check("资源归属：房主模组操作使用原生库房而不是第二个起始钱包",
                shown == 77 && paid && host.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 72,
                "原生界面和权威命令必须共用房主自己的实际余额");
            var guest = new Controllers.StockroomsController();
            guest.Container.Resources[Gameplay.GameResources.ResourceID.res_wood] = 30;
            Type seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object guestSeat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(guestSeat, true);
            seatType.GetField("Controller").SetValue(guestSeat, guest);
            seatType.GetField("Container").SetValue(guestSeat, guest.Container);
            purses["p1"] = guestSeat;
            var person = new Patient();
            NetPopulation.Bind(person, "p1");
            NetPopulation.Active = () => true; NetPopulation.GuestMode = () => false;
            var converter = new Converter(host);
            object[] scope = { converter, person, null };
            MethodInfo enter = typeof(NetPopulation).GetMethod("ConversionPrefix");
            MethodInfo leave = typeof(NetPopulation).GetMethod("ConversionFinalizer");
            if (enter != null) enter.Invoke(null, scope);
            converter.DropOne();
            if (leave != null) leave.Invoke(null, new object[] { null, scope[2] });
            check("资源归属：解散小队的原生转换只使用本玩家库存并恢复共享控制器",
                host.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 72
                    && guest.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 29
                    && ReferenceEquals(converter.Current, host),
                "共享转换器的临时钱包必须在完成或异常后恢复");
            if (enter != null) enter.Invoke(null, scope);
            var failure = new InvalidOperationException("conversion aborted");
            object propagated = leave == null ? null : leave.Invoke(null, new object[] { failure, scope[2] });
            check("资源归属：转换失败仍恢复共享库存并保留原异常",
                ReferenceEquals(propagated, failure) && ReferenceEquals(converter.Current, host),
                "异常不能留下会污染下一位玩家的共享状态");
            object[] medicine = { host.Container, null };
            NetPopulation.ResourcesPrefix(person.Sickness, medicine);
            ((Gameplay.GameResources.FakeResourcesContainer)medicine[0]).TryRemoveResource(
                Gameplay.GameResources.ResourceID.res_wood, 2);
            check("资源归属：无owner字段的原生疾病对象也使用病人自己的资源",
                host.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 72
                    && guest.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 27,
                "不能让全局ConsumeMedicine替客人从房主库存扣款");
            NetTreasury.Reset();
            check("资源归属：清理联机会话不会清空借用的房主库房",
                host.Container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 72,
                "只释放模组拥有的容器，不能销毁原生存量");
        }
        finally
        {
            purses.Clear(); foreach (var entry in existing) purses[entry.Key] = entry.Value;
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            stockrooms.SetValue(null, oldStockrooms); NetPeerRegistry.ApplyRoster(peers); NetCoop.Enter(owner);
            NetPopulation.Active = oldActive; NetPopulation.GuestMode = oldGuest;
        }
    }
    private sealed class Patient
    {
        public string Id { get { return "guest-patient"; } }
        public object Sickness { get; } = new object();
    }
    private sealed class Converter
    {
        private Controllers.StockroomsController _stockroomsController;
        public Converter(Controllers.StockroomsController rooms) { _stockroomsController = rooms; }
        public object Current { get { return _stockroomsController; } }
        public void DropOne()
        { _stockroomsController.Container.TryRemoveResource(Gameplay.GameResources.ResourceID.res_wood, 1); }
    }
    private enum AddReason { None }
    private sealed class FailedContainer
    {
        public float GetResourceQuantity(Gameplay.GameResources.ResourceID id) { throw new InvalidOperationException("read failed"); }
        public bool TryRemoveResource(Gameplay.GameResources.ResourceID id, float amount, bool all) { throw new InvalidOperationException("spend failed"); }
        public bool AddResource(Gameplay.GameResources.ResourceID id, float amount, AddReason reason) { throw new InvalidOperationException("deposit failed"); }
    }
    private static void NativePurseFailure(Action<string, bool, string> check)
    {
        var fields = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        { var field = typeof(NetTreasury).GetField(name, Private); fields[field] = field.GetValue(null); field.SetValue(null, value); };
        var purses = (System.Collections.IDictionary)typeof(NetTreasury).GetField("Purses", Private).GetValue(null);
        object oldSeat = purses["p1"]; string oldOwner = NetTreasury.CurrentOwner;
        try
        {
            var seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(seatType, true);
            seatType.GetField("Native").SetValue(seat, true);
            seatType.GetField("Container").SetValue(seat, new FailedContainer());
            var ledger = (Dictionary<string, float>)seatType.GetField("Ledger").GetValue(seat);
            ledger["res_wood"] = 150;
            purses["p1"] = seat; NetTreasury.Enter("p1");
            set("_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            set("_getQuantity", typeof(FailedContainer).GetMethod("GetResourceQuantity"));
            set("_tryRemove", typeof(FailedContainer).GetMethod("TryRemoveResource"));
            set("_add", typeof(FailedContainer).GetMethod("AddResource"));
            check("资源归属：原生库存失败不能退回过期账本假报余额或收支成功",
                NetTreasury.Get("res_wood") == 0 && !NetTreasury.TrySpend("res_wood", 10)
                    && !NetTreasury.Gain("res_wood", 10) && ledger["res_wood"] == 150,
                "实际容器失败必须使权威操作失败，不能凭另一份账本继续结算");
        }
        finally
        {
            foreach (var pair in fields) pair.Key.SetValue(null, pair.Value);
            if (oldSeat == null) purses.Remove("p1"); else purses["p1"] = oldSeat;
            NetTreasury.Enter(oldOwner);
        }
    }

    private sealed class TransferDraft
    {
        private readonly bool _stockroom;
        public TransferDraft(bool stockroom) { _stockroom = stockroom; }
        public bool HasStorageModule { get { return _stockroom; } }
        public bool IsStockroom { get { return _stockroom; } }
        public bool IsPrivateStockroom { get { return false; } }
    }

    private sealed class TransferStructure
    {
        private TransferController _stockroomsController;
        public TransferDraft Draft { get; private set; }
        public TransferController Consumer { get { return _stockroomsController; } }
        public TransferStructure(bool stockroom = true, TransferController consumer = null)
        { Draft = new TransferDraft(stockroom); _stockroomsController = consumer; }
    }

    private sealed class TransferController
    {
        private readonly HashSet<object> _stockrooms = new HashSet<object>();
        public bool RejectAdd;
        public bool Contains(object structure) { return _stockrooms.Contains(structure); }
        public void Seed(object structure) { _stockrooms.Add(structure); }
        private void TryAddStockroom(object structure)
        { if (!RejectAdd) _stockrooms.Add(structure); }
        private void RemoveStockroom(object structure)
        { if (_stockrooms.Count != 1) _stockrooms.Remove(structure); }
    }

    private static void StockroomTransfer(Action<string, bool, string> check)
    {
        var fields = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        {
            FieldInfo field = typeof(NetTreasury).GetField(name, Private);
            fields[field] = field.GetValue(null);
            field.SetValue(null, value);
        };
        var purses = (System.Collections.IDictionary)typeof(NetTreasury)
            .GetField("Purses", Private).GetValue(null);
        var previousPurses = new Dictionary<object, object>();
        foreach (System.Collections.DictionaryEntry entry in purses)
            previousPurses[entry.Key] = entry.Value;
        string previousOwner = NetTreasury.CurrentOwner;
        try
        {
            purses.Clear();
            set("_typesResolved", true);
            set("_stockroomsType", typeof(TransferController));
            set("_tryAddStockroom", typeof(TransferController).GetMethod(
                "TryAddStockroom", BindingFlags.NonPublic | BindingFlags.Instance));
            set("_removeStockroom", typeof(TransferController).GetMethod(
                "RemoveStockroom", BindingFlags.NonPublic | BindingFlags.Instance));

            var structure = new TransferStructure();
            var oldController = new TransferController();
            var newController = new TransferController();
            oldController.Seed(structure);
            purses["p0"] = CreateNativeSeat(oldController);
            purses["p1"] = CreateNativeSeat(newController);

            bool lastRoomMoved = NetTreasury.TransferStructure(structure, "p0", "p1");
            check("stockroom transfer: last native warehouse cannot remain in both purses",
                !lastRoomMoved && oldController.Contains(structure)
                    && !newController.Contains(structure),
                "a no-op native RemoveStockroom must reject transfer before new-owner adoption");

            oldController.Seed(new object());
            newController.RejectAdd = true;
            bool rejectedAdoption = NetTreasury.TransferStructure(structure, "p0", "p1");
            check("stockroom transfer: rejected adoption restores the previous purse",
                !rejectedAdoption && oldController.Contains(structure)
                    && !newController.Contains(structure),
                "failed destination adoption must roll membership back before ownership can change");

            newController.RejectAdd = false;
            var ordinary = new TransferStructure(false, oldController);
            bool ordinaryMoved = NetTreasury.TransferStructure(ordinary, "p0", "p1");
            check("structure transfer: ordinary buildings rebind without stockroom membership",
                ordinaryMoved && ordinary.Consumer == newController
                    && !oldController.Contains(ordinary) && !newController.Contains(ordinary),
                "non-stockroom buildings use owner purse rebinding, not warehouse registration");
        }
        finally
        {
            foreach (var pair in fields) pair.Key.SetValue(null, pair.Value);
            purses.Clear();
            foreach (var pair in previousPurses) purses[pair.Key] = pair.Value;
            NetTreasury.Enter(previousOwner);
        }
    }

    private static object CreateNativeSeat(object controller)
    {
        var seatType = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
        object seat = Activator.CreateInstance(seatType, true);
        seatType.GetField("Native").SetValue(seat, true);
        seatType.GetField("Controller").SetValue(seat, controller);
        return seat;
    }
}

namespace Data.Building
{
    public sealed class BuildingsDatas
    {
        public static BuildingsDatas Instance { get; } = new BuildingsDatas();
        public object GetPlaceableObjectDraftById(string id) { return id == "factory" ? new object() : null; }
    }
}

namespace Controllers
{
    public sealed class HqController
    {
        public static object MainHeadquarter { get; set; }
        public object MainHq { get; set; }
    }
    public sealed class BuildingsController
    {
        public System.Collections.IEnumerable Buildings { get; set; }
        public System.Collections.IEnumerable AdaptedBuildings { get; set; }
        public void Register(object building) { }
    }
}

namespace Cameras
{
    public sealed class GameCamera
    {
        public static GameCamera Active = new GameCamera();
        public Fog VolumetricFogPosT { get; } = new Fog();
        public sealed class Fog { public bool enabled = true; }
    }
}
