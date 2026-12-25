using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;
using Newtonsoft.Json.Linq;

internal static class MultiRoomRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static object Get(string name) { return typeof(NetPatches).GetField(name, Hidden).GetValue(null); }
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }
    private static void Identity(object target, string name, string value)
    { target.GetType().GetField(name)?.SetValue(target, value); }
    private static string Text(object target, string name)
    { return target.GetType().GetField(name)?.GetValue(target) as string ?? ""; }
    private sealed class ExistingHeadquarters : UnityEngine.Component
    {
        public string GetId() { return "multi-room-saved-hq"; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        Handshake(check); ManualApproval(check); ManualPopup(check); Lobby(check); Lifecycle(check); WorldPersistence(check);
    }

    private static void ManualPopup(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(DecisionPanel) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        try
        {
            foreach (string mode in new[] { "approve", "cancel", "stale", "timeout", "unavailable" })
            {
                Set("_hosting", false); Set("_reconnectAllowed", false);
                Set("_s", new MultiplayerSection());
                var popup = new DecisionRecoveryRegressionTests.Popup { Fail = mode == "unavailable" };
                DecisionRecoveryRegressionTests.Bind(popup);
                var link = new ConnectionJourneyRegressionTests.Link(); int loads = 0;
                using (var guest = new NetSession(NetRole.Client, "rooms") { Diagnostic = true })
                {
                    Call("Wire", guest); Set("_session", guest);
                    guest.OnCityInfo = delegate { loads++; };
                    guest.OnRoomInfo = delegate { Call("ConfirmManualRoom", guest); };
                    guest.JoinOn(link, 42);
                    SignedHandshake.Welcome(guest, link.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                        .I32(42).Text("host").I32(10).I32(20).I32(16).Text("p1").I32(1).I32(9)
                        .Text("manual-world").Text("manual-room").Build()));
                    guest.Tick(0.01f);
                    bool waiting = guest.AwaitingRoomApproval && popup.Open && popup.Title == "确认房间" && loads == 0;
                    if (mode == "unavailable")
                        check("Multi-room: unavailable native confirmation stops joining with a visible explanation",
                            loads == 0 && Get("_session") == null && NetPatches.NoticeLine().Contains("无法显示房间确认"),
                            "notice=" + NetPatches.NoticeLine());
                    else
                    {
                        bool retired;
                        if (mode == "approve") popup.Click(0);
                        else if (mode == "cancel") popup.Click(popup.Buttons.Length - 1);
                        else
                        {
                            Action stale = popup.Buttons[0].Click;
                            if (mode == "timeout") guest.Tick(121f);
                            else Call("Leave", "left by player", true, false);
                            // Update observes the dropped offer before the next network tick posts its explanation.
                            DecisionPanel.Tick();
                            retired = !popup.Open;
                            if (mode == "timeout") Call("DrainMainThreadWork");
                            bool notice = popup.Open;
                            stale();
                            check("Multi-room: native confirmation " + mode + " retires before the next notice",
                                retired && popup.Open == notice && (!notice || popup.Title != "确认房间"),
                                "retired=" + retired + " next=" + (popup.Open ? popup.Title : "none"));
                        }
                        check("Multi-room: native confirmation " + mode + " affects only its live offer",
                            waiting && (!popup.Open || popup.Title != "确认房间") && (mode == "approve" ? guest.Active && loads == 1
                                : !guest.Active && loads == 0 && Get("_session") == null),
                            "waiting=" + waiting + " open=" + popup.Open + " loads=" + loads + " phase=" + guest.Phase);
                    }
                    Call("Leave", "left by player", true, false);
                }
            }
        }
        finally { foreach (var field in saved) field.Key.SetValue(null, field.Value); }
    }

    private static void ManualApproval(Action<string, bool, string> check)
    {
        foreach (string mode in new[] { "approve", "cancel", "timeout" })
        {
            var link = new ConnectionJourneyRegressionTests.Link(); int offers = 0, loads = 0;
            using (var guest = new NetSession(NetRole.Client, "rooms") { Diagnostic = true })
            {
                typeof(NetSession).GetField("OnRoomInfo")?.SetValue(guest, (Action)delegate { offers++; });
                guest.OnCityInfo = delegate { loads++; }; guest.JoinOn(link, 42);
                SignedHandshake.Welcome(guest, link.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(42).Text("host").I32(10).I32(20).I32(16).Text("p1").I32(1).I32(9)
                    .Text("manual-world").Text("manual-room").Build()));
                guest.Tick(0.01f);
                if (mode == "approve") link.Incoming.Enqueue(NetSession.EncSaveNotice(true));
                link.Incoming.Enqueue(NetMessage.Ping(123)); guest.Tick(11f);
                check("Multi-room: manual " + mode + " waits for consent without the ten-second network timeout",
                    offers == 1 && loads == 0 && guest.Phase == NetPhase.Handshaking,
                    "offers=" + offers + " loads=" + loads + " phase=" + guest.Phase);
                if (mode == "cancel") guest.Dispose();
                if (mode == "timeout")
                {
                    link.Incoming.Enqueue(NetMessage.Ping(124)); guest.Tick(121f);
                    check("Multi-room: an abandoned manual confirmation expires without loading",
                        loads == 0 && guest.Phase == NetPhase.Dropped && guest.Reason == "room confirmation timed out",
                        "reason=" + guest.Reason);
                }
                else
                {
                    typeof(NetSession).GetMethod("AcceptRoomOffer")?.Invoke(guest, null);
                    check("Multi-room: manual " + mode + " only loads on a live confirmed offer",
                        mode == "approve" ? guest.Active && loads == 1 : guest.Phase == NetPhase.Idle && loads == 0,
                        "loads=" + loads + " phase=" + guest.Phase);
                    if (mode == "approve")
                    {
                        guest.Tick(25f);
                        check("Multi-room: host save announced during confirmation survives approval",
                            guest.Active, "phase=" + guest.Phase + " reason=" + guest.Reason);
                    }
                }
            }
        }
    }

    private static void Handshake(Action<string, bool, string> check)
    {
        foreach (bool same in new[] { false, true })
        {
            var hostLink = new ConnectionJourneyRegressionTests.Link();
            var guestLink = new ConnectionJourneyRegressionTests.Link(); string admitted = null;
            using (var host = new NetSession(NetRole.Host, "rooms") { Diagnostic = true, WorldId = "same-city-save", RoomId = "opening-B" })
            using (var guest = new NetSession(NetRole.Client, "rooms") { Diagnostic = true, ClientKey = "persistent-player",
                ExpectedWorldId = "same-city-save", ExpectedRoomId = same ? "opening-B" : "opening-A" })
            {
                host.AuthenticatedSeatFor = delegate(string name, string identity, string key, string remote) { admitted = identity; return "p1"; };
                guest.IdentityDirectory = SignedHandshake.DirectoryFor("persistent-player");
                host.HostOn(hostLink, 42); guest.JoinOn(guestLink, 42); guest.Tick(0.01f);
                foreach (NetMessage message in guestLink.Sent) hostLink.Incoming.Enqueue(message);
                guestLink.Sent.Clear();
                host.Tick(0.01f);
                foreach (NetMessage message in hostLink.Sent) guestLink.Incoming.Enqueue(message);
                hostLink.Sent.Clear();
                guest.Tick(0.01f);
                SignedHandshake.PumpIdentityProof(guest, guestLink);
                foreach (NetMessage message in guestLink.Sent) hostLink.Incoming.Enqueue(message);
                guestLink.Sent.Clear(); host.Tick(0.01f);
                foreach (NetMessage message in hostLink.Sent) guestLink.Incoming.Enqueue(message);
                guest.Tick(0.01f);
                check(same ? "Multi-room: full Hello Welcome roundtrip keeps player and world identity"
                    : "Multi-room: reopening the same save refuses the previous opening before seating",
                    same ? host.Active && guest.Active && guest.WorldId == "same-city-save" && guest.RoomId == "opening-B"
                        && admitted == "persistent-player" && guest.MyOwner == "p1"
                        : !host.Active && !guest.Active && admitted == null && guest.Reason == "room changed",
                    "host=" + host.Phase + " guest=" + guest.Phase + " admitted=" + admitted);
            }
        }
        foreach (bool same in new[] { false, true })
        {
            var link = new ConnectionJourneyRegressionTests.Link(); int seats = 0;
            using (var host = new NetSession(NetRole.Host, "rooms") { Diagnostic = true })
            {
                Identity(host, "WorldId", "world-B"); Identity(host, "RoomId", "room-B");
                host.SeatFor = delegate { seats++; return "p1"; }; SignedHandshake.AutoHostOn(host, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("rooms").Text("guest")
                    .Text("").Text("").Text("stable-player")
                    .Text(same ? "world-B" : "world-A").Text(same ? "room-B" : "room-A").Build()));
                host.Tick(0.01f);
                check(same ? "Multi-room: matching room identity admits the player"
                    : "Multi-room: stale join is rejected before colony admission",
                    same ? host.Active && seats == 1 : host.Reason == "room changed" && seats == 0,
                    "phase=" + host.Phase + " reason=" + host.Reason + " seated=" + seats);
            }
        }
        foreach (bool same in new[] { false, true })
        {
            var link = new ConnectionJourneyRegressionTests.Link(); int loads = 0;
            using (var guest = new NetSession(NetRole.Client, "rooms") { Diagnostic = true })
            {
                Identity(guest, "ExpectedWorldId", "world-A"); Identity(guest, "ExpectedRoomId", "room-A");
                guest.OnCityInfo = delegate { loads++; }; guest.JoinOn(link, 42);
                SignedHandshake.Welcome(guest, link.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(42).Text("host").I32(10).I32(20).I32(16).Text("p1").I32(1).I32(9)
                    .Text("world-A").Text(same ? "room-A" : "room-B").Build()));
                guest.Tick(0.01f);
                check(same ? "Multi-room: selected room loads and pins its identity"
                    : "Multi-room: changed room never starts loading another world",
                    same ? guest.Active && loads == 1 && Text(guest, "RoomId") == "room-A"
                        : guest.Reason == "room changed" && loads == 0 && !guest.Active,
                    "loads=" + loads + " phase=" + guest.Phase + " room=" + Text(guest, "RoomId"));
            }
        }
        foreach (bool same in new[] { false, true })
        {
            var link = new ConnectionJourneyRegressionTests.Link(); int seats = 0;
            using (var host = new NetSession(NetRole.Host, "rooms") { Diagnostic = true })
            {
                Identity(host, "RelayCode", "BBB234"); host.SeatFor = delegate { seats++; return "p1"; };
                SignedHandshake.AutoHostOn(host, link, 42);
                link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("rooms").Text("guest").Text("").Text("").Text("stable-player")
                    .Text("").Text("").Text(same ? "BBB234" : "AAA234").Build()));
                host.Tick(0.01f);
                check(same ? "Multi-room: a legacy lobby relay identity admits the correct opening"
                    : "Multi-room: even a legacy lobby Steam row cannot enter a replacement room",
                    same ? host.Active && seats == 1 : host.Reason == "room changed" && seats == 0,
                    "phase=" + host.Phase + " reason=" + host.Reason);
            }
        }
    }

    private static void Lobby(Action<string, bool, string> check)
    {
        var merge = typeof(MenuInject).GetMethod("MergeRoom", Hidden);
        var old = new NetLobby.Room { Name = "same name", Ip = "10.0.0.8", Port = 7777, Relay = "AAA234", Players = 8 };
        var fresh = new NetLobby.Room { Name = old.Name, Ip = old.Ip, Port = old.Port, Relay = "BBB234", Players = 1 };
        Identity(old, "RoomId", "old-room"); Identity(fresh, "RoomId", "new-room");
        var rows = new List<NetLobby.Room> { old }; merge.Invoke(null, new object[] { rows, fresh });
        check("Multi-room: stale full room cannot hide a new room at the same address",
            rows.Count == 2 && rows.Contains(fresh), "visible=" + rows.Count);
        var replica = new NetLobby.Room { Name = fresh.Name, Ip = "other route", Port = 7788, Relay = fresh.Relay, Players = 1 };
        Identity(replica, "RoomId", "new-room"); merge.Invoke(null, new object[] { rows, replica });
        check("Multi-room: one room advertised by two lobbies is shown once", rows.Count == 2, "visible=" + rows.Count);
        var legacyRoute = new NetLobby.Room
        {
            Name = "dual route", RoomId = "dual-room", WorldId = "dual-world",
            Ip = "10.0.0.10", Port = 7777, Relay = "CCC234",
        };
        var cloudflareRoute = new NetLobby.Room
        {
            Name = legacyRoute.Name, RoomId = legacyRoute.RoomId, WorldId = legacyRoute.WorldId,
            Code = "CFR123", SignalUrl = "wss://lobby.example.test/v1/rooms/CFR123/signal",
            Transport = "webrtc", Age = 99,
        };
        rows = new List<NetLobby.Room> { legacyRoute };
        merge.Invoke(null, new object[] { rows, cloudflareRoute });
        merge.Invoke(null, new object[] { rows, legacyRoute });
        check("Multi-room: a dual-listed room keeps Cloudflare signalling and its legacy fallback",
            rows.Count == 1 && rows[0].IsCloudflare && rows[0].Relay == "CCC234",
            "rows=" + rows.Count + " signal=" + rows[0].SignalUrl);
        var legacyA = new NetLobby.Room { Name = "legacy", Ip = "10.0.0.9", Port = 7777, Relay = "CCC234" };
        var legacyB = new NetLobby.Room { Name = legacyA.Name, Ip = legacyA.Ip, Port = legacyA.Port, Relay = "DDD234" };
        rows = new List<NetLobby.Room> { legacyA }; merge.Invoke(null, new object[] { rows, legacyB });
        check("Multi-room: legacy lobby entries with different relay codes stay separate", rows.Count == 2, "visible=" + rows.Count);
        var book = new NetDiscovery.PeerBook();
        book.Add(new NetDiscovery.Peer { Ip = "10.0.0.8", Port = 7777, Room = "A" }, 0f);
        book.Add(new NetDiscovery.Peer { Ip = "10.0.0.8", Port = 7778, Room = "B" }, 0f);
        check("Multi-room: LAN rooms on distinct ports of one host do not overwrite each other", book.Count == 2, "visible=" + book.Count);
        var wifi = new NetDiscovery.Peer { Ip = "192.168.1.8", Port = 8111, RoomId = "opening", WorldId = "world" };
        var vpn = new NetDiscovery.Peer { Ip = "26.5.4.3", Port = 8111, RoomId = wifi.RoomId, WorldId = wifi.WorldId };
        book.Clear(); book.Add(wifi, 0f); book.Add(vpn, 1f);
        string first = book.List()[0].Ip;
        List<string> routes = book.List()[0].Routes;
        book.Add(vpn, 3f); book.Add(wifi, 3f); book.Add(vpn, 4f);
        bool stable = book.Count == 1 && book.List()[0].Ip == first;
        book.Prune(3.5f + NetDiscovery.PeerTtlSeconds);
        check("Virtual LAN: one opening retains all adapter routes and prioritizes Radmin",
            stable && first == vpn.Ip && routes.Count == 2 && routes[0] == vpn.Ip
                && routes.Contains(wifi.Ip), "routes=" + string.Join(",", routes.ToArray()));
        check("Virtual LAN: one opening survives when its physical route expires",
            book.Count == 1 && book.List()[0].Routes.Count == 1 && book.List()[0].Ip == vpn.Ip,
            "stale route expired independently");
        var connectListener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient accepted = null;
        NetLink routeLink = null;
        try
        {
            connectListener.Start();
            int connectPort = ((IPEndPoint)connectListener.LocalEndpoint).Port;
            routeLink = NetLink.ConnectAny(new[] { "192.0.2.1", IPAddress.Loopback.ToString() }, connectPort, 150);
            Stopwatch elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < 3000 && (!routeLink.Connected || accepted == null))
            {
                if (accepted == null && connectListener.Pending()) accepted = connectListener.AcceptTcpClient();
                Thread.Sleep(5);
            }
            check("Virtual LAN: direct join falls through from an unreachable route to the reachable adapter",
                routeLink.Connected && routeLink.RemoteAddress == "127.0.0.1:" + connectPort
                    && routeLink.CandidateType == "lan-routes" && accepted != null,
                "connected=" + routeLink.Connected + " remote=" + routeLink.RemoteAddress
                    + " pending=" + connectListener.Pending() + " error=" + routeLink.LastError);
        }
        finally
        {
            if (routeLink != null) routeLink.Dispose();
            if (accepted != null) accepted.Close();
            connectListener.Stop();
        }
        var selectedRoute = new NetLobby.Room
        {
            Ip = "192.0.2.16", DirectRoutes = new List<string> { "26.5.4.3", "10.0.0.8", "192.0.2.16" }
        };
        List<string> orderedRoutes = NetPatches.DirectJoinRoutes("10.0.0.8", selectedRoute);
        check("Virtual LAN: a manually selected adapter is dialed before automatic route priority",
            orderedRoutes.Count == 3 && orderedRoutes[0] == "10.0.0.8"
                && orderedRoutes[1] == "26.5.4.3" && orderedRoutes[2] == selectedRoute.Ip,
            "routes=" + string.Join(",", orderedRoutes.ToArray()));
        var manyRoutes = new List<string> { "192.0.2.7" };
        for (int i = 1; i <= 12; i++) manyRoutes.Add("10.1.0." + i);
        List<string> boundedRoutes = NetPatches.DirectJoinRoutes("192.0.2.7", new NetLobby.Room
        {
            Ip = "192.0.2.7", DirectRoutes = manyRoutes
        });
        check("Virtual LAN: route fallback stays within the bounded join budget without dropping the selection",
            boundedRoutes.Count == 8 && boundedRoutes[0] == "192.0.2.7"
                && boundedRoutes.Distinct().Count() == boundedRoutes.Count,
            "routes=" + boundedRoutes.Count);
        NetDiscovery.Peer beacon;
        check("Multi-room: LAN discovery carries the selected world and opening",
            NetDiscovery.DecodeBeacon(NetDiscovery.EncodeBeacon("A", 7777, "city", 1, "world-A", "room-A"), out beacon)
                && beacon.WorldId == "world-A" && beacon.RoomId == "room-A", "beacon roundtrip");
        string beaconBuild = "0.26.12.15 3 BETA";
        NetDiscovery.Peer builtBeacon = null, legacyBeacon = null;
        var legacyFormat = new NetWriter().I32(0x49465A31).Text("A").I32(7777).Text("city")
            .I32(1).Text("world-A").Text("room-A").Build();
        check("Multi-room: LAN discovery carries the exact game build while still reading old beacons",
            NetDiscovery.DecodeBeacon(NetDiscovery.EncodeBeacon("A", 7777, "city", 1,
                    "world-A", "room-A", beaconBuild), out builtBeacon)
                && builtBeacon.GameBuild == beaconBuild
                && NetDiscovery.DecodeBeacon(legacyFormat, out legacyBeacon)
                && legacyBeacon.GameBuild == "",
            "current=" + (builtBeacon == null ? "missing" : builtBeacon.GameBuild)
                + " legacy=" + (legacyBeacon == null ? "missing" : legacyBeacon.GameBuild));
        NetMenuConfig.RememberRoom("76561198000000001", 7777, old);
        NetMenuConfig.RememberRoom("76561198000000001", 7777, fresh);
        check("Multi-room: choosing a new room replaces its Steam fallback and expected identity",
            NetMenuConfig.SelectedRoomFor("76561198000000001", 7777)?.RoomId == "new-room"
                && NetMenuConfig.SelectedRoomFor("76561198000000001", 7778) == null
                && NetMenuConfig.RelayFallbackFor("76561198000000001") == "BBB234", "route belongs to one selected room");
        NetMenuConfig.ClearLobbySelection();
    }

    private static void Lifecycle(Action<string, bool, string> check)
    {
        var saved = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(NetPatches).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) saved[field] = field.GetValue(null);
        var savedDecision = new Dictionary<FieldInfo, object>();
        foreach (FieldInfo field in typeof(DecisionPanel).GetFields(Hidden))
            if (!field.IsLiteral && !field.IsInitOnly) savedDecision[field] = field.GetValue(null);
        string oldPath = UnityEngine.Application.dataPath;
        object oldHeadquarters = Controllers.HqController.MainHeadquarter;
        FieldInfo hostHqProperty = typeof(NetHost).GetField("_hqProperty2", Hidden);
        object oldHostHqProperty = hostHqProperty.GetValue(null);
        string directory = Path.Combine(Path.GetTempPath(), "ifz-multi-room-" + Guid.NewGuid().ToString("N"));
        try
        {
            UnityEngine.Application.dataPath = Path.Combine(directory, "Game_Data");
            Set("_hosting", false); Set("_session", null);
            Set("_s", new MultiplayerSection { LobbyEnabled = false, HostIp = "10.0.0.9" });
            Set("_tradeCursor", "p1");
            BindingFlags menuFlags = BindingFlags.NonPublic | BindingFlags.Static;
            typeof(NetMenus).GetField("_tradeEscort", menuFlags).SetValue(null, 42);
            typeof(NetMenus).GetField("_tradeGiveText", menuFlags).SetValue(null, "37.5");
            Set("_purseSeen", true); Set("_food", 987); Set("_hasHq", true); Set("_syncSeeded", true);
            ((IList)Get("_carriedOps")).Add(new BuildingOp()); NetChat.Receive("old room chat");
            Call("Leave", "left by player", true, false);
            check("Multi-room: even an already closed room clears chat and command targets",
                NetChat.History.Count == 0 && (string)Get("_tradeCursor") == ""
                    && (int)typeof(NetMenus).GetField("_tradeEscort", menuFlags).GetValue(null) == 0
                    && (string)typeof(NetMenus).GetField("_tradeGiveText", menuFlags).GetValue(null) == "20",
                "chat=" + NetChat.History.Count + " target=" + Get("_tradeCursor"));
            check("Multi-room: leave discards stale building deltas and displayed stock",
                !(bool)Get("_syncSeeded") && ((IList)Get("_carriedOps")).Count == 0
                    && !(bool)Get("_purseSeen") && !(bool)Get("_hasHq") && NetPatches.FoodShown == 0,
                "seeded=" + Get("_syncSeeded") + " queued=" + ((IList)Get("_carriedOps")).Count);
            NetPeerRegistry.Reset(); NetBases.Reset(); NetPeerRegistry.StartHost("original", "original-host");
            NetPeerRegistry.DeactivateAll();
            var listener = new TcpListener(IPAddress.Any, 0); listener.Server.ExclusiveAddressUse = true; listener.Start();
            try
            {
                ((MultiplayerSection)Get("_s")).Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                object map = MapEssentials.Map.Coordinate;
                try
                {
                    MapEssentials.Map.Coordinate = new MapCoord { Tx = 10, Ty = 20, Zoom = 16 }; Call("HostRoom");
                    check("Multi-room: occupied port does not replace or activate the saved host identity",
                        !NetPatches.Hosting && !NetServer.Running && NetPeerRegistry.Of("p0")?.Key == "original-host"
                            && NetPeerRegistry.ActiveCount == 0, "host key=" + NetPeerRegistry.Of("p0")?.Key);
                }
                finally { MapEssentials.Map.Coordinate = map; }
            }
            finally { listener.Stop(); }
            object coordinate = MapEssentials.Map.Coordinate;
            try
            {
                var savedHeadquarters = new ExistingHeadquarters();
                savedHeadquarters.transform.position = new UnityEngine.Vector3(123f, 7f, -456f);
                Controllers.HqController.MainHeadquarter = savedHeadquarters;
                hostHqProperty.SetValue(null, null);
                NetWorld.Bind();
                NetBases.Reset();
                MapEssentials.Map.Coordinate = new MapCoord { Tx = 10, Ty = 20, Zoom = 16 };
                ((MultiplayerSection)Get("_s")).Port = 0;
                Call("HostRoom");
                NetBases.Base hostBase = NetBases.Of(NetPatches.CurrentSeat);
                check("Virtual LAN: opening a room uses the TCP listener without a directory or relay",
                    NetPatches.Hosting && NetServer.Running && NetServer.Port > 0 && (int)Get("_hostPort") == NetServer.Port
                    && (string)Get("_relayCode") == "" && ((IList)Get("_relaySeats")).Count == 0
                    && ((IList)Get("_lobbyLeases")).Count == 0 && Get("_lobbyReg") == null,
                    "hosting=" + NetPatches.Hosting + " relay seats=" + ((IList)Get("_relaySeats")).Count);
                check("Virtual LAN: opening an existing save registers the host's live headquarters before any guest joins",
                    hostBase != null && hostBase.Owner == NetPatches.CurrentSeat
                        && hostBase.X == 123f && hostBase.Z == -456f
                        && ReferenceEquals(hostBase.Structure, savedHeadquarters),
                    hostBase == null ? "host base is not registered" : hostBase.Key + " @ " + hostBase.X + "," + hostBase.Z);
            }
            finally
            {
                Call("Leave", "left by player", true, false);
                MapEssentials.Map.Coordinate = coordinate;
                Controllers.HqController.MainHeadquarter = oldHeadquarters;
                hostHqProperty.SetValue(null, oldHostHqProperty);
            }
            var activeLink = new ConnectionJourneyRegressionTests.Link();
            using (var active = new NetSession(NetRole.Host, "rooms") { Diagnostic = true })
            {
                active.HostOn(activeLink, 42); Set("_hosting", true); Set("_session", active);
                GameplayPersistence.NativeInitPostfix();
                check("Multi-room: a native world initialization closes the previous hosted room immediately",
                    !NetPatches.Hosting && activeLink.Disposed && Get("_session") == null,
                    "hosting=" + NetPatches.Hosting + " disposed=" + activeLink.Disposed);
            }
            Set("_session", null);
            Set("_hosting", true); NetPatches.RequestSession("host");
            check("Multi-room: repeated hosting explains the current room instead of silently queuing",
                NetPatches.PendingSession == null && NetPatches.NoticeLine().Contains("已经"),
                "pending=" + NetPatches.PendingSession + " notice=" + NetPatches.NoticeLine());
            string path = NetMenuConfig.ConfigPath(directory);
            Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, "{}");
            string changed = MenuInject.WriteConfig(new NetMenuConfig.Draft { Role = "host", RoomName = "other room" });
            check("Multi-room: an active room refuses configuration that pretends to switch rooms",
                changed != null && File.ReadAllText(path) == "{}", "refusal=" + changed);
            Set("_hosting", false); Set("_guestReadySent", false);
            var guestLink = new ConnectionJourneyRegressionTests.Link();
            using (var guest = new NetSession(NetRole.Client, "rooms") { Diagnostic = true })
            {
                Call("Wire", guest); Set("_session", guest);
                guest.OnCityInfo = delegate { Call("OnHostCityOffered", guest); };
                Action oldLoad = Commands.MenuConsoleCommandsHandler.OnLoad;
                Commands.MenuConsoleCommandsHandler.OnLoad = GameplayPersistence.NativeInitPostfix;
                guest.JoinOn(guestLink, 42);
                SignedHandshake.Welcome(guest, guestLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(42).Text("host").I32(10).I32(20).I32(16).Text("p1").I32(1).I32(9)
                    .Text("pinned-world").Text("pinned-room").Text("ABC234").Build()));
                try { guest.Tick(0.01f); }
                finally { Commands.MenuConsoleCommandsHandler.OnLoad = oldLoad; }
                check("Multi-room: native initialization of an offered host city keeps the guest connection",
                    guest.Active && !guestLink.Disposed && ReferenceEquals(Get("_session"), guest), "phase=" + guest.Phase);
                check("Multi-room: a manual Steam join learns only the current room relay from Welcome",
                    (string)Get("_joinRelayCode") == "ABC234", "relay=" + Get("_joinRelayCode"));
                NetChat.Receive("message in pinned room");
                Call("HandlePeerLeft", guest, "connection lost: interrupted");
                check("Multi-room: a transient reconnect keeps chat from the pinned room",
                    NetChat.History.Count == 1, "history=" + NetChat.History.Count);
                check("Multi-room: an interrupted guest retains its world and opening for reconnect",
                    (bool)Get("_reconnectAllowed") && (string)Get("_joinWorldId") == "pinned-world"
                        && (string)Get("_joinRoomId") == "pinned-room", "reconnect=" + Get("_reconnectAllowed"));
                var retryListener = new TcpListener(IPAddress.Loopback, 0); retryListener.Start();
                try
                {
                    var settings = (MultiplayerSection)Get("_s");
                    settings.HostIp = "127.0.0.1"; settings.Port = ((IPEndPoint)retryListener.LocalEndpoint).Port;
                    Call("JoinRoom");
                    var retry = (NetSession)Get("_session");
                    check("Multi-room: production joining stores private credentials under the local user profile",
                        retry != null && Path.GetFullPath(retry.IdentityDirectory) == Path.GetFullPath(Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IFZ.ModPack")),
                        "install directory must not own new private credentials");
                    check("Multi-room: the production reconnect carries its pinned identity into the new handshake",
                        retry != null && retry.ExpectedWorldId == "pinned-world" && retry.ExpectedRoomId == "pinned-room",
                        "expected=" + retry?.ExpectedRoomId);
                    string userDirectory = Path.Combine(directory, "user-profile");
                    File.WriteAllText(Path.Combine(directory, "IFZ.ModPack", "identities"), "installation cannot store credentials");
                    retry.IdentityDirectory = userDirectory;
                    string firstKey;
                    bool joined;
                    Commands.MenuConsoleCommandsHandler.OnLoad = GameplayPersistence.NativeInitPostfix;
                    try { joined = CompleteProductionHandshake(retryListener, retry, out firstKey); }
                    finally { Commands.MenuConsoleCommandsHandler.OnLoad = oldLoad; }
                    check("Multi-room: production joining completes a proved TCP handshake when installation credential storage is blocked",
                        joined && retry.Active && retry.IdentityCode.Length == 8,
                        "joined=" + joined + " phase=" + retry.Phase + " reason=" + retry.Reason);
                    Call("Leave", "could not reach peer: room changed", false, false);
                    check("Multi-room: replacement-room refusal stops automatic reconnect",
                        !(bool)Get("_reconnectAllowed") && (string)Get("_joinRoomId") == "", "retry stopped");
                    Call("JoinRoom");
                    var manual = (NetSession)Get("_session");
                    check("Multi-room: a bare address join installs native room confirmation",
                        typeof(NetSession).GetField("OnRoomInfo")?.GetValue(manual) is Action,
                        "an address alone must never silently choose another save");
                    manual.IdentityDirectory = userDirectory;
                    DecisionPanel.Reset();
                    DecisionRecoveryRegressionTests.Bind(new DecisionRecoveryRegressionTests.Popup());
                    string secondKey;
                    bool rejoined = CompleteProductionHandshake(retryListener, manual, out secondKey);
                    check("Multi-room: repeated production joining retains its proved key and reaches manual room confirmation",
                        rejoined && manual.AwaitingRoomApproval && firstKey == secondKey && !string.IsNullOrEmpty(firstKey),
                        "rejoined=" + rejoined + " sameKey=" + (firstKey == secondKey)
                            + " phase=" + manual.Phase + " reason=" + manual.Reason);
                    Call("Leave", "left by player", true, false);
                }
                finally { retryListener.Stop(); }
            }
        }
        finally
        {
            Call("Leave", "multi-room cleanup", true, false); NetCoop.ResetSaveState();
            DecisionPanel.Reset();
            foreach (var field in savedDecision) field.Key.SetValue(null, field.Value);
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            UnityEngine.Application.dataPath = oldPath;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static bool CompleteProductionHandshake(TcpListener listener, NetSession guest, out string key)
    {
        key = null;
        Stopwatch clock = Stopwatch.StartNew();
        while (!listener.Pending() && clock.ElapsedMilliseconds < 3000) Thread.Sleep(1);
        if (!listener.Pending()) return false;
        string proved = null;
        using (var host = new NetSession(NetRole.Host, (string)Call("ModVersion"))
            { Diagnostic = true, WorldId = "pinned-world", RoomId = "pinned-room", RelayCode = "ABC234" })
        {
            host.AuthenticatedSeatFor = delegate(string name, string legacy, string publicKey, string remote)
            { proved = publicKey; return "p1"; };
            host.SetCity(10, 20, 16);
            host.HostOn(NetLink.Accepted(listener.AcceptTcpClient()), 42);
            while (clock.ElapsedMilliseconds < 3000)
            {
                host.Tick(0.01f); guest.Tick(0.01f);
                if (host.Active && (guest.Active || guest.AwaitingRoomApproval)) { key = proved; return true; }
                if (host.Phase == NetPhase.Dropped || guest.Phase == NetPhase.Dropped) break;
                Thread.Sleep(1);
            }
            key = proved;
        }
        return false;
    }

    public sealed class MapCoord { public int Tx { get; set; } public int Ty { get; set; } public int Zoom { get; set; } }
    private static void WorldPersistence(Action<string, bool, string> check)
    {
        string directory = Path.Combine(Path.GetTempPath(), "ifz-world-identity-" + Guid.NewGuid().ToString("N"));
        try
        {
            NetCoop.ResetSaveState(); typeof(NetCoop).GetMethod("EnsureWorldId")?.Invoke(null, null);
            string a = JObject.Parse(NetCoop.CaptureSaveSnapshot()).Value<string>("WorldId");
            NetCoop.Save(directory); NetCoop.ResetSaveState(); NetCoop.Load(directory);
            string restored = JObject.Parse(NetCoop.CaptureSaveSnapshot()).Value<string>("WorldId");
            NetCoop.ResetSaveState(); typeof(NetCoop).GetMethod("EnsureWorldId")?.Invoke(null, null);
            string b = JObject.Parse(NetCoop.CaptureSaveSnapshot()).Value<string>("WorldId");
            check("Multi-room: same save restores world identity and a fresh world gets another",
                !string.IsNullOrEmpty(a) && restored == a && !string.IsNullOrEmpty(b) && b != a,
                "world=" + a + " restored=" + restored + " new=" + b);
        }
        finally { NetCoop.ResetSaveState(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
