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
        public bool HasPendingMessages { get { return Incoming.Count > 0; } }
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
        if (wire) { SignedHandshake.PrepareNativeWorld(); Call("Wire", session); }
        session.AuthenticatedSeatFor = delegate { return owner; };
        SignedHandshake.AutoHostOn(session, link, 42);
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

    private static bool RosterReportsWar(Link link, string first, string second, bool atWar)
    {
        NetMessage message = link.Sent.FindLast(m => m.Type == NetMsg.Roster);
        if (message == null) return false;
        NetCmd.RoomState room = NetCmd.DecRoster(message.Payload);
        bool hasPair = room.Pacts.Contains(first + "|" + second) || room.Pacts.Contains(second + "|" + first);
        return room.Seats.Exists(peer => peer.Owner == first) && room.Seats.Exists(peer => peer.Owner == second)
            && hasPair == atWar;
    }

    private static void FeedSteamFrame(SteamLink link, uint frameId, int totalBytes)
    {
        int chunkSize = SteamBridge.ChunkBytes;
        int chunks = (totalBytes + chunkSize - 1) / chunkSize;
        for (int i = 0; i < chunks; i++)
        {
            int offset = i * chunkSize;
            int take = Math.Min(chunkSize, totalBytes - offset);
            byte[] packet = new byte[SteamLink.ChunkHeader + take];
            packet[0] = (byte)(frameId >> 24);
            packet[1] = (byte)(frameId >> 16);
            packet[2] = (byte)(frameId >> 8);
            packet[3] = (byte)frameId;
            packet[4] = (byte)(i >> 8);
            packet[5] = (byte)i;
            packet[6] = (byte)(chunks >> 8);
            packet[7] = (byte)chunks;
            for (int j = 0; j < 8; j++) packet[8 + j] = (byte)(link.ConnectionEpoch >> ((7 - j) * 8));
            if (offset == 0) packet[SteamLink.ChunkHeader] = NetMsg.Snapshot;
            link.Consume(packet, packet.Length);
        }
    }

    private static byte[] EpochPacket(SteamLink link, byte[] legacy)
    {
        byte[] packet = new byte[legacy.Length + 8];
        Buffer.BlockCopy(legacy, 0, packet, 0, 8);
        for (int j = 0; j < 8; j++) packet[8 + j] = (byte)(link.ConnectionEpoch >> ((7 - j) * 8));
        Buffer.BlockCopy(legacy, 8, packet, SteamLink.ChunkHeader, legacy.Length - 8);
        return packet;
    }

    public static void Run(Action<string, bool, string> check)
    {
        check("Network regression: retired Altara remains ignored from stale server lists",
            NetServers.Normalize("http://sg-sgp05.altare.global:26475") == null
            && NetServers.Normalize("http://sg-sgp12.tryaltare.ai:26475") == null
            && !NetLobby.DefaultUrl.Contains("altare.global")
            && NetServers.ParseServers("{\"servers\":[\"http://host.noblehost.cc:30811\","
                + "\"http://sg-sgp05.altare.global:26475\","
                + "\"http://sg-sgp12.tryaltare.ai:26475\"]}").Count == 1,
            "stale node lists must not send players back to the disabled host");
        RegressionLifecycle.OpenNetworkWork();
        SharedFrameAllocation(check);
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

        Link previousProtocolLink = new Link();
        NetSession previousProtocol = new NetSession(NetRole.Host, "net-regression");
        int previousProtocolSeats = 0;
        previousProtocol.SeatFor = delegate { previousProtocolSeats++; return "p1"; };
        previousProtocol.HostOn(previousProtocolLink, 42);
        previousProtocolLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
            .I32(NetSession.ProtoVersion - 1).Text("net-regression").Text("pre-wave-lifecycle-build").Build()));
        previousProtocol.Tick(0.01f);
        check("network regression: a peer predating proved colony identity is rejected before seating",
            previousProtocol.Phase == NetPhase.Dropped && previousProtocolSeats == 0,
            "Saved colony identity proof requires the previous protocol even within mod version 1.3.6");
        previousProtocol.Dispose();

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
        byte[] firstChunk = EpochPacket(malformedSteam, new byte[] { 0, 0, 0, 9, 0, 0, 0, 2, NetMsg.Snapshot });
        byte[] mismatchedChunk = EpochPacket(malformedSteam, new byte[] { 0, 0, 0, 9, 0, 2, 0, 3, 0 });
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
        byte[] emptyWorldReady = EpochPacket(emptyFrameSteam, new byte[] { 0, 0, 0, 10, 0, 0, 0, 1, NetMsg.WorldReady });
        emptyFrameSteam.Consume(emptyWorldReady, emptyWorldReady.Length);
        NetMessage emptyFrame;
        bool deliveredEmptyFrame = emptyFrameSteam.TryReceive(out emptyFrame);
        check("network regression: Steam preserves the zero-payload WorldReady frame",
            deliveredEmptyFrame && emptyFrame.Type == NetMsg.WorldReady && emptyFrame.Payload.Length == 0,
            "the world-ready signal is a type-only frame and must request the post-load baseline");
        emptyFrameSteam.Dispose();

        SteamLink closedSteamQueue = new SteamLink(80, false);
        byte[] queuedSteamPing = EpochPacket(closedSteamQueue, new byte[] { 0, 0, 0, 1, 0, 0, 0, 1, NetMsg.Ping });
        closedSteamQueue.Consume(queuedSteamPing, queuedSteamPing.Length);
        closedSteamQueue.MarkClosed("steam peer silent");
        closedSteamQueue.Dispose();
        check("network regression: disposing an already-closed Steam link releases queued frames",
            !closedSteamQueue.HasPendingMessages && closedSteamQueue.QueuedMessageBytes == 0
                && closedSteamQueue.BufferedBytes == 0,
            "closed links must not pin completed payloads in SteamP2P's link table");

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

        Link burstLink = new Link();
        NetSession burstSession = Host(burstLink, "p1", false);
        burstSession.Tick(0.01f);
        burstLink.Sent.Clear();
        for (int i = 0; i < 200; i++) burstLink.Incoming.Enqueue(NetMessage.Ping((ushort)i));
        burstSession.Tick(0.01f);
        int firstPump = burstLink.Sent.Count;
        int pendingAfterFirstPump = burstLink.Incoming.Count;
        check("network regression: a receive burst cannot consume an unbounded game frame",
            firstPump > 0 && firstPump <= 32 && pendingAfterFirstPump > 0,
            "processed=" + firstPump + " pending=" + pendingAfterFirstPump);
        for (int i = 0; i < 16 && burstLink.Incoming.Count > 0; i++)
            burstSession.Tick(0.01f);
        check("network regression: budgeted receive pumping eventually drains the backlog",
            burstSession.Active && burstLink.Incoming.Count == 0 && burstLink.Sent.Count == 200,
            "processed=" + burstLink.Sent.Count + " pending=" + burstLink.Incoming.Count);
        burstSession.Dispose();

        Link delayedByeLink = new Link();
        NetSession delayedBye = Host(delayedByeLink, "p1", false);
        delayedBye.Tick(0.01f);
        string delayedByeReason = "";
        delayedBye.OnPeerLeft += delegate(string value) { delayedByeReason = value; };
        for (int i = 0; i < 80; i++) delayedByeLink.Incoming.Enqueue(NetMessage.Ping((ushort)i));
        delayedByeLink.Incoming.Enqueue(new NetMessage(NetMsg.Bye,
            new NetWriter().Text("closing after queued traffic").Build()));
        delayedByeLink.Drop("read: peer closed the stream");
        delayedBye.Tick(0.01f);
        bool failureWasDeferred = delayedBye.Active && delayedByeLink.HasPendingMessages;
        for (int i = 0; i < 8 && delayedBye.Active; i++) delayedBye.Tick(0.01f);
        check("network regression: a frame budget does not discard a queued graceful Bye",
            failureWasDeferred && delayedBye.Phase == NetPhase.Dropped
                && delayedByeReason == "peer left: closing after queued traffic",
            "drain the bounded backlog over later frames before classifying EOF as an abrupt drop");
        delayedBye.Dispose();

        Link cityLink = new Link();
        NetSession city = new NetSession(NetRole.Client, "net-regression");
        int cityActivations = 0;
        city.OnActivated += delegate { cityActivations++; };
        city.OnCityInfo += delegate { city.Dispose(); };
        city.JoinOn(cityLink, 0);
        SignedHandshake.Welcome(city, cityLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
            .I32(42).Text("host").I32(1).I32(2).I32(15).Text("p1").Build()));
        city.Tick(0.01f);
        check("网络回归：城市回调关闭后不重新激活", city.Phase == NetPhase.Idle
            && cityLink.Disposed && cityActivations == 0, "激活次数=" + cityActivations);

        var savingLink = new Link();
        using (var saving = new NetSession(NetRole.Client, "net-regression") { Diagnostic = true })
        {
            saving.JoinOn(savingLink, 42);
            SignedHandshake.Welcome(saving, savingLink.Incoming, new NetMessage(NetMsg.Welcome, new NetWriter()
                .I32(42).Text("host").I32(0).I32(0).I32(0).Text("p1").Build()));
            saving.Tick(.01f);
            savingLink.Incoming.Enqueue(NetSession.EncSaveNotice(true)); saving.Tick(.01f);
            saving.Tick(25f);
            bool survived = saving.Active;
            savingLink.Incoming.Enqueue(NetSession.EncSaveNotice(false)); saving.Tick(.01f);
            saving.Tick(NetSession.IdleTimeoutSec + 1f);
            check("Host save: a guest survives a long announced save and resumes the normal idle limit",
                survived && saving.Phase == NetPhase.Dropped, "survived=" + survived + " phase=" + saving.Phase);
        }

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
            Socket cleanupSocket = cleanupAccepted.Client;
            cleanupPeer.Client.Shutdown(SocketShutdown.Send);
            bool sawDrop = cleanupDropped.WaitOne(2000);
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
            try
            {
                for (int i = 0; i < 2000; i++) floodStream.Write(tiny, 0, tiny.Length);
            }
            catch (IOException) { }
            catch (SocketException) { }
            PropertyInfo queuedCountProperty = typeof(NetLink).GetProperty("QueuedMessageCount",
                BindingFlags.NonPublic | BindingFlags.Instance);
            int queueLimit = (int)(typeof(NetLink).GetField("MaxQueuedMessages",
                BindingFlags.NonPublic | BindingFlags.Static)?.GetRawConstantValue() ?? 0);
            SpinWait.SpinUntil(() => !floodLink.Connected
                || queuedCountProperty != null
                    && (int)queuedCountProperty.GetValue(floodLink, null) >= queueLimit, 3000);
            int queuedCount = queuedCountProperty == null ? -1
                : (int)queuedCountProperty.GetValue(floodLink, null);
            bool dropped = floodDropped.WaitOne(150);
            check("network regression: TCP receive queue is bounded against a peer flooding frames",
                floodLink.Connected && !dropped && queueLimit > 0 && queuedCount == queueLimit,
                "a full inbox pauses its reader and lets TCP backpressure hold the peer without dropping the link");
        }
        finally
        {
            if (floodLink != null) floodLink.Dispose();
            if (floodAccepted != null) floodAccepted.Close();
            if (floodPeer != null) floodPeer.Close();
            floodListener.Stop();
            floodDropped.Dispose();
        }

        TcpListener byteListener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient bytePeer = null, byteAccepted = null;
        NetLink byteLink = null;
        ManualResetEvent byteDropped = new ManualResetEvent(false);
        try
        {
            byteListener.Start();
            bytePeer = new TcpClient();
            bytePeer.Connect(IPAddress.Loopback, ((IPEndPoint)byteListener.LocalEndpoint).Port);
            byteAccepted = byteListener.AcceptTcpClient();
            byteLink = NetLink.Accepted(byteAccepted);
            byteLink.OnDropped += delegate { byteDropped.Set(); };

            int frameBytes = NetLink.MaxFrameBytes;
            byte[] header = new byte[NetLink.HeaderBytes];
            header[0] = (byte)(frameBytes >> 24);
            header[1] = (byte)(frameBytes >> 16);
            header[2] = (byte)(frameBytes >> 8);
            header[3] = (byte)frameBytes;
            header[4] = NetMsg.Snapshot;
            byte[] maximumPayload = new byte[frameBytes - 1];
            NetworkStream stream = bytePeer.GetStream();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    stream.Write(header, 0, header.Length);
                    stream.Write(maximumPayload, 0, maximumPayload.Length);
                }
            }
            catch (IOException) { }
            catch (SocketException) { }

            PropertyInfo queuedBytesProperty = typeof(NetLink).GetProperty("QueuedMessageBytes",
                BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo byteLimitField = typeof(NetLink).GetField("MaxQueuedMessageBytes",
                BindingFlags.NonPublic | BindingFlags.Static);
            int byteLimit = byteLimitField == null ? 0 : (int)byteLimitField.GetRawConstantValue();
            SpinWait.SpinUntil(() => !byteLink.Connected
                || queuedBytesProperty != null
                    && (int)queuedBytesProperty.GetValue(byteLink, null) >= byteLimit, 5000);
            int queuedBytes = queuedBytesProperty == null ? -1
                : (int)queuedBytesProperty.GetValue(byteLink, null);
            bool dropped = byteDropped.WaitOne(150);
            check("network regression: TCP inbox has a byte budget for maximum-size frames",
                byteLink.Connected && !dropped && byteLimit >= frameBytes && queuedBytes == byteLimit,
                "the third full frame waits for capacity instead of exceeding the per-link budget or dropping; queued="
                + queuedBytes + "/" + byteLimit);
        }
        finally
        {
            if (byteLink != null) byteLink.Dispose();
            if (byteAccepted != null) byteAccepted.Close();
            if (bytePeer != null) bytePeer.Close();
            byteListener.Stop();
            byteDropped.Dispose();
        }

        SteamLink steamByteLink = new SteamLink(79, false);
        FeedSteamFrame(steamByteLink, 1, NetLink.MaxFrameBytes);
        FeedSteamFrame(steamByteLink, 2, NetLink.MaxFrameBytes);
        FeedSteamFrame(steamByteLink, 3, NetLink.MaxFrameBytes);
        check("network regression: Steam reassembly and inbox share a bounded memory budget",
            !steamByteLink.Connected,
            "a third maximum frame must close the peer before queued plus partial assembly bytes exceed 16 MiB");
        steamByteLink.Dispose();

        TcpListener slowListener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient slowPeer = null, slowAccepted = null;
        NetLink slowLink = null;
        ManualResetEvent slowDone = new ManualResetEvent(false);
        ManualResetEvent slowDropped = new ManualResetEvent(false);
        Thread slowProducer = null;
        bool producerReturned = false, peerDropped = false;
        try
        {
            slowListener.Start();
            slowPeer = new TcpClient();
            slowPeer.ReceiveBufferSize = 4096;
            slowPeer.Connect(IPAddress.Loopback, ((IPEndPoint)slowListener.LocalEndpoint).Port);
            slowAccepted = slowListener.AcceptTcpClient();
            slowAccepted.SendBufferSize = 8192;
            slowLink = NetLink.Accepted(slowAccepted);
            slowLink.OnDropped += delegate { slowDropped.Set(); };
            byte[] bulk = new byte[1024 * 1024];
            slowProducer = new Thread(new ThreadStart(delegate
            {
                for (int i = 0; i < 64; i++)
                    slowLink.Send(new NetMessage(NetMsg.Chat, bulk));
                slowDone.Set();
            }));
            slowProducer.IsBackground = true;
            slowProducer.Start();
            producerReturned = slowDone.WaitOne(1500);
            peerDropped = slowDropped.WaitOne(50);
            bool stillConnected = slowLink.Connected;
            PropertyInfo outboundCountProperty = typeof(NetLink).GetProperty("QueuedOutboundBytes",
                BindingFlags.NonPublic | BindingFlags.Instance);
            FieldInfo outboundLimitField = typeof(NetLink).GetField("MaxQueuedOutboundBytes",
                BindingFlags.NonPublic | BindingFlags.Static);
            int outboundBytes = outboundCountProperty == null ? -1
                : (int)outboundCountProperty.GetValue(slowLink, null);
            int outboundLimit = outboundLimitField == null ? 0
                : (int)outboundLimitField.GetRawConstantValue();
            check("network regression: a stalled TCP reader cannot block game-thread sends",
                producerReturned && peerDropped && !stillConnected
                    && outboundBytes >= 0 && outboundLimit > 0 && outboundBytes <= outboundLimit,
                "returned=" + producerReturned + " dropped=" + peerDropped + " connected=" + stillConnected
                    + " queued=" + outboundBytes + "/" + outboundLimit);
        }
        finally
        {
            if (slowLink != null) slowLink.Dispose();
            if (slowProducer != null) slowProducer.Join(1000);
            if (slowAccepted != null) slowAccepted.Close();
            if (slowPeer != null) slowPeer.Close();
            slowListener.Stop();
            slowDone.Dispose();
            slowDropped.Dispose();
        }

        TcpListener fullQueueListener = new TcpListener(IPAddress.Loopback, 0);
        TcpClient fullQueuePeer = null, fullQueueAccepted = null;
        NetLink fullQueueLink = null;
        try
        {
            fullQueueListener.Start();
            fullQueuePeer = new TcpClient();
            fullQueuePeer.Connect(IPAddress.Loopback, ((IPEndPoint)fullQueueListener.LocalEndpoint).Port);
            fullQueueAccepted = fullQueueListener.AcceptTcpClient();
            fullQueueLink = NetLink.Accepted(fullQueueAccepted);
            typeof(NetLink).GetField("_queuedOutboundBytes", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(fullQueueLink, NetLink.MaxQueuedOutboundBytes);
            typeof(NetLink).GetField("_queuedOutboundFrames", BindingFlags.NonPublic | BindingFlags.Instance)
                .SetValue(fullQueueLink, 1);
            byte[] maximumPayload = new byte[NetLink.MaxFrameBytes - 1];
            NetMessage maximumMessage = new NetMessage(NetMsg.Chat, maximumPayload);
            long before = GC.GetAllocatedBytesForCurrentThread();
            fullQueueLink.Send(maximumMessage);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            check("network regression: a full outbound queue rejects before copying another maximum frame",
                !fullQueueLink.Connected && allocated <= 512 * 1024,
                "queue admission should fail before an 8 MiB frame copy; allocated=" + allocated);
        }
        finally
        {
            if (fullQueueLink != null) fullQueueLink.Dispose();
            if (fullQueueAccepted != null) fullQueueAccepted.Close();
            if (fullQueuePeer != null) fullQueuePeer.Close();
            fullQueueListener.Stop();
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
            NetPeer latePeer = NetPeerRegistry.Join("late guest", "late-key");
            using (var late = Host(new Link(), latePeer.Owner, true))
            {
                Call("TrackHostSession", late);
                FullAuditBaselineFlowRegressionTests.NativeGroupPacing(check, () => late.Tick(0.01f));
                check("网络回归：传输首份名单时另一位客人完成握手", late.Active && NetRoom.Count == 3, "seats=" + NetRoom.Count);
                Call("HandlePeerLeft", late, "peer left: closing");
            }
            first.Sent.Clear();
            second.Sent.Clear();
            NetPact.SetTruce(p1.Owner, p2.Owner, false);
            first.Incoming.Enqueue(NetCmd.EncTruceSeat(p2.Owner, true, 899));
            Call("PumpSessions", 0.01f);
            NetMessage refused = first.Sent.FindLast(m => m.Type == NetMsg.CmdResult);
            NetReader refusal = refused == null ? null : new NetReader(refused.Payload);
            check("网络回归：世界基线完成前拒绝停战且不广播关系变化",
                !s1.WorldSynchronized && refusal != null && refusal.U16() == 899 && !refusal.Bool()
                    && !string.IsNullOrEmpty(refusal.Text()) && !NetPact.TruceBetween(p1.Owner, p2.Owner)
                    && !Has(first.Sent, NetMsg.Roster) && !Has(second.Sent, NetMsg.Roster),
                "明确拒绝未同步命令，关系保持交战");
            first.Incoming.Enqueue(new NetMessage(NetMsg.WorldReady, new byte[0]));
            second.Incoming.Enqueue(new NetMessage(NetMsg.WorldReady, new byte[0]));
            for (int tick = 0; tick < 1000 && s1.Active && s2.Active
                && (!s1.WorldSynchronized || !s2.WorldSynchronized); tick++) Call("PumpSessions", 0f);
            check("网络回归：双方通过真实WorldReady完成基线后才能提交命令",
                s1.WorldSynchronized && s2.WorldSynchronized
                    && Has(first.Sent, NetMsg.BaselineReady) && Has(second.Sent, NetMsg.BaselineReady)
                    && RosterReportsWar(first, p1.Owner, p2.Owner, true)
                    && RosterReportsWar(second, p1.Owner, p2.Owner, true),
                "两名客人先收到交战关系和基线完成标记");
            first.Sent.Clear();
            second.Sent.Clear();
            first.Incoming.Enqueue(NetCmd.EncTruceSeat(p2.Owner, true, 900));
            Call("PumpSessions", 0f);
            check("网络回归：客人停战同步给所有连接", NetPact.TruceBetween(p1.Owner, p2.Owner)
                && RosterReportsWar(first, p1.Owner, p2.Owner, false)
                && RosterReportsWar(second, p1.Owner, p2.Owner, false), "双方收到包含实际停战关系的roster");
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
            check("网络回归：宽限结束释放重连计时但保留离线殖民地", NetBases.Of(p1.Owner) != null
                && !NetPact.TruceBetween(p1.Owner, "p0")
                && !Get<Dictionary<string, float>>("_awaySeats").ContainsKey(p1.Owner),
                "离线玩家保留原总部和关系，不占同时在线名额");
            UnityEngine.Time.unscaledDeltaTime = 0.25f;
            Call("TickInner");
            check("网络回归：没有客人时房主世界仍正常推进",
                NetPatches.Hosting && NetPatches.SessionActive, "等待客人不结束本局");
            Call("Leave", "left by player", true, false);
            check("网络回归：离房清理全部host连接", Get<List<NetSession>>("_hostSessions").Count == 0
                && !NetPatches.Hosting && !NetPatches.SessionActive, "会话与房间清理");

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
            Call("Leave", "left by player", true, false);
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
                    && afterFallback.HostIp == selectedSteam && Get<bool>("_reconnectAllowed")
                    && Get<string>("_joinRelayCode") == fallbackCode && Get<bool>("_retryRelayNext"),
                "switch only the next dial, preserving the selected Steam target");
            Call("Leave", "left by player", true, false);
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
            && NetServers.Normalize("http://mc.yqst.top:31037") == "http://mc.yqst.top:31037"
            && NetServers.Normalize("http://har.yqst.top:31037") == "http://har.yqst.top:31037",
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
        check("网络回归：仅接受已登记的新大厅裸 IPv4 地址",
            NetServers.Normalize("http://5.175.222.202:31037") == "http://5.175.222.202:31037"
            && NetServers.Normalize("http://5.175.222.202:31038") == null
            && NetServers.Normalize("http://5.175.222.203:31037") == null,
            "必须精确匹配新节点 IP 和面板分配端口，不能放开任意 IP");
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
            + "\"http://host.noblehost.cc:30811\",\"http://5.175.222.202:31037\","
            + "\"http://5.175.222.203:31037\",42,null]}");
        check("网络回归：下发列表保留登记的 IP、去重保序并丢弃其他 IP",
            parsed.Count == 2 && parsed[0] == "http://host.noblehost.cc:30811"
            && parsed[1] == "http://5.175.222.202:31037",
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
                "{\"urls\":[\"http://cached.nodaroo.fun:1\",\"http://evil.test:1\",\"http://de3.nodaroo.fun:28068\"],"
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

    private static void SharedFrameAllocation(Action<string, bool, string> check)
    {
        TcpListener listener = null;
        TcpClient peer = null, accepted = null;
        NetLink link = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            peer = new TcpClient();
            peer.Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            accepted = listener.AcceptTcpClient();
            link = NetLink.Accepted(accepted);
            peer.ReceiveTimeout = 3000;
            var stream = peer.GetStream();
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            object gate = typeof(NetLink).GetField("_outboxGate", fields).GetValue(link);
            lock (gate)
            {
                for (int i = 0; i < 40; i++)
                    link.Send(new NetMessage(NetMsg.Delta, new byte[] { (byte)i }));
                link.Send(new NetMessage(NetMsg.BaselineReady, null));
                for (ushort i = 0; i < 9; i++) link.Send(NetMessage.Ping(i));
            }
            bool ordered = true;
            for (int i = 0; i < 50; i++)
            {
                var frame = new byte[5];
                stream.ReadExactly(frame);
                int size = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(frame, 0)) - 1;
                var payload = new byte[size];
                stream.ReadExactly(payload);
                if (i < 8 || i == 9)
                    ordered &= frame[4] == NetMsg.Ping && size == 2 && BitConverter.ToUInt16(payload, 0) == (i == 9 ? 8 : i);
                else if (i == 49) ordered &= frame[4] == NetMsg.BaselineReady && size == 0;
                else ordered &= frame[4] == NetMsg.Delta && size == 1 && payload[0] == (i == 8 ? 0 : i - 9);
            }
            SpinWait.SpinUntil(() => link.QueuedOutboundBytes == 0, 1500);
            int reserved = (int)typeof(NetLink).GetField("_queuedOutboundFrames", fields).GetValue(link);
            check("Broadcast transport: coalesced frames keep burst order, empty marker and release every reservation",
                ordered && reserved == 0 && link.QueuedOutboundBytes == 0, "ordered=" + ordered + " reserved=" + reserved);
            var message = new NetMessage(NetMsg.Delta, new byte[512 * 1024]);
            message.Payload[0] = 91;
            message.Payload[message.Payload.Length - 1] = 92;
            long before = GC.GetAllocatedBytesForCurrentThread();
            link.Send(message);
            link.Send(message);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            check("Broadcast transport: queuing the same large message does not copy its payload per send",
                link.Connected && allocated < 64 * 1024, "allocated=" + allocated);
            link.Send(new NetMessage(NetMsg.BaselineReady, null));
            byte[] wire = new byte[(message.Payload.Length + 5) * 2];
            stream.ReadExactly(wire);
            bool exact = true;
            for (int off = 0; off < wire.Length; off += message.Payload.Length + 5)
                exact &= IPAddress.NetworkToHostOrder(BitConverter.ToInt32(wire, off)) == message.Payload.Length + 1
                    && wire[off + 4] == NetMsg.Delta
                    && wire.AsSpan(off + 5, message.Payload.Length).SequenceEqual(message.Payload);
            check("Broadcast transport: consecutive large frames preserve both type bytes and payloads",
                exact, "first type=" + wire[4]);
        }
        finally
        {
            if (link != null) link.Dispose();
            else if (accepted != null) accepted.Close();
            if (peer != null) peer.Close();
            if (listener != null) listener.Stop();
        }
    }
}
