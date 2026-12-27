using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class ColonySessionRegressionTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    private static void Set(string name, object value)
    { typeof(NetPatches).GetField(name, Private).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Private).Invoke(null, args); }

    private sealed class Link : INetLink
    {
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>();
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Connected { get { return true; } }
        public bool HasPendingMessages { get { return Incoming.Count > 0; } }
        public float RttMs { get { return 0; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { if (message != null) Sent.Add(message); }
        public bool TryReceive(out NetMessage message)
        { message = Incoming.Count > 0 ? Incoming.Dequeue() : null; return message != null; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { }
        public NetMessage Last(byte kind) { return Sent.FindLast(m => m.Type == kind); }
    }

    private static NetSession Host(Link link, string seat)
    {
        SignedHandshake.PrepareNativeWorld();
        var session = new NetSession(NetRole.Host, "colony-regression");
        session.SeatFor = delegate { return seat; };
        Call("Wire", session);
        session.AuthenticatedSeatFor = delegate { return seat; };
        SignedHandshake.AutoHostOn(session, link, 42);
        link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
            .I32(NetSession.ProtoVersion).Text("colony-regression").Text(seat)
            .Text("").Text("").Text(seat + "-client").Build()));
        session.Tick(0.01f);
        link.Incoming.Enqueue(new NetMessage(NetMsg.WorldReady, new byte[0]));
        for (int tick = 0; tick < 1000 && session.Active && !session.WorldSynchronized; tick++) session.Tick(.01f);
        return session;
    }

    private static bool Accepted(NetMessage message)
    {
        if (message == null) return false;
        var reader = new NetReader(message.Payload);
        reader.U16();
        return reader.Bool();
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        NetCoop.Reset();
        NetTreasury.Reset();
        NetPeerRegistry.Reset();
        NetBases.Reset();
        NetRoom.Reset();
        NetPeerRegistry.Join("host", "colony-host");
        NetPeerRegistry.Join("one", "colony-one");
        NetPeerRegistry.Join("two", "colony-two");
        Set("_hosting", true);
        Set("_mySeat", "p0");
        Set("_s", new MultiplayerSection());
        var first = new Link();
        var second = new Link();
        var s1 = Host(first, "p1");
        var s2 = Host(second, "p2");
        try
        {
            NetCoop.Enter("p1");
            NetTreasury.Set("res_food_rations", 111f);
            NetCoop.Enter("p2");
            NetTreasury.Set("res_food_rations", 222f);
            NetCoop.Exit();
            first.Sent.Clear();
            second.Sent.Clear();
            Call("HostBroadcast", 0.11f);
            var one = first.Last(NetMsg.SlowState);
            var two = second.Last(NetMsg.SlowState);
            check("殖民地回归：两位客人分别收到自己的库存", s1.WorldSynchronized && s2.WorldSynchronized && one != null && two != null
                && NetCmd.DecSlowState(one.Payload).Food == 111
                && NetCmd.DecSlowState(two.Payload).Food == 222, "p1=111, p2=222");
            second.Sent.Clear();
            Call("SendInitialState", s2);
            for (int tick = 0; tick < 1000 && s2.SendingBaseline && s2.Active; tick++) s2.Tick(0f);
            check("殖民地回归：晚加入初始库存属于该客人",
                s2.Active && s2.WorldSynchronized && !s2.SendingBaseline
                    && NetCmd.DecSlowState(second.Last(NetMsg.SlowState).Payload).Food == 222,
                "初始快照也必须使用p2上下文");
            check("殖民地回归：初始归属表先于需要玩家编号的世界数据",
                second.Sent.Count > 0 && second.Sent[0].Type == NetMsg.Roster,
                "解码小队前先建立玩家编号表");
            first.Sent.Clear(); second.Sent.Clear();
            Call("HostBroadcast", 0.11f);
        first.Sent.Clear(); second.Sent.Clear();
        Set("_deltaClock", 0f);
        Call("HostBroadcast", 0.11f);
        check("殖民地回归：已无消费者的旧移动通道不再占用实时带宽",
            first.Last(NetMsg.Delta) == null && second.Last(NetMsg.Delta) == null,
            "duplicate raw movement deltas compete with units, groups and commands");
            check("殖民地回归：各自库存未变时不会反复发送",
                first.Last(NetMsg.SlowState) == null && second.Last(NetMsg.SlowState) == null,
                "每位客人独立维护变化基线");
            NetCoop.Enter("p2"); NetTreasury.Set("res_food_rations", 223); NetCoop.Exit();
            Call("HostBroadcast", 0.11f);
            check("殖民地回归：一位客人库存变化不串到其他玩家",
                first.Last(NetMsg.SlowState) == null && second.Last(NetMsg.SlowState) != null
                    && NetCmd.DecSlowState(second.Last(NetMsg.SlowState).Payload).Food == 223,
                "p2变化只发给p2");

            NetBases.Register("hq-host", "p0", 10, 20, new object());
            NetBases.Register("hq-one", "p1", 100, 200, new object());
            NetMessage roster = NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs());
            Set("_hosting", false);
            Set("_mySeat", "p1");
            var clientLink = new Link();
            var client = new NetSession(NetRole.Client, "colony-regression");
            Call("Wire", client);
            NetBases.Reset();
            client.OnRoster(roster);
            check("殖民地回归：客机收到两个不同玩家的总部归属",
                NetBases.Of("p0") != null && NetBases.Of("p1") != null
                && NetBases.Of("p0").Key == "hq-host" && NetBases.Of("p1").Key == "hq-one",
                "不能只同步名字却丢掉基地表");
            client.Dispose();

            Set("_hosting", true);
            int moved = 0;
            var env = new NetCmd.Env
            {
                ResolveGroup = delegate { return new object(); },
                OrderMoveGroup = delegate { moved++; }
            };
            NetCoop.Enter("p1");
            NetMessage unknown = NetCmd.Execute(NetCmd.EncSquadMove(9876, 1, 2, 501), env);
            NetCoop.Exit();
            check("殖民地回归：没有归属的小队不能被客人控制",
                !Accepted(unknown) && moved == 0, "未知归属默认拒绝");

            NetSession unseated = new NetSession(NetRole.Host, "colony-regression");
            Call("Wire", unseated);
            float tide = NetPact.Tide;
            unseated.OnCommand(NetCmd.EncTide(2f, 502));
            check("殖民地回归：未绑定玩家的连接不能借用p1执行命令",
                NetPact.Tide == tide, "无有效房间席位不执行");
            unseated.Dispose();

            int forged = 0;
            s1.OnRoster += delegate { forged++; };
            first.Incoming.Enqueue(roster);
            s1.Tick(0.01f);
            check("殖民地回归：房主拒绝客人伪造世界和归属状态",
                forged == 0, "Roster只允许房主发给客人");
            var feedback = new NetSession(NetRole.Client, "colony-regression");
            Call("Wire", feedback);
            Set("_hosting", false); Set("_session", feedback);
            feedback.JoinOn(clientLink, 42);
            SignedHandshake.Welcome(feedback, clientLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                .I32(42).Text("host").I32(0).I32(0).I32(0).Text("p1").I32(1).I32(9).Build()));
            feedback.Tick(0.01f);
            feedback.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0])); Set("_guestReadySent", true);
            clientLink.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); feedback.Tick(0.01f);
            Call("Issue", NetCmd.EncGift("res_food_rations", 10f, false, 899));
            bool beforeAck = NetPatches.NetworkLine(false).Contains("上次指令");
            var refusal = NetCmd.EncResult(899, false, "not enough res_food_rations");
            refusal.ReceivedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            clientLink.Incoming.Enqueue(refusal); feedback.Tick(0.01f);
            check("Order latency: only a matched host receipt provides the last command time",
                !beforeAck && NetPatches.NetworkLine(false).Contains("上次指令"), NetPatches.NetworkLine(false));
            var duplicate = NetCmd.EncResult(899, true, "duplicate");
            duplicate.ReceivedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            clientLink.Incoming.Enqueue(duplicate); feedback.Tick(.01f);
            string timings = NetDiag.Page(false);
            check("Order latency: diagnostic totals count a refused order once and ignore duplicate receipts",
                timings.Contains("指令回执") && timings.Contains("客机等候处理") && timings.Contains("/1 次")
                    && !timings.Contains("/2 次"), NetPatches.NetworkLine(false));
            check("殖民地回归：收到拒绝后提供面向玩家的失败原因",
                NetPatches.NoticeLine().Contains("口粮") && !NetPatches.NoticeLine().Contains("res_"),
                "拒绝原因经过实际回执消费路径转换");
            float now = UnityEngine.Time.unscaledTime;
            try
            {
                Call("Issue", NetCmd.EncGift("res_food_rations", 1f, false, 900));
                bool waiting = NetDiag.Page(false).Contains("等待回执 1 条");
                UnityEngine.Time.unscaledTime += 31;
                Call("ExpirePendingOrders");
                clientLink.Incoming.Enqueue(NetCmd.EncResult(900, true, "late")); feedback.Tick(.01f);
                string afterTimeout = NetDiag.Page(false);
                check("Order latency: expired receipts remain separate from measured acknowledgements",
                    waiting && afterTimeout.Contains("超时未收到 1 条") && afterTimeout.Contains("/1 次"), afterTimeout);
                feedback.JoinOn(new Link(), 42);
                check("Order latency: reconnect starts fresh counters", feedback.LastOrderMs < 0
                    && feedback.ExpiredOrders == 0 && feedback.OrderTimes.Summary("test") == ""
                    && feedback.OrderQueueTimes.Summary("test") == "", "new connection");
            }
            finally { UnityEngine.Time.unscaledTime = now; }
            feedback.Dispose();
            Set("_session", null); Set("_guestReadySent", false); Set("_hosting", true);

            ClaimValidation(check);
            HeadquartersFlow(check);
            StockroomOwnership(check);
            LocalSquadOwnership(check);
            NativePurseStarts(check);
            TimeRequests(check);
            CityOffer(check);
            WorkerOwnership(check);
            StructureRoster(check);
            float pickedX, pickedZ;
            check("殖民地回归：选中总部从建筑自身读取真实坐标",
                NetPick.PositionOf(new ClaimBuilding("position"), out pickedX, out pickedZ)
                    && pickedX == 10f && pickedZ == 20f,
                "不能把可用的Position读成原点");
        }
        finally
        {
            s1.Dispose(); s2.Dispose();
            Set("_hosting", false);
            Set("_mySeat", "p0");
            Set("_session", null);
            Call("DrainMainThreadWork");
            NetRoom.Reset(); NetPeerRegistry.Reset(); NetBases.Reset();
            NetCoop.Exit(); NetCoop.Reset(); NetTreasury.Reset(); NetPact.Reset();
        }
    }

    private static void ClaimValidation(Action<string, bool, string> check)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var old = new Dictionary<FieldInfo, object>();
        Action<string, object> field = delegate(string name, object value)
        {
            FieldInfo f = typeof(NetBasesPatches).GetField(name, flags);
            old[f] = f.GetValue(null);
            f.SetValue(null, value);
        };
        try
        {
            field("_adaptImmediately", typeof(ClaimBuilding).GetMethod("AdaptImmediately"));
            field("_datasType", typeof(ClaimDatas));
            field("_datasInstance", typeof(ClaimDatas).GetProperty("Instance"));
            field("_getDraftById", typeof(ClaimDatas).GetMethod("GetPlaceableObjectDraftById"));
            field("_styleEnum", typeof(ClaimStyle));
            field("_getId", typeof(ClaimBuilding).GetMethod("GetId"));
            field("_getPosition", typeof(ClaimBuilding).GetProperty("Position").GetGetMethod());
            var host = new ClaimBuilding("claimed-host");
            NetBases.Reset();
            NetBases.Register("claimed-host", "p0", 10, 20, host);
            string conflict = NetBasesPatches.Claim(host, "p1", 1);
            check("殖民地回归：认领别人总部在改造前拒绝，不能假报成功",
                conflict != null && host.Adaptations == 0 && NetBases.Of("p1") == null,
                "拒绝必须早于AdaptImmediately");
            var invalid = new ClaimBuilding("invalid-share");
            string malformed = NetBasesPatches.Claim(invalid, "p1", float.NaN);
            check("殖民地回归：非法总部面积不进入原生改造",
                malformed != null && invalid.Adaptations == 0, "NaN不能进入世界状态");
        }
        finally
        {
            foreach (var pair in old) pair.Key.SetValue(null, pair.Value);
            NetBases.Reset();
        }
    }

    private enum ClaimStyle { Vertical, Horizontal }
    private sealed class ClaimDraft { }
    private sealed class ClaimDatas
    {
        public static ClaimDatas Instance { get; } = new ClaimDatas();
        public ClaimDraft GetPlaceableObjectDraftById(string id) { return new ClaimDraft(); }
    }
    private sealed class ClaimBuilding
    {
        private readonly string _id;
        public int Adaptations;
        public ClaimBuilding(string id) { _id = id; }
        public string GetId() { return _id; }
        public UnityEngine.Vector3 Position { get { return new UnityEngine.Vector3(10, 0, 20); } }
        public bool IsHq { get; set; }
        public FactoryWork ProductionWork = new FactoryWork();
        public void AdaptImmediately(ClaimDraft draft, ClaimStyle style, float partial,
            bool reset = true, bool force = true) { Adaptations++; }
    }

    private static void HeadquartersFlow(Action<string, bool, string> check)
    {
        Type setup = typeof(NetPatches).Assembly.GetType("IFZ.ModPack.NetHeadquarters");
        check("殖民地回归：客机有受会话和世界就绪约束的总部选择流程",
            setup != null, "必须有可执行的选择、确认和回执流程");
        if (setup == null) return;
        Func<string, object[], object> invoke = (name, args) =>
            setup.GetMethod(name, BindingFlags.Public | BindingFlags.Static).Invoke(null, args);
        Action<string, object> field = (name, value) => setup.GetField(name,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, value);
        invoke("Reset", new object[0]);
        var picker = new HqPicker();
        int requests = 0;
        object requested = null;
        float requestedShare = 0;
        field("GuestMode", (Func<bool>)(() => true));
        field("MySeat", (Func<string>)(() => "p1"));
        field("SendClaim", (Func<object, float, bool, ushort>)((building, share, horizontal) =>
        { requests++; requested = building; requestedShare = share; return (ushort)(600 + requests); }));
        field("_controller", picker);
        NetBases.Reset();
        invoke("WorldReady", new object[0]);
        invoke("Tick", new object[0]);
        check("殖民地回归：未收到房主基地表时不让客人盲选总部",
            picker.Starts == 0, "先确认会话内已有总部归属");
        invoke("RosterReceived", new object[0]);
        invoke("Tick", new object[0]);
        invoke("Tick", new object[0]);
        check("殖民地回归：进图和基地表齐备后自动打开一次原生选总部",
            picker.Starts == 1 && picker.IsSelecting, "不依赖Esc按钮和隐藏提示");
        var building = new ClaimBuilding("own-picked");
        picker._selectedBuilding = building;
        picker._currPartialValue = 0.4f;
        bool nativeRuns = (bool)invoke("ConfirmPrefix", new object[] { picker });
        invoke("ConfirmPrefix", new object[] { picker });
        check("殖民地回归：原生确认先请求房主且等待期间不重复发送",
            !nativeRuns && requests == 1 && ReferenceEquals(requested, building)
                && requestedShare == 0.4f && picker.Completions == 0 && building.Adaptations == 0,
            "确认前不在客机创建总部");
        invoke("OnResult", new object[] { (ushort)601, false, "occupied" });
        invoke("ConfirmPrefix", new object[] { picker });
        check("殖民地回归：房主拒绝后仍能重新选择并提交",
            requests == 2 && picker.Completions == 0, "拒绝不假报起家成功");
        building.IsHq = true;
        NetBases.Register("own-picked", "p1", 10, 20, building);
        invoke("Tick", new object[0]);
        check("殖民地回归：只有归属表没有确认回执时不提前完成",
            picker.Completions == 0, "状态和命令回执必须对上");
        invoke("OnResult", new object[] { (ushort)602, true, "base claimed" });
        invoke("Tick", new object[0]);
        check("殖民地回归：房主确认且自己的总部已同步后完成原生流程",
            picker.Completions == 1 && !picker.IsSelecting, "结束选总部，恢复原生操作");
        invoke("BeginSelection", new object[0]);
        invoke("Tick", new object[0]);
        check("殖民地回归：更换总部时不会被旧总部记录自动结束选择",
            picker.Completions == 1 && picker.IsSelecting, "新一轮选择仍须新的请求和回执");
        invoke("Reset", new object[0]);
        check("殖民地回归：离开会话后释放原生总部选择状态",
            !picker.IsSelecting, "不能把玩家留在选择光标和锁定状态");
        var reconnect = new HqPicker();
        field("_controller", reconnect);
        invoke("WorldReady", new object[0]);
        invoke("RosterReceived", new object[0]);
        invoke("Tick", new object[0]);
        check("殖民地回归：带自己总部重连时不会要求再选或再送初始物资",
            reconnect.Starts == 0 && requests == 2, "重连沿用已有归属");
        invoke("Reset", new object[0]);
        field("GuestMode", null); field("MySeat", null); field("SendClaim", null);
    }

    private sealed class HqPicker
    {
        public int Starts, Completions;
        public bool IsSelecting { get; private set; }
        public object _selectedBuilding;
        public float _currPartialValue;
        public void HandleOnMapGenerated(object proposed) { }
        public void HandleGameStarted(object proposed) { Starts++; IsSelecting = true; }
        public bool CanBeHorizontallyAdapted(object building) { return true; }
        private void OnSelectionConfirmed() { Completions++; IsSelecting = false; }
    }

    private static void StockroomOwnership(Action<string, bool, string> check)
    {
        MethodInfo prefix = typeof(NetBasesPatches).GetMethod("StockroomPrefix");
        check("殖民地回归：原生仓库登记经过玩家归属路由", prefix != null,
            "客人的总部不能自动进入房主全局仓库");
        if (prefix == null) return;
        Type treasury = typeof(NetTreasury);
        var purses = (System.Collections.IDictionary)treasury.GetField("Purses", Private).GetValue(null);
        object previous = purses["p1"];
        FieldInfo add = treasury.GetField("_tryAddStockroom", Private);
        object oldAdd = add.GetValue(null);
        Func<bool> oldActive = NetBasesPatches.Active;
        Func<bool> oldEconomy = NetEconomy.Active;
        try
        {
            object seat = Activator.CreateInstance(treasury.GetNestedType("Seat", BindingFlags.NonPublic), true);
            var owned = new Stockroom();
            seat.GetType().GetField("Native").SetValue(seat, true);
            seat.GetType().GetField("Controller").SetValue(seat, owned);
            purses["p1"] = seat;
            add.SetValue(null, typeof(Stockroom).GetMethod("Register"));
            NetBasesPatches.Active = () => true;
            var headquarters = new ClaimBuilding("stockroom-hq");
            NetBases.Register("stockroom-hq", "p1", 10, 20, headquarters);
            NetTreasury.Enter("p2");
            bool globalRuns = (bool)prefix.Invoke(null, new object[] { new Stockroom(), headquarters });
            check("殖民地回归：客人的原生仓库只登记到其自身容器",
                !globalRuns && owned.Registrations == 1 && NetTreasury.CurrentOwner == "p2",
                "路由后恢复原玩家上下文");
            bool ownerRuns = (bool)prefix.Invoke(null, new object[] { owned, headquarters });
            check("殖民地回归：归属仓库本身允许原生登记且不递归转发",
                ownerRuns && owned.Registrations == 1, "防止重复登记和递归");
            var warehouse = new ClaimBuilding("ordinary-warehouse");
            NetCoop.BindStructure(warehouse, "p1");
            bool ordinaryRuns = (bool)prefix.Invoke(null, new object[] { new Stockroom(), warehouse });
            check("殖民地回归：客人后续改造的仓库也不会登记给房主",
                !ordinaryRuns && owned.Registrations == 2, "归属不限于总部");
            FieldInfo structureType = typeof(NetBuild).GetField("_structureType", Private);
            FieldInfo roomsType = typeof(NetBuild).GetField("_stockroomsType", Private);
            object oldStructureType = structureType.GetValue(null), oldRoomsType = roomsType.GetValue(null);
            try
            {
                structureType.SetValue(null, typeof(ClaimBuilding));
                roomsType.SetValue(null, typeof(Stockroom));
                NetTreasury.Enter("p1");
                typeof(NetAdopt).GetMethod("Finish", Private).Invoke(null,
                    new object[] { new NetAdopt.Claim { Building = warehouse, Owner = "p1" } });
                check("殖民地回归：客人改造完工后的生产也使用自己的库房",
                    ReferenceEquals(warehouse.ProductionWork.Container, owned),
                    "独立经济必须覆盖完工后的实际生产消费端");
            }
            finally { structureType.SetValue(null, oldStructureType); roomsType.SetValue(null, oldRoomsType); }
            NetBasesPatches.Active = () => false;
            NetEconomy.Active = () => true;
            int before = owned.Registrations;
            bool guestGlobal = (bool)prefix.Invoke(null, new object[] { new Stockroom(), warehouse });
            check("殖民地回归：客机镜像仓库同样隔离房主和客人的库存",
                !guestGlobal && owned.Registrations == before+1,
                "资源登记不能只在房主模式启用，否则客机仍把所有基地并入一座仓库");
        }
        finally
        {
            if (previous == null) purses.Remove("p1"); else purses["p1"] = previous;
            add.SetValue(null, oldAdd); NetBasesPatches.Active = oldActive; NetEconomy.Active = oldEconomy; NetTreasury.Exit();
        }
    }
    private sealed class Stockroom
    {
        public int Registrations;
        public void Register(object structure) { Registrations++; }
    }
    private sealed class FactoryWork { public Stockroom Container = new Stockroom(); }

    private static void LocalSquadOwnership(Action<string, bool, string> check)
    {
        FieldInfo permission = typeof(NetOrders).GetField("CanControl");
        check("殖民地回归：原生选队和操作在本机也检查归属", permission != null,
            "房主也不能直接操作客人的队伍");
        if (permission == null) return;
        object mine = new object(), theirs = new object();
        object oldPermission = permission.GetValue(null);
        FieldInfo selected = typeof(NetOrders).GetField("_selectedSquads", Private);
        object oldSelected = selected.GetValue(null);
        Func<bool> oldGuest = NetOrders.GuestMode;
        var controller = new SelectionController();
        controller.Selected.Add(mine); controller.Selected.Add(theirs);
        try
        {
            permission.SetValue(null, (Func<object, bool>)(g => ReferenceEquals(g, mine)));
            selected.SetValue(null, typeof(SelectionController).GetField("Selected"));
            NetOrders.GuestMode = () => false;
            bool runs = NetOrders.MoveSelectedPrefix(controller, new UnityEngine.Vector3(1, 0, 2));
            check("殖民地回归：房主框选混合队伍时命令只留给自己",
                runs && controller.Selected.Count == 1 && ReferenceEquals(controller.Selected[0], mine),
                "本地原生命令执行前剔除别人的队伍");
            controller.Selected.Clear(); controller.Selected.Add(theirs);
            runs = NetOrders.MoveSelectedPrefix(controller, new UnityEngine.Vector3(1, 0, 2));
            check("殖民地回归：只选到别人队伍时不运行原生命令",
                !runs && controller.Selected.Count == 0, "不产生本地伪移动");
        }
        finally
        {
            permission.SetValue(null, oldPermission); selected.SetValue(null, oldSelected);
            NetOrders.GuestMode = oldGuest;
        }
    }
    private sealed class SelectionController
    { public readonly List<object> Selected = new List<object>(); }

    private static void NativePurseStarts(Action<string, bool, string> check)
    {
        var old = new Dictionary<FieldInfo, object>();
        Action<string, object> set = (name, value) =>
        {
            FieldInfo f = typeof(NetTreasury).GetField(name, Private);
            old[f] = f.GetValue(null); f.SetValue(null, value);
        };
        try
        {
            set("_typesResolved", true);
            set("_stockroomsType", typeof(NativeRooms));
            set("_containerType", typeof(NativeContainer));
            set("_resourceIdType", typeof(Gameplay.GameResources.ResourceID));
            set("_getQuantity", typeof(NativeContainer).GetMethod("GetResourceQuantity"));
            set("_tryRemove", typeof(NativeContainer).GetMethod("TryRemoveResource"));
            set("_add", typeof(NativeContainer).GetMethod("AddResource"));
            set("_forceAdd", typeof(NativeContainer).GetMethod("AddResource"));
            set("_canStore", null);
            Type shape = typeof(NetTreasury).GetNestedType("Seat", BindingFlags.NonPublic);
            object seat = Activator.CreateInstance(shape, true);
            var ledger = (Dictionary<string, float>)shape.GetField("Ledger").GetValue(seat);
            ledger["res_food_rations"] = 123;
            ledger["res_wood"] = 87;
            MethodInfo bind = typeof(NetTreasury).GetMethod("BindSeat", Private);
            bool bound = (bool)bind.Invoke(null, new[] { seat });
            var container = shape.GetField("Container").GetValue(seat) as NativeContainer;
            check("殖民地回归：原生独立库房接管已有余额而不是变成空钱包",
                bound && container != null
                    && container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_food_rations) == 123
                    && container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 87,
                "离线账本或初始物资必须迁入原生容器");
            if (container != null)
            {
                container.Values[Gameplay.GameResources.ResourceID.res_wood] = 81;
                bind.Invoke(null, new[] { seat });
                check("殖民地回归：重复绑定原生库房不重送初始物资",
                    container.GetResourceQuantity(Gameplay.GameResources.ResourceID.res_wood) == 81,
                    "已有容器保留消费后的余额");
            }
        }
        finally { foreach (var pair in old) pair.Key.SetValue(null, pair.Value); }
    }
    private sealed class NativeRooms
    {
        public NativeContainer Container { get; }
        public NativeContainer VirtualResourcesContainer { get; }
    }
    private sealed class NativeContainer
    {
        public readonly Dictionary<Gameplay.GameResources.ResourceID, float> Values =
            new Dictionary<Gameplay.GameResources.ResourceID, float>();
        public NativeContainer() { }
        public float GetResourceQuantity(Gameplay.GameResources.ResourceID id)
        { float value; return Values.TryGetValue(id, out value) ? value : 0; }
        public bool AddResource(Gameplay.GameResources.ResourceID id, float value,
            Gameplay.GameResources.ResourceAddReason reason)
        { Values[id] = GetResourceQuantity(id) + value; return true; }
        public bool TryRemoveResource(Gameplay.GameResources.ResourceID id, float value, bool all)
        { Values[id] = Math.Max(0, GetResourceQuantity(id) - value); return true; }
    }

    private enum SpeedType { Pause, Normal, Medium, Fast }
    private static void TimeRequests(Action<string, bool, string> check)
    {
        MethodInfo speed = typeof(NetClock).GetMethod("SpeedPrefix");
        check("殖民地回归：客人的原生调速入口发送共享时间请求", speed != null,
            "不能只在每帧覆盖速度而保留本地调速");
        if (speed == null) return;
        byte applied = 255;
        int applications = 0;
        var env = new NetCmd.Env { SetTimeSpeed = value => { applied = value; applications++; return null; } };
        NetMessage accepted = NetCmd.Execute(NetCmd.EncTimeSpeed(3, 700), env);
        NetMessage invalid = NetCmd.Execute(NetCmd.EncTimeSpeed(255, 701), env);
        check("殖民地回归：房主执行合法调速并拒绝非法速度",
            Accepted(accepted) && !Accepted(invalid) && applied == 3 && applications == 1,
            "非法请求不能到达原生时间控制器");
        int sent = 0;
        byte choice = 255;
        FieldInfo guest = typeof(NetClock).GetField("GuestMode");
        FieldInfo send = typeof(NetClock).GetField("SendRequest");
        object oldGuest = guest.GetValue(null), oldSend = send.GetValue(null);
        try
        {
            guest.SetValue(null, (Func<bool>)(() => true));
            send.SetValue(null, (Action<byte>)(value => { sent++; choice = value; }));
            bool runs = (bool)speed.Invoke(null, new object[] { SpeedType.Fast });
            check("殖民地回归：客人点击倍速只发请求而不改本地时间",
                !runs && sent == 1 && choice == 3, "Fast由房主统一执行");
            NetClock.Follow(7, 12, 7f);
            bool toggle = (bool)typeof(NetClock).GetMethod("TogglePrefix").Invoke(null, null);
            check("殖民地回归：客人暂停依据房主当前时间状态",
                !toggle && sent == 2 && choice == 0, "整局暂停请求");
            guest.SetValue(null, (Func<bool>)(() => false));
            runs = (bool)speed.Invoke(null, new object[] { SpeedType.Normal });
            check("殖民地回归：单机和房主保留原生时间操作", runs && sent == 2,
                "不干扰未联机游戏");
        }
        finally
        {
            guest.SetValue(null, oldGuest); send.SetValue(null, oldSend); NetClock.Unbind();
        }
    }

    private sealed class Coordinate
    {
        public int Tx { get { return 1234; } }
        public int Ty { get { return 5678; } }
        public int Zoom { get { return 15; } }
    }
    private static void CityOffer(Action<string, bool, string> check)
    {
        object oldCoordinate = MapEssentials.Map.Coordinate;
        bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        Action oldLoad = Commands.MenuConsoleCommandsHandler.OnLoad;
        var oldRoom = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_hosting", "_guestRecovery", "_guestReadySent", "_guestCityLoad", "_guestScenePending" })
        {
            FieldInfo field = typeof(NetPatches).GetField(name, Private);
            oldRoom[field] = field.GetValue(null);
        }
        var link = new Link();
        var client = new NetSession(NetRole.Client, "colony-regression");
        try
        {
            Set("_hosting", false); Set("_guestRecovery", false); Set("_guestReadySent", false);
            Set("_guestCityLoad", null); Set("_guestScenePending", false);
            MapEssentials.Map.Coordinate = new Coordinate();
            object[] coordinates = { 0, 0, 0 };
            bool read = (bool)Call("ReadCityCoordinate", coordinates);
            check("殖民地回归：房主城市信息从真实MapEssentials静态入口读取",
                read && (int)coordinates[0] == 1234 && (int)coordinates[1] == 5678
                    && (int)coordinates[2] == 15, "不能只修指纹而仍用错误的Gameplay.Map找城市");
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            Commands.MenuConsoleCommandsHandler.Padding = -1;
            var stalePerson = new PopulationRegressionTests.Resident { Id = "previous-room-person" };
            NetPopulation.Bind(stalePerson, "p2");
            bool previousWorldIntact = false;
            Commands.MenuConsoleCommandsHandler.OnLoad = delegate
            {
                previousWorldIntact = NetPopulation.AttributedOwner(stalePerson) == "p2";
                NetPatches.OnWorldInitializing();
            };
            client.OnCityInfo += () => Call("OnHostCityOffered", client);
            Set("_session", client);
            client.JoinOn(link, 0);
            SignedHandshake.Welcome(client, link.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                .I32(42).Text("host").I32(1234).I32(5678).I32(15).Text("p1").I32(1).I32(9).Build()));
            client.Tick(0.01f);
            check("殖民地回归：主菜单残留同城坐标时仍自动加载房主城市",
                client.Active && Commands.MenuConsoleCommandsHandler.Padding == 1,
                "有坐标不等于已加载可玩的地图");
            check("殖民地回归：进入另一房间前释放旧人物和席位归属",
                previousWorldIntact && NetPopulation.AttributedOwner(stalePerson) == null,
                "另一房间的相同人物ID不能继承旧房间的p2归属");
        }
        finally
        {
            client.Dispose(); Set("_session", null);
            Commands.MenuConsoleCommandsHandler.OnLoad = oldLoad;
            foreach (var entry in oldRoom) entry.Key.SetValue(null, entry.Value);
            MapEssentials.Map.Coordinate = oldCoordinate;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
        }
    }

    private sealed class Worker
    {
        public int PositionReads;
        public UnityEngine.Vector3 At;
        public UnityEngine.Vector3 Position { get { PositionReads++; return At; } }
    }
    private sealed class WorkersGroup
    { public object[] Characters { get; set; } }
    private static void WorkerOwnership(Action<string, bool, string> check)
    {
        FieldInfo bound = typeof(NetLabor).GetField("_bound", Private);
        FieldInfo characters = typeof(NetLabor).GetField("_characters", Private);
        FieldInfo position = typeof(NetLabor).GetField("_position", Private);
        FieldInfo why = typeof(NetLabor).GetField("_why", Private);
        object oldWhy = why.GetValue(null);
        object oldBound = bound.GetValue(null), oldCharacters = characters.GetValue(null), oldPosition = position.GetValue(null);
        try
        {
            NetLabor.Reset();
            bound.SetValue(null, true);
            characters.SetValue(null, typeof(WorkersGroup).GetProperty("Characters"));
            position.SetValue(null, typeof(Worker).GetProperty("Position"));
            var one = new Worker(); var two = new Worker();
            var g1 = new WorkersGroup { Characters = new object[] { one } };
            var g2 = new WorkersGroup { Characters = new object[] { two } };
            NetCoop.BindSquad(NetHost.HandleOf(g1), "p1");
            NetCoop.BindSquad(NetHost.HandleOf(g2), "p2");
            NetLabor.Enlist(g1); NetLabor.Enlist(g2); NetLabor.BeginFrame();
            check("Labor workload: an idle frame does not read worker positions",
                one.PositionReads + two.PositionReads == 0, "reads=" + (one.PositionReads + two.PositionReads));
            NetCoop.Enter("p1");
            var first = NetLabor.Near(0, 0, 34);
            check("Labor workload: the first active site snapshots each worker once",
                one.PositionReads + two.PositionReads == 2, "reads=" + (one.PositionReads + two.PositionReads));
            NetCoop.Enter("p2");
            var second = NetLabor.Near(0, 0, 34);
            check("Labor workload: other seats reuse the same frame snapshot",
                one.PositionReads + two.PositionReads == 2, "reads=" + (one.PositionReads + two.PositionReads));
            check("殖民地回归：同地点施工也只使用本玩家的人员",
                first.Length == 1 && ReferenceEquals(first[0], one)
                    && second.Length == 1 && ReferenceEquals(second[0], two),
                "位置相同不能跨玩家借用施工队");
            two.At = new UnityEngine.Vector3(1000f, 0f, 0f);
            NetLabor.BeginFrame();
            check("Labor workload: invalidating a frame does not immediately rebuild it",
                one.PositionReads + two.PositionReads == 2, "reads=" + (one.PositionReads + two.PositionReads));
            var moved = NetLabor.Near(0, 0, 34);
            check("Labor workload: the next active frame observes moved workers",
                moved.Length == 0 && one.PositionReads + two.PositionReads == 4,
                "near=" + moved.Length + " reads=" + (one.PositionReads + two.PositionReads));
            for (int i = 0; i < 120; i++) NetLabor.BeginFrame();
            check("Labor workload: repeated unused frames never scan the corps",
                one.PositionReads + two.PositionReads == 4, "120 idle frames; reads=" + (one.PositionReads + two.PositionReads));
            int readsBeforeUnbind = one.PositionReads + two.PositionReads;
            NetLabor.Unbind(); NetLabor.BeginFrame();
            check("Labor workload: unbound queries remain empty without position reads",
                NetLabor.Near(0, 0, 34).Length == 0 && one.PositionReads + two.PositionReads == readsBeforeUnbind,
                "unbind clears the pending snapshot");

            NetLabor.Reset(); bound.SetValue(null, true);
            var roster = new List<Worker>();
            var byOwner = new Dictionary<string, List<Worker>>();
            for (int seat = 0; seat < 8; seat++)
            {
                string owner = "p" + seat;
                var workers = new List<Worker>();
                for (int i = 0; i < 125; i++) { var worker = new Worker(); workers.Add(worker); roster.Add(worker); }
                var group = new WorkersGroup { Characters = workers.ToArray() };
                byOwner.Add(owner, workers);
                NetCoop.BindSquad(NetHost.HandleOf(group), owner); NetLabor.Enlist(group);
            }
            for (int i = 0; i < 120; i++) NetLabor.BeginFrame();
            int idleReads = 0; foreach (Worker worker in roster) idleReads += worker.PositionReads;
            bool isolated = true;
            for (int site = 0; site < 8; site++)
                foreach (var pair in byOwner)
                {
                    NetCoop.Enter(pair.Key); object[] builders = NetLabor.Near(0, 0, 34);
                    isolated &= builders.Length > 0;
                    foreach (object builder in builders) isolated &= pair.Value.Contains((Worker)builder);
                }
            int activeReads = 0; foreach (Worker worker in roster) activeReads += worker.PositionReads;
            check("Labor workload: 1000 workers cost zero idle reads and one snapshot for 64 site queries",
                idleReads == 0 && activeReads == 1000 && isolated,
                "8 seats; 120 idle frames=" + idleReads + " reads; 64 active queries=" + activeReads + " reads");
        }
        finally
        {
            NetLabor.Reset(); bound.SetValue(null, oldBound); characters.SetValue(null, oldCharacters);
            position.SetValue(null, oldPosition); NetCoop.Exit();
            why.SetValue(null, oldWhy);
        }
    }

    private static void StructureRoster(Action<string, bool, string> check)
    {
        var warehouse = new ClaimBuilding("roster-warehouse");
        NetCoop.BindStructure(warehouse, "p2");
        bool takeover = NetCoop.BindStructure(warehouse, "p1");
        check("殖民地回归：普通建筑归属不能被另一个玩家直接覆盖",
            !takeover && NetCoop.OwnerOfStructure(warehouse) == "p2", "换主必须经过明确的占领流程");
        NetMessage roster = NetCmd.EncRoster(NetPeerRegistry.Snapshot(), NetPact.ExportPairs());
        NetCoop.Reset();
        var client = new NetSession(NetRole.Client, "colony-regression");
        Set("_hosting", false);
        Call("Wire", client);
        client.OnRoster(roster);
        check("殖民地回归：普通建筑归属也能到达客机的原生操作入口",
            NetCoop.OwnerOfStructure(warehouse) == "p2", "训练等操作不能只认得总部归属");
        client.Dispose();
        Set("_hosting", true);
    }
}
