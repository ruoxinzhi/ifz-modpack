using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using IFZ.ModPack;
using ZenjectExtensions.Installers;
using Loader = Commands.MenuConsoleCommandsHandler;

internal static class GuestJoinLifecycleRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static object Get(string name) { return typeof(NetPatches).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }

    private static NetMessage Welcome(int fingerprint, int x = 100, int y = 200, int padding = 2,
                                      string world = "world-A", string room = "room-A")
    {
        return new NetMessage(NetMsg.Welcome, new NetWriter().I32(fingerprint).Text("host")
            .I32(x).I32(y).I32(15).Text("p1").I32(padding).I32(9).Text(world).Text(room).Build());
    }

    private static int Map(int x = 100, int y = 200, int padding = 2)
    {
        MapEssentials.Map.Coordinate = new MultiRoomRegressionTests.MapCoord { Tx = x, Ty = y, Zoom = 15 };
        GameInitializer.Padding = padding; GameInitializer.ExpeditionSize = 9;
        return (int)Call("MapFingerprint");
    }

    private static NetSession Join(ConnectionJourneyRegressionTests.Link link, int fingerprint, NetMessage welcome)
    {
        var session = new NetSession(NetRole.Client, "guest-city") { Diagnostic = true, ClientKey = "guest-city" };
        Call("Wire", session); Set("_session", session);
        session.OnCityInfo += delegate { Call("OnHostCityOffered", session); };
        session.JoinOn(link, fingerprint);
        SignedHandshake.Welcome(session, link.Incoming, welcome); session.Tick(0.01f);
        if (ScenesManager.IsSceneSwitching) ScenesManager.IsMainSceneActive = false;
        return session;
    }

    private static void Reset()
    {
        Call("Leave", "game ended", true, false); Call("DrainMainThreadWork");
        ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = false;
        ScenesManager.IsMainSceneActive = true;
        Loader.OnLoad = null; Loader.ThrowOnLoad = false; Loader.LoadCalls = 0;
        Set("_s", new MultiplayerSection()); Set("_reconnectAllowed", false);
        Set("_coopSaveSessionTracked", false);
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetClock), typeof(NetFreeze), typeof(NetHeadquarters) })
            foreach (FieldInfo field in type.GetFields(Hidden | BindingFlags.Public))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        bool started = GameInitializer.IsGameStarted, switching = ScenesManager.IsSceneSwitching;
        bool main = ScenesManager.IsMainSceneActive;
        int padding = GameInitializer.Padding, expedition = GameInitializer.ExpeditionSize;
        object coordinate = MapEssentials.Map.Coordinate;
        float now = UnityEngine.Time.unscaledTime;
        try
        {
            NetPatches.Apply(new ModPackConfig { Enabled = true });
            RoomAddressSnapshot(check);
            OriginAndReadiness(check);
            BuildingReadiness(check);
            ProgressDoesNotBlock(check);
            RetainedWorld(check);
            SwitchingAndCancellation(check);
            RefusedAndMismatchedLoad(check);
            InterruptedLoad(check);
            TrackedSceneTransition(check);
            CancelledStartedLoad(check);
            HostLoadingGrace(check);
            MainMenuRecovery(check);
            Reset();
            Set("_s", new MultiplayerSection { PlayerName = new string('A', 30) });
            string generated = (string)Call("PlayerLabelForRoom");
            check("Room address: a long nickname still produces a registerable default room name",
                NetLobby.ValidRoomName(generated) && generated.StartsWith("A"), "length=" + generated.Length);
            Set("_s", new MultiplayerSection { RoomName = "Riverside", PlayerName = "Alice" });
            check("Room address: LAN and public discovery share the host's chosen name",
                (string)Call("PlayerLabelForRoom") == "Riverside", "explicit room name takes precedence");
            using (var guest = Join(new ConnectionJourneyRegressionTests.Link(), 0, Welcome(Map(), 0, 0)))
            {
                Call("DrainMainThreadWork");
                check("Guest city: no usable terrain offer at the title screen cannot leave the join active",
                    !guest.Active && !NetPatches.ConnectionPending && Loader.LoadCalls == 0,
                    "phase=" + guest.Phase + " pending=" + NetPatches.ConnectionPending);
            }
            Reset(); Set("_applied", false);
            NetPatches.RequestSession("join"); NetPatches.Tick();
            check("Guest city: a failed network binding cannot strand a queued title join",
                !NetPatches.ConnectionPending && Get("_session") == null, "pending=" + NetPatches.PendingSession);
        }
        finally
        {
            Reset(); NetPatches.RemoveAll();
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
            GameInitializer.IsGameStarted = started; ScenesManager.IsSceneSwitching = switching;
            ScenesManager.IsMainSceneActive = main;
            GameInitializer.Padding = padding; GameInitializer.ExpeditionSize = expedition;
            MapEssentials.Map.Coordinate = coordinate; UnityEngine.Time.unscaledTime = now;
        }
    }

    private static void MainMenuRecovery(Action<string, bool, string> check)
    {
        foreach (bool disconnected in new[] { false, true })
        {
            Reset(); Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var guest = Join(link, 0, Welcome(Map())))
            {
                if (disconnected) Call("Leave", "host city load failed", false, false);
                ScenesManager.IsSceneSwitching = false; ScenesManager.IsMainSceneActive = false;
                Call("TickInner");
                check("Guest city recovery: an unstarted Game scene retains guest protection " + disconnected,
                    !NetPatches.WorldAuthority && NetPatches.ConnectionPending,
                    "GameStarted=false alone does not identify the main menu");
                ScenesManager.IsMainSceneActive = true;
                NetPatches.Tick();
                check("Guest city recovery: the native main menu releases the failed join for a new attempt " + disconnected,
                    Get("_session") == null && !NetPatches.ConnectionPending && NetPatches.WorldAuthority
                        && NetPatches.SessionRequestRefusal(NetMenuConfig.RoleJoin) == null
                        && !link.Sent.Exists(message => message.Type == NetMsg.WorldReady),
                    "pending=" + NetPatches.ConnectionPending + " recovery=" + Get("_guestRecovery")
                        + " refusal=" + NetPatches.SessionRequestRefusal(NetMenuConfig.RoleJoin));
            }
        }
    }

    private static void RoomAddressSnapshot(Action<string, bool, string> check)
    {
        Reset();
        FieldInfo bound = typeof(SteamBridge).GetField("_bound", Hidden);
        FieldInfo tried = typeof(SteamBridge).GetField("_tried", Hidden);
        object oldBound = bound.GetValue(null), oldTried = tried.GetValue(null);
        try
        {
            bound.SetValue(null, false); tried.SetValue(null, true);
            Set("_hosting", true); Set("_relayCode", ""); Set("_lobbyReg", null);
            Set("_s", new MultiplayerSection { HostIp = "192.0.2.91", Port = 7777 });
            Set("_hostLanAddress", "");
            check("Room address: a previous join target is never shared as the host address",
                NetMenus.RoomCode() == "", NetMenus.RoomCode());
            Set("_relayCode", "ABC234");
            check("Room address: a generated relay code needs a connected seat before sharing",
                NetMenus.RoomCode() == "", NetMenus.RoomCode());
            Set("_relayCode", "");
            Set("_hostLanAddress", "192.0.2.10");
            Set("_hostPort", 7777);
            Set("_s", new MultiplayerSection { Port = 8888 });
            check("Room address: native room rendering uses the completed room address without another DNS lookup",
                NetMenus.RoomCode != null && NetMenus.RoomCode() == "192.0.2.10:7777",
                "the invitation follows the listening port even after editing the settings");
            Set("_hosting", false);
            check("Room address: a guest cannot share an invitation for the host",
                NetMenus.RoomCode() == "", NetMenus.RoomCode());
            Set("_hosting", true); Set("_hostLanAddress", "127.0.0.1");
            check("Room address: a loopback address is never an invitation",
                NetMenus.RoomCode() == "", NetMenus.RoomCode());
            Set("_hostLanAddress", "192.0.2.10");
            Call("Leave", "left by player", true, false);
            Set("_hosting", true);
            check("Room address: a later room cannot display the previous opening's local address",
                NetMenus.RoomCode != null && NetMenus.RoomCode() == "",
                "leaving retires the address before another room can render");

            var wifi = new NetDiscovery.LanRoute("WLAN", IPAddress.Parse("192.168.1.6"), IPAddress.Parse("255.255.255.0"));
            var vpn = new NetDiscovery.LanRoute("Virtual LAN", IPAddress.Parse("26.11.22.33"), IPAddress.Parse("255.0.0.0"));
            var point = new NetDiscovery.LanRoute("Tunnel", IPAddress.Parse("100.64.10.20"), IPAddress.Parse("255.255.255.255"));
            check("Virtual LAN: subnet broadcasts follow each adapter mask and point links keep their IP",
                wifi.Broadcast.ToString() == "192.168.1.255" && vpn.Broadcast.ToString() == "26.255.255.255"
                && point.Broadcast.Equals(IPAddress.Broadcast) && point.Ip == "100.64.10.20", "three simulated routes");
            FieldInfo workerField = typeof(NetDiscovery).GetField("_beaconWorker", Hidden);
            object worker = Activator.CreateInstance(workerField.FieldType, true);
            FieldInfo routes = worker.GetType().GetField("Routes");
            workerField.SetValue(null, worker);
            try
            {
                Set("_hostPort", 8123); Set("_s", new MultiplayerSection { LobbyEnabled = false });
                routes.SetValue(worker, new[] { wifi, vpn });
                bool first = NetMenus.RoomCode() == "192.168.1.6:8123" && NetPatches.CanSwitchInvite();
                NetPatches.SwitchInvite();
                routes.SetValue(worker, new[] { vpn, wifi });
                check("Virtual LAN: selected interface follows its IP and the live listener port after reordering",
                    first && NetMenus.RoomCode() == "26.11.22.33:8123" && NetPatches.InviteKind(NetMenus.RoomCode(), false) == vpn.Name,
                    "virtual adapter selection");
                routes.SetValue(worker, new[] { wifi });
                bool disconnected = NetMenus.RoomCode() == "" && NetPatches.CanSwitchInvite();
                NetPatches.SwitchInvite();
                check("Virtual LAN: retiring a selected IP does not silently share another network",
                    disconnected && NetMenus.RoomCode() == "192.168.1.6:8123", "explicit reselection required");
                Set("_selectedInviteIp", "");
                Set("_s", new MultiplayerSection()); Set("_lobbyReg", new NetLobby.Registration { Code = "ABC234" });
                bool directory = NetMenus.RoomCode() == "ABC234" && NetPatches.IsDirectoryInvite(NetMenus.RoomCode());
                Set("_hosting", false);
                check("Virtual LAN: public rooms default to their searchable code and guests have no invitation",
                    directory && NetMenus.RoomCode() == "", "a LAN address is also available");
                Set("_hosting", true);
                NetPatches.SwitchInvite();
                bool direct = NetMenus.RoomCode() == "192.168.1.6:8123";
                NetPatches.SwitchInvite();
                check("Virtual LAN: a public host can switch back and forth between the directory and IP",
                    direct && NetMenus.RoomCode() == "ABC234", "IP is also available on public rooms");
            }
            finally { Set("_lobbyReg", null); worker.GetType().GetMethod("Finished").Invoke(worker, null); workerField.SetValue(null, null); }
        }
        finally
        {
            Reset(); bound.SetValue(null, oldBound); tried.SetValue(null, oldTried);
        }
    }

    private static void ProgressDoesNotBlock(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_popup", "_settingsType", "_popupShow", "_settingsText", "_settingsAction", "_bindFailures", "_bindRetryAt" })
        {
            FieldInfo field = typeof(DecisionPanel).GetField(name, Hidden);
            saved[field] = field.GetValue(null);
        }
        var popup = new NativeDialogOverhaulRegressionTests.Popup();
        Action<string, object> bind = (name, value) => typeof(DecisionPanel).GetField(name, Hidden).SetValue(null, value);
        try
        {
            Reset(); DecisionPanel.Reset(); NetMenus.Close();
            bind("_popup", popup); bind("_settingsType", typeof(NativeDialogOverhaulRegressionTests.Button));
            bind("_popupShow", popup.GetType().GetMethod("Show"));
            bind("_settingsText", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetText"));
            bind("_settingsAction", typeof(NativeDialogOverhaulRegressionTests.Button).GetMethod("SetAction"));
            bind("_bindFailures", 0); bind("_bindRetryAt", 0f);
            NetPatches.PushNotice("连接前尚未关闭的提示", 180f);
            bool initiallyVisible = popup.Open, blockedAtLoad = true;
            Loader.OnLoad = delegate { blockedAtLoad = popup.Open; ScenesManager.IsSceneSwitching = true; };
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var guest = Join(link, 0, Welcome(Map())))
            {
                check("Guest city: starting the host load retires an unacknowledged connection popup before native cleanup",
                    initiallyVisible && !blockedAtLoad && !popup.Open, "the loading stage does not ask the player to dismiss a modal");
                popup.ClearReferences();
                Map(Loader.X - Loader.Padding, Loader.Y + Loader.Padding, Loader.Padding);
                NetPatches.OnWorldInitializing(); ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true;
                Call("TickInner");
                link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); guest.Tick(.01f);
                DecisionPanel.Tick();
                check("Guest city: join completion leaves the native headquarters stage unobstructed",
                    guest.WorldSynchronized && !popup.Open && !DecisionPanel.InputBlocked
                        && NetPatches.NoticeLine().Contains("总部"),
                    "progress and completion remain visible status, without resurrecting an old connecting window");
            }
        }
        finally
        {
            Reset(); DecisionPanel.Reset();
            foreach (var entry in saved) entry.Key.SetValue(null, entry.Value);
        }
    }

    private static void OriginAndReadiness(Action<string, bool, string> check)
    {
        foreach (int padding in new[] { 0, 1, 4 })
        {
            Reset(); int hostFingerprint = Map(100, 200, padding);
            Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var guest = Join(link, hostFingerprint, Welcome(hostFingerprint, padding: padding)))
            {
                ScenesManager.IsSceneSwitching = false;
                GameInitializer.IsGameStarted = true; Call("TickInner");
                check("Guest city: old matching terrain cannot announce readiness before the requested scene initializes p=" + padding,
                    !link.Sent.Exists(m => m.Type == NetMsg.WorldReady), "readiness belongs to the requested scene");
                // Native ScenesManager.LoadGame subtracts/adds padding from the requested center.
                Map(Loader.X - Loader.Padding, Loader.Y + Loader.Padding, Loader.Padding);
                NetPatches.OnWorldInitializing();
                ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true;
                Call("TickInner");
                check("Guest city: native center conversion reproduces the host grid origin p=" + padding,
                    Loader.X == 100 + padding && Loader.Y == 200 - padding
                    && (int)Call("MapFingerprint") == hostFingerprint,
                    "requested center=" + Loader.X + "," + Loader.Y);
                check("Guest city: matching initialized map requests one authoritative baseline p=" + padding,
                    guest.Active && link.Sent.FindAll(m => m.Type == NetMsg.WorldReady).Count == 1,
                    "phase=" + guest.Phase + " ready=" + link.Sent.FindAll(m => m.Type == NetMsg.WorldReady).Count);
                link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); guest.Tick(0.01f);
                check("Guest city: baseline completion unlocks the headquarters stage p=" + padding,
                    guest.WorldSynchronized && (bool)typeof(NetHeadquarters).GetField("_worldReady", Hidden).GetValue(null),
                    "the normal baseline acknowledgment opens the HQ stage without a second load");
                if (padding == 0)
                {
                    Call("Leave", "left by player", true, false);
                    check("Guest city: deliberately leaving a completed join releases the local world",
                        !NetPatches.SessionActive && !NetPatches.ConnectionPending
                            && NetPatches.WorldAuthority && !NetFreeze.Frozen,
                        "unfinished-load quarantine does not change an ordinary completed-room departure");
                }
            }
        }
    }

    private static void BuildingReadiness(Action<string, bool, string> check)
    {
        Reset(); int fingerprint = Map(); GameInitializer.IsGameStarted = true;
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, fingerprint, Welcome(fingerprint, 0, 0)))
            check("Guest city: a missing host origin cannot authorize a same-sized solo scene",
                !guest.Active && Loader.LoadCalls == 0, "phase=" + guest.Phase);

        Reset(); Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
        link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            NetPatches.OnWorldInitializing(); ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true;
            Call("TickInner");
            link.Incoming.Enqueue(NetCmd.EncBuildings(new List<BuildingOp> {
                new BuildingOp { Key = "missing-house", DraftId = "fixture-unavailable", Op = BuildingOp.OpCreate } }));
            link.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); guest.Tick(.01f);
            check("Guest building sync: a missing replica holds the ready marker and player controls",
                guest.Active && !guest.WorldSynchronized && !NetPatches.GuestCommandsReady, "phase=" + guest.Phase);
            link.Incoming.Enqueue(NetCmd.EncBuildings(new List<BuildingOp> {
                new BuildingOp { Key = "missing-house", Op = BuildingOp.OpRemove } })); guest.Tick(.01f);
            check("Guest building sync: a later demolition resolves a pending create without a second marker",
                guest.WorldSynchronized && NetPatches.GuestCommandsReady, "phase=" + guest.Phase);
        }
    }

    private static void InterruptedLoad(Action<string, bool, string> check)
    {
        Reset(); Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            guest.Tick(13f);
            Call("TickInner");
            check("Guest city: a drop during native loading never briefly grants solo authority",
                guest.Phase == NetPhase.Dropped && !NetPatches.WorldAuthority,
                "the cleanup callback has not run yet");
            Call("DrainMainThreadWork");
            Set("_reconnectAt", UnityEngine.Time.unscaledTime);
            Call("ServiceReconnect");
            check("Guest city: recovering an interrupted native load waits for its scene before redialing",
                Get("_session") == null && (int)Get("_reconnectTries") == 0 && (bool)Get("_reconnectAllowed")
                    && NetPatches.ConnectionStageLine().Contains("加载") && NetMenus.StatusLine().Contains("加载"),
                "attempts=" + Get("_reconnectTries") + " stage=" + NetPatches.ConnectionStageLine());
            Set("_reconnectAt", float.PositiveInfinity);
            NetPatches.OnWorldInitializing();
            ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true;
            Call("TickInner");
            check("Guest city: finishing an interrupted native load preserves recovery and the paused guest world",
                (bool)Get("_reconnectAllowed") && !NetPatches.WorldAuthority && NetFreeze.Frozen,
                "late native initialization cannot cancel reconnect or start a solo shadow simulation");
        }
    }

    private static void HostLoadingGrace(Action<string, bool, string> check)
    {
        foreach (bool ready in new[] { false, true })
        {
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var host = new NetSession(NetRole.Host, "load-grace") { Diagnostic = true })
            {
                host.SeatFor = delegate { return "p1"; };
                host.OnWorldReady = delegate { };
                SignedHandshake.AutoHostOn(host, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                    .Text("load-grace").Text("guest").Text("").Text("").Text("loading-guest").Build()));
                host.Tick(.01f);
                if (ready) { link.Incoming.Enqueue(new NetMessage(NetMsg.WorldReady, new byte[0])); host.Tick(.01f); }
                link.Sent.Clear();
                for (int i = 0; i < 1200; i++) host.SendTo(new NetMessage(NetMsg.Delta, new byte[4]));
                host.SendChat("still here");
                int updates = link.Sent.FindAll(m => m.Type == NetMsg.Delta).Count;
                check("Guest city: live world updates start at WorldReady while chat remains available " + ready,
                    updates == (ready ? 1200 : 0) && link.Sent.Exists(m => m.Type == NetMsg.Chat),
                    "updates=" + updates);
                host.Tick(13f);
                check(ready ? "Guest city: normal idle timeout still applies after the guest declares its world ready"
                    : "Guest city: the host tolerates a native loading hitch before WorldReady",
                    ready ? !host.Active : host.Active, "phase=" + host.Phase + " reason=" + host.Reason);
                if (!ready)
                {
                    // Heartbeats cannot reserve a seat forever without ever producing a world.
                    for (int i = 0; i < 61 && host.Active; i++)
                    { link.Incoming.Enqueue(NetMessage.Ping(1)); host.Tick(10f); }
                    check("Guest city: heartbeats cannot keep an unready guest admitted indefinitely",
                        !host.Active && host.Reason.Contains("world loading"), "reason=" + host.Reason);
                }
            }
        }
    }

    private static void TrackedSceneTransition(Action<string, bool, string> check)
    {
        Reset(); int fingerprint = Map(); GameInitializer.IsGameStarted = true;
        NetPatches.Tick();
        bool tracked = (bool)Get("_coopSaveSessionTracked");
        Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; GameInitializer.IsGameStarted = false; };
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, fingerprint, Welcome(fingerprint)))
        {
            NetPatches.Tick();
            check("Guest city public tick: unloading a tracked previous world cannot cancel the requested host scene",
                tracked && guest.Active && ReferenceEquals(Get("_session"), guest) && !NetPatches.WorldAuthority,
                "tracked=" + tracked + " phase=" + guest.Phase + " authority=" + NetPatches.WorldAuthority);
            Map(Loader.X - Loader.Padding, Loader.Y + Loader.Padding, Loader.Padding);
            NetPatches.OnWorldInitializing(); ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true;
            NetPatches.Tick();
            check("Guest city public tick: the replacement scene still reaches its baseline request",
                guest.Active && link.Sent.FindAll(m => m.Type == NetMsg.WorldReady).Count == 1,
                "phase=" + guest.Phase + " ready=" + link.Sent.FindAll(m => m.Type == NetMsg.WorldReady).Count);
        }
        Reset(); GameInitializer.IsGameStarted = true; NetPatches.Tick();
        GameInitializer.IsGameStarted = false; NetPatches.Tick();
        check("Guest city public tick: an ordinary world ending still retires tracking without a guest load",
            !(bool)Get("_coopSaveSessionTracked") && Get("_session") == null && !NetPatches.ConnectionPending,
            "only a native load owned by the join may preserve a transition");
    }

    private static void CancelledStartedLoad(Action<string, bool, string> check)
    {
        foreach (bool initialized in new[] { false, true })
        {
            Reset(); Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var guest = Join(link, 0, Welcome(Map())))
            {
                if (initialized)
                {
                    NetPatches.OnWorldInitializing();
                    ScenesManager.IsSceneSwitching = false;
                }
                string stage = initialized ? " after native init" : " before native init";
                Call("CancelConnectionOrLeave", "left by player");
                check("Guest city cancellation: stopping the connection retains authority isolation for its uncancellable native load" + stage,
                    Get("_session") == null && !guest.Active && !(bool)Get("_reconnectAllowed") && !NetPatches.WorldAuthority,
                    "cancel ends networking without promoting the pending host scene to solo authority");
                if (!initialized) NetPatches.OnWorldInitializing();
                ScenesManager.IsSceneSwitching = false;
                Call("CancelConnectionOrLeave", "left by player");
                check("Guest city cancellation: cancelling again during map generation cannot release the unfinished scene" + stage,
                    !NetPatches.WorldAuthority && Get("_session") == null && !(bool)Get("_reconnectAllowed"),
                    "a second cancel still cannot stop the native scene load");
                UnityEngine.Time.unscaledTime += 31f;
                GameInitializer.IsGameStarted = true;
                NetPatches.Tick();
                check("Guest city cancellation: a late scene stays paused and never resurrects the cancelled connection" + stage,
                    Get("_session") == null && !(bool)Get("_reconnectAllowed") && !NetPatches.WorldAuthority && NetFreeze.Frozen,
                    "authority=" + NetPatches.WorldAuthority + " frozen=" + NetFreeze.Frozen);
                check("Guest city cancellation: a scene finishing after the disconnect banner expires explains its pause" + stage,
                    NetPatches.NoticeLine().Contains("暂停"),
                    "late completion must publish its current state after the old twelve-second banner expires");
                int revision = (int)Get("_noticeRevision");
                NetPatches.Tick();
                check("Guest city cancellation: the paused completion status is published once" + stage,
                    (int)Get("_noticeRevision") == revision,
                    "later frames do not keep extending or reopening the completion notice");
                Call("Leave", "left by player", true, false);
                check("Guest city cancellation: explicitly leaving the finished quarantined scene releases its restriction" + stage,
                    NetPatches.WorldAuthority && !NetFreeze.Frozen,
                    "pending load protection must not survive a later deliberate world release");
            }
        }
    }

    private static void RetainedWorld(Action<string, bool, string> check)
    {
        foreach (string scenario in new[] { "same", "other-save", "other-opening", "solo", "other-map" })
        {
            Reset(); int fingerprint = Map(); GameInitializer.IsGameStarted = true;
            Set("_guestRecovery", scenario != "solo");
            Set("_joinWorldId", "world-A"); Set("_joinRoomId", "room-A");
            Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
            var link = new ConnectionJourneyRegressionTests.Link();
            using (var guest = Join(link, scenario == "other-map" ? fingerprint + 1 : fingerprint,
                Welcome(fingerprint, world: scenario == "other-save" ? "world-B" : "world-A",
                    room: scenario == "other-opening" ? "room-B" : "room-A")))
            {
                check("Guest city: only the retained world and opening may skip loading " + scenario,
                    guest.Active && Loader.LoadCalls == (scenario == "same" ? 0 : 1),
                    "loads=" + Loader.LoadCalls + " phase=" + guest.Phase);
                if (scenario == "same")
                {
                    Call("TickInner");
                    check("Guest city: retained-scene reconnect still requests a fresh authoritative baseline",
                        link.Sent.FindAll(m => m.Type == NetMsg.WorldReady).Count == 1,
                        "skipping terrain reload never skips world synchronization");
                }
            }
        }
    }

    private static void SwitchingAndCancellation(Action<string, bool, string> check)
    {
        Reset(); ScenesManager.IsSceneSwitching = true;
        var link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            check("Guest city: an existing transition defers the host load without cancelling the join",
                guest.Active && Loader.LoadCalls == 0 && ReferenceEquals(Get("_session"), guest), "phase=" + guest.Phase);
            ScenesManager.IsSceneSwitching = false;
            Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
            Call("TickInner"); Call("TickInner");
            check("Guest city: the queued host load starts exactly once after the prior transition",
                Loader.LoadCalls == 1, "loads=" + Loader.LoadCalls);
        }
        Reset(); ScenesManager.IsSceneSwitching = true;
        link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            Call("Leave", "left by player", true, false); ScenesManager.IsSceneSwitching = false;
            Call("OnHostCityOffered", guest); Call("TickInner");
            check("Guest city: cancellation retires a deferred load and every stale offer callback",
                Loader.LoadCalls == 0 && Get("_session") == null, "loads=" + Loader.LoadCalls);
        }
        Reset(); ScenesManager.IsSceneSwitching = true;
        link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            UnityEngine.Time.unscaledTime += 31f; Call("TickInner");
            check("Guest city: a preceding transition cannot hold a queued join indefinitely",
                Get("_session") == null && !guest.Active && Loader.LoadCalls == 0,
                "a rejected native load is not retried every frame");
        }
    }

    private static void RefusedAndMismatchedLoad(Action<string, bool, string> check)
    {
        foreach (bool throws in new[] { false, true })
        {
            Reset(); GameInitializer.IsGameStarted = true;
            NetFreeze.Thaw(); Controllers.Time.TimeController.SpeedMultiplier = 2f;
            string soloWorld = NetCoop.EnsureWorldId();
            NetBases.Reset(); NetBases.Register("solo-existing-base", "p0", 5f, 6f, new object());
            Loader.ThrowOnLoad = throws;
            var failedLink = new ConnectionJourneyRegressionTests.Link();
            using (var failed = Join(failedLink, 0, Welcome(Map())))
            {
                UnityEngine.Time.unscaledTime += 11f; Call("TickInner");
                check("Guest city: an unaccepted load preserves the existing solo world " + (throws ? "throw" : "no-start"),
                    !failed.Active && NetPatches.WorldAuthority && !NetFreeze.Frozen
                    && NetCoop.WorldId == soloWorld && NetBases.Find("solo-existing-base") != null
                    && Controllers.Time.TimeController.SpeedMultiplier == 2f,
                    "failed joining cannot erase the current colony or leave it frozen");
            }
        }
        Reset(); var link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            // The native void wrapper can return while the actual async loader never starts.
            UnityEngine.Time.unscaledTime += 11f; Call("TickInner");
            check("Guest city: a native load that never starts cannot wait indefinitely or gain world authority",
                Get("_session") == null && !guest.Active && !link.Sent.Exists(m => m.Type == NetMsg.WorldReady),
                "phase=" + guest.Phase + " notice=" + NetPatches.NoticeLine());
        }
        Reset(); Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
        link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            NetPatches.OnWorldInitializing(); Map(999, 999);
            ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true; Call("TickInner");
            check("Guest city: a completed wrong map stops joining instead of silently waiting for HQ forever",
                Get("_session") == null && !guest.Active && !link.Sent.Exists(m => m.Type == NetMsg.WorldReady),
                "phase=" + guest.Phase);
        }
        Reset(); Loader.OnLoad = delegate { ScenesManager.IsSceneSwitching = true; };
        link = new ConnectionJourneyRegressionTests.Link();
        using (var guest = Join(link, 0, Welcome(Map())))
        {
            UnityEngine.Time.unscaledTime += 601f; Call("TickInner");
            check("Guest city: an unfinished native load has a bounded lifetime",
                Get("_session") == null && !guest.Active, "a loading screen cannot keep a guest session forever");
            NetPatches.OnWorldInitializing();
            ScenesManager.IsSceneSwitching = false; GameInitializer.IsGameStarted = true;
            Call("TickInner");
            check("Guest city: a native scene completing after the loading deadline remains a paused guest copy",
                !NetPatches.WorldAuthority && NetFreeze.Frozen && (bool)Get("_guestRecovery")
                    && !(bool)Get("_reconnectAllowed") && Loader.LoadCalls == 1,
                "terminal loading failure cannot turn its late scene into an independent solo world");
        }
    }
}
