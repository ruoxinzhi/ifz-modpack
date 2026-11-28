using System;
using System.Collections.Generic;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using IFZ.ModPack;

internal static class NetRegressionTests
{
    private sealed class Link : INetLink
    {
        public readonly Queue<NetMessage> Incoming = new Queue<NetMessage>();
        public readonly List<NetMessage> Sent = new List<NetMessage>();
        public bool Disposed;
        public int Ticks;
        public bool Connected { get { return !Disposed; } }
        public float RttMs { get { return 0f; } }
        public event Action<string> OnDropped;
        public void Send(NetMessage message) { Sent.Add(message); }
        public bool TryReceive(out NetMessage message)
        {
            message = Incoming.Count == 0 ? null : Incoming.Dequeue();
            return message != null;
        }
        public void Tick(float dt) { Ticks++; }
        public void OnPong(ushort id) { }
        public void Dispose() { Disposed = true; }
        public void Drop(string reason) { if (OnDropped != null) OnDropped(reason); }
    }

    private static FieldInfo Field(string name)
    {
        return typeof(NetPatches).GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
    }

    private static void Set(string name, object value) { Field(name).SetValue(null, value); }
    private static T Get<T>(string name) { return (T)Field(name).GetValue(null); }
    private static void Call(string name, params object[] args)
    {
        typeof(NetPatches).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
            .Invoke(null, args);
    }

