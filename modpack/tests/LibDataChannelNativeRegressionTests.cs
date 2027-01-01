using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using IFZ.ModPack;

internal static class LibDataChannelNativeRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        NativeRuntimeLoads(check);
        IceCredentialsCannotDrift(check);
        SelectedCandidateIsClassifiedByTyp(check);
        NativeObjectsHaveBoundedLifecycle(check);
        if (LibDataChannelRuntime.Available)
        {
            NativeFailureRejectsPendingInput(check);
            NativeCallbackTiming(check);
            NativePacketOwnership(check);
        }
        NativeLoopbackCarriesGameFrame(check);
    }

    private static void NativePacketOwnership(Action<string, bool, string> check)
    {
        const int size = 4096, packets = 64;
        using (var peer = new LibDataChannelPeer(new List<string>()))
        using (var channel = peer.CreateDataChannel("ifz-game"))
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x87UL))
        {
            byte[] body = new byte[size + 1];
            body[0] = NetMsg.Command;
            byte[] packet = WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, 0x87UL, body);
            var bytes = GCHandle.Alloc(packet, GCHandleType.Pinned);
            var target = GCHandle.Alloc(channel);
            try
            {
                var onMessage = typeof(LibDataChannelDataChannel).GetMethod("OnMessage",
                    BindingFlags.Static | BindingFlags.NonPublic);
                var args = new object[] { 0, bytes.AddrOfPinnedObject(), packet.Length, GCHandle.ToIntPtr(target) };
                long start = Stopwatch.GetTimestamp();
                for (int i = 1; i <= packets; i++)
                {
                    packet[packet.Length - 1] = (byte)i;
                    onMessage.Invoke(null, args);
                }
                long end = Stopwatch.GetTimestamp();
                packet[packet.Length - 1] = 0;
                // The native callback has already copied the transient pointer.
                // Measure the polling thread from native queue to decoded inbox.
                long before = GC.GetAllocatedBytesForCurrentThread();
                link.PumpIncoming();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                NetMessage msg;
                bool intact = true;
                for (int i = 1; i <= packets; i++)
                    intact &= link.TryReceive(out msg) && msg.Type == NetMsg.Command && msg.Payload.Length == size
                        && msg.Payload[size - 1] == i && start <= msg.ReceivedAt && msg.ReceivedAt <= end;
                check("WebRTC native: exclusive delivery copies only the decoded payload on the polling thread",
                    intact && !link.HasPendingMessages && allocated < packets * (size + 512),
                    "intact=" + intact + " allocated=" + allocated + " for " + packets + " packets");

                int observed = 0;
                channel.Message += (data, count) => { observed++; Array.Clear(data, 0, count); };
                packet[packet.Length - 1] = 93;
                onMessage.Invoke(null, args);
                link.PumpIncoming();
                check("WebRTC native: another listener cannot overwrite a queued packet",
                    observed == 1 && link.TryReceive(out msg) && msg.Type == NetMsg.Command
                        && msg.Payload.Length == size && msg.Payload[size - 1] == 93,
                    "observed=" + observed + " error=" + link.LastError);
            }
            finally { bytes.Free(); target.Free(); }
        }
    }

    private static void NativeCallbackTiming(Action<string, bool, string> check)
    {
        const BindingFlags callback = BindingFlags.Static | BindingFlags.NonPublic;
        using (var peer = new LibDataChannelPeer(new List<string>()))
        using (var channel = peer.CreateDataChannel("ifz-game"))
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x86UL))
        using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
        {
            byte[] packet = WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, 0x86UL, new byte[] { NetMsg.Command, 1 });
            var bytes = GCHandle.Alloc(packet, GCHandleType.Pinned);
            var target = GCHandle.Alloc(channel);
            try
            {
                var ptr = GCHandle.ToIntPtr(target);
                typeof(LibDataChannelDataChannel).GetMethod("OnOpen", callback).Invoke(null, new object[] { 0, ptr });
                host.HostOn(link, 0);
                typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(host, NetPhase.Active);
                typeof(NetSession).GetProperty("WorldSynchronized").SetValue(host, true);
                host.Tick(.01f);
                int orders = 0, native = 0;
                long receivedAt = 0;
                host.OnCommand = m => { if (orders++ == 0) receivedAt = m.ReceivedAt; };
                channel.Message += (data, count) => native++;
                var onMessage = typeof(LibDataChannelDataChannel).GetMethod("OnMessage", callback);
                var args = new object[] { 0, bytes.AddrOfPinnedObject(), packet.Length, ptr };
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < 257; i++) onMessage.Invoke(null, args);
                long end = Stopwatch.GetTimestamp();
                host.PumpEarlyInput();
                bool early = orders == 8 && native == 8 && start <= receivedAt && receivedAt <= end;
                host.Tick(.37f); host.PumpLateInput();
                bool bounded = orders == 32 && native == 256 && link.ReceiveRevision == 256;
                host.PumpEarlyInput();
                check("WebRTC native receive time: three polls retain callback time and one 256-event budget across a hitch",
                    early && bounded && native == 257 && link.ReceiveRevision == 257 && orders == 40,
                    "early=" + early + " bounded=" + bounded + " native=" + native + " orders=" + orders);
            }
            finally { bytes.Free(); target.Free(); }
        }
    }

    private static void NativeRuntimeLoads(Action<string, bool, string> check)
    {
        string error;
        bool ok = LibDataChannelRuntime.SmokeTest(out error);
        check("WebRTC native: pinned x64 library loads and creates a peer connection",
            ok && LibDataChannelRuntime.Available, error ?? "");
    }

    private static void IceCredentialsCannotDrift(Action<string, bool, string> check)
    {
        string uri, error;
        bool built = LibDataChannelIceServerUri.TryBuild(
            "turn:turn.cloudflare.com:3478?transport=udp", "user+name", "p@ss:/", out uri, out error);
        bool rejected = !LibDataChannelIceServerUri.TryBuild(
            "turn:evil.example:3478", "user", "secret", out _, out error);
        check("WebRTC ICE: TURN credentials stay encoded and only Cloudflare hosts are accepted",
            built && rejected && uri == "turn:user%2Bname:p%40ss%3A%2F@turn.cloudflare.com:3478?transport=udp"
                && !uri.Contains("p@ss"),
            uri);
    }

    private static void SelectedCandidateIsClassifiedByTyp(Action<string, bool, string> check)
    {
        LibDataChannelSelectedPair direct = LibDataChannelSelectedPair.Parse(
            "candidate:1 1 udp 2122260223 192.0.2.2 50000 typ host generation 0",
            "candidate:2 1 udp 1686052607 198.51.100.8 60000 typ srflx raddr 10.0.0.2");
        LibDataChannelSelectedPair relay = LibDataChannelSelectedPair.Parse(
            "candidate:1 1 udp 2122260223 192.0.2.2 50000 typ host generation 0",
            "candidate:3 1 udp 41885439 203.0.113.9 3478 typ relay raddr 198.51.100.8");
        check("WebRTC ICE: selected pair reports direct P2P unless either side is relay",
            direct.CandidateType == "host" && !direct.Relay
                && relay.CandidateType == "relay" && relay.Relay,
            direct.CandidateType + "/" + relay.CandidateType);
    }

    private static void NativeObjectsHaveBoundedLifecycle(Action<string, bool, string> check)
    {
        bool ok = false;
        string detail = "";
        try
        {
            using (var peer = new LibDataChannelPeer(new List<string>()))
            using (LibDataChannelDataChannel channel = peer.CreateDataChannel("ifz-game"))
            {
                LibDataChannelSelectedPair pair;
                ok = peer.Id > 0 && !channel.IsOpen
                    && !channel.TrySend(new byte[1024], 0, 1024)
                    && !peer.TryGetSelectedPair(out pair)
                    && channel.MaxMessageSize >= 16 * 1024;
                detail = "peer=" + peer.Id + " max=" + channel.MaxMessageSize;
            }
        }
        catch (Exception e)
        {
            detail = e.GetType().Name + ": " + e.Message;
        }
        check("WebRTC native: peer and reliable channel construct, refuse pre-open send and dispose", ok, detail);
    }

    private static void NativeFailureRejectsPendingInput(Action<string, bool, string> check)
    {
        using (var peer = new LibDataChannelPeer(new List<string>()))
        using (var channel = peer.CreateDataChannel("ifz-game"))
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x84UL))
        {
            // Inject the native error callback independently of an orderly SCTP close.
            var target = GCHandle.Alloc(channel);
            try
            {
                int drops = 0;
                bool cleared = false, joined = false;
                Thread cleanup = null;
                link.OnDropped += _ =>
                {
                    drops++;
                    cleared = !link.HasPendingMessages;
                    // The host synchronously joins the worker that disposes this link.
                    cleanup = new Thread(link.Dispose) { IsBackground = true };
                    cleanup.Start();
                    joined = cleanup.Join(1000);
                };
                byte[] packet = WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, 0x84UL, new byte[] { NetMsg.Chat });
                typeof(WebRtcDataChannelLink).GetMethod("OnChannelMessage", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(link, new object[] { packet, packet.Length });
                link.Tick(.01f);
                bool pending = link.HasPendingMessages;
                typeof(LibDataChannelDataChannel).GetMethod("OnError", BindingFlags.Static | BindingFlags.NonPublic)
                    .Invoke(null, new object[] { 0, IntPtr.Zero, GCHandle.ToIntPtr(target) });
                link.Tick(.01f);
                if (cleanup != null && !joined) cleanup.Join(1000);
                NetMessage message;
                check("WebRTC native: an error is terminal even when a complete frame was waiting",
                    pending && drops == 1 && cleared && !link.TryReceive(out message),
                    "before=" + pending + " cleared=" + cleared + " drops=" + drops);
                check("WebRTC native: a drop callback can join the worker releasing its channel",
                    joined, "joined=" + joined + " drops=" + drops);
            }
            finally { target.Free(); }
        }
    }

    private static void NativeLoopbackCarriesGameFrame(Action<string, bool, string> check)
    {
        bool ok = false;
        string detail = "";
        try
        {
            using (var host = new LibDataChannelPeer(new List<string>()))
            using (var connection = new CloudflareWebRtcConnection(null, false, "local", new List<string>(), false))
            using (LibDataChannelDataChannel hostChannel = host.CreateDataChannel("ifz-game"))
            using (LibDataChannelDataChannel hostFast = host.CreateFastDataChannel("ifz-fast"))
            {
                // Drive signalling locally, but keep the real connection's drop/release callbacks.
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                Type owner = typeof(CloudflareWebRtcConnection);
                var guest = (LibDataChannelPeer)owner.GetField("_peer", hidden).GetValue(connection);
                host.SetLocalDescription("offer");
                string offer = WaitDescription(host, "offer", 5000);
                guest.SetRemoteDescription("offer", offer);
                guest.SetLocalDescription("answer");
                string answer = WaitDescription(guest, "answer", 5000);
                host.SetRemoteDescription("answer", answer);
                LibDataChannelDataChannel guestChannel = null;
                LibDataChannelDataChannel guestFast = null;
                var guestCandidates = new List<KeyValuePair<string, string>>();
                var hostCandidates = new List<KeyValuePair<string, string>>();
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 8000)
                {
                    LibDataChannelPeer.Event value;
                    while (host.TryDequeue(out value))
                    {
                        if (value.Kind == LibDataChannelPeer.EventKind.LocalCandidate)
                            hostCandidates.Add(new KeyValuePair<string, string>(value.Text, value.Type));
                    }
                    while (guest.TryDequeue(out value))
                    {
                        if (value.Kind == LibDataChannelPeer.EventKind.LocalCandidate)
                            guestCandidates.Add(new KeyValuePair<string, string>(value.Text, value.Type));
                        else if (value.Kind == LibDataChannelPeer.EventKind.IncomingChannel
                            && value.Channel != null)
                        {
                            if (value.Channel.Label == "ifz-game" && guestChannel == null)
                                guestChannel = value.Channel;
                            else if (value.Channel.Label == "ifz-fast" && guestFast == null)
                                guestFast = value.Channel;
                            else value.Channel.Dispose();
                        }
                    }
                    for (int i = 0; i < hostCandidates.Count; i++)
                        guest.AddRemoteCandidate(hostCandidates[i].Key, hostCandidates[i].Value);
                    hostCandidates.Clear();
                    for (int i = 0; i < guestCandidates.Count; i++)
                        host.AddRemoteCandidate(guestCandidates[i].Key, guestCandidates[i].Value);
                    guestCandidates.Clear();
                    hostChannel.Tick();
                    hostFast.Tick();
                    if (guestChannel != null) guestChannel.Tick();
                    if (guestFast != null) guestFast.Tick();
                    if (guestChannel != null && guestFast != null
                        && guestChannel.IsOpen && guestFast.IsOpen
                        && hostChannel.IsOpen && hostFast.IsOpen) break;
                    Thread.Sleep(10);
                }
                LibDataChannelSelectedPair hostPair = null, guestPair = null;
                bool connected = guestChannel != null && guestFast != null
                    && hostChannel.IsOpen && hostFast.IsOpen
                    && guestChannel.IsOpen && guestFast.IsOpen
                    && host.TryGetSelectedPair(out hostPair) && guest.TryGetSelectedPair(out guestPair);
                if (connected)
                {
                    byte[] hello = Encoding.UTF8.GetBytes("pre-subscription-hello");
                    bool helloQueued = guestChannel.TrySend(hello, 0, hello.Length);
                    for (int i = 0; i < 60; i++)
                    {
                        hostChannel.Tick();
                        Thread.Sleep(5);
                    }
                    byte[] helloReceived = null;
                    Action<byte[], int> receiveHello = delegate(byte[] bytes, int count)
                    {
                        if (count != hello.Length) return;
                        var copy = new byte[count];
                        Array.Copy(bytes, copy, count);
                        helloReceived = copy;
                    };
                    hostChannel.Message += receiveHello;
                    for (int i = 0; i < 100 && helloReceived == null; i++)
                    {
                        hostChannel.Tick();
                        Thread.Sleep(5);
                    }
                    hostChannel.Message -= receiveHello;
                    bool helloRetained = helloQueued && helloReceived != null
                        && Encoding.UTF8.GetString(helloReceived) == "pre-subscription-hello";
                    check("WebRTC native: a first message survives Tick calls before Message subscription",
                        helloRetained, "queued=" + helloQueued + " received=" + (helloReceived != null));

                    owner.GetMethod("AttachChannel", hidden).Invoke(connection, new object[] { guestChannel });
                    owner.GetMethod("AttachFastChannel", hidden).Invoke(connection, new object[] { guestFast });
                    owner.GetMethod("TryReady", hidden).Invoke(connection, null);
                    using (var sender = new WebRtcDataChannelLink(hostChannel, hostFast, hostPair.CandidateType,
                               WebRtcDataChannelLink.ProtocolEpoch))
                    using (var receiver = connection.Link)
                    {
                        byte[] body = new byte[96 * 1024 + 13];
                        for (int i = 0; i < body.Length; i++) body[i] = (byte)(i * 17 + 3);
                        bool queued = sender.TrySend(new NetMessage(NetMsg.Snapshot, body));
                        byte[] fastBody = new byte[22 * 1024];
                        for (int i = 0; i < fastBody.Length; i++) fastBody[i] = (byte)(i * 13 + 9);
                        var fast = new NetMessage(NetMsg.Groups, fastBody)
                        {
                            PreferFast = true
                        };
                        bool fastQueued = sender.TrySend(fast);
                        NetMessage received = null, receivedFast = null;
                        bool got = false, gotFast = false;
                        for (int i = 0; i < 400 && (!got || !gotFast); i++)
                        {
                            sender.Tick(.01f);
                            receiver.Tick(.01f);
                            NetMessage next;
                            while (receiver.TryReceive(out next))
                            {
                                if (next.Type == NetMsg.Snapshot) { received = next; got = true; }
                                else if (next.Type == NetMsg.Groups) { receivedFast = next; gotFast = true; }
                            }
                            if (!got || !gotFast) Thread.Sleep(2);
                        }
                        ok = queued && got && received.Type == NetMsg.Snapshot
                            && received.Payload.Length == body.Length
                            && fastQueued && gotFast && receivedFast.FastSequence > 0
                            && receivedFast.FastTimestamp > 0
                            && receivedFast.Payload.Length == fastBody.Length;
                        if (ok)
                        {
                            for (int i = 0; i < body.Length; i++)
                                if (received.Payload[i] != body[i]) { ok = false; break; }
                            for (int i = 0; ok && i < fastBody.Length; i++)
                                if (receivedFast.Payload[i] != fastBody[i]) { ok = false; break; }
                        }
                        detail = "pair=" + hostPair.CandidateType + "/" + guestPair.CandidateType
                            + " reliable=" + queued + "/" + got
                            + " fast=" + fastQueued + "/" + gotFast;
                        if (ok) NativeCloseKeepsLastReceipt(check, connection, sender, receiver, hostChannel, guestChannel);
                    }
                }
                else detail = "native DataChannel did not open before deadline";
            }
        }
        catch (Exception e) { ok = false; detail = e.GetType().Name + ": " + e.Message; }
        check("WebRTC native: local SDP/ICE loopback carries reliable and fast channels together",
            ok, detail);
    }

    private static void NativeCloseKeepsLastReceipt(Action<string, bool, string> check,
        CloudflareWebRtcConnection connection, WebRtcDataChannelLink sender, WebRtcDataChannelLink receiver,
        LibDataChannelDataChannel host, LibDataChannelDataChannel guest)
    {
        int drops = 0, releases = 0, packets = 0;
        // The host removes and disposes the connection when its failure callback fires.
        connection.Failed += (source, reason) => { releases++; source.Dispose(); };
        receiver.OnDropped += _ => drops++;
        guest.Message += (bytes, count) => packets++;
        // Queue more than the decoded inbox can hold. The native close marker
        // now sits several 256-event pumps behind the first pending result.
        const int prefix = 1280;
        for (ushort i = 0; i < prefix; i++)
        {
            sender.Send(NetCmd.EncResult(i, true, "done"));
            if ((i + 1) % 32 == 0) sender.Tick(0f);
        }
        sender.Send(NetCmd.EncResult(1400, true, "ok"));
        sender.Send(new NetMessage(NetMsg.Bye, new NetWriter().Text("finished").Build()));
        sender.Tick(0f);
        bool sent = sender.PendingFrameCount == 0;
        host.Close();
        bool closed = SpinWait.SpinUntil(() => !guest.IsOpen, 5000);
        int received = 0;
        bool ordered = true;
        NetMessage message;
        for (int frame = 0; received < prefix && frame < 48; frame++)
        {
            receiver.Tick(.01f);
            for (int n = 0; n < 32 && received < prefix && receiver.TryReceive(out message); n++)
            {
                ordered &= message.Type == NetMsg.CmdResult && new NetReader(message.Payload).U16() == received;
                received++;
            }
        }
        // OnClosed clears IsOpen just before enqueuing the actual close event.
        if (drops == 0) SpinWait.SpinUntil(() => { receiver.Tick(0f); return drops != 0; }, 1000);
        bool held = drops == 1 && releases == 0 && !receiver.Connected && receiver.HasPendingMessages;
        bool receipt = receiver.TryReceive(out message) && message.Type == NetMsg.CmdResult
            && new NetReader(message.Payload).U16() == 1400;
        bool bye = receiver.TryReceive(out message) && message.Type == NetMsg.Bye
            && new NetReader(message.Payload).Text() == "finished";
        bool drained = !receiver.TryReceive(out message) && !receiver.HasPendingMessages;
        receiver.Dispose();
        check("WebRTC native: a paused receiver reads the last receipt and Bye before connection teardown",
            sent && closed && packets == prefix + 2 && received == prefix && ordered && held
                && receipt && bye && drained && drops == 1 && releases == 1,
            "sent=" + sent + " closed=" + closed + " packets=" + packets + " held=" + held
                + " prefix=" + received + " ordered=" + ordered + " receipt=" + receipt
                + " bye=" + bye + " drops=" + drops + " releases=" + releases);
    }

    private static string WaitDescription(LibDataChannelPeer peer, string type, int timeoutMs)
    {
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < timeoutMs)
        {
            LibDataChannelPeer.Event value;
            while (peer.TryDequeue(out value))
                if (value.Kind == LibDataChannelPeer.EventKind.LocalDescription
                    && value.Type == type) return value.Text;
            Thread.Sleep(5);
        }
        throw new TimeoutException("native " + type + " description timed out");
    }
}
