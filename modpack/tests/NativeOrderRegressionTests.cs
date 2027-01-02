using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class NativeOrderRegressionTests
{
    private sealed class Group
    {
        public int Handle;
        public Group() { OrdersHandlers._group = this; }
        public Handler OrdersHandlers { get; } = new Handler();
    }
    private sealed class Handler
    {
        public Group _group;
        public int Calls; public string Owner; public object Order; public bool ClearOrders, OverrideClearByShifting;
        public void GiveOrder(object order, bool clearOrders = true, bool overrideClearByShifting = true)
        { Calls++; Owner = NetCoop.CurrentOwner; Order = order; ClearOrders = clearOrders; OverrideClearByShifting = overrideClearByShifting; }
    }
    private sealed class Building { public string GetId() { return "target-building"; } }
    private sealed class Keys { public bool IsShifPressed { get { return true; } } }
    private sealed class Controller
    {
        public readonly List<object> Selected = new List<object>();
        public IEnumerable<object> Squads { get { return Selected; } }
        public readonly Keys _gameKeysController = new Keys();
        public void MoveSelected(Building building, UnityEngine.Vector3 point) { }
        public void AttackBuildingSelected(Building building) { }
        public void AttackGroupSelected(Group group) { }
        public void FollowWithSelected(Group group) { }
    }
    private static readonly List<object> Intents = new List<object>();
    public static void Capture(object intent) { Intents.Add(intent); }
    private static int _applied;
    public static string Execute(object intent) { _applied++; return null; }

    public static void Run(Action<string, bool, string> check)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var selected = typeof(NetOrders).GetField("_selectedSquads", flags);
        object oldSelected = selected.GetValue(null);
        var mirror = typeof(NetOrders).GetField("_mirror", flags);
        object oldMirror = mirror.GetValue(null);
        var oldActive = NetOrders.Active; var oldCanSend = NetOrders.CanSend;
        var oldGuest = NetOrders.GuestMode; var oldControl = NetOrders.CanControl;
        var oldHandle = NetOrders.HandleOf;
        var send = typeof(NetOrders).GetField("SendIntent");
        object oldSend = send == null ? null : send.GetValue(null);
        var prefix = typeof(NetOrders).GetMethod("IntentPrefix");
        string owner = NetCoop.CurrentOwner;
        try
        {
            var mine = new Group { Handle = 801 }; var theirs = new Group { Handle = 802 };
            var controller = new Controller();
            controller.Selected.Add(mine); controller.Selected.Add(theirs);
            NetOrders.Active = () => true; NetOrders.CanSend = () => true;
            mirror.SetValue(null, 0);
            NetOrders.GuestMode = () => true;
            NetOrders.CanControl = value => ReferenceEquals(value, mine);
            NetOrders.HandleOf = value => value is Group ? ((Group)value).Handle : 0;
            selected.SetValue(null, typeof(Controller).GetField("Selected"));
            if (send != null) send.SetValue(null, Delegate.CreateDelegate(send.FieldType,
                typeof(NativeOrderRegressionTests).GetMethod("Capture")));
            var building = new Building();
            string[] names = { "MoveSelected", "AttackBuildingSelected", "AttackGroupSelected", "FollowWithSelected" };
            byte[] kinds = { 1, 2, 3, 4 };
            for (int i = 0; i < names.Length; i++)
            {
                Intents.Clear();
                controller.Selected.Clear(); controller.Selected.Add(mine); controller.Selected.Add(theirs);
                object[] args = i == 0 ? new object[] { building, new UnityEngine.Vector3(11, 0, 22) }
                    : new object[] { i == 1 ? (object)building : theirs };
                if (prefix != null) prefix.Invoke(null, new object[] { controller,
                    typeof(Controller).GetMethod(names[i]), args });
                bool routed = Intents.Count == 1
                    && Convert.ToByte(GameBridge.Member(Intents[0], "Kind")) == kinds[i]
                    && Convert.ToInt32(GameBridge.Member(Intents[0], "Handle")) == 801
                    && Convert.ToBoolean(GameBridge.Member(Intents[0], "Queued"));
                check("原生操作：" + names[i] + "只转发本玩家意图并保留Shift队列", routed,
                    "不能只过滤选择列表而让操作停在客机");
            }
            MethodInfo encode = typeof(NetCmd).GetMethod("EncSquadIntent");
            FieldInfo execute = typeof(NetCmd.Env).GetField("SquadIntent");
            _applied = 0;
            if (Intents.Count > 0 && encode != null && execute != null)
            {
                NetCoop.BindSquad(801, "p1"); NetCoop.BindSquad(802, "p0");
                var env = new NetCmd.Env();
                execute.SetValue(env, Delegate.CreateDelegate(execute.FieldType,
                    typeof(NativeOrderRegressionTests).GetMethod("Execute")));
                NetCoop.Enter("p1");
                var message = (NetMessage)encode.Invoke(null, new object[] { Intents[0], (ushort)890 });
                var ok = NetCmd.Execute(message, env);
                NetCoop.Enter("p0");
                var refused = NetCmd.Execute(message, env);
                check("原生操作：意图到达权威执行且其他玩家不能借用小队",
                    Accepted(ok) && !Accepted(refused) && _applied == 1,
                    "房主侧必须再检查来源小队归属");
            }
            else check("原生操作：意图到达权威执行且其他玩家不能借用小队", false,
                "缺少意图编码或权威执行入口");
            var bases = NetBases.Export();
            try
            {
                NetOrders.GuestMode = () => false; NetOrders.HandleOf = NetHost.HandleOf;
                NetCoop.BindSquad(NetHost.HandleOf(mine), "p0");
                NetCoop.BindSquad(NetHost.HandleOf(theirs), "p1");
                NetBases.Register("return-home", "p0", 0, 0, building);
                controller.Selected.Clear(); controller.Selected.Add(mine); controller.Selected.Add(theirs);
                NetCoop.Enter("p1"); bool returned = false;
                NetOrders.ReturnAllPrefix(controller, ref returned);
                check("原生操作：房主全员回总部使用自己的上下文并恢复默认席位",
                    returned && mine.OrdersHandlers.Calls == 1 && mine.OrdersHandlers.Owner == "p0"
                        && theirs.OrdersHandlers.Calls == 0 && NetCoop.CurrentOwner == "p1",
                    "默认命令上下文p1不能让房主的全员撤回被拒绝");
            }
            finally { NetBases.Import(bases); }
            CheckConvoyEntry(mine, check);
        CheckDirectGiveOrderRouting(check);
        }
        finally
        {
            selected.SetValue(null, oldSelected); NetOrders.GuestMode = oldGuest;
            mirror.SetValue(null, oldMirror); NetOrders.Active = oldActive; NetOrders.CanSend = oldCanSend;
            NetOrders.CanControl = oldControl; NetOrders.HandleOf = oldHandle;
            if (send != null) send.SetValue(null, oldSend); NetCoop.Enter(owner); Intents.Clear();
        }
    }

    private static bool Accepted(NetMessage message)
    { var r = new NetReader(message.Payload); r.U16(); return r.Bool(); }

    private static void CheckDirectGiveOrderRouting(Action<string, bool, string> check)
    {
        const BindingFlags staticHidden = BindingFlags.Static | BindingFlags.NonPublic;
        var orderGroup = typeof(NetOrders).GetField("_orderGroup", staticHidden);
        var mirror = typeof(NetOrders).GetField("_mirror", staticHidden);
        var groundDepth = typeof(NetOrders).GetField("_groundInputDepth", staticHidden);
        var areaDepth = typeof(NetOrders).GetField("_areaSearchDepth", staticHidden);
        object oldOrderGroup = orderGroup.GetValue(null);
        object oldMirror = mirror.GetValue(null), oldGroundDepth = groundDepth.GetValue(null);
        object oldArea = areaDepth.GetValue(null);
        var oldActive = NetOrders.Active; var oldGuest = NetOrders.GuestMode;
        var oldCanSend = NetOrders.CanSend; var oldCanControl = NetOrders.CanControl;
        var oldHandle = NetOrders.HandleOf; var oldIntent = NetOrders.SendIntent;
        var oldSendGround = NetOrders.SendGround; var oldVehicles = NetVehicleRepairs.Snapshot;
        UnityEngine.Object[] oldScenes;
        bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out oldScenes);
        string oldOwner = NetCoop.CurrentOwner;
        var group = new Group();
        int handle = NetHost.HandleOf(group);
        var intents = new List<NetOrders.Intent>();
        var grounds = new List<NetOrders.GroundMove>();
        try
        {
            NetCoop.BindSquad(handle, "p2");
            NetOrders.Active = () => true; NetOrders.GuestMode = () => true;
            NetOrders.CanSend = () => true; NetOrders.CanControl = _ => true;
            NetOrders.HandleOf = _ => handle;
            NetOrders.SendIntent = intents.Add;
            NetOrders.SendGround = move => { grounds.Add(move); return true; };
            orderGroup.SetValue(null, typeof(Handler).GetField("_group",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public));
            mirror.SetValue(null, 0); groundDepth.SetValue(null, 0); areaDepth.SetValue(null, 0);

            Func<object, byte, string, int> route = (order, kind, key) =>
            {
                intents.Clear(); grounds.Clear(); NetOrders.GroundMove state = null;
                bool native = NetOrders.GroundOrderPrefix(group.OrdersHandlers, order,
                    true, false, false, ref state);
                return !native && intents.Count == 1 && intents[0].Kind == kind
                    && (key == null || intents[0].StructureKey == key) ? 1 : 0;
            };
            var building = new Building();
            var vehicle = new Gameplay.Vehicles.Vehicle { Id = "car-x" };
            var swarm = new Gameplay.Units.Swarms.Swarm { Id = "swarm-x" };
            var virtualGroup = new Gameplay.Units.Virtual.VirtualGroup { ID = "virtual-x" };
            var attackInfo = new Gameplay.Units.Orders.AttackOnGroundInfo(
                new UnityEngine.Vector3(4f, 5f, 6f), Gameplay.GameResources.ResourceID.res_ammo, 3.5f);
            check("Native order direct: single-squad return-to-HQ is sent to the host",
                route(new Gameplay.Units.Orders.MoveToBuildingOrder(building), 8, "target-building") == 1,
                "ordinary GoToHQ must not stay local");
            check("Native order direct: single-squad disband is sent to the host",
                route(new Gameplay.Units.Orders.DisbandOrder(), 5, "") == 1,
                "single-squad disband must not stay local");
            check("Native order direct: replenish is sent to the host",
                route(new Gameplay.Units.Orders.ReplenishOrder(), 9, "") == 1,
                "replenish must not stay local");
            check("Native order direct: vehicle boarding is sent with the selected vehicle",
                route(new Gameplay.Units.Orders.BoardVehicleOrder(vehicle), 10, "car-x") == 1,
                "boarding must not stay local");
            check("Native order direct: swarm attack is sent with the swarm identity",
                route(new Gameplay.Units.Orders.AttackSwarmOrder(swarm), 11, "swarm-x") == 1,
                "swarm attack must not stay local");
            check("Native order direct: virtual-group attack is sent with the group identity",
                route(new Gameplay.Units.Orders.AttackVirtualGroupOrder(virtualGroup), 12, "virtual-x") == 1,
                "virtual-group attack must not stay local");
            int attack = route(new Gameplay.Units.Orders.AttackOnGroundOrder(attackInfo), 13, "");
            check("Native order direct: ground attack preserves target, radius and weapon",
                attack == 1 && Convert.ToSingle(GameBridge.Member(intents[0], "X")) == 4f
                && Convert.ToSingle(GameBridge.Member(intents[0], "Y")) == 5f
                && Convert.ToSingle(GameBridge.Member(intents[0], "Z")) == 6f
                && Convert.ToSingle(GameBridge.Member(intents[0], "Radius")) == 3.5f
                && Convert.ToString(GameBridge.Member(intents[0], "Weapon")) == "res_ammo",
                "ground attack must carry its native targeting data");
            intents.Clear(); grounds.Clear(); NetOrders.GroundMove moveState = null;
            bool moveNative = NetOrders.GroundOrderPrefix(group.OrdersHandlers,
                new Gameplay.Units.Orders.MoveOrder(new UnityEngine.Vector3(8f, 0f, 9f)),
                true, false, true, ref moveState);
            check("Native order direct: a native simulation MoveOrder outside a player click is not echoed",
                moveNative && grounds.Count == 0 && moveState == null && intents.Count == 0,
                "ground=" + grounds.Count);

            // The host must reconstruct the typed orders rather than accepting a kind byte.
            NetOrders.GuestMode = () => false; NetCoop.Enter("p2");
            NetOrders.HandleOf = _ => handle;
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Controllers.BuildingsController)] =
                new Controllers.BuildingsController { Buildings = new[] { building } };
            var spawner = new Gameplay.Units.Spawning.SwarmSpawner();
            spawner.StubSwarms.Add(swarm);
            var virtuals = new Gameplay.Units.Enemy.VirtualGroupsController();
            virtuals.Created.Add(virtualGroup);
            scene.Container.Values[typeof(Gameplay.Units.Spawning.SwarmSpawner)] = spawner;
            scene.Container.Values[typeof(Gameplay.Units.Enemy.VirtualGroupsController)] = virtuals;
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            NetVehicleRepairs.Snapshot = () => new List<object> { vehicle };
            GameBridge.ClearResolveCache();
            string moveError = NetOrders.ExecuteIntent(new NetOrders.Intent
            { Kind = 8, Handle = handle, StructureKey = "target-building", Queued = true });
            var moveOrder = group.OrdersHandlers.Order as Gameplay.Units.Orders.MoveToBuildingOrder;
            check("Native order direct: host builds a return-to-HQ order without a click position",
                moveError == null && moveOrder != null && !moveOrder.MoveToPosition.HasValue,
                "error=" + (moveError ?? "none"));
            string replenishError = NetOrders.ExecuteIntent(new NetOrders.Intent
            { Kind = 9, Handle = handle, Queued = true });
            check("Native order direct: host builds the native replenish order",
                replenishError == null && group.OrdersHandlers.Order is Gameplay.Units.Orders.ReplenishOrder,
                "error=" + (replenishError ?? "none"));
            string boardError = NetOrders.ExecuteIntent(new NetOrders.Intent
            { Kind = 10, Handle = handle, StructureKey = "car-x", Queued = true });
            check("Native order direct: host resolves the selected vehicle for boarding",
                boardError == null && group.OrdersHandlers.Order is Gameplay.Units.Orders.BoardVehicleOrder
                && ReferenceEquals(((Gameplay.Units.Orders.BoardVehicleOrder)group.OrdersHandlers.Order).Vehicle, vehicle),
                "error=" + (boardError ?? "none"));
            string swarmError = NetOrders.ExecuteIntent(new NetOrders.Intent
            { Kind = 11, Handle = handle, StructureKey = "swarm-x", Queued = true });
            check("Native order direct: host resolves the swarm identity for attack",
                swarmError == null && group.OrdersHandlers.Order is Gameplay.Units.Orders.AttackSwarmOrder
                && ReferenceEquals(((Gameplay.Units.Orders.AttackSwarmOrder)group.OrdersHandlers.Order).Swarm, swarm),
                "error=" + (swarmError ?? "none"));
            string virtualError = NetOrders.ExecuteIntent(new NetOrders.Intent
            { Kind = 12, Handle = handle, StructureKey = "virtual-x", Queued = true });
            check("Native order direct: host resolves the virtual group identity for attack",
                virtualError == null && group.OrdersHandlers.Order is Gameplay.Units.Orders.AttackVirtualGroupOrder
                && ReferenceEquals(((Gameplay.Units.Orders.AttackVirtualGroupOrder)group.OrdersHandlers.Order).VirtualGroup, virtualGroup),
                "error=" + (virtualError ?? "none"));
            string groundError = NetOrders.ExecuteIntent(new NetOrders.Intent
            { Kind = 13, Handle = handle, X = 4f, Y = 5f, Z = 6f, Radius = 3.5f, Weapon = "res_ammo", Queued = true });
            var groundOrder = group.OrdersHandlers.Order as Gameplay.Units.Orders.AttackOnGroundOrder;
            check("Native order direct: host reconstructs the ground-attack order",
                groundError == null && groundOrder != null
                && groundOrder.Info.AttackPoint.x == 4f && groundOrder.Info.AttackPoint.y == 5f
                && groundOrder.Info.AttackPoint.z == 6f && groundOrder.Info.Radius == 3.5f
                && groundOrder.Info.AttackableAccessoryResourceWeaponID
                    == Gameplay.GameResources.ResourceID.res_ammo,
                "error=" + (groundError ?? "none"));
        }
        finally
        {
            NetOrders.Active = oldActive; NetOrders.GuestMode = oldGuest;
            NetOrders.CanSend = oldCanSend; NetOrders.CanControl = oldCanControl;
            NetOrders.HandleOf = oldHandle; NetOrders.SendIntent = oldIntent; NetOrders.SendGround = oldSendGround;
            NetVehicleRepairs.Snapshot = oldVehicles;
            orderGroup.SetValue(null, oldOrderGroup); mirror.SetValue(null, oldMirror);
            groundDepth.SetValue(null, oldGroundDepth); areaDepth.SetValue(null, oldArea);
            NetCoop.ForgetSquad(handle); NetHost.ForgetGroup(group); NetCoop.Enter(oldOwner);
            if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = oldScenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache(); intents.Clear(); grounds.Clear();
        }
    }

    private static void CheckConvoyEntry(Group group, Action<string, bool, string> check)
    {
        UnityEngine.Object[] priorScenes;
        bool hadScenes = UnityEngine.Resources.All.TryGetValue(typeof(Zenject.SceneContext), out priorScenes);
        string oldOwner = NetCoop.CurrentOwner;
        try
        {
            var convoy = new Gameplay.Rebuilding.Towers.ConvoyStructure { Id = "convoy-entry-native" };
            var destroyed = new Gameplay.Rebuilding.Towers.ConvoyStructure { Id = "convoy-entry-destroyed" };
            UnityEngine.Object.Destroy(destroyed);
            var convoys = new Gameplay.Rebuilding.Towers.ConvoyStructureController();
            convoys.ConvoyStructures.Add(convoy); convoys.ConvoyStructures.Add(destroyed);
            var scene = new Zenject.SceneContext();
            scene.Container.Values[typeof(Gameplay.Rebuilding.Towers.ConvoyStructureController)] = convoys;
            scene.Container.Values[typeof(Controllers.BuildingsController)] = new Controllers.BuildingsController();
            UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = new UnityEngine.Object[] { scene };
            GameBridge.ClearResolveCache();
            int handle = NetHost.HandleOf(group);
            NetCoop.Enter("p0");
            int before = group.OrdersHandlers.Calls;
            string error = NetOrders.ExecuteIntent(new NetOrders.Intent { Kind = NetOrders.Enter, Handle = handle,
                StructureKey = "convoy-entry-native", X = 17f, Z = 29f, Queued = true });
            var order = group.OrdersHandlers.Order as Gameplay.Units.Orders.MoveToConvoyStructureOrder;
            check("convoy entry resolves the native controller and gives the typed native order",
                error == null && group.OrdersHandlers.Calls == before + 1
                && order != null && ReferenceEquals(order.ConvoyStructure, convoy),
                "A convoy is not a city Building; the host must resolve its supported native target. error=" + error);
            check("convoy entry preserves the clicked position and Shift queue",
                order != null && order.ClickPosition.HasValue && order.ClickPosition.Value.x == 17f
                && order.ClickPosition.Value.z == 29f && !group.OrdersHandlers.ClearOrders
                && !group.OrdersHandlers.OverrideClearByShifting,
                "MoveToConvoyStructureOrder uses ClickPosition rather than MoveToPosition.");

            before = group.OrdersHandlers.Calls;
            error = NetOrders.ExecuteIntent(new NetOrders.Intent { Kind = NetOrders.Enter, Handle = handle,
                StructureKey = "convoy-entry-destroyed" });
            check("convoy entry rejects a destroyed native target",
                error != null && group.OrdersHandlers.Calls == before, "A stale convoy must not receive an order.");
            error = NetOrders.ExecuteIntent(new NetOrders.Intent { Kind = NetOrders.Enter, Handle = handle,
                StructureKey = "convoy-entry-missing" });
            check("convoy entry rejects an absent native target",
                error != null && group.OrdersHandlers.Calls == before, "A missing convoy must not receive an order.");
            NetCoop.Enter("p1");
            error = NetOrders.ExecuteIntent(new NetOrders.Intent { Kind = NetOrders.Enter, Handle = handle,
                StructureKey = "convoy-entry-native" });
            check("convoy entry retains squad ownership enforcement",
                error != null && group.OrdersHandlers.Calls == before, "A different seat must not command this squad.");
        }
        finally
        {
            if (hadScenes) UnityEngine.Resources.All[typeof(Zenject.SceneContext)] = priorScenes;
            else UnityEngine.Resources.All.Remove(typeof(Zenject.SceneContext));
            GameBridge.ClearResolveCache(); NetCoop.Enter(oldOwner);
        }
    }
}