    private static NetSession Host(Link link, string owner, bool wire)
    {
        NetSession session = new NetSession(NetRole.Host, "net-regression");
        session.SeatFor = delegate { return owner; };
        if (wire) Call("Wire", session);
        session.HostOn(link, 42);
        link.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
            .I32(NetSession.ProtoVersion).Text("net-regression").Text(owner)
            .Text("").Text("").Text(owner + "-key").Build()));
        return session;
    }

    private static int Moved(NetMessage message)
    {
        NetReader reader = new NetReader(message.Payload);
        reader.I32();
        return (int)reader.Var();
    }

    private static bool Has(List<NetMessage> messages, byte type)
    {
        for (int i = 0; i < messages.Count; i++) if (messages[i].Type == type) return true;
        return false;
    }

    public static void Run(Action<string, bool, string> check)
    {
        List<UnitSample> live = new List<UnitSample>
        {
            new UnitSample { Id = 1, Kind = 1, X = 1f, Count = 2 }
        };
        NetDelta sender = new NetDelta { Source = delegate { return live; } };
        sender.BuildDelta();
        for (int i = 1; i < 29; i++) sender.BuildDelta();
        live[0] = new UnitSample { Id = 1, Kind = 1, X = 8f, Count = 2 };
        check("网络回归：第30次压缩仍发送移动", Moved(sender.BuildDelta()) == 1, "期望1个移动单位");
        sender.Clear();
        sender.BuildDelta();
        live[0] = new UnitSample { Id = 1, Kind = 2, X = 12f, Count = 4 };
        live.Add(new UnitSample { Id = 2, X = 3f, Count = 1 });
        NetMessage snapshot = sender.BuildSnapshot();
        check("网络回归：私人快照不推进共享时钟", new NetReader(snapshot.Payload).I32() == 1, "仍在delta tick 1");
        check("网络回归：私人快照不吞已有客人的变化", Moved(sender.BuildDelta()) == 2, "移动和新增都应广播");
        sender.Clear();
        sender.MaxUnitsPerMessage = 1;
        sender.BuildDelta();
        for (int i = 1; i < 29; i++) sender.BuildDelta();
        live[0] = new UnitSample { Id = 1, X = 30f, Count = 2 };
        live[1] = new UnitSample { Id = 2, X = 40f, Count = 1 };
        check("网络回归：压缩不吞限额外更新", Moved(sender.BuildDelta()) == 1
            && Moved(sender.BuildDelta()) == 1, "连续两包各有一个变化");
        sender.Clear();
        NetDelta viewer = new NetDelta();
        viewer.ApplySnapshot(sender.BuildSnapshot());
        live.Clear();
        for (int i = 0; i < NetDelta.CompactEveryTicks; i++) viewer.ApplyDelta(sender.BuildDelta());
        check("网络回归：仅快照见过的死亡单位也清理", new List<int>(viewer.KnownIds).Count == 0, "无残留标记");

        Link byeLink = new Link();
        NetSession byeSession = Host(byeLink, "p1", false);
        byeSession.Tick(0.01f);
        string reason = "";
        byeSession.OnPeerLeft += delegate(string value) { reason = value; };
        byeLink.Incoming.Enqueue(new NetMessage(NetMsg.Bye, new NetWriter().Text("closing").Build()));
        byeLink.Drop("read: peer closed the stream");
        byeSession.Tick(0.01f);
        check("网络回归：Bye先于紧随的EOF分类", reason == "peer left: closing", reason);
        byeSession.Dispose();

        Link rejectedLink = new Link();
        NetSession rejected = new NetSession(NetRole.Host, "net-regression");
        int rejectedCommands = 0;
        rejected.OnCommand += delegate { rejectedCommands++; };
        rejected.HostOn(rejectedLink, 42);
        rejectedLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
            .I32(NetSession.ProtoVersion).Text("other-version").Text("guest").Build()));
        rejectedLink.Incoming.Enqueue(NetCmd.EncTruceSeat("p0", false, 901));
        rejected.Tick(0.01f);
        check("网络回归：握手拒绝后不再分派队列命令", rejected.Phase == NetPhase.Dropped
            && rejectedCommands == 0, "命令数=" + rejectedCommands);
        rejected.Dispose();

        Link callbackLink = new Link();
        NetSession callbackSession = Host(callbackLink, "p1", false);
        callbackSession.OnActivated += delegate { callbackSession.Dispose(); };
        bool callbackSafe = true;
        try { callbackSession.Tick(0.01f); }
        catch (NullReferenceException) { callbackSafe = false; }
        check("网络回归：激活回调关闭会话后安全结束收件", callbackSafe
            && callbackSession.Phase == NetPhase.Idle && callbackLink.Disposed,
            "回调可同步离房");
        callbackSession.Dispose();

        Link earlyLink = new Link();
        NetSession early = new NetSession(NetRole.Host, "net-regression");
        int earlyCommands = 0;
        early.OnCommand += delegate { earlyCommands++; };
        early.HostOn(earlyLink, 42);
        earlyLink.Incoming.Enqueue(NetCmd.EncTruceSeat("p0", false, 902));
        early.Tick(0.01f);
        check("网络回归：Welcome前不分派游戏命令", early.Phase == NetPhase.Handshaking
            && earlyCommands == 0, "命令数=" + earlyCommands);
        early.Dispose();

        Link repeatLink = new Link();
        NetSession repeat = Host(repeatLink, "p1", false);
        int activations = 0;
        repeat.OnActivated += delegate { activations++; };
        repeat.Tick(0.01f);
        repeatLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
            .I32(NetSession.ProtoVersion).Text("net-regression").Text("p1").Build()));
        repeat.Tick(0.01f);
        check("网络回归：活动会话忽略重复Hello", repeat.Active && activations == 1,
            "激活次数=" + activations);
        repeat.Dispose();

        Link cityLink = new Link();
        NetSession city = new NetSession(NetRole.Client, "net-regression");
        int cityActivations = 0;
        city.OnActivated += delegate { cityActivations++; };
        city.OnCityInfo += delegate { city.Dispose(); };
        city.JoinOn(cityLink, 0);
        cityLink.Incoming.Enqueue(new NetMessage(NetMsg.Welcome, new NetWriter()
            .I32(42).Text("host").I32(1).I32(2).I32(15).Text("p1").Build()));
        city.Tick(0.01f);
        check("网络回归：城市回调关闭后不重新激活", city.Phase == NetPhase.Idle
            && cityLink.Disposed && cityActivations == 0, "激活次数=" + cityActivations);

        TcpListener cleanupListener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient cleanupPeer = null;
        TcpClient cleanupAccepted = null;
        NetLink cleanupLink = null;
        ManualResetEvent cleanupDropped = new ManualResetEvent(false);
        try
        {
            cleanupListener.Start();
            int port = ((IPEndPoint)cleanupListener.LocalEndpoint).Port;
            cleanupPeer = new TcpClient();
            cleanupPeer.Connect(IPAddress.Loopback, port);
            cleanupAccepted = cleanupListener.AcceptTcpClient();
            cleanupLink = NetLink.Accepted(cleanupAccepted);
            cleanupLink.OnDropped += delegate { cleanupDropped.Set(); };
            cleanupPeer.Client.Shutdown(SocketShutdown.Send);
            bool sawDrop = cleanupDropped.WaitOne(2000);
            Socket cleanupSocket = cleanupAccepted.Client;
            cleanupLink.Dispose();
            check("网络回归：真实TCP掉线后Dispose释放socket", sawDrop
                && cleanupSocket.SafeHandle.IsClosed, "EOF后关闭本端句柄");
        }
        finally
        {
            if (cleanupLink != null) cleanupLink.Dispose();
            if (cleanupAccepted != null) cleanupAccepted.Close();
            if (cleanupPeer != null) cleanupPeer.Close();
            cleanupListener.Stop();
            cleanupDropped.Dispose();
        }

        float oldTime = UnityEngine.Time.unscaledTime;
        float oldDt = UnityEngine.Time.unscaledDeltaTime;
        MultiplayerSection oldSettings = Get<MultiplayerSection>("_s");
        try
        {
            Set("_s", new MultiplayerSection { HostIp = "127.0.0.1" });
            Set("_hosting", true);
            Set("_session", null);
            Get<List<NetSession>>("_hostSessions").Clear();
            NetRoom.Reset();
            NetPeerRegistry.Reset();
            NetBases.Reset();
            NetPact.Reset();
            NetPeerRegistry.Join("host", "host-key");
            NetPeer p1 = NetPeerRegistry.Join("guest1", "p1-key");
            NetPeer p2 = NetPeerRegistry.Join("guest2", "p2-key");
            Link first = new Link();
            Link second = new Link();
            NetSession s1 = Host(first, p1.Owner, true);
            NetSession s2 = Host(second, p2.Owner, true);
            Call("TrackHostSession", s1);
            Call("TrackHostSession", s2);
            Call("PumpSessions", 0.01f);
            check("网络回归：两个待握手连接都进入房间", s1.Active && s2.Active && NetRoom.Count == 2, "两名客人激活");
            check("网络回归：每连接每帧只泵一次", first.Ticks == 1 && second.Ticks == 1, "无重复tick");
            first.Sent.Clear();
            second.Sent.Clear();
            NetPact.SetTruce(p1.Owner, p2.Owner, false);
            s1.OnCommand(NetCmd.EncTruceSeat(p2.Owner, true, 900));
            check("网络回归：客人停战同步给所有连接", NetPact.TruceBetween(p1.Owner, p2.Owner)
                && Has(first.Sent, NetMsg.Roster) && Has(second.Sent, NetMsg.Roster), "双方收到roster");
            NetBases.Register("net-regression-base", p1.Owner, 1f, 1f, new object());
            NetPact.SetTruce(p1.Owner, "p0", false);
            Call("HandlePeerLeft", s1, "connection lost: test");
            check("网络回归：主连接掉线房间保持活动", NetPatches.SessionActive && NetRoom.Count == 1
                && ReferenceEquals(Get<NetSession>("_session"), s2), "保留第二连接");
            check("网络回归：掉线席位离线但保留基地停战", !p1.Active && NetBases.Of(p1.Owner) != null
                && !NetPact.TruceBetween(p1.Owner, "p0"), "宽限内关系数据保留");
            check("网络回归：掉线释放连接", first.Disposed, "已释放传输");
            NetCmd.RoomState roster = NetCmd.DecRoster(second.Sent.FindLast(m => m.Type == NetMsg.Roster).Payload);
            check("网络回归：广播席位明确离线", roster.Seats.Find(p => p.Owner == p1.Owner).Active == false, "wire Active=false");
            Call("HandlePeerLeft", s2, "peer left: closing");
            check("网络回归：最后客人退出仍可等待重连", NetPatches.SessionActive && NetRoom.Count == 0, "房主房间继续");
            UnityEngine.Time.unscaledTime += 91f;
            Call("ExpireAwaySeats");
            check("网络回归：空房间宽限到期清理", NetBases.Of(p1.Owner) == null
                && NetPact.TruceBetween(p1.Owner, "p0"), "基地关系均退役");
            Set("_autosaveClock", 0f);
            UnityEngine.Time.unscaledDeltaTime = 0.25f;
            Call("TickInner");
            check("网络回归：主机业务tick推进自动保存时钟", Get<float>("_autosaveClock") == 0.25f, "时钟从0推进");
            Call("Leave", "left by player", true);
            check("网络回归：离房清理全部host连接", Get<List<NetSession>>("_hostSessions").Count == 0
                && Get<float>("_autosaveClock") == 0f, "会话与计时清理");

            NetSession pending = new NetSession(NetRole.Client, "net-regression");
            Link pendingLink = new Link();
            pending.JoinOn(pendingLink, 42);
            Set("_session", pending);
            Set("_reconnectAllowed", true);
            Set("_reconnectTries", 2);
            Set("_reconnectAt", UnityEngine.Time.unscaledTime + 10f);
            Call("TickInner");
            check("网络回归：正在握手不误报重连成功", Get<bool>("_reconnectAllowed")
                && pending.Phase == NetPhase.Handshaking, "等待Welcome");
            Call("HandlePeerLeft", pending, "could not reach peer: handshake stalled");
            check("网络回归：重连失败保留尝试次数", Get<int>("_reconnectTries") == 2
                && Get<bool>("_reconnectAllowed"), "仍为第2次");
            Set("_reconnectTries", 3);
            Call("TickInner");
            check("网络回归：未活动时仍执行重连上限", !Get<bool>("_reconnectAllowed"), "第三次失败后终止");
            Set("_reconnectAllowed", true);
            Call("Leave", "left by player", true);
            check("网络回归：等待重连时主动退出可取消", !Get<bool>("_reconnectAllowed"), "无socket也能取消");
            NetSession graceful = new NetSession(NetRole.Client, "net-regression");
            graceful.JoinOn(new Link(), 42);
            Set("_session", graceful);
            Call("HandlePeerLeft", graceful, "peer left: closing");
            check("网络回归：对方主动离开不重连", !Get<bool>("_reconnectAllowed"), "不重试已关房间");
        }
        finally
        {
            Set("_hosting", false);
            NetSession current = Get<NetSession>("_session");
            if (current != null) current.Dispose();
            foreach (NetSession session in Get<List<NetSession>>("_hostSessions")) session.Dispose();
            Get<List<NetSession>>("_hostSessions").Clear();
            Get<Dictionary<string, float>>("_awaySeats").Clear();
            Set("_session", null);
            Set("_reconnectAllowed", false);
            Set("_s", oldSettings);
            Call("DrainMainThreadWork");
            NetRoom.Reset();
            NetPeerRegistry.Reset();
            NetBases.Reset();
            NetPact.Reset();
            UnityEngine.Time.unscaledTime = oldTime;
            UnityEngine.Time.unscaledDeltaTime = oldDt;
        }
    }
}
