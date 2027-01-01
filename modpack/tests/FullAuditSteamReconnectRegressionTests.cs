using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using IFZ.ModPack;

internal static class FullAuditSteamReconnectRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly FieldInfo Window = typeof(SteamP2P).GetField("_window", Hidden);
    private static readonly FieldInfo PacketsLeft = typeof(SteamP2P).GetField("_packetsLeft", Hidden);
    private sealed class Packet
    {
        public ulong Sender;
        public byte[] Bytes;
    }
    private sealed class Endpoint
    {
        public ulong Id;
        public readonly Queue<Packet> Incoming = new Queue<Packet>();
        public readonly Dictionary<ulong, SteamLink> Links = new Dictionary<ulong, SteamLink>();
        public readonly Dictionary<ulong, SteamLink> Candidates = new Dictionary<ulong, SteamLink>();
        public readonly List<SteamLink> Pending = new List<SteamLink>();
        public readonly List<Packet> Sent = new List<Packet>();
        public int NativeCloses;
        public object PollWindow;
        public int Remaining;
    }
    private static Endpoint Current;
    private static Endpoint Host, Guest;
    public static Steamworks.CSteamID Id() { return new Steamworks.CSteamID(Current.Id); }
    public static bool Available(out uint size, int channel)
    { size = Current.Incoming.Count == 0 ? 0u : (uint)Current.Incoming.Peek().Bytes.Length; return size > 0; }
    public static bool Read(byte[] bytes, uint count, out uint size, out Steamworks.CSteamID sender, int channel)
    {
        size = 0; sender = default(Steamworks.CSteamID);
        if (Current.Incoming.Count == 0) return false;
        Packet packet = Current.Incoming.Dequeue();
        if (packet.Bytes.Length > count) return false;
        Buffer.BlockCopy(packet.Bytes, 0, bytes, 0, packet.Bytes.Length);
        size = (uint)packet.Bytes.Length; sender = new Steamworks.CSteamID(packet.Sender); return true;
    }
    public static bool Close(Steamworks.CSteamID id) { Current.NativeCloses++; return true; }
    private static IDictionary Map(string name)
    {
        FieldInfo field = typeof(SteamP2P).GetField(name, Hidden);
        return field == null ? null : (IDictionary)field.GetValue(null);
    }
    private static void CopyIn(string name, Dictionary<ulong, SteamLink> values)
    { IDictionary map = Map(name); if (map == null) return; map.Clear(); foreach (var pair in values) map[pair.Key] = pair.Value; }
    private static void CopyOut(string name, Dictionary<ulong, SteamLink> values)
    { IDictionary map = Map(name); if (map == null) return; values.Clear(); foreach (DictionaryEntry pair in map) values[(ulong)pair.Key] = (SteamLink)pair.Value; }
    private static void At(Endpoint endpoint, Action action)
    {
        Current = endpoint; CopyIn("Links", endpoint.Links); CopyIn("Candidates", endpoint.Candidates);
        // Separate processes do not share a frame budget, even when both enter
        // the same Unity phase before either reaches the next one.
        Window.SetValue(null, endpoint.PollWindow);
        PacketsLeft.SetValue(null, endpoint.Remaining);
        var pending = (List<SteamLink>)typeof(SteamP2P).GetField("Pending", Hidden).GetValue(null);
        pending.Clear(); pending.AddRange(endpoint.Pending);
        try { action(); }
        finally
        {
            CopyOut("Links", endpoint.Links); CopyOut("Candidates", endpoint.Candidates);
            endpoint.Pending.Clear(); endpoint.Pending.AddRange(pending);
            endpoint.PollWindow = Window.GetValue(null);
            endpoint.Remaining = (int)PacketsLeft.GetValue(null);
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        CompletePackets(check);
        bool running = Steamworks.SteamAPI.Running; var sender = Steamworks.SteamNetworking.SendPacket;
        var accept = SteamP2P.AcceptIncoming; var peers = NetPeerRegistry.Snapshot();
        var bridge = new Dictionary<FieldInfo, object>();
        var savedLinks = new Dictionary<ulong, SteamLink>(); CopyOut("Links", savedLinks);
        var savedCandidates = new Dictionary<ulong, SteamLink>(); CopyOut("Candidates", savedCandidates);
        object savedWindow = Window.GetValue(null), savedRemaining = PacketsLeft.GetValue(null);
        var pending = (List<SteamLink>)typeof(SteamP2P).GetField("Pending", Hidden).GetValue(null);
        var savedPending = new List<SteamLink>(pending);
        Host = new Endpoint { Id = 76561198000002001UL }; Guest = new Endpoint { Id = 76561198000002002UL };
        var hosts = new List<NetSession>(); NetSession first = null, reconnect = null; NetSession original = null;
        var owners = new Dictionary<string, NetSession>();
        try
        {
            Steamworks.SteamAPI.Running = true; SteamBridge.Rebond(); bool ready = SteamBridge.Available;
            foreach (string name in new[] { "_getSteamId", "_isAvailable", "_read", "_close" })
            { FieldInfo field = typeof(SteamBridge).GetField(name, Hidden); bridge[field] = field.GetValue(null); }
            typeof(SteamBridge).GetField("_getSteamId", Hidden).SetValue(null, typeof(FullAuditSteamReconnectRegressionTests).GetMethod("Id"));
            typeof(SteamBridge).GetField("_isAvailable", Hidden).SetValue(null, typeof(FullAuditSteamReconnectRegressionTests).GetMethod("Available"));
            typeof(SteamBridge).GetField("_read", Hidden).SetValue(null, typeof(FullAuditSteamReconnectRegressionTests).GetMethod("Read"));
            typeof(SteamBridge).GetField("_close", Hidden).SetValue(null, typeof(FullAuditSteamReconnectRegressionTests).GetMethod("Close"));
            Steamworks.SteamNetworking.SendPacket = (remote, bytes, count, mode, channel) =>
            {
                var copied = new byte[count]; Buffer.BlockCopy(bytes, 0, copied, 0, (int)count);
                var packet = new Packet { Sender = Current.Id, Bytes = copied }; Current.Sent.Add(packet);
                Endpoint recipient = remote.m_SteamID == Host.Id ? Host : remote.m_SteamID == Guest.Id ? Guest : null;
                if (recipient == null) return false; recipient.Incoming.Enqueue(packet); return true;
            };
            SteamP2P.AcceptIncoming = () => Current == Host;
            NetPeerRegistry.Reset(); NetPeerRegistry.StartHost("host", "steam-reconnect-host");
            Action hostTick = () =>
            {
                SteamP2P.Pump(); SteamLink link;
                while ((link = SteamP2P.TakePending()) != null)
                {
                    var session = new NetSession(NetRole.Host, "steam-reconnect-audit")
                        { Diagnostic = true, WorldId = "steam-reconnect-world", RoomId = "steam-reconnect-room" };
                    session.AuthenticatedSeatFor = (name, legacy, key, remote) =>
                    { NetPeer admitted = NetPeerRegistry.JoinAuthenticated(name, legacy, key, remote); return admitted == null ? null : admitted.Owner; };
                    session.OnActivated = () =>
                    {
                        NetSession prior;
                        if (owners.TryGetValue(session.MyOwner, out prior) && !ReferenceEquals(prior, session)) prior.Dispose();
                        owners[session.MyOwner] = session;
                    };
                    session.HostOn(link, 42); hosts.Add(session);
                }
                foreach (NetSession session in hosts.ToArray()) session.Tick(0.01f);
            };
            Func<NetSession> join = () =>
            {
                var session = new NetSession(NetRole.Client, "steam-reconnect-audit")
                {
                    Diagnostic = true, ClientKey = "same-steam-client",
                    ExpectedWorldId = "steam-reconnect-world", ExpectedRoomId = "steam-reconnect-room",
                    IdentityDirectory = SignedHandshake.DirectoryFor("steam-reconnect-" + Guid.NewGuid().ToString("N"))
                };
                session.JoinOn(SteamP2P.Connect(Host.Id), 42); return session;
            };
            At(Guest, () => first = join());
            PumpPair(first, hostTick, delegate { return first.Active && owners.ContainsKey("p1"); });
            original = hosts.Count == 0 ? null : hosts[0];
            check("Steam reconnect: the two API queues complete an actual proved Steam handshake",
                ready && first.Active && original != null && original.Active && first.MyOwner == "p1",
                "guest=" + first.Phase + " host=" + (original == null ? "none" : original.Phase.ToString()));
            byte[] largeState = new byte[SteamBridge.ChunkBytes * 2 + 17]; byte[] received = null;
            for (int i = 0; i < largeState.Length; i++) largeState[i] = (byte)(i % 251);
            first.OnSnapshot = message => received = message.Payload;
            At(Host, () => { if (original != null) original.SendTo(new NetMessage(NetMsg.Snapshot, largeState)); });
            for (int frame = 0; frame < 8 && received == null; frame++)
            { At(Host, hostTick); At(Guest, () => { SteamP2P.Pump(); first.Tick(0.01f); }); }
            bool sameState = received != null && received.Length == largeState.Length;
            for (int i = 0; sameState && i < largeState.Length; i++) sameState = received[i] == largeState[i];
            check("Steam reconnect: the API queues preserve a fragmented reliable session message",
                sameState, "received=" + (received == null ? 0 : received.Length));
            // The guest may resume after several seconds in the native loader. Its API
            // queue then holds more than a whole decoded inbox of reliable frames.
            int delivered = 0;
            bool ordered = true;
            first.OnSnapshot = message => ordered &= new NetReader(message.Payload).I32() == delivered++;
            for (int batch = 0; batch < 80; batch++)
                At(Host, () =>
                {
                    for (int item = 0; item < 16; item++)
                        original.SendTo(new NetMessage(NetMsg.Snapshot, new NetWriter().I32(batch * 16 + item).Build()));
                    hostTick();
                });
            for (int step = 0; step < 55 && delivered < 1280 && first.Active; step++)
                At(Guest, () => { SteamP2P.Pump(); first.Tick(0.01f); });
            check("Steam loading: a reliable burst larger than the decoded inbox survives a stalled guest",
                ordered && first.Active && delivered == 1280 && Guest.Incoming.Count == 0,
                "received=" + delivered + " remaining=" + Guest.Incoming.Count + " reason=" + first.Reason);
            int largeDelivered = 0;
            var chunk = new byte[SteamBridge.ChunkBytes - 1];
            first.OnSnapshot = m => ordered &= m.Payload.Length == chunk.Length && m.Payload[0] == (byte)largeDelivered++;
            At(Host, () =>
            {
                SteamLink wire = SteamP2P.LinkFor(Guest.Id);
                for (int i = 0; i < 400; i++)
                {
                    chunk[0] = (byte)i;
                    wire.Send(new NetMessage(NetMsg.Snapshot, chunk));
                }
            });
            for (int step = 0; step < 20 && largeDelivered < 400 && first.Active; step++)
                At(Guest, () => { SteamP2P.Pump(); SteamP2P.Pump(); first.Tick(0.01f); });
            check("Steam loading: repeated pumps respect the byte budget before the next consumer tick",
                first.Active && ordered && largeDelivered == 400 && Guest.Incoming.Count == 0,
                "received=" + largeDelivered + " remaining=" + Guest.Incoming.Count + " reason=" + first.Reason);
            int built = 0, consumed = 0, peakOutstanding = 0;
            IEnumerable<NetMessage> Stream()
            {
                while (built < 3000) yield return new NetMessage(NetMsg.Snapshot, new NetWriter().I32(++built).Build());
            }
            first.OnSnapshot = m => ordered &= new NetReader(m.Payload).I32() == ++consumed;
            original.OnWorldReady = () => original.BeginBaseline(Stream());
            At(Guest, () => first.SendTo(new NetMessage(NetMsg.WorldReady, Array.Empty<byte>())));
            for (int step = 0; step < 280 && first.Active && !first.WorldSynchronized; step++)
            {
                for (int i = 0; i < 4; i++) At(Host, hostTick);
                peakOutstanding = Math.Max(peakOutstanding, built - consumed);
                if (step >= 48) At(Guest, () => { SteamP2P.Pump(); first.Tick(.04f); });
            }
            check("Steam loading: the host stops building for a stalled guest, then resumes in order before the marker",
                first.WorldSynchronized && original.WorldSynchronized && ordered && consumed == 3000 && peakOutstanding <= 512,
                "received=" + consumed + " peak=" + peakOutstanding + " reason=" + first.Reason);
            CheckInputWindows(check, original, first);
            Packet hello = Guest.Sent[0];
            Host.Incoming.Enqueue(hello); At(Host, hostTick);
            check("Steam reconnect: a duplicate Hello from the same connection does not retire an active owner",
                original != null && original.Active && hosts.Count == 1 && Host.Pending.Count == 0,
                "hostSessions=" + hosts.Count);
            var late = new List<Packet>();
            At(Host, () =>
            {
                int before = Host.Sent.Count;
                if (original != null) original.SendTo(new NetMessage(NetMsg.Bye, new NetWriter().Text("old delayed close").Build()));
                late.AddRange(Host.Sent.GetRange(before, Host.Sent.Count - before));
            });
            Guest.Incoming.Clear(); Guest.Links.Clear(); Guest.Candidates.Clear(); Guest.Pending.Clear();
            At(Guest, () =>
            {
                reconnect = join(); reconnect.IdentityDirectory = first.IdentityDirectory; reconnect.Tick(0.1f);
            });
            At(Host, hostTick);
            check("Steam reconnect: a new unproved transport attempt cannot evict the old authenticated session",
                original != null && original.Active && owners.Count == 1 && ReferenceEquals(owners["p1"], original),
                "original=" + (original == null ? "none" : original.Phase.ToString()));
            PumpPair(reconnect, hostTick, delegate { return reconnect.Active; });
            int closesBefore = Host.NativeCloses;
            check("Steam reconnect: a fresh attempt recovers its proved colony before either handshake timeout",
                reconnect.Active && reconnect.MyOwner == "p1" && owners.Count == 1
                    && !ReferenceEquals(owners["p1"], original),
                "guest=" + reconnect.Phase + " hosts=" + hosts.Count + " reason=" + reconnect.Reason);
            check("Steam reconnect: retiring the old session cannot close the new native Steam session",
                reconnect.Active && Host.NativeCloses == closesBefore,
                "nativeCloses=" + (Host.NativeCloses - closesBefore));
            foreach (Packet packet in late) Guest.Incoming.Enqueue(packet);
            At(Guest, () => { SteamP2P.Pump(); reconnect.Tick(0.1f); });
            check("Steam reconnect: a delayed Bye from the old connection cannot drop the recovered guest",
                reconnect.Active, "guest=" + reconnect.Phase + " reason=" + reconnect.Reason);
            NetSession recovered; owners.TryGetValue("p1", out recovered);
            int hostCloses = Host.NativeCloses;
            var invalidAttempt = new SteamLink(Host.Id, false);
            NetMessage opening = new NetMessage(NetMsg.Hello, new NetWriter().I32(NetSession.ProtoVersion)
                .Text("steam-reconnect-audit").Text("new attempt").Text("").Text(Guest.Id.ToString())
                .Text("same-steam-client").Text("steam-reconnect-world").Text("steam-reconnect-room").Text("").Build());
            At(Guest, () => invalidAttempt.Send(opening)); At(Host, hostTick);
            At(Guest, () => invalidAttempt.Send(new NetMessage(NetMsg.IdentityProof, new NetWriter().Text("bad key").Text("bad proof").Build())));
            At(Host, hostTick);
            check("Steam reconnect: rejecting an unproved replacement preserves the authenticated transport and native session",
                recovered != null && recovered.Active && ReferenceEquals(Host.Links[Guest.Id], typeof(NetSession)
                    .GetField("_link", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(recovered))
                    && Host.Candidates.Count == 0 && Host.NativeCloses == hostCloses,
                "candidates=" + Host.Candidates.Count + " nativeCloses=" + (Host.NativeCloses - hostCloses));
            At(Guest, () => { invalidAttempt.RelinquishNativeSession(); invalidAttempt.Dispose(); });
            int sessionsBeforeFlood = hosts.Count;
            var attempts = new List<SteamLink>();
            At(Guest, () =>
            {
                for (int i = 0; i < 24; i++)
                { var attempt = new SteamLink(Host.Id, false); attempts.Add(attempt); attempt.Send(opening); }
            });
            At(Host, hostTick);
            check("Steam reconnect: many epochs from one Steam account share one bounded proof attempt",
                Host.Candidates.Count == 1 && hosts.Count == sessionsBeforeFlood + 1 && recovered != null && recovered.Active,
                "candidates=" + Host.Candidates.Count + " sessionsAdded=" + (hosts.Count - sessionsBeforeFlood));
            NetSession stalled = hosts[hosts.Count - 1];
            At(Host, () => stalled.Tick(61f));
            check("Steam reconnect: an abandoned proof attempt expires without closing the old active connection",
                stalled.Phase == NetPhase.Dropped && Host.Candidates.Count == 0 && recovered != null
                    && recovered.Active && Host.NativeCloses == hostCloses,
                "stalled=" + stalled.Phase + " candidates=" + Host.Candidates.Count);
            At(Guest, () =>
            {
                foreach (SteamLink attempt in attempts) { attempt.RelinquishNativeSession(); attempt.Dispose(); }
            });
            At(Host, () => { if (original != null) original.Dispose(); });
            check("Steam reconnect: delayed cleanup of the first session cannot delete the recovered mapping",
                recovered != null && recovered.Active && Host.Links.ContainsKey(Guest.Id) && Host.NativeCloses == hostCloses,
                "links=" + Host.Links.Count + " nativeCloses=" + (Host.NativeCloses - hostCloses));
            At(Host, () => { recovered.Tick(45f); recovered.Tick(0.01f); });
            At(Guest, () => { SteamP2P.Pump(); reconnect.Tick(45f); reconnect.Tick(0.01f); });
            check("Steam loading: a long native load and queued heartbeats survive on both peers",
                recovered.Active && reconnect.Active, "host=" + recovered.Reason + " guest=" + reconnect.Reason);
            LargeMapBaseline(check, recovered, reconnect);
            const ulong unfinishedRemote = 76561198000002999UL;
            At(Host, () =>
            {
                bool acceptedPending = SteamP2P.AcceptRequest(unfinishedRemote);
                SteamLink incomplete = SteamP2P.LinkFor(unfinishedRemote);
                int beforeClose = Host.NativeCloses;
                if (incomplete != null)
                {
                    for (uint frame = 1; frame <= 1025; frame++)
                    {
                        byte[] packet = new byte[SteamLink.ChunkHeader + 3];
                        packet[0] = (byte)(frame >> 24); packet[1] = (byte)(frame >> 16);
                        packet[2] = (byte)(frame >> 8); packet[3] = (byte)frame;
                        packet[7] = 1; packet[15] = 128; packet[SteamLink.ChunkHeader] = NetMsg.Ping;
                        incomplete.Consume(packet, packet.Length);
                    }
                }
                SteamLink taken = SteamP2P.TakePending();
                check("Steam reconnect: a failed link before session wrapping releases its native session and pending budget",
                    acceptedPending && incomplete != null && incomplete.Closed && taken == null && SteamP2P.LinkFor(unfinishedRemote) == null
                        && SteamP2P.PendingCount == 0 && Host.NativeCloses == beforeClose + 1,
                    "mapped=" + (SteamP2P.LinkFor(unfinishedRemote) != null) + " pending=" + SteamP2P.PendingCount
                        + " nativeCloses=" + (Host.NativeCloses - beforeClose));
            });
            At(Guest, () =>
            {
                using (var probe = new SteamLink(Host.Id, false))
                {
                    probe.RelinquishNativeSession();
                    int initial = Guest.Sent.Count;
                    probe.Tick(0f); // Steam probes immediately, then once per second.
                    probe.Tick(.91f); probe.Tick(.21f); probe.Tick(.91f);
                    int regular = Guest.Sent.Count - initial;
                    probe.Tick(3.95f); probe.Tick(.08f);
                    check("Steam: uneven frames retain both heartbeat deadlines; a long stall sends only one probe",
                        regular == 3 && Guest.Sent.Count == initial + 4
                        && Guest.Sent[initial + 3].Bytes[SteamLink.ChunkHeader] == NetMsg.Ping,
                        "before stall=" + regular + " total=" + (Guest.Sent.Count - initial));
                }
            });
        }
        finally
        {
            At(Guest, () => { if (first != null) first.Dispose(); if (reconnect != null) reconnect.Dispose(); SteamP2P.Reset(); });
            At(Host, () => { foreach (NetSession session in hosts) session.Dispose(); SteamP2P.Reset(); });
            CopyIn("Links", savedLinks); CopyIn("Candidates", savedCandidates); pending.Clear(); pending.AddRange(savedPending);
            Window.SetValue(null, savedWindow); PacketsLeft.SetValue(null, savedRemaining);
            foreach (var pair in bridge) pair.Key.SetValue(null, pair.Value);
            SteamP2P.AcceptIncoming = accept; Steamworks.SteamNetworking.SendPacket = sender;
            Steamworks.SteamAPI.Running = running; SteamBridge.Rebond(); NetPeerRegistry.RestoreHistory(peers, null);
            Current = Host = Guest = null;
        }
        MethodInfo explain = typeof(NetPatches).GetMethod("PlainReason", Hidden);
        string storage = (string)explain.Invoke(null, new object[] { "could not reach peer: could not save player identity" });
        string invalid = (string)explain.Invoke(null, new object[] { "could not reach peer: invalid player identity proof" });
        check("Identity feedback: a local credential failure explains storage instead of blaming the network",
            storage.Contains("凭据") && storage.Contains("保存"), storage);
        check("Identity feedback: a rejected proof names identity verification instead of the address",
            invalid.Contains("身份") && invalid.Contains("验证"), invalid);
        LocalIdentityRecovery(check);
    }

    private static void CompletePackets(Action<string, bool, string> check)
    {
        const int n = 64, size = 4096, header = SteamLink.ChunkHeader;
        using (var link = new SteamLink(76561198000002001UL, false, 42))
        {
            link.RelinquishNativeSession();
            byte[] packet = new byte[header + 1 + size];
            packet[7] = 1; packet[15] = 42; packet[header] = NetMsg.Snapshot;
            link.Consume(packet, packet.Length);
            NetMessage msg;
            link.TryReceive(out msg);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (byte i = 1; i <= n; i++)
            {
                packet[3] = packet[header + 1] = packet[header + size] = i;
                link.Consume(packet, packet.Length);
            }
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            bool intact = link.BufferedBytes == n * (size + 1);
            for (int i = 1; i <= n; i++)
                intact &= link.TryReceive(out msg) && msg.Type == NetMsg.Snapshot && msg.Payload.Length == size
                    && msg.Payload[0] == i && msg.Payload[size - 1] == i;
            check("Steam receive: complete packets own their bytes without a second payload copy",
                intact && link.BufferedBytes == 0 && link.Connected && bytes < n * (size + 512),
                "intact=" + intact + " allocated=" + bytes + " for " + n + " packets");
        }
    }

    private static void CheckInputWindows(Action<string, bool, string> check, NetSession host, NetSession guest)
    {
        int orders = 0, receipts = 0, snapshots = 0;
        long orderAt = 0, receiptAt = 0;
        host.OnCommand = m =>
        {
            if (++orders != 1) return;
            orderAt = m.ReceivedAt;
            host.SendTo(NetCmd.EncResult(1, true, "ok"));
        };
        guest.OnCmdResult = m => { receipts++; receiptAt = m.ReceivedAt; };
        guest.OnSnapshot = m => { if (m.Type == NetMsg.Snapshot) snapshots++; };
        At(Host, () => { SteamP2P.Pump(); host.Tick(.01f); });
        At(Guest, () =>
        {
            SteamP2P.Pump(); guest.Tick(.01f);
            guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 1));
        });
        long before = System.Diagnostics.Stopwatch.GetTimestamp();
        At(Host, () =>
        {
            SteamP2P.PumpInput(true); host.PumpEarlyInput();
            bool early = orders == 1;
            SteamP2P.Pump(); host.Tick(.01f);
            for (int i = 0; i < 20; i++) host.SendTo(new NetMessage(NetMsg.Snapshot, new byte[] { (byte)i }));
            host.PumpLateInput(); host.PumpLateInput();
            check("Steam early input: command dispatch and acknowledgement precede the regular tick",
                early && orderAt >= before, "early=" + early + " orders=" + orders);
        });
        At(Guest, () =>
        {
            SteamP2P.PumpInput(true); guest.PumpEarlyInput();
            bool early = receipts == 1 && snapshots == 0;
            SteamP2P.Pump(); guest.Tick(.01f);
            check("Steam late output: one bounded shipment of post-Update state follows the receipt in FIFO order",
                early && receiptAt >= orderAt && snapshots == 8, "early=" + early + " snapshots=" + snapshots);
        });
        At(Host, () =>
        {
            SteamP2P.Pump(); host.Tick(.01f);
            for (int i = 0; i < 10; i++) host.SendTo(new NetMessage(NetMsg.Snapshot, new byte[] { (byte)i }));
            host.PumpLateInput();
        });
        At(Guest, () =>
        {
            SteamP2P.Pump(); guest.Tick(.01f);
            check("Steam late output: regular sends and late sends share the original 16-chunk limit",
                snapshots == 24, "snapshots=" + snapshots);
            for (int i = 0; i < 265; i++) guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, (ushort)(i + 2)));
        });
        At(Host, () =>
        {
            int queued = Host.Incoming.Count;
            SteamP2P.PumpInput(true); host.PumpEarlyInput();
            SteamP2P.PumpInput(true); host.PumpEarlyInput();
            bool bounded = orders == 9 && Host.Incoming.Count == queued - 8;
            SteamP2P.Pump(); host.Tick(.47f);
            SteamP2P.PumpInput(false); host.PumpLateInput();
            bounded &= orders == 33 && Host.Incoming.Count == queued - 256;
            for (int i = 0; i < 10; i++) { SteamP2P.Pump(); host.Tick(.01f); }
            check("Steam three polls: a stalled game drains only 256 native packets and dispatches 32 orders before resuming",
                bounded && orders == 266 && Host.Incoming.Count == 0, "bounded=" + bounded + " orders=" + orders);
        });
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        At(Guest, () => { SteamP2P.Pump(); guest.Tick(1.01f); });
        At(Host, () =>
        {
            // The next regular tick will answer the guest's Ping behind this clock.
            host.SendTo(new NetMessage(NetMsg.Clock, new NetWriter().I32(3).F32(10f).I32(600).F32(1f).F32(100f).Build()));
            host.PumpLateInput();
            SteamP2P.Pump(); host.Tick(.01f);
        });
        At(Guest, () =>
        {
            SteamLink link = SteamP2P.LinkFor(Host.Id);
            NetMessage clock = null, pong = null;
            guest.OnClock = m => { clock = m; ((INetOrderedInbox)link).TryPeek(out pong); };
            SteamP2P.PumpInput(false);
            long stop = System.Diagnostics.Stopwatch.GetTimestamp();
            guest.PumpLateInput();
            bool dispatched = clock != null && pong != null && pong.HeartbeatHandled;
            SteamP2P.Pump(); guest.Tick(.28f);
            float last = ((INetLatency)link).RoundTrips.LastMs;
            check("Steam receive time: the late poll keeps a clock and Pong ordered and timestamps both before dispatch",
                dispatched && pong.Type == NetMsg.Pong
                && start <= clock.ReceivedAt && clock.ReceivedAt <= pong.ReceivedAt && pong.ReceivedAt <= stop
                && last >= 0 && last <= (stop - start) * 1000d / System.Diagnostics.Stopwatch.Frequency + .001,
                "dispatched=" + dispatched + " rtt=" + last + " reason=" + guest.Reason);
        });
        ushort accepted = 0, replied = 0;
        host.OnCommand = m =>
        {
            accepted = new NetReader(m.Payload).U16();
            host.SendTo(NetCmd.EncResult(accepted, true, "ok"));
        };
        guest.OnCmdResult = m => replied = new NetReader(m.Payload).U16();
        At(Guest, () =>
        {
            guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 300));
            SteamP2P.PumpInput(true); guest.PumpEarlyInput();
        });
        At(Host, () => { SteamP2P.PumpInput(true); host.PumpEarlyInput(); });
        bool firstEarly = accepted == 300;
        At(Host, () => { SteamP2P.Pump(); host.Tick(.07f); });
        At(Guest, () =>
        {
            SteamP2P.Pump(); guest.Tick(.006f);
            guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 301));
        });
        bool firstAck = replied == 300;
        At(Host, () => { SteamP2P.PumpInput(false); host.PumpLateInput(); });
        At(Guest, () => { SteamP2P.PumpInput(false); guest.PumpLateInput(); });
        check("Steam independent polls: both players can use consecutive early and late windows on different frame clocks",
            firstEarly && firstAck && accepted == 301 && replied == 301,
            "early=" + firstEarly + " ack=" + firstAck + " late=" + accepted + " reply=" + replied);
    }

    private static void LargeMapBaseline(Action<string, bool, string> check, NetSession host, NetSession guest)
    {
        var saved = NetAreaWorks.ExportWorld();
        var active = NetAreaWorks.Active; var guestMode = NetAreaWorks.GuestMode;
        try
        {
            const int count = 65536;
            var map = new List<NetAreaWorks.WorldData>(count);
            for (int id = 1; id <= count; id++)
                map.Add(new NetAreaWorks.WorldData { MapId = id.ToString(), Removed = true });
            NetAreaWorks.Active = () => true; NetAreaWorks.GuestMode = () => false;
            NetAreaWorks.ImportWorld(map);
            host.OnWorldReady = () => host.BeginBaseline(NetAreaWorks.Baseline());
            int received = 0, frame = 0; bool ordered = true;
            guest.OnNativeTaskState = message =>
            {
                var reader = new NetReader(message.Payload);
                if (reader.U8() == 2) ordered &= reader.Text() == (++received).ToString() && reader.Bool();
            };
            At(Guest, () => guest.SendTo(new NetMessage(NetMsg.WorldReady, Array.Empty<byte>())));
            // At 16 packets per host frame this supported save needs at least 136 s at 30 Hz.
            for (; frame < 5400 && host.Active && guest.Active && !guest.WorldSynchronized; frame++)
            {
                At(Host, () => { SteamP2P.Pump(); host.Tick(1f / 30); });
                At(Guest, () => { SteamP2P.Pump(); guest.Tick(1f / 30); });
            }
            check("Steam loading: a 30 Hz guest finishes all 65536 map records despite a transfer longer than two minutes",
                ordered && received == count && host.WorldSynchronized && guest.WorldSynchronized,
                "received=" + received + " frames=" + frame + " host=" + host.Reason + " guest=" + guest.Reason);
        }
        finally
        {
            NetAreaWorks.ImportWorld(saved); NetAreaWorks.Active = active; NetAreaWorks.GuestMode = guestMode;
        }
    }

    private static bool PumpPair(NetSession guest, Action hostTick, Func<bool> completed)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < 30000 && !completed())
        {
            At(Guest, () => { SteamP2P.Pump(); guest.Tick(0.001f); });
            At(Host, hostTick);
            System.Threading.Thread.Sleep(1);
        }
        return completed();
    }

    private static void LocalIdentityRecovery(Action<string, bool, string> check)
    {
        string blocked = Path.Combine(Path.GetTempPath(), "ifz-identity-blocked-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocked, "a file cannot contain a credential directory");
        MethodInfo reconnects = typeof(NetPatches).GetMethod("IsDrop", Hidden);
        MethodInfo explain = typeof(NetPatches).GetMethod("PlainReason", Hidden);
        try
        {
            foreach (bool badChallenge in new[] { false, true })
            {
                var link = new ConnectionJourneyRegressionTests.Link(); string failure = null;
                using (var guest = new NetSession(NetRole.Client, "local-identity-recovery")
                    { Diagnostic = true, ClientKey = "local-identity", IdentityDirectory = blocked })
                {
                    guest.OnPeerLeft = reason => failure = reason; guest.JoinOn(link, 42); guest.Tick(0.01f);
                    string claim = SteamBridge.MySteamIdText; if (claim.Length == 0) claim = guest.ClientKey;
                    link.Incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter()
                        .Text(badChallenge ? new string('w', 257) : "world-local-failure").Text("room-local-failure")
                        .Text(NetIdentity.Nonce()).Text("").Text(claim).Build()));
                    var wait = System.Diagnostics.Stopwatch.StartNew();
                    while (guest.Phase != NetPhase.Dropped && wait.ElapsedMilliseconds < 10000)
                    { guest.Tick(0.01f); System.Threading.Thread.Sleep(1); }
                    bool retry = failure != null && (bool)reconnects.Invoke(null, new object[] { failure });
                    check(badChallenge ? "Identity recovery: a locally rejected malformed challenge cannot start network retries"
                        : "Identity recovery: a local credential write failure cannot start network retries",
                        guest.Phase == NetPhase.Dropped && failure != null && !retry,
                        "reason=" + failure + " retry=" + retry);
                }
            }
            var silent = new ConnectionJourneyRegressionTests.Link(); string timedOut = null;
            using (var guest = new NetSession(NetRole.Client, "local-identity-recovery") { Diagnostic = true })
            {
                guest.OnPeerLeft = reason => timedOut = reason; guest.JoinOn(silent, 42); guest.Tick(0.01f);
                guest.Tick(NetSession.HandshakeTimeoutSec + 0.1f);
                check("Identity recovery: a silent transport still qualifies for bounded network recovery",
                    timedOut != null && (bool)reconnects.Invoke(null, new object[] { timedOut }), "reason=" + timedOut);
            }

            var hostLink = new ConnectionJourneyRegressionTests.Link();
            string remoteTimeout = null; int seatsAllocated = 0;
            using (var host = new NetSession(NetRole.Host, "remote-proof-timeout")
            { Diagnostic = true, WorldId = "remote-proof-world", RoomId = "remote-proof-room" })
            {
                host.OnPeerLeft = reason => remoteTimeout = reason;
                host.AuthenticatedSeatFor = delegate { seatsAllocated++; return "p1"; };
                host.HostOn(hostLink, 42);
                hostLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("remote-proof-timeout").Text("slow remote")
                    .Text("").Text("").Text("slow-remote-id").Build()));
                host.Tick(0.01f);
                bool challengedBeforeTimeout = host.Phase == NetPhase.Handshaking
                    && hostLink.Sent.Exists(message => message.Type == NetMsg.IdentityChallenge);
                host.Tick(NetSession.HandshakeTimeoutSec + 0.1f);
                check("Identity recovery: host keeps the network handshake deadline while awaiting a remote proof",
                    challengedBeforeTimeout && host.Phase == NetPhase.Dropped
                        && remoteTimeout != null
                        && remoteTimeout.IndexOf("handshake stalled", StringComparison.OrdinalIgnoreCase) >= 0
                        && seatsAllocated == 0,
                    "challenged=" + challengedBeforeTimeout + " phase=" + host.Phase
                        + " reason=" + remoteTimeout + " seats=" + seatsAllocated);
            }

            var liveLink = new ConnectionJourneyRegressionTests.Link();
            using (var host = new NetSession(NetRole.Host, "live-proof")
            { Diagnostic = true, WorldId = "slow-world", RoomId = "slow-room" })
            {
                host.HostOn(liveLink, 42);
                liveLink.Incoming.Enqueue(new NetMessage(NetMsg.Hello, new NetWriter()
                    .I32(NetSession.ProtoVersion).Text("live-proof").Text("new guest")
                    .Text("").Text("").Text("slow-guest").Build()));
                host.Tick(0.01f);
                for (ushort i = 1; i <= 3; i++) { liveLink.Incoming.Enqueue(NetMessage.Ping(i)); host.Tick(10f); }
                bool stillWaiting = host.Phase == NetPhase.Handshaking;
                for (ushort i = 4; i <= 9; i++) { liveLink.Incoming.Enqueue(NetMessage.Ping(i)); host.Tick(10f); }
                check("Identity recovery: a responsive guest can finish first-time setup but cannot extend it indefinitely",
                    stillWaiting && host.Phase == NetPhase.Dropped && string.IsNullOrEmpty(host.MyOwner),
                    "waitingAt30s=" + stillWaiting + " final=" + host.Phase);
            }

            object identityGate = typeof(NetIdentity).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            var lockHeld = new System.Threading.ManualResetEvent(false);
            var releaseLock = new System.Threading.ManualResetEvent(false);
            var holder = new System.Threading.Thread(delegate()
            {
                lock (identityGate)
                {
                    lockHeld.Set();
                    releaseLock.WaitOne();
                }
            }) { IsBackground = true };
            try
            {
                holder.Start();
                bool storeBlocked = lockHeld.WaitOne(2000);
                var stalled = new ConnectionJourneyRegressionTests.Link(); string localTimeout = null;
                using (var guest = new NetSession(NetRole.Client, "local-identity-recovery")
                { Diagnostic = true, ClientKey = "identity-timeout", IdentityDirectory = Path.Combine(Path.GetTempPath(), "ifz-identity-timeout") })
                {
                    guest.OnPeerLeft = reason => localTimeout = reason;
                    guest.JoinOn(stalled, 42); guest.Tick(0.01f);
                    string claim = SteamBridge.MySteamIdText;
                    if (claim.Length == 0) claim = guest.ClientKey;
                    stalled.Incoming.Enqueue(new NetMessage(NetMsg.IdentityChallenge, new NetWriter()
                        .Text("world-timeout").Text("room-timeout").Text(NetIdentity.Nonce()).Text("").Text(claim).Build()));
                    guest.Tick(0.01f);
                    guest.Tick(60.1f);
                    bool retry = localTimeout != null && (bool)reconnects.Invoke(null, new object[] { localTimeout });
                    string feedback = localTimeout == null ? "" : (string)explain.Invoke(null, new object[] { localTimeout });
                    check("Identity recovery: a stalled local proof stops the join without network retries",
                        storeBlocked && guest.Phase == NetPhase.Dropped && localTimeout != null
                            && localTimeout.IndexOf("identity proof timed out", StringComparison.OrdinalIgnoreCase) >= 0
                            && !retry && feedback.Contains("本机身份凭据") && feedback.Contains("超时"),
                        "blocked=" + storeBlocked + " phase=" + guest.Phase + " reason=" + localTimeout
                            + " retry=" + retry + " feedback=" + feedback);
                }
            }
            finally
            {
                releaseLock.Set();
                if (holder.IsAlive) holder.Join(2000);
                releaseLock.Dispose(); lockHeld.Dispose();
            }
        }
        finally { File.Delete(blocked); }
    }
}
