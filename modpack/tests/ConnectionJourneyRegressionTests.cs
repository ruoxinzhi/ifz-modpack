using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using IFZ.ModPack;

internal static class ConnectionJourneyRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static void Set(string name, object value) { typeof(NetPatches).GetField(name, Hidden).SetValue(null, value); }
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }
    internal sealed class Link : INetLink
    {
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>();
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Disposed;
        public bool Connected { get { return !Disposed; } }
        public bool HasPendingMessages { get { return Incoming.Count > 0; } }
        public float RttMs { get { return 0; } }
        public event Action<string> OnDropped { add { } remove { } }
        public void Send(NetMessage message) { Sent.Add(message); }
        public bool TryReceive(out NetMessage message)
        { message = Incoming.Count == 0 ? null : Incoming.Dequeue(); return message != null; }
        public void Tick(float dt) { }
        public void OnPong(ushort id) { }
        public void Dispose() { Disposed = true; }
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        string oldPath = UnityEngine.Application.dataPath, oldPersistent = UnityEngine.Application.persistentDataPath;
        string directory = Path.Combine(Path.GetTempPath(), "ifz-connect-journey-" + Guid.NewGuid().ToString("N"));
        var saved = new Dictionary<FieldInfo, object>();
        foreach (string name in new[] { "_s", "_session", "_hosting", "_reconnectAllowed", "_pendingSession" })
        { FieldInfo field = typeof(NetPatches).GetField(name, Hidden); saved[field] = field.GetValue(null); }
        List<string> oldBans = NetAdmin.Keys(); bool oldStarted = ZenjectExtensions.Installers.GameInitializer.IsGameStarted;
        try
        {
            UnityEngine.Application.dataPath = Path.Combine(directory, "Game_Data");
            UnityEngine.Application.persistentDataPath = directory;
            Directory.CreateDirectory(UnityEngine.Application.dataPath);
            Set("_session", null); Set("_hosting", false); Set("_reconnectAllowed", false);
            Set("_s", new MultiplayerSection { PlayerName = "旅途玩家" });
            NetPatches.RequestSession("host"); Call("Leave", "left by player", true, false);
            check("联机全流程：尚未进图时取消开房不会在下一次进图偷偷开房",
                NetPatches.PendingSession == null, "cancel must also clear requests that have no socket yet");
            using (var pending = new NetSession(NetRole.Client, "journey"))
            {
                Set("_session", pending);
                check("联机全流程：异步连接准备期间可见取消入口且不提前取得世界权限",
                    NetPatches.ConnectionPending && !NetPatches.SessionActive,
                    "the joining UI must track pending work independently of gameplay authority");
                Call("Leave", "left by player", true, false);
                check("联机全流程：取消准备中的加入后恢复未联机状态",
                    !NetPatches.ConnectionPending && !NetPatches.SessionActive, "the pending session cannot survive cancellation");
            }

            var namedLink = new Link();
            using (var guest = new NetSession(NetRole.Client, "journey") { Diagnostic = true, ClientKey = "journey-name" })
            {
                Call("Wire", guest); guest.JoinOn(namedLink, 42); guest.Tick(0.01f);
                NetMessage hello = namedLink.Sent.Find(m => m.Type == NetMsg.Hello);
                var reader = new NetReader(hello.Payload); reader.I32(); reader.Text();
                check("联机全流程：玩家填写的名字实际进入握手和房间名单", reader.Text() == "旅途玩家",
                    "the configured player must not be shown as survivor");
            }
            NetAdmin.Reset(); NetAdmin.Ban("76561198000000919", "banned guest");
            Set("_hosting", true);
            var baselineLink = new Link();
            SignedHandshake.PrepareNativeWorld();
            using (var host = new NetSession(NetRole.Host, "journey") { Diagnostic = true })
            {
                Call("Wire", host); host.SeatFor = delegate { return "p1"; };
                host.AuthenticatedSeatFor = delegate { return "p1"; };
                SignedHandshake.AutoHostOn(host, baselineLink, 42);
                baselineLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("journey").Text("baseline guest")
                    .Text("").Text("").Text("journey-baseline").Build()));
                host.Tick(0.01f);
                check("联机全流程：房主不在客人地图就绪前抢发世界基线",
                    host.Active && !baselineLink.Sent.Exists(m => m.Type == NetMsg.Snapshot || m.Type == NetMsg.BaselineReady),
                    "early state can arrive late and falsely finish a later world load");
                baselineLink.Sent.Clear();
                baselineLink.Incoming.Enqueue(new NetMessage(NetMsg.WorldReady, new byte[0])); host.Tick(0.01f);
                for (int tick = 0; tick < 1000 && host.SendingBaseline && host.Active; tick++) host.Tick(0f);
                int end = baselineLink.Sent.FindIndex(m => m.Type == NetMsg.BaselineReady);
                check("联机全流程：房主按顺序发完名单世界和资源后才确认基线完成",
                    host.Active && host.WorldSynchronized && !host.SendingBaseline
                    && end > 0 && end == baselineLink.Sent.Count - 1
                    && baselineLink.Sent.Exists(m => m.Type == NetMsg.Roster)
                    && !baselineLink.Sent.Exists(m => m.Type == NetMsg.Snapshot)
                    && baselineLink.Sent.Exists(m => m.Type == NetMsg.SlowState)
                    && baselineLink.Sent.Exists(m => m.Type == NetMsg.GameplayState),
                    "baselineEnd=" + end + " messages=" + baselineLink.Sent.Count);
            }
            var bannedLink = new Link(); int seated = 0;
            using (var host = new NetSession(NetRole.Host, "journey") { Diagnostic = true })
            {
                Call("Wire", host); host.OnActivated = null;
                host.SeatFor = delegate { seated++; return "p1"; };
                host.HostOn(bannedLink, 42);
                bannedLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("journey").Text("renamed banned guest")
                    .Text("").Text("76561198000000919").Text("other-id").Build()));
                host.Tick(0.01f);
                check("联机全流程：封禁名单在正式入房链路生效且在分配殖民地之前拒绝",
                    host.Phase == NetPhase.Dropped && seated == 0 && host.Reason == "banned",
                    "phase=" + host.Phase + " seated=" + seated);
            }

            Set("_hosting", false); ZenjectExtensions.Installers.GameInitializer.IsGameStarted = false;
            Commands.MenuConsoleCommandsHandler.ThrowOnLoad = true;
            var loadLink = new Link(); int activated = 0;
            using (var guest = new NetSession(NetRole.Client, "journey") { Diagnostic = true })
            {
                Call("Wire", guest); guest.OnActivated = delegate { activated++; };
                guest.OnCityInfo += delegate { Call("OnHostCityOffered", guest); };
                Set("_session", guest); guest.JoinOn(loadLink, 0);
                SignedHandshake.Welcome(guest, loadLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(42).Text("host").I32(100).I32(200).I32(15).Text("p1").I32(1).I32(9).Build()));
                guest.Tick(0.01f);
                check("联机全流程：房主地图加载请求失败不能继续显示已联机",
                    activated == 0 && !guest.Active && !NetPatches.SessionActive,
                    "activation=" + activated + " phase=" + guest.Phase);
            }
            Commands.MenuConsoleCommandsHandler.ThrowOnLoad = false;
            Set("_session", null); Set("_hosting", false);
            Set("_s", new MultiplayerSection { HostIp = "76561198000000123" });
            Call("JoinRoom");
            check("联机全流程：Steam不可用时Steam号不会被当作TCP主机地址",
                typeof(NetPatches).GetField("_session", Hidden).GetValue(null) == null,
                "an unavailable Steam route must offer relay instead of dialing a numeric DNS name");
            Call("Leave", "left by player", true, false);

            var resumeLink = new Link();
            using (var guest = new NetSession(NetRole.Client, "journey") { Diagnostic = true })
            {
                guest.JoinOn(resumeLink, 42);
                Set("_session", guest); Set("_reconnectAllowed", true);
                SignedHandshake.Welcome(guest, resumeLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(42).Text("host").I32(0).I32(0).I32(0).Text("p1").I32(1).I32(9).Build()));
                guest.Tick(0.01f); Call("ServiceReconnect");
                bool waitsForWorld = (bool)typeof(NetPatches).GetField("_reconnectAllowed", Hidden).GetValue(null);
                resumeLink.Incoming.Enqueue(new NetMessage(NetMsg.BaselineReady, new byte[0])); guest.Tick(0.01f);
                check("联机全流程：本地图就绪前的旧基线结束包不能提前解除等待",
                    !guest.WorldSynchronized, "only the baseline requested after WorldReady can finish joining");
                guest.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0])); Call("ServiceReconnect");
                bool waitsForBaseline = (bool)typeof(NetPatches).GetField("_reconnectAllowed", Hidden).GetValue(null);
                resumeLink.Incoming.Enqueue(new NetMessage(22, new byte[0])); guest.Tick(0.01f); Call("ServiceReconnect");
                check("联机全流程：重连成功必须等本地图就绪并收到房主完整基线结束确认",
                    waitsForWorld && waitsForBaseline
                    && !(bool)typeof(NetPatches).GetField("_reconnectAllowed", Hidden).GetValue(null),
                    "handshakeWait=" + waitsForWorld + " baselineWait=" + waitsForBaseline);
            }
            Call("Leave", "left by player", true, false);
            var kickedLink = new Link();
            using (var guest = new NetSession(NetRole.Client, "journey") { Diagnostic = true })
            {
                Call("Wire", guest); guest.OnActivated = null;
                guest.JoinOn(kickedLink, 42); Set("_session", guest);
                SignedHandshake.Welcome(guest, kickedLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                    .I32(42).Text("host").I32(0).I32(0).I32(0).Text("p1").I32(1).I32(9).Build()));
                guest.Tick(0.01f); Set("_reconnectAllowed", true);
                kickedLink.Incoming.Enqueue(new NetMessage(NetMsg.Bye, new NetWriter().Text("removed by host").Build()));
                guest.Tick(0.01f); Call("DrainMainThreadWork");
                check("联机全流程：被房主移出后不会再自动闯回房间",
                    !(bool)typeof(NetPatches).GetField("_reconnectAllowed", Hidden).GetValue(null)
                    && !NetPatches.SessionActive, "a graceful removal is not a transport failure");
            }
            GracefulTcp(check, false); GracefulTcp(check, true); GracefulTcp(check, false, true);
            RelayReservation(check);
            LazyRelayReservation(check);
        }
        finally
        {
            Commands.MenuConsoleCommandsHandler.ThrowOnLoad = false;
            Call("Leave", "journey test cleanup", true, false); Call("DrainMainThreadWork");
            NetAdmin.Reset();
            foreach (string key in oldBans)
                if (key.StartsWith("steam:")) NetAdmin.Ban(key.Substring(6), ""); else NetAdmin.Ban("", key.Substring(5));
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            UnityEngine.Application.dataPath = oldPath; UnityEngine.Application.persistentDataPath = oldPersistent;
            ZenjectExtensions.Installers.GameInitializer.IsGameStarted = oldStarted;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private sealed class GateStream : NetworkStream
    {
        public readonly ManualResetEvent Entered = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        public GateStream(Socket socket) : base(socket, false) { }
        public override void Write(byte[] buffer, int offset, int count)
        { Entered.Set(); if (!Release.WaitOne(4000)) throw new IOException("test writer gate timed out"); base.Write(buffer, offset, count); }
    }

    private static void RelayReservation(Action<string, bool, string> check)
    {
        var seats = (IList)typeof(NetPatches).GetField("_relaySeats", Hidden).GetValue(null);
        object[] previous = new object[seats.Count]; seats.CopyTo(previous, 0); seats.Clear();
        Type seatType = typeof(NetPatches).GetNestedType("RelaySeat", BindingFlags.NonPublic);
        var link = new NetLink(); link.Dispose();
        object seat = Activator.CreateInstance(seatType, true);
        seatType.GetField("Link").SetValue(seat, link);
        seatType.GetField("Url").SetValue(seat, "http://127.0.0.1:1");
        seatType.GetField("Bound").SetValue(seat, true);
        seats.Add(seat); Set("_hosting", true);
        try
        {
            Call("ServiceRelayHosts");
            check("联机全流程：客人正常离开后其失效中转隧道进入补位重建",
                seatType.GetField("Link").GetValue(seat) == null
                && !(bool)seatType.GetField("Bound").GetValue(seat),
                "a disposed bound link may have no LastError but still needs replacement");
        }
        finally
        {
            seats.Clear(); foreach (object old in previous) seats.Add(old); Set("_hosting", false);
        }
    }

    private static void LazyRelayReservation(Action<string, bool, string> check)
    {
        var seats = (IList)typeof(NetPatches).GetField("_relaySeats", Hidden).GetValue(null);
        object[] previous = new object[seats.Count]; seats.CopyTo(previous, 0); seats.Clear();
        FieldInfo overrideField = typeof(MenuInject).GetField("_lobbyUrlOverride", Hidden);
        object previousOverride = overrideField.GetValue(null);
        const string url = "http://127.0.0.1:1";
        try
        {
            overrideField.SetValue(null, new List<string> { url });
            Set("_relayCode", "");
            Call("OpenRelay");
            Type seatType = typeof(NetPatches).GetNestedType("RelaySeat", BindingFlags.NonPublic);
            bool probedOnce = seats.Count == 1
                && (string)seatType.GetField("Url").GetValue(seats[0]) == url
                && seatType.GetField("Link").GetValue(seats[0]) == null;
            seats.Clear();
            MethodInfo expand = typeof(NetPatches).GetMethod("EnsureRelaySeats", Hidden);
            if (expand != null) expand.Invoke(null, new object[] { url });
            bool expanded = seats.Count == 7;
            check("Relay reservation: one reachable lobby expands from one probe to its seven-seat group",
                probedOnce && expanded, "probed=" + probedOnce + " group=" + seats.Count);
        }
        finally
        {
            try { Call("CloseRelay", true); } catch (Exception) { }
            seats.Clear(); foreach (object old in previous) seats.Add(old);
            overrideField.SetValue(null, previousOverride);
        }
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 3000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (!condition()) { if (watch.ElapsedMilliseconds >= timeoutMs) return false; Thread.Sleep(1); }
        return true;
    }

    private static void GracefulTcp(Action<string, bool, string> check, bool reject, bool relay = false)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0); GateStream blocked = null;
        NetLink hostLink = null; NetSession host = null, guest = null; TcpClient accepted = null;
        var seats = (IList)typeof(NetPatches).GetField("_relaySeats", Hidden).GetValue(null);
        object[] previous = new object[seats.Count]; seats.CopyTo(previous, 0);
        try
        {
            listener.Start(); var client = new TcpClient(); client.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            accepted = listener.AcceptTcpClient(); hostLink = NetLink.Accepted(accepted);
            blocked = new GateStream(accepted.Client);
            typeof(NetLink).GetField("_stream", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(hostLink, blocked);
            hostLink.Send(NetMessage.Ping(61)); bool writerHeld = blocked.Entered.WaitOne(2000);
            host = new NetSession(NetRole.Host, "journey-tcp") { Diagnostic = true };
            guest = new NetSession(NetRole.Client, reject ? "different-build" : "journey-tcp")
            { Diagnostic = true, ClientKey = "journey-tcp-guest" };
            SignedHandshake.HostOn(host, hostLink, 42);
            guest.IdentityDirectory = SignedHandshake.DirectoryFor("journey-tcp-guest");
            guest.JoinOn(NetLink.Accepted(client), 42);
            string reason = ""; guest.OnPeerLeft += delegate(string why) { reason = why; };
            guest.Tick(0.01f); bool helloArrived = WaitUntil(() => hostLink.HasPendingMessages);
            host.Tick(0.01f);
            if (!reject) host.Dispose();
            if (relay)
            {
                seats.Clear();
                Type seatType = typeof(NetPatches).GetNestedType("RelaySeat", BindingFlags.NonPublic);
                object seat = Activator.CreateInstance(seatType, true);
                seatType.GetField("Link").SetValue(seat, hostLink);
                seatType.GetField("Url").SetValue(seat, "http://127.0.0.1:1");
                seatType.GetField("Bound").SetValue(seat, true);
                seats.Add(seat); Set("_hosting", true); Call("ServiceRelayHosts");
            }
            blocked.Release.Set();
            bool finished = WaitUntil(() => { guest.Tick(0.01f); return guest.Phase == NetPhase.Dropped; });
            check(relay ? "联机全流程：中转空位重建不能截断旧连接尚未发出的离开通知"
                         : reject ? "联机全流程：真实TCP握手拒绝先送达具体原因再关连接"
                         : "联机全流程：真实TCP主动关房先送达离开通知而不是触发自动重连",
                writerHeld && helloArrived && finished && reason.StartsWith("peer left: ")
                    && reason.Contains(reject ? "version mismatch" : "closing"), reason);
        }
        finally
        {
            if (blocked != null) blocked.Release.Set();
            if (host != null) host.Dispose(); if (guest != null) guest.Dispose();
            if (hostLink != null) hostLink.Dispose(); if (accepted != null) accepted.Close(); listener.Stop();
            if (relay) { seats.Clear(); foreach (object old in previous) seats.Add(old); Set("_hosting", false); }
        }
    }
}