namespace Gameplay.Units.Orders
{
    public sealed class MoveToBuildingOrder
    {
        public readonly object Building;
        public UnityEngine.Vector3? MoveToPosition;
        public MoveToBuildingOrder(object building) { Building = building; }
    }
    public sealed class MoveToConvoyStructureOrder
    {
        public readonly Gameplay.Rebuilding.Towers.ConvoyStructure ConvoyStructure;
        public UnityEngine.Vector3? ClickPosition;
        public MoveToConvoyStructureOrder(Gameplay.Rebuilding.Towers.ConvoyStructure convoyStructure, bool isForExchange = false)
        { ConvoyStructure = convoyStructure; }
    }
    public sealed class DisbandOrder { }
    public sealed class ReplenishOrder { }
    public sealed class BoardVehicleOrder
    {
        public readonly Gameplay.Vehicles.Vehicle Vehicle;
        public BoardVehicleOrder(Gameplay.Vehicles.Vehicle vehicle) { Vehicle = vehicle; }
    }
    public sealed class AttackSwarmOrder
    {
        public readonly Gameplay.Units.Swarms.Swarm Swarm;
        public AttackSwarmOrder(Gameplay.Units.Swarms.Swarm swarm) { Swarm = swarm; }
    }
    public sealed class AttackVirtualGroupOrder
    {
        public readonly Gameplay.Units.Virtual.VirtualGroup VirtualGroup;
        public AttackVirtualGroupOrder(Gameplay.Units.Virtual.VirtualGroup group) { VirtualGroup = group; }
    }
    public sealed class AttackOnGroundInfo
    {
        public readonly UnityEngine.Vector3 AttackPoint;
        public readonly Gameplay.GameResources.ResourceID AttackableAccessoryResourceWeaponID;
        public readonly float Radius;
        public AttackOnGroundInfo(UnityEngine.Vector3 point,
            Gameplay.GameResources.ResourceID weapon, float radius)
        { AttackPoint = point; AttackableAccessoryResourceWeaponID = weapon; Radius = radius; }
    }
    public sealed class AttackOnGroundOrder
    {
        public readonly AttackOnGroundInfo Info;
        public AttackOnGroundOrder(AttackOnGroundInfo info) { Info = info; }
    }
}

namespace Gameplay.Rebuilding.Towers
{
    public sealed class ConvoyStructure : UnityEngine.Component
    {
        public string Id;
        public string GetId() { return Id; }
    }
    public sealed class ConvoyStructureController
    {
        public readonly List<ConvoyStructure> ConvoyStructures = new List<ConvoyStructure>();
        public ConvoyStructure GetById(string id)
        { return ConvoyStructures.Find(convoy => string.Equals(convoy.Id, id, StringComparison.InvariantCultureIgnoreCase)); }
    }
}

namespace Gameplay.Vehicles
{
public sealed class Vehicle
{
public string Id { get; set; }
}
}
