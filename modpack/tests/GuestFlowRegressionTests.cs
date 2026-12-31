using System;
using System.Collections.Generic;
using System.Reflection;
using IFZ.ModPack;

internal static class GuestFlowRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static object Get(string name) { return typeof(NetPatches).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }
    private static Dictionary<string, float> Resources(NetCmd.SlowState state)
    { return typeof(NetCmd.SlowState).GetField("Resources")?.GetValue(state) as Dictionary<string, float>; }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetMirror), typeof(NetFreeze), typeof(NetClock),
            typeof(NetOrders), typeof(NetRecruit), typeof(NetInputGuard) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        bool started = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        float speed = Controllers.Time.TimeController.SpeedMultiplier;
        try
        {
            NetCoop.ResetSaveState(); NetTreasury.Unbind(); NetTreasury.Reset();
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            Set("_hosting", false); Set("_session", null); Set("_s", new MultiplayerSection());
            Set("_reconnectAllowed", false); Set("_pendingSession", null);
            ResourcesAndHome(check);
            RoomStatus(check);
            CommandLifecycle(check);
            RequestAccounting(check);
            NativeReadiness(check);
            BaselineDeadline(check);
            PanelRefresh(check);
            ProtocolBoundaries(check);
        }
        finally
        {
            Call("Leave", "guest flow cleanup", true, false); NetPatches.RemoveAll();
            NetCoop.ResetSaveState(); NetTreasury.Unbind(); NetTreasury.Reset();
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = started;
            Controllers.Time.TimeController.SpeedMultiplier = speed;
        }
    }

    private static void ResourcesAndHome(Action<string, bool, string> check)
    {
        NetBases.Register("guest-home", "p2", 90f, 130f, new object());
        NetCoop.Enter("p2");
        NetTreasury.Set("res_grain", 77.25f); NetTreasury.Set("res_metal", 31.5f);
        NetTreasury.Set("eq_pistol", 4f);
        var snapshot = (NetCmd.SlowState)Call("BuildSlowState");
        var packet = NetCmd.EncSlowState(snapshot); var decoded = NetCmd.DecSlowState(packet.Payload);
        var stock = Resources(decoded);
        check("Guest flow: every material and equipment quantity travels in the guest purse snapshot",
            stock != null && stock.TryGetValue("res_grain", out float grain) && grain == 77.25f
                && stock.TryGetValue("res_metal", out float metal) && metal == 31.5f
                && stock.TryGetValue("eq_pistol", out float pistol) && pistol == 4f,
            "snapshot resource count=" + (stock == null ? 0 : stock.Count));
        check("Guest flow: the guest snapshot locates its own headquarters instead of the host headquarters",
            decoded.HqX == 90f && decoded.HqZ == 130f, "hq=" + decoded.HqX + "," + decoded.HqZ);
        NetTreasury.Set("res_grain", 0f);
        var zero = (NetCmd.SlowState)Call("BuildSlowState");
        check("Guest flow: non-core resource changes trigger synchronization even when the original five stay equal",
            NetCmd.SlowStateChanged(snapshot, zero), "grain changed from 77.25 to zero");

        var visible = new Dictionary<string, float> { { "res_grain", 999f }, { "res_metal", 0f }, { "eq_pistol", 99f } };
        NetMirror.Read = id => visible.TryGetValue(id, out float value) ? value : 0f;
        NetMirror.Add = (id, amount) => { visible[id] = NetMirror.Read(id) + amount; return true; };
        NetMirror.Take = (id, amount) => { visible[id] = NetMirror.Read(id) - amount; return true; };
        Set("_hosting", false); Set("_mySeat", "p2");
        var partial = new NetCmd.SlowState { Ammo = 9,
            Resources = new Dictionary<string, float> { { "res_ammo", 9.75f } } };
        Call("ApplySlowState", NetCmd.EncSlowState(partial));
        check("Guest trade: a partial first heartbeat cannot invent local starting stock for an unsynced resource",
            NetMenus.TradeStock("res_ammo") == 9.75f && NetMenus.TradeStock("res_food_rations") == null,
            "ammo=" + NetMenus.TradeStock("res_ammo") + " food=" + NetMenus.TradeStock("res_food_rations"));
        Call("ApplySlowState", packet);
        check("Guest trade: the preview follows the host snapshot even when local stock has already changed",
            NetMenus.TradeStock("res_grain") == 77.25f, "grain=" + NetMenus.TradeStock("res_grain"));
        check("Guest flow: native resource displays receive materials and equipment from the host",
            visible["res_grain"] == 77.25f && visible["res_metal"] == 31.5f && visible["eq_pistol"] == 4f,
            "grain=" + visible["res_grain"] + " metal=" + visible["res_metal"] + " pistol=" + visible["eq_pistol"]);
        Call("ApplySlowState", NetCmd.EncSlowState(zero));
        check("Guest trade: an authoritative zero is available, not pending",
            NetMenus.TradeStock("res_grain") == 0f, "grain=" + NetMenus.TradeStock("res_grain"));
        check("Guest flow: zero authoritative stock clears stale native quantities",
            visible["res_grain"] == 0f, "grain=" + visible["res_grain"]);
        NetTreasury.Set("res_grain", 0.25f);
        Call("ApplySlowState", NetCmd.EncSlowState((NetCmd.SlowState)Call("BuildSlowState")));
        check("Guest flow: fractional authoritative quantities are not rounded away",
            visible["res_grain"] == 0.25f, "grain=" + visible["res_grain"]);
        NetCoop.Exit();
        Set("_mySeat", "p99");
        check("Guest trade: another seat cannot read a prior seat's preview before its first heartbeat",
            NetMenus.TradeStock("res_grain") == null, "grain=" + NetMenus.TradeStock("res_grain"));
        Call("ApplySlowState", NetCmd.EncSlowState(new NetCmd.SlowState { Food = 12 }));
        check("Guest trade: a legacy heartbeat only establishes its five explicit balances",
            NetMenus.TradeStock("res_food_rations") == 12f && NetMenus.TradeStock("res_grain") == null,
            "food=" + NetMenus.TradeStock("res_food_rations") + " grain=" + NetMenus.TradeStock("res_grain"));
        Call("ApplySlowState", packet);
        check("Guest flow: a purse update cannot invent a headquarters before the guest chooses one",
            !(bool)Get("_hasHq"), "headquarters must come from the guest base record");
        NetCoop.Enter("p3"); NetTreasury.Set("res_metal", 7f);
        var other = (NetCmd.SlowState)Call("BuildSlowState");
        check("Guest flow: another colony receives only its own stock",
            Resources(other)["res_metal"] == 7f && Resources(other)["res_ammo"] == 120f, "independent current-seat purse");
        NetCoop.Exit();

        using (var purse = new FunctionalRoomAuditRegressionTests.CapacityPurse())
        {
            NetCoop.Enter("p1"); Set("_mySeat", "p1");
            purse.Container.Stock[Gameplay.GameResources.ResourceID.res_food_rations] = 21f;
            Call("ApplySlowState", NetCmd.EncSlowState((NetCmd.SlowState)Call("BuildSlowState")));
            purse.Container.Stock[Gameplay.GameResources.ResourceID.res_food_rations] = float.NaN;
            purse.Container.Stock[Gameplay.GameResources.ResourceID.res_ammo] = 42f;
            purse.Container.Stock[Gameplay.GameResources.ResourceID.res_cans] = 3.5f;
            Call("ApplySlowState", NetCmd.EncSlowState((NetCmd.SlowState)Call("BuildSlowState")));
            check("Guest flow: a bad core balance preserves the guest's last reading without blocking other stock",
                NetPatches.FoodShown == 21 && visible["res_food_rations"] == 21f && NetPatches.AmmoShown == 42
                && visible["res_ammo"] == 42f && visible["res_cans"] == 3.5f,
                "food=" + NetPatches.FoodShown + " mirrored=" + visible["res_food_rations"]);
            purse.Container.FailReads = true;
            Call("ApplySlowState", NetCmd.EncSlowState((NetCmd.SlowState)Call("BuildSlowState")));
            check("Guest flow: a warehouse read failure cannot empty the guest's native resource panel",
                NetPatches.AmmoShown == 42 && visible["res_ammo"] == 42f, "ammo=" + NetPatches.AmmoShown);
            purse.Container.FailReads = false;
            purse.Container.Stock[Gameplay.GameResources.ResourceID.res_food_rations] = 0f;
            Call("ApplySlowState", NetCmd.EncSlowState((NetCmd.SlowState)Call("BuildSlowState")));
            check("Guest flow: a real zero after a failed read clears the previous amount",
                NetPatches.FoodShown == 0 && visible["res_food_rations"] == 0f, "food=" + NetPatches.FoodShown);
            NetCoop.Exit();
        }

        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, -1f })
        {
            byte[] basic = NetCmd.EncSlowState(new NetCmd.SlowState()).Payload;
            byte[] tail = new NetWriter().Var(1).Text("res_grain").F32(invalid).Build();
            byte[] payload = new byte[basic.Length + tail.Length];
            Array.Copy(basic, payload, basic.Length); Array.Copy(tail, 0, payload, basic.Length, tail.Length);
            bool refused = false;
            try { NetCmd.DecSlowState(payload); } catch (Exception) { refused = true; }
            check("Guest flow: invalid full-purse quantity is rejected at the wire boundary", refused, "quantity=" + invalid);
        }
    }

    private static void RoomStatus(Action<string, bool, string> check)
    {
        NetCoop.Enter("p2"); Set("_mySeat", "p2");
        NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "host-key");
        NetTrade.Import(new List<NetTrade.Convoy> { new NetTrade.Convoy { Id = 1, Owner = "p2", Target = "p0" } });
        NetWar.Award("p0", 30);
        ((Dictionary<string, float>)typeof(NetWar).GetField("Pressure", Hidden).GetValue(null))["guest-home"] = 45f;
        ((Dictionary<string, string>)typeof(NetWar).GetField("Attackers", Hidden).GetValue(null))["guest-home"] = "p0";
        var full = (NetCmd.SlowState)Call("BuildSlowState");
        var packet = NetCmd.EncSlowState(full);
        NetTrade.Reset(); NetWar.Reset(); Call("ApplySlowState", packet);
        var tradeLine = typeof(NetMenus).GetField("TradeStatus")?.GetValue(null) as Func<string>;
        check("Guest flow: the trade page displays the host convoy totals rather than empty local counters",
            tradeLine != null && tradeLine().Contains("在途 1"), "trade=" + tradeLine?.Invoke());
        check("Guest flow: the relations page displays authoritative war scores",
            NetMenus.ScoreLine().Contains("host 30"), "score=" + NetMenus.ScoreLine());
        check("Guest flow: the guest sees the host siege progress on its own base",
            NetMenus.NetWarSiegeLine().Contains("45/300"), "siege=" + NetMenus.NetWarSiegeLine());
        var cleared = (NetCmd.SlowState)Call("BuildSlowState");
        check("Guest flow: changed room statistics trigger a heartbeat even when stock and clock are unchanged",
            NetCmd.SlowStateChanged(full, cleared), "convoy, score and siege changed");
        Call("ApplySlowState", NetCmd.EncSlowState(cleared));
        check("Guest flow: resolved sieges and empty convoy totals clear stale guest UI",
            tradeLine != null && tradeLine().Contains("在途 0") && NetMenus.NetWarSiegeLine() == "", "cleared remote status");
        NetCoop.Exit();
    }

    private static NetSession Client(ConnectionJourneyRegressionTests.Link link)
    {
        var client = new NetSession(NetRole.Client, "guest-flow") { Diagnostic = true };
        Call("Wire", client); Set("_session", client); Set("_hosting", false);
        client.JoinOn(link, 42);
        return client;
    }
    private static void Activate(NetSession client, ConnectionJourneyRegressionTests.Link link)
    {
        SignedHandshake.Welcome(client, link.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter().I32(42).Text("host")
            .I32(0).I32(0).I32(16).Text("p1").I32(1).I32(9).Text("world").Text("room").Build()));
        client.Tick(0.01f);
    }
    private static void Synchronize(NetSession client, ConnectionJourneyRegressionTests.Link link)
    {
        client.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0])); Set("_guestReadySent", true);
        link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); client.Tick(0.01f);
    }

    private static void CommandLifecycle(Action<string, bool, string> check)
    {
        NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "host-key");
        NetPeerRegistry.Join("guest", "guest-key"); Set("_mySeat", "p1");
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var client = Client(link))
        {
            Call("Issue", NetCmd.EncTide(1f, 100));
            check("Guest flow: connecting client cannot send gameplay commands before Hello",
                !link.Sent.Exists(m => m.Type == NetMsg.Command), "sent=" + link.Sent.Count);
            link.Sent.Clear(); Activate(client, link);
            check("Guest flow: the signed handshake activates the client before command checks",
                client.Active, "phase=" + client.Phase + " reason=" + client.Reason);
            if (!client.Active) return;
            Call("Issue", NetCmd.EncTide(1f, 101));
            check("Guest flow: handshake alone cannot enable commands before the world baseline",
                !link.Sent.Exists(m => m.Type == NetMsg.Command), "world synchronized=" + client.WorldSynchronized);
            Synchronize(client, link); link.Sent.Clear();
            check("Guest flow: the baseline is applied before submitting commands",
                client.WorldSynchronized, "phase=" + client.Phase + " reason=" + client.Reason);
            if (!client.WorldSynchronized) return;
            Call("Issue", NetCmd.EncTide(1f, 102));
            check("Guest flow: synchronized client sends a gameplay command exactly once",
                link.Sent.FindAll(m => m.Type == NetMsg.Command).Count == 1, "sent=" + link.Sent.Count);
            ConfigureClock(); NetClock.Follow(2, 4, 3f); NetFreeze.Bind(); NetFreeze.Freeze();
            Call("TickInner");
            check("Guest flow: a clock that binds after baseline releases the fallback pause exactly once",
                !NetFreeze.Frozen && Controllers.Time.TimeController.SpeedMultiplier == 3f,
                "frozen=" + NetFreeze.Frozen + " speed=" + Controllers.Time.TimeController.SpeedMultiplier);

            Set("_tradeCursor", "p0"); link.Sent.Clear();
            NetMenus.SubmitTrade(new NetMenus.TradeTerms { Recipient="p0", Give="res_food_rations", GiveAmount=20,
                Want="", WantAmount=0, Escort=0 });
            NetMessage convoy = link.Sent.FindLast(m => m.Type == NetMsg.Command);
            check("Guest flow: convoy UI waits for authority instead of claiming dispatch immediately",
                convoy != null && NetPatches.NoticeLine().Contains("等待房主"), "notice=" + NetPatches.NoticeLine());
            if (convoy != null)
            {
                ushort id = new NetReader(convoy.Payload).U16();
                link.Incoming.Enqueue(NetCmd.EncResult(id, true, "贸易提案已送达，等待对方接受")); client.Tick(0.01f);
                check("Guest flow: trade proposal success waits for host acknowledgement and recipient acceptance",
                    NetPatches.NoticeLine().Contains("房主已确认") && NetPatches.NoticeLine().Contains("贸易提案已发送")
                        && NetPatches.NoticeLine().Contains("接受") && !NetPatches.NoticeLine().Contains("出发"),
                    "notice=" + NetPatches.NoticeLine());
            }
            link.Sent.Clear(); NetMenus.RecallConvoy();
            NetMessage recall = link.Sent.FindLast(m => m.Type == NetMsg.Command);
            check("Guest flow: convoy recall is submitted to the host without changing the guest world",
                recall != null && NetCmd.KindOf(recall.Payload) == 23 && NetPatches.NoticeLine().Contains("等待房主"),
                "notice=" + NetPatches.NoticeLine());
            if (recall != null)
            {
                ushort recallId = new NetReader(recall.Payload).U16();
                link.Incoming.Enqueue(NetCmd.EncResult(recallId, true, "convoy recalled")); client.Tick(0.01f);
                check("Guest flow: recall success is visible only after the host acknowledgement",
                    NetPatches.NoticeLine().Contains("房主已确认") && NetPatches.NoticeLine().Contains("召回"),
                    "notice=" + NetPatches.NoticeLine());
            }
            link.Sent.Clear(); NetMenus.SetTruceWith("p0", false);
            NetMessage diplomacy = link.Sent.FindLast(m => m.Type == NetMsg.Command);
            check("Guest flow: diplomacy waits for the host before reporting changed relations",
                diplomacy != null && NetCmd.KindOf(diplomacy.Payload) == NetCmd.TruceSeat
                    && NetPatches.NoticeLine().Contains("等待房主"), "notice=" + NetPatches.NoticeLine());
            if (diplomacy == null) return;
            ushort diplomacyId = new NetReader(diplomacy.Payload).U16();
            link.Incoming.Enqueue(NetCmd.EncResult(diplomacyId, false, "对方已离线")); client.Tick(0.01f);
            check("Guest flow: host refusal remains visible instead of a claimed diplomatic success",
                NetPatches.NoticeLine().Contains("对方已离线"), "notice=" + NetPatches.NoticeLine());
            link.Incoming.Enqueue(NetCmd.EncResult(diplomacyId, true, "hostile")); client.Tick(0.01f);
            check("Guest flow: duplicate acknowledgements cannot overwrite the original outcome",
                NetPatches.NoticeLine().Contains("对方已离线"), "notice=" + NetPatches.NoticeLine());
            Call("Issue", NetCmd.EncAlliance(NetCmd.OfferAlliance, "p0", 110));
            link.Incoming.Enqueue(NetCmd.EncResult(110, true, "opaque server detail")); client.Tick(0.01f);
            check("Guest flow: alliance feedback uses the submitted action rather than guessing the server text",
                NetPatches.NoticeLine().Contains("同盟邀请") && NetPatches.NoticeLine().Contains("房主已确认"),
                "notice=" + NetPatches.NoticeLine());
            string confirmed = NetPatches.NoticeLine();
            link.Incoming.Enqueue(NetCmd.EncResult(65000, false, "unrelated old result")); client.Tick(0.01f);
            check("Guest flow: an unrelated acknowledgement cannot replace current player feedback",
                NetPatches.NoticeLine() == confirmed, "notice=" + NetPatches.NoticeLine());
            float now = UnityEngine.Time.unscaledTime;
            try
            {
                link.Sent.Clear(); Call("Issue", NetCmd.EncTrade("p0", "res_wood", 10, "", 0, 115));
                UnityEngine.Time.unscaledTime = now + 31f; Call("ExpirePendingOrders");
                check("Guest flow: missing command acknowledgements report an unknown result and never resend paid actions",
                    NetPatches.NoticeLine().Contains("核对") && link.Sent.FindAll(m => m.Type == NetMsg.Command).Count == 1,
                    "notice=" + NetPatches.NoticeLine());
                Set("_cmdId", (ushort)0);
                Call("Issue", NetCmd.EncTide(1f, 1)); Set("_cmdId", ushort.MaxValue);
                check("Guest flow: wrapped request identifiers skip still-pending operations",
                    (ushort)Call("NextId") == 2, "zero and outstanding request 1 are reserved");
            }
            finally { UnityEngine.Time.unscaledTime = now; }

            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = true;
            Controllers.Time.TimeController.SpeedMultiplier = 2f;
            client.Tick(13f);
            check("Guest flow: a dropped session cannot regain world authority while its cleanup callback is queued",
                client.Phase == NetPhase.Dropped && !NetPatches.WorldAuthority,
                "phase=" + client.Phase + " authority=" + NetPatches.WorldAuthority);
            Call("DrainMainThreadWork");
            Set("_reconnectAt", float.PositiveInfinity);
            check("Guest flow: disconnected guest keeps client authority restrictions during reconnect",
                !NetPatches.WorldAuthority, "world authority=" + NetPatches.WorldAuthority);
            NativeRecoveryReadiness(check, link, "while reconnecting");
            Call("TickInner");
            check("Guest flow: disconnected guest world pauses rather than simulating alone",
                Controllers.Time.TimeController.SpeedMultiplier == 0f,
                "local speed=" + Controllers.Time.TimeController.SpeedMultiplier);
        }
        var resumedLink = new ConnectionJourneyRegressionTests.Link();
        using (var resumed = Client(resumedLink))
        {
            Activate(resumed, resumedLink);
            ConfigureClock(); NetClock.Follow(2, 4, 3f); Synchronize(resumed, resumedLink);
            check("Guest flow: successful reconnect unpauses onto the host clock and enables guest commands",
                NetPatches.GuestCommandsReady && !NetFreeze.Frozen
                && Controllers.Time.TimeController.SpeedMultiplier == 3f, "speed=" + Controllers.Time.TimeController.SpeedMultiplier);
            Call("HandlePeerLeft", resumed, "connection lost: exhausted recovery");
        }
        Set("_reconnectTries", 3); Call("ServiceReconnect"); Call("TickInner");
        check("Guest flow: exhausted reconnect keeps the detached guest paused with its authority restricted",
            !NetPatches.WorldAuthority && NetPatches.ConnectionPending
            && Controllers.Time.TimeController.SpeedMultiplier == 0f, "exhausted recovery is still a guest copy");
        NativeRecoveryReadiness(check, resumedLink, "after reconnect exhaustion");
        Set("_notice", "");
        check("Guest flow: exhausted recovery status never claims it is still connecting",
            NetMenus.StatusLine().Contains("暂停") && !NetMenus.StatusLine().Contains("正在连接"),
            "status=" + NetMenus.StatusLine());
        NetPatches.OnWorldInitializing();
        check("Guest flow: starting another world after exhausted reconnect clears recovery and restores solo authority",
            NetPatches.WorldAuthority && !NetPatches.ConnectionPending && !NetFreeze.Frozen,
            "world authority=" + NetPatches.WorldAuthority);
        bool soloState = false, soloReturned = true;
        bool soloMove = NetOrders.MoveInputPrefix(null, new UnityEngine.Vector3(), ref soloState);
        NetOrders.MoveInputFinalizer(null, soloState);
        check("Guest flow: leaving the guest world restores single-player native operations",
            !NetOrders.GuestMode() && soloMove && !soloState && NetOrders.IntentPrefix(null, null, null)
                && NetOrders.ReturnAllPrefix(null, ref soloReturned) && soloReturned
                && NetStructureOrders.MutationPrefix() && NetStructureOrders.SimulationPrefix()
                && NetStructureOrders.ProductionPrefix(null, null, false) && NetStructureOrders.RepairPrefix(null)
                && NetStructureOrders.RepairAllPrefix(null) && NetStructureOrders.CancelRepairPrefix(null),
            "single-player native mutation remains enabled");
        Call("Leave", "left by player", true, false);
        Set("_guestRecovery", false); Set("_guestReadySent", false); Set("_reconnectAllowed", false);
        var failedLink = new ConnectionJourneyRegressionTests.Link();
        Controllers.Time.TimeController.SpeedMultiplier = 2f;
        using (var failed = Client(failedLink)) Call("HandlePeerLeft", failed, "could not reach peer: failed solo join");
        check("Guest flow: a failed join from a solo world never freezes that solo world",
            NetPatches.WorldAuthority && !NetFreeze.Frozen
            && Controllers.Time.TimeController.SpeedMultiplier == 2f, "speed=" + Controllers.Time.TimeController.SpeedMultiplier);
        Call("Leave", "left by player", true, false);
        Set("_hosting", true); NetPact.SetTide(1f);
        bool executed = (bool)Call("Issue", NetCmd.EncTide(1.5f, 250));
        check("Guest flow: host menu commands execute locally without a guest connection",
            executed && NetPact.Tide == 1.5f, "tide=" + NetPact.Tide);
        Set("_hosting", false);
    }

    private static void ConfigureClock()
    {
        Type type = typeof(Controllers.Time.TimeController), changer = typeof(Controllers.Time.TimeChangerController);
        var values = new Dictionary<string, object> { { "_bound", true }, { "_timeInstance", new Controllers.Time.TimeController() },
            { "_changerInstance", new Controllers.Time.TimeChangerController() }, { "_setDay", type.GetMethod("SetDay") },
            { "_setHour", type.GetMethod("SetHour") }, { "_setSpeed", changer.GetMethod("SetSpeedMultiplier") },
            { "_day", type.GetProperty("Day") }, { "_hourInt", type.GetProperty("HourInt") }, { "_speed", type.GetProperty("SpeedMultiplier") } };
        foreach (var item in values) typeof(NetClock).GetField(item.Key, Hidden).SetValue(null, item.Value);
    }

    private static void RequestAccounting(Action<string, bool, string> check)
    {
        Call("Leave", "request accounting setup", true, false);
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var client = Client(link))
        {
            Activate(client, link); Synchronize(client, link); link.Sent.Clear();
            for (ushort i = 1000; i < 1256; i++) Call("Issue", NetCmd.EncTide(1f, i));
            bool overflow = (bool)Call("Issue", NetCmd.EncTide(1f, 1256));
            check("Guest flow: acknowledgement backlog is bounded and excess actions are visibly refused",
                !overflow && link.Sent.FindAll(m => m.Type == NetMsg.Command).Count == 256
                && NetPatches.NoticeLine().Contains("等待房主处理"), "sent=" + link.Sent.Count);
            check("Guest flow: a full request backlog also closes native build, movement and recruit input",
                !NetInputGuard.CanSend() && !NetOrders.CanSend() && !NetRecruit.CanSend(),
                "native operations cannot bypass the command admission boundary");
            link.Incoming.Enqueue(NetCmd.EncResult(1000, true, "tide")); client.Tick(0.01f);
            bool resumed = (bool)Call("Issue", NetCmd.EncTide(1f, 1256));
            check("Guest flow: receiving an acknowledgement releases capacity for the next action",
                resumed && link.Sent.FindAll(m => m.Type == NetMsg.Command).Count == 257, "pending capacity recovered");
            Call("Leave", "left by player", true, false);
            var pending = Get("_pendingOrders") as System.Collections.IDictionary;
            check("Guest flow: leaving clears all outstanding requests instead of carrying them to another room",
                pending != null && pending.Count == 0, "pending=" + pending?.Count);
        }
    }

    private sealed class PlaceObjectCursor { }
    private sealed class LookCursor { }
    private static void NativeRecoveryReadiness(Action<string, bool, string> check,
        ConnectionJourneyRegressionTests.Link link, string stage)
    {
        check("Guest flow: detached native admission uses the actual recovery bindings " + stage,
            !NetPatches.SessionActive && !NetPatches.WorldAuthority && !NetPatches.GuestCommandsReady
                && !NetOrders.Active() && NetOrders.GuestMode() && !NetOrders.CanSend()
                && !NetStructureOrders.Active() && NetStructureOrders.GuestMode() && !NetStructureOrders.CanSend(),
            "active=" + NetPatches.SessionActive + " guest=" + NetOrders.GuestMode());
        int commands = link.Sent.FindAll(packet => packet.Type == NetMsg.Command).Count;
        bool state = false;
        bool move = NetOrders.MoveInputPrefix(null, new UnityEngine.Vector3(), ref state);
        NetOrders.MoveInputFinalizer(null, state);
        check("Guest flow: detached ground movement cannot edit the shadow order queue " + stage,
            !move && !state, "native move admitted=" + move);
        bool intent = NetOrders.IntentPrefix(null, null, null);
        bool returned = true; bool returnAll = NetOrders.ReturnAllPrefix(null, ref returned);
        check("Guest flow: detached combat, disband and home orders remain refused " + stage,
            !intent && !returnAll && !returned, "intent admitted=" + intent + " return admitted=" + returnAll);
        check("Guest flow: detached structure mutation and simulation remain host authoritative " + stage,
            !NetStructureOrders.MutationPrefix() && !NetStructureOrders.SimulationPrefix(),
            "native work cannot run locally");
        bool production = NetStructureOrders.ProductionPrefix(null, null, false);
        bool repair = NetStructureOrders.RepairPrefix(null);
        bool repairAll = NetStructureOrders.RepairAllPrefix(null);
        bool cancelRepair = NetStructureOrders.CancelRepairPrefix(null);
        check("Guest flow: detached production and repair panels cannot run native edits " + stage,
            !production && !repair && !repairAll && !cancelRepair,
            "production=" + production + " repair=" + repair + " all=" + repairAll + " cancel=" + cancelRepair);
        check("Guest flow: detached native actions cannot enqueue network commands " + stage,
            link.Sent.FindAll(packet => packet.Type == NetMsg.Command).Count == commands,
            "command count=" + commands);
        NetOrders.BeginMirror();
        try
        {
            state = false; returned = true;
            move = NetOrders.MoveInputPrefix(null, new UnityEngine.Vector3(), ref state);
            NetOrders.MoveInputFinalizer(null, state);
            check("Guest flow: detached order mirroring remains allowed without forwarding " + stage,
                move && !state && NetOrders.IntentPrefix(null, null, null)
                    && NetOrders.ReturnAllPrefix(null, ref returned) && returned
                    && link.Sent.FindAll(packet => packet.Type == NetMsg.Command).Count == commands,
                "authoritative corrections bypass only local input admission");
        }
        finally { NetOrders.EndMirror(); }
    }
    private sealed class HomeCandidate
    {
        public UnityEngine.Vector3 Position { get { return new UnityEngine.Vector3(300, 0, 400); } }
        public string GetId() { return "pending-home"; }
    }
    private static void NativeReadiness(Action<string, bool, string> check)
    {
        NetOrders.Active = () => true;
        NetOrders.GuestMode = () => true; NetOrders.CanSend = () => false;
        bool move = NetOrders.MoveSelectedPrefix(null, new UnityEngine.Vector3());
        bool intent = NetOrders.IntentPrefix(null, null, null);
        bool returned = true; bool returnAll = NetOrders.ReturnAllPrefix(null, ref returned);
        check("Guest flow: unsynchronized native movement, combat and return-home never run locally",
            !move && !intent && !returnAll && !returned, "all native mutation prefixes refused");
        NetRecruit.GuestMode = () => true; NetRecruit.CanSend = () => false;
        bool waiting = NetRecruit.AddRequestPrefix(null); NetRecruit.CanSend = () => true;
        bool malformed = NetRecruit.AddRequestPrefix(null);
        check("Guest flow: recruitment blocks local execution both before synchronization and with malformed arguments",
            !waiting && !malformed, "no local worker or equipment consumption");
        NetInputGuard.Restricted = () => true; NetInputGuard.CanSend = () => false;
        MethodInfo prefix = typeof(NetInputGuard).GetMethod("Prefix", Hidden);
        check("Guest flow: unsynchronized building cursors are blocked while view cursors remain usable",
            !(bool)prefix.Invoke(null, new object[] { new PlaceObjectCursor() })
            && (bool)prefix.Invoke(null, new object[] { new LookCursor() }), "view-only interaction remains available");
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var client = Client(link))
        {
            Activate(client, link); Set("_guestReadySent", false);
            check("Guest flow: an unsent headquarters request returns failure instead of leaving the picker pending",
                NetHeadquarters.SendClaim(new HomeCandidate(), 1f, false) == 0, "no request was sent before baseline");
            Call("Leave", "left by player", true, false);
            check("Guest flow: explicitly cancelling a pending guest session releases pause and recovery restrictions",
                NetPatches.WorldAuthority && !NetPatches.ConnectionPending && !NetFreeze.Frozen, "cancelled join");
        }
    }

    private static void BaselineDeadline(Action<string, bool, string> check)
    {
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var client = new NetSession(NetRole.Client, "guest-flow") { Diagnostic = true })
        {
            client.JoinOn(link, 42); Activate(client, link);
            for (int i = 0; i < 125 && client.Active; i++)
            { link.Incoming.Enqueue(NetMessage.Ping(1)); client.Tick(1f); }
            check("Guest flow: map loading does not spend the baseline response timeout before WorldReady",
                client.Active && !client.WorldSynchronized, "city load and baseline have separate lifetimes");
            client.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
            for (int i = 0; i < 125 && client.Active; i++)
            { link.Incoming.Enqueue(NetMessage.Ping(1)); client.Tick(1f); }
            check("Guest flow: live heartbeats cannot leave a guest waiting forever for a missing baseline end marker",
                client.Phase == NetPhase.Dropped && client.Reason.Contains("marker not received"), "phase=" + client.Phase + " reason=" + client.Reason);
        }
        link = new ConnectionJourneyRegressionTests.Link();
        using (var client = new NetSession(NetRole.Client, "guest-flow") { Diagnostic = true })
        {
            client.JoinOn(link, 42); Activate(client, link);
            client.ApplyPendingWorld = dt => false;
            client.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
            for (int i = 0; i < 110 && client.Active; i++)
            { link.Incoming.Enqueue(NetMessage.Ping(1)); client.Tick(1f); }
            link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0]));
            for (int i = 0; i < 110 && client.Active; i++)
            { link.Incoming.Enqueue(NetMessage.Ping(1)); client.Tick(1f); }
            check("Guest flow: a late baseline marker still gives the city time to apply its world",
                client.Active && !client.WorldSynchronized, "phase=" + client.Phase + " reason=" + client.Reason);
            for (int i = 0; i < 15 && client.Active; i++)
            { link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); client.Tick(1f); }
            check("Guest flow: duplicate markers cannot postpone a baseline application timeout",
                client.Phase == NetPhase.Dropped && client.Reason.Contains("application incomplete"), "phase=" + client.Phase + " reason=" + client.Reason);
        }
        link = new ConnectionJourneyRegressionTests.Link();
        using (var client = new NetSession(NetRole.Client, "guest-flow") { Diagnostic = true })
        {
            client.JoinOn(link, 42); Activate(client, link);
            client.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
            link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); client.Tick(0.01f);
            for (int i = 0; i < 125 && client.Active; i++)
            { link.Incoming.Enqueue(NetMessage.Ping(1)); client.Tick(1f); }
            check("Guest flow: a completed baseline never times out a healthy active game",
                client.Active && client.WorldSynchronized, "baseline timeout ends after synchronization");
        }
    }

    private sealed class Label { public string text { get; set; } }
    private sealed class Panel { public bool activeSelf { get { return true; } } }
    private static void PanelRefresh(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetMenus), typeof(MenuInject) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        try
        {
            var label = new Label(); var trade = new Label(); var war = new Label();
            typeof(NetMenus).GetField("_bound", Hidden).SetValue(null, true);
            typeof(NetMenus).GetField("_root", Hidden).SetValue(null, new Panel());
            typeof(NetMenus).GetField("_chatHistoryLabel", Hidden).SetValue(null, label);
            typeof(NetMenus).GetField("_tradeGiveInput", Hidden).SetValue(null, new Label { text = "20" });
            typeof(NetMenus).GetField("_tradeDetailsLabel", Hidden).SetValue(null, trade);
            typeof(NetMenus).GetField("_tradeDetailsPage", Hidden).SetValue(null, 0);
            typeof(NetMenus).GetField("_warStatusLabel", Hidden)?.SetValue(null, war);
            NetMenus.SessionActive = () => true; NetMenus.Hosting = () => false; NetMenus.ConnectionPending = () => false;
            typeof(NetMenus).GetField("_builtForLive", Hidden).SetValue(null, true);
            typeof(NetMenus).GetField("_builtForConnecting", Hidden).SetValue(null, false);
            NetMenus.ChatHistory = () => new List<string> { "host：new incoming chat" };
            NetMenus.TradeStatus = null;
            var tradeSource = typeof(NetMenus).GetField("TradeStatus");
            tradeSource?.SetValue(null, new Func<string>(() => "在途 2"));
            NetMenus.ScoreLine = () => "战功：host 30"; NetMenus.NetWarSiegeLine = () => "围攻：45/300 秒";
            TickTab(4); TickTab(2); TickTab(1);
            typeof(NetMenus).GetField("_identityLabel", Hidden).SetValue(null, new Label());
            TickTab(0);
            check("Guest flow: native entry delegation still refreshes newly received chat without reopening the panel",
                label.text != null && label.text.Contains("new incoming chat"), "chat=" + label.text);
            check("Guest flow: open trade and relations labels refresh as authoritative progress changes",
                trade.text != null && trade.text.Contains("在途 2") && war.text.Contains("战功：host 30") && war.text.Contains("围攻：45/300 秒"),
                "trade=" + trade.text + " overview=" + war.text);

            void TickTab(int tab)
            {
                typeof(NetMenus).GetField("_tab", Hidden).SetValue(null, tab);
                typeof(NetMenus).GetField("_tabSig", Hidden).SetValue(null, typeof(NetMenus).GetMethod("TabSignature", Hidden).Invoke(null, null));
                NetMenus.Tick(1.1f);
            }
        }
        finally { foreach (var field in saved) field.Key.SetValue(null, field.Value); }
    }

    private static void ProtocolBoundaries(Action<string, bool, string> check)
    {
        byte[] legacy = NetCmd.EncSlowState(new NetCmd.SlowState()).Payload;
        byte[][] tails = { new NetWriter().Var(2).Text("res_grain").F32(1).Text("res_grain").F32(2).Build(),
            new NetWriter().Var(513).Build(), new NetWriter().Var(1).Text("res_grain").Build(),
            new NetWriter().Var(0).Text("unfinished status").Build() };
        foreach (byte[] tail in tails)
        {
            byte[] payload = new byte[legacy.Length + tail.Length];
            Array.Copy(legacy, payload, legacy.Length); Array.Copy(tail, 0, payload, legacy.Length, tail.Length);
            bool rejected = false; try { NetCmd.DecSlowState(payload); } catch (Exception) { rejected = true; }
            check("Guest flow: malformed full-stock and room-status tails fail closed", rejected, "tail bytes=" + tail.Length);
        }
        byte[] partial = new byte[51]; Array.Copy(legacy, partial, Math.Min(legacy.Length, partial.Length));
        bool refused = false; try { NetCmd.DecSlowState(partial); } catch (Exception) { refused = true; }
        check("Guest flow: a truncated objective tail cannot become a partly applied world snapshot", refused, "payload bytes=51");
        check("Guest flow: a complete old-format resource heartbeat remains readable",
            Resources(NetCmd.DecSlowState(legacy)) == null, "optional full-stock tail absent");
    }
}
