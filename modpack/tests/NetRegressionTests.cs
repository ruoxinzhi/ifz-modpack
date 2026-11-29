using System;
using System.Collections.Generic;
using System.IO;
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

        Link malformedLink = new Link();
        NetSession malformed = new NetSession(NetRole.Host, "net-regression");
        int malformedSeatCalls = 0;
        malformed.SeatFor = delegate { malformedSeatCalls++; return "p1"; };
        malformed.HostOn(malformedLink, 42);
        malformedLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new byte[0]));
        bool malformedEscaped = false;
        try { malformed.Tick(0.01f); }
        catch (Exception) { malformedEscaped = true; }
        check("network regression: malformed Hello is contained and closes only its session",
            !malformedEscaped && malformed.Phase == NetPhase.Dropped && malformedSeatCalls == 0,
            "no parser exception may escape the network pump or allocate a seat");
        malformed.Dispose();

        Link missingIdentityLink = new Link();
        NetSession missingIdentity = new NetSession(NetRole.Host, "net-regression");
        int missingIdentitySeats = 0;
        missingIdentity.SeatFor = delegate { missingIdentitySeats++; return "p1"; };
        missingIdentity.HostOn(missingIdentityLink, 42);
        missingIdentityLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
            .I32(NetSession.ProtoVersion).Text("net-regression").Text("same-version-old-client").Build()));
        missingIdentity.Tick(0.01f);
        check("network regression: current-protocol Hello requires stable identity fields before seating",
            missingIdentity.Phase == NetPhase.Dropped && missingIdentitySeats == 0,
            "a current build cannot silently fall back to display-name ownership");
        missingIdentity.Dispose();

        bool shortStringRejected = false;
        try { new NetReader(new byte[] { 4, 0, 0, 0, (byte)'x' }).Text(); }
        catch (System.IO.EndOfStreamException) { shortStringRejected = true; }
        check("network regression: truncated wire strings are rejected instead of accepted partially",
            shortStringRejected, "the declared UTF-8 byte length must be present in full");
        bool oversizedVarRejected = false;
        try { new NetReader(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x10 }).Var(); }
        catch (System.IO.IOException) { oversizedVarRejected = true; }
        check("network regression: over-wide variable integers are rejected",
            oversizedVarRejected, "a uint32 varint cannot carry bits beyond its fifth byte");

        SteamLink malformedSteam = new SteamLink(77, false);
        byte[] firstChunk = new byte[] { 0, 0, 0, 9, 0, 0, 0, 2, NetMsg.Snapshot };
        byte[] mismatchedChunk = new byte[] { 0, 0, 0, 9, 0, 2, 0, 3, 0 };
        bool steamChunkEscaped = false;
        try
        {
            malformedSteam.Consume(firstChunk, firstChunk.Length);
            malformedSteam.Consume(mismatchedChunk, mismatchedChunk.Length);
        }
        catch (Exception) { steamChunkEscaped = true; }
        NetMessage malformedFrame;
        check("network regression: inconsistent Steam chunk metadata is rejected without throwing",
            !steamChunkEscaped && !malformedSteam.TryReceive(out malformedFrame),
            "a frame's chunk count cannot change between packets");
        malformedSteam.Dispose();

        SteamLink emptyFrameSteam = new SteamLink(78, false);
        byte[] emptyWorldReady = new byte[] { 0, 0, 0, 10, 0, 0, 0, 1, NetMsg.WorldReady };
        emptyFrameSteam.Consume(emptyWorldReady, emptyWorldReady.Length);
        NetMessage emptyFrame;
        bool deliveredEmptyFrame = emptyFrameSteam.TryReceive(out emptyFrame);
        check("network regression: Steam preserves the zero-payload WorldReady frame",
            deliveredEmptyFrame && emptyFrame.Type == NetMsg.WorldReady && emptyFrame.Payload.Length == 0,
            "the world-ready signal is a type-only frame and must request the post-load baseline");
        emptyFrameSteam.Dispose();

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

        Link delayedPumpLink = new Link();
        NetSession delayedPump = Host(delayedPumpLink, "p1", false);
        delayedPump.Tick(0.01f);
        delayedPumpLink.Incoming.Enqueue(NetMessage.Ping(77));
        delayedPump.Tick(NetSession.IdleTimeoutSec + 0.5f);
        check("network regression: already received heartbeat is drained before idle timeout",
            delayedPump.Active && delayedPumpLink.Sent.Exists(delegate(NetMessage m)
                { return m.Type == NetMsg.Pong; }),
            "a frame hitch cannot discard a queued peer heartbeat");
        delayedPump.Dispose();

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

        TcpListener floodListener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient floodPeer = null, floodAccepted = null;
        NetLink floodLink = null;
        ManualResetEvent floodDropped = new ManualResetEvent(false);
        try
        {
            floodListener.Start();
            floodPeer = new TcpClient();
            floodPeer.Connect(IPAddress.Loopback, ((IPEndPoint)floodListener.LocalEndpoint).Port);
            floodAccepted = floodListener.AcceptTcpClient();
            floodLink = NetLink.Accepted(floodAccepted);
            floodLink.OnDropped += delegate { floodDropped.Set(); };
            byte[] tiny = new byte[] { 0, 0, 0, 1, NetMsg.Ping };
            NetworkStream floodStream = floodPeer.GetStream();
            for (int i = 0; i < 2000; i++) floodStream.Write(tiny, 0, tiny.Length);
            bool bounded = floodDropped.WaitOne(3000);
            PropertyInfo queuedCountProperty = typeof(NetLink).GetProperty("QueuedMessageCount",
                BindingFlags.NonPublic | BindingFlags.Instance);
            int queuedCount = queuedCountProperty == null ? -1
                : (int)queuedCountProperty.GetValue(floodLink, null);
            int queueLimit = (int)(typeof(NetLink).GetField("MaxQueuedMessages",
                BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue() ?? 0);
            check("network regression: TCP receive queue is bounded against a peer flooding frames",
                bounded && queueLimit > 0 && queuedCount <= queueLimit,
                "overflow drops the link instead of retaining an unbounded message backlog");
        }
        finally
        {
            if (floodLink != null) floodLink.Dispose();
            if (floodAccepted != null) floodAccepted.Close();
            if (floodPeer != null) floodPeer.Close();
            floodListener.Stop();
            floodDropped.Dispose();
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
            MethodInfo rememberRoute = typeof(NetMenuConfig).GetMethod("RememberLobbyRoute");
            MethodInfo relayFallback = typeof(NetMenuConfig).GetMethod("RelayFallbackFor");
            string selectedSteam = "76561198000000077";
            string fallbackCode = "ABC234";
            bool routeApi = rememberRoute != null && relayFallback != null;
            string found = "", unrelated = "";
            if (routeApi)
            {
                rememberRoute.Invoke(null, new object[] { selectedSteam, fallbackCode });
                found = (string)relayFallback.Invoke(null, new object[] { selectedSteam });
                unrelated = (string)relayFallback.Invoke(null, new object[] { "76561198000000078" });
                Set("_s", new MultiplayerSection { HostIp = selectedSteam, Port = 7777 });
                NetSession failedSteam = new NetSession(NetRole.Client, "net-regression");
                failedSteam.JoinOn(new SteamLink(ulong.Parse(selectedSteam), false), 42);
                Set("_session", failedSteam);
                Call("HandlePeerLeft", failedSteam, "could not reach peer: handshake stalled");
            }
            MultiplayerSection afterFallback = Get<MultiplayerSection>("_s");
            check("network regression: failed lobby Steam handshake retries through that room's relay",
                routeApi && found == fallbackCode && unrelated == "" && afterFallback != null
                    && afterFallback.HostIp == fallbackCode && Get<bool>("_reconnectAllowed"),
                "do not repeat a dead Steam route when the selected room advertises a relay");
            if (rememberRoute != null) rememberRoute.Invoke(null, new object[] { selectedSteam, null });
            NetSession fallbackSession = Get<NetSession>("_session");
            if (fallbackSession != null) fallbackSession.Dispose();
            Set("_session", null);
            Set("_reconnectAllowed", false);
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

        // ---- 大厅节点列表：远端下发的东西一律从严，坏一条丢一条，坏一份整份放弃 ----
        check("网络回归：正常节点地址原样接受",
            NetServers.Normalize("http://host.noblehost.cc:30811") == "http://host.noblehost.cc:30811"
            && NetServers.Normalize("  https://au3.nodaroo.fun:25927/  ") == "https://au3.nodaroo.fun:25927"
            && NetServers.Normalize("http://de3.nodaroo.fun") == "http://de3.nodaroo.fun",
            "尾斜杠与空白要归一化，缺端口也要能用");
        check("网络回归：非 http 协议一律拒绝",
            NetServers.Normalize("ftp://host.noblehost.cc") == null
            && NetServers.Normalize("javascript:alert(1)") == null
            && NetServers.Normalize("host.noblehost.cc:30811") == null
            && NetServers.Normalize("//host.noblehost.cc") == null,
            "只认 http/https 绝对地址");
        check("网络回归：外来域名一律拒绝",
            NetServers.Normalize("http://evil.example:30811") == null
            && NetServers.Normalize("http://noblehost.cc.evil.test") == null
            && NetServers.Normalize("http://1.2.3.4:30811") == null
            && NetServers.Normalize("http://nodaroo.fun.evil.test:1") == null,
            "伪装成后缀的域名（noblehost.cc.evil.test）不能通过");
        check("网络回归：路径、用户信息与查询串一律拒绝",
            NetServers.Normalize("http://host.noblehost.cc:30811/api") == null
            && NetServers.Normalize("http://a:b@host.noblehost.cc:30811") == null
            && NetServers.Normalize("http://host.noblehost.cc:30811?x=1") == null
            && NetServers.Normalize("http://host.noblehost.cc:30811#f") == null,
            "接口地址是拼出来的，不能让一条地址跳出主机范围");
        check("网络回归：端口必须是 1..65535",
            NetServers.Normalize("http://host.noblehost.cc:0") == null
            && NetServers.Normalize("http://host.noblehost.cc:70000") == null
            && NetServers.Normalize("http://host.noblehost.cc:8o") == null,
            "非法端口会让 BuildApi 拼出不存在的地址");

        List<string> parsed = NetServers.ParseServers(
            "{\"ok\":true,\"servers\":[\"http://host.noblehost.cc:30811\","
            + "\"http://evil.example:1\",\"http://de3.nodaroo.fun:28068\","
            + "\"http://host.noblehost.cc:30811\",42,null]}");
        check("网络回归：下发列表只留合格的、去重、保序",
            parsed.Count == 2 && parsed[0] == "http://host.noblehost.cc:30811"
            && parsed[1] == "http://de3.nodaroo.fun:28068",
            "坏一条丢一条，不能因为一条坏就整份不要");
        check("网络回归：坏 JSON 整份放弃",
            NetServers.ParseServers("not json").Count == 0
            && NetServers.ParseServers("{\"ok\":false}").Count == 0
            && NetServers.ParseServers("{\"servers\":\"http://host.noblehost.cc\"}").Count == 0
            && NetServers.ParseServers("").Count == 0,
            "结构不对就当没拿到，回退缓存");
        List<string> many = new List<string>();
        for (int i = 0; i < 20; i++) many.Add("\"http://n" + i + ".nodaroo.fun:1\"");
        check("网络回归：下发条数有上限",
            NetServers.ParseServers("{\"servers\":[" + string.Join(",", many) + "]}").Count
                == NetServers.MaxCount,
            "一份被塞满的列表不该把每台都拨一遍");

        check("网络回归：内置兜底来自唯一那份地址常量",
            NetServers.Builtin().Count >= 1
            && NetServers.Builtin()[0] == NetServers.Bootstrap()
            && NetServers.OwnDomain(NetServers.Bootstrap()),
            "内置地址自己也得过白名单，否则离线时一个都用不了");
        check("网络回归：缓存过期后不再代表现状",
            NetServers.CacheUsableSeconds > NetServers.RefreshAfterSeconds
            && NetServers.RefreshAfterSeconds >= 60,
            "缓存要能救急，但不能把一台早就下线的机器一直当成活的");

        // 缓存往返：磁盘上的列表要能被认出来并优先于内置常量（否则每次启动都要重新问，
        // 而问的那一下正好落在玩家点「开房」的时刻）。
        string tmpDir = Path.Combine(Path.GetTempPath(),
            "ifz-servers-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpDir);
            string cfgPath = Path.Combine(tmpDir, "modpack.json");
            string cachePath = NetServers.CachePath(cfgPath);
            check("网络回归：缓存和配置放同一个目录",
                Path.GetDirectoryName(cachePath) == tmpDir
                && Path.GetFileName(cachePath) == "lobby-servers.json", cachePath);
            long stamp = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            File.WriteAllText(cachePath,
                "{\"urls\":[\"http://cached.nodaroo.fun:1\",\"http://evil.test:1\"],"
                + "\"fetched_at\":" + stamp + "}");
            NetServers.Reset();
            List<string> fromDisk = NetServers.Resolve(cachePath);
            check("网络回归：缓存里的列表优先于内置，且重新过一遍校验",
                fromDisk.Count == 1 && fromDisk[0] == "http://cached.nodaroo.fun:1",
                string.Join(",", fromDisk.ToArray()));
        }
        finally
        {
            NetServers.Reset();
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); }
            catch (Exception) { }
        }
    }
}
