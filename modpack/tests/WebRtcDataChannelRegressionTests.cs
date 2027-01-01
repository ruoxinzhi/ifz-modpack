using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using IFZ.ModPack;

internal static class WebRtcDataChannelRegressionTests
{
    private sealed class FakeChannel : IWebRtcDataChannel, IWebRtcDataChannelPump
    {
        public readonly List<byte[]> Sent = new List<byte[]>();
        public int MaxMessageSize { get; set; } = 1024;
        private int _bufferedAmount;
        public int BufferedAmount
        {
            get
            {
                if (ThrowStatus) throw new InvalidOperationException("native status failed");
                return _bufferedAmount;
            }
            set { _bufferedAmount = value; }
        }
        public bool IsOpen { get; set; } = true;
        public bool RejectSends;
        public bool ThrowStatus;
        public bool ThrowSend;
        public bool Closed;
        public Action SendObserved;
        public int Pumps;
        public byte[] OnNextPump;
        public event Action<byte[], int> Message;
        public event Action<string> ClosedEvent;

        public bool TrySend(byte[] buffer, int offset, int count)
        {
            if (!IsOpen || RejectSends || count > MaxMessageSize) return false;
            if (ThrowSend) throw new InvalidOperationException("native send failed");
            byte[] copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            Sent.Add(copy);
            if (SendObserved != null) SendObserved();
            return true;
        }

        public void Push(byte[] chunk)
        { if (Message != null) Message(chunk, chunk.Length); }

        public void Tick()
        {
            Pumps++;
            byte[] packet = OnNextPump;
            OnNextPump = null;
            if (packet != null) Push(packet);
        }

        public void Drop(string reason)
        {
            IsOpen = false;
            if (ClosedEvent != null) ClosedEvent(reason);
        }

        public void Close()
        {
            Closed = true;
            IsOpen = false;
        }

        public void Dispose() { Close(); }
    }

    public static void Run(Action<string, bool, string> check)
    {
        FastChannelContract(check);
        SingleChunkBurst(check);
        FastChannelSeparatesTraffic(check);
        FastFailuresStayNonBlocking(check);
        ReliableBarrierFencesDelayedFastState(check);
        StreamIdsStayIsolatedAcrossChannels(check);
        ReliableStreamIdsSurviveControlWrap(check);
        LargeFrameRoundTrip(check);
        MalformedAndBudgetFailures(check);
        BackpressureAndTransportMetadata(check);
        ControlCapacityUnderBackpressure(check);
        GracefulByeDelivery(check);
        SessionDrainsClosedChannel(check);
        ClosedTailHonorsBudget(check);
        BurstDoesNotOverrunInbox(check, false);
        BurstDoesNotOverrunInbox(check, true);
        SlowBaselineReceiver(check, false);
        SlowBaselineReceiver(check, true);
        SlowBaselineReceiver(check, false, 65536, 15);
        ClosedTailCanBeAborted(check);
        CloseAfterFlushDisposeRace(check);
        NativeCallbackCanReenterDuringSend(check);
        SessionPumpsHandshake(check);
        NoExtraFrameForNetworkDispatch(check);
        InputWindows(check);
        ClockAndPongTiming(check);
        IndependentFrameHitches(check);
        LateOrderDispatch(check);
        LateOrderDuringWorldTransfer(check);
    }

    private static void SingleChunkBurst(Action<string, bool, string> check)
    {
        const int size = 4096, n = 32;
        var reliable = new FakeChannel { MaxMessageSize = 8192 };
        var fast = new FakeChannel { MaxMessageSize = 8192 };
        using (var link = new WebRtcDataChannelLink(reliable, fast, "host", 42))
        {
            for (byte i = 1; i <= n; i++)
            {
                var body = new byte[size];
                body[0] = body[size - 1] = i;
                link.Send(new NetMessage(NetMsg.Snapshot, body));
                link.Send(new NetMessage(NetMsg.Units, body) { PreferFast = true });
            }
            link.Tick(0); link.Tick(0);
            for (int i = 0; i < n; i++)
            {
                reliable.Push(reliable.Sent[i]); fast.Push(fast.Sent[i]);
                Array.Clear(reliable.Sent[i], 0, reliable.Sent[i].Length);
                Array.Clear(fast.Sent[i], 0, fast.Sent[i].Length);
            }
            // Measure only decoding, after the callbacks release their buffers.
            long before = GC.GetAllocatedBytesForCurrentThread();
            link.PumpIncoming();
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            bool intact = link.Connected;
            for (int i = 0; i < 2 * n; i++)
            {
                NetMessage msg;
                int id = 1 + i / 2;
                intact &= link.TryReceive(out msg) && msg.Payload.Length == size
                    && msg.Payload[0] == id && msg.Payload[size - 1] == id
                    && (i % 2 == 0 ? msg.Type == NetMsg.Snapshot && msg.FastSequence == 0
                        : msg.Type == NetMsg.Units && msg.FastSequence == id && msg.FastTimestamp > 0);
            }
            check("WebRTC receive: single chunks keep order and sequence without a second decode copy",
                intact && !link.HasPendingMessages && bytes < 2 * n * (size + 512),
                "intact=" + intact + " allocated=" + bytes + " for " + (2 * n) + " packets");
        }
    }

    // Simulated milliseconds, independent of test-machine speed. Each player
    // changes render cadence halfway through; stalls fall on opposite sides of
    // Update. The other player and the reliable wire keep running throughout.
    private static byte[] FrameSchedule(bool host)
    {
        var fast = new[] { 4, 7, 15, 9, 5, 7, 4, 11, 16, 8 };
        var slow = new[] { 73, 31, 48, 88, 22, 36, 54, 58, 62, 25 };
        var schedule = new byte[6000];
        int hitchAt = host ? 1400 : 3600;
        for (int start = host ? 0 : 3, n = 0; start < 5400; n++)
        {
            int[] profile = (start < 2500) == host ? fast : slow;
            int frame = profile[n % profile.Length], update = start + frame / 3;
            if (start <= hitchAt && start + frame > hitchAt)
            {
                frame += host ? 347 : 483;
                if (!host) update += 483;
            }
            schedule[start] = 1;
            schedule[update] = 2;
            schedule[start + frame - 1] = 3;
            start += frame;
        }
        return schedule;
    }

    private static void IndependentFrameHitches(Action<string, bool, string> check)
    {
        var room = FrameSchedule(true); var player = FrameSchedule(false);
        int[] ackAge = new int[2], clockAge = new int[2];
        int early = 0, late = 0, orders = 0, clocks = 0;
        bool ordered = true;
        for (int mode = 0; mode < 2; mode++)
        {
            var a = new FakeChannel(); var b = new FakeChannel();
            using (var client = new WebRtcDataChannelLink(a, "host", 0x98UL))
            using (var server = new WebRtcDataChannelLink(b, "host", 0x98UL))
            using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
            using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
            {
                host.HostOn(server, 0); guest.JoinOn(client, 0);
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                foreach (var s in new[] { host, guest })
                {
                    typeof(NetSession).GetField("_phase", hidden).SetValue(s, NetPhase.Active);
                    typeof(NetSession).GetProperty("WorldSynchronized").SetValue(s, true);
                }
                typeof(NetSession).GetField("_worldReadySent", hidden).SetValue(guest, true);
                var orderAt = new List<int>(); var clockAt = new List<int>();
                int now = 0, received = 0, acked = 0, synced = 0;
                host.OnCommand = m =>
                {
                    ushort id = new NetReader(m.Payload).U16();
                    ordered &= id == ++received;
                    if (room[now] == 1) early++;
                    if (room[now] == 3) late++;
                    host.SendTo(NetCmd.EncResult(id, true, "ok"));
                };
                guest.OnCmdResult = m =>
                {
                    ordered &= new NetReader(m.Payload).U16() == acked + 1;
                    ackAge[mode] += now - orderAt[acked++];
                };
                guest.OnClock = m =>
                {
                    var r = new NetReader(m.Payload);
                    ordered &= r.I32() == 3 && r.F32() == clockAt[synced] * .001f;
                    clockAge[mode] += now - clockAt[synced++];
                };
                var toHost = new Queue<(int due, byte[] packet)>();
                var toGuest = new Queue<(int due, byte[] packet)>();
                int nextHost = 0, nextGuest = 0, upstream = 0, downstream = 0;
                int lastHost = 0, lastGuest = 0, nextOrder = 0, nextClock = 0;
                for (; now < room.Length; now++)
                {
                    while (toHost.Count > 0 && toHost.Peek().due <= now) b.Push(toHost.Dequeue().packet);
                    while (toGuest.Count > 0 && toGuest.Peek().due <= now) a.Push(toGuest.Dequeue().packet);
                    if (room[now] == 2)
                    {
                        host.Tick((now - lastHost) * .001f); lastHost = now;
                        if (now < 4800 && now >= nextClock)
                        {
                            nextClock = now + 200; clockAt.Add(now);
                            host.SendTo(new NetMessage(NetMsg.Clock, new NetWriter()
                                .I32(3).F32(now * .001f).I32(600).F32(1f).F32(100f + now * .001f).Build()));
                        }
                    }
                    else if (mode == 1 && room[now] == 1) host.PumpEarlyInput();
                    else if (mode == 1 && room[now] == 3) host.PumpLateInput();
                    if (player[now] == 2)
                    {
                        guest.Tick((now - lastGuest) * .001f); lastGuest = now;
                        if (now < 4800 && now >= nextOrder)
                        {
                            nextOrder = now + 47; orderAt.Add(now);
                            guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, (ushort)orderAt.Count));
                        }
                    }
                    else if (mode == 1 && player[now] == 1) guest.PumpEarlyInput();
                    else if (mode == 1 && player[now] == 3) guest.PumpLateInput();
                    // Replay the same asymmetric jitter per packet in both runs;
                    // later packets cannot overtake an earlier reliable one.
                    foreach (var p in a.Sent) toHost.Enqueue((nextHost = Math.Max(nextHost, now + 5 + upstream++ * 7 % 13), p));
                    foreach (var p in b.Sent) toGuest.Enqueue((nextGuest = Math.Max(nextGuest, now + 8 + downstream++ * 11 % 17), p));
                    a.Sent.Clear(); b.Sent.Clear();
                }
                ordered &= host.Active && guest.Active && received == orderAt.Count && acked == received && synced == clockAt.Count;
                if (mode == 0) { orders = received; clocks = synced; }
                else ordered &= received == orders && synced == clocks;
            }
        }
        check("WebRTC independent hitch: early and late input reduce total simulated wait for both orders and clocks",
            ordered && early > 0 && late > 0 && ackAge[1] < ackAge[0] && clockAge[1] < clockAge[0],
            "orders=" + orders + " early=" + early + " late=" + late + " totalAckMs=" + string.Join("/", ackAge)
            + " clocks=" + clocks + " totalClockMs=" + string.Join("/", clockAge) + " ordered=" + ordered);
    }

    private static void ClockAndPongTiming(Action<string, bool, string> check)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var wire = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(wire, "host", 0x97UL))
        using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
        {
            guest.JoinOn(link, 0);
            typeof(NetSession).GetField("_phase", hidden).SetValue(guest, NetPhase.Active);
            typeof(NetSession).GetField("_worldReadySent", hidden).SetValue(guest, true);
            typeof(NetSession).GetProperty("WorldSynchronized").SetValue(guest, true);
            NetMessage clock = null, pong = null;
            bool clockFirst = false, acked = false, snapshot = false;
            guest.OnClock = m => { clock = m; clockFirst = guest.RttMs < 0; ((INetOrderedInbox)link).TryPeek(out pong); };
            guest.OnCmdResult = m => acked = clockFirst && guest.RttMs >= 0;
            guest.OnSnapshot = m => snapshot = true;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            guest.Tick(1.01f);
            wire.Push(WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, 0x97UL,
                new NetWriter().U8(NetMsg.Clock).I32(3).F32(10f).I32(600).F32(1f).F32(100f).Build()));
            wire.Push(WebRtcDataChannelLink.BuildTestChunk(2, 0, 1, 0x97UL, new byte[] { NetMsg.Pong, 1, 0 }));
            wire.Push(WebRtcDataChannelLink.BuildTestChunk(3, 0, 1, 0x97UL, new byte[] { NetMsg.CmdResult, 1, 0, 1 }));
            wire.Push(WebRtcDataChannelLink.BuildTestChunk(4, 0, 1, 0x97UL, new byte[] { NetMsg.Snapshot, 1 }));
            long stop = System.Diagnostics.Stopwatch.GetTimestamp();
            guest.PumpEarlyInput();
            bool early = acked && !snapshot;
            guest.Tick(.31f);
            check("WebRTC receive time: early clock, Pong and receipt stay ordered; world data waits for Tick",
                early && snapshot && clock != null && pong != null && pong.Type == NetMsg.Pong && pong.HeartbeatHandled
                && start <= clock.ReceivedAt && clock.ReceivedAt <= pong.ReceivedAt && pong.ReceivedAt <= stop
                && guest.RttMs >= 0 && guest.RttMs <= (stop - start) * 1000d / System.Diagnostics.Stopwatch.Frequency + .001,
                "early=" + early + " acked=" + acked + " rtt=" + guest.RttMs + " reason=" + guest.Reason);
        }
    }

    private static void InputWindows(Action<string, bool, string> check)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var a = new FakeChannel(); var b = new FakeChannel();
        using (var client = new WebRtcDataChannelLink(a, "host", 0x95UL))
        using (var server = new WebRtcDataChannelLink(b, "host", 0x95UL))
        using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
        using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
        {
            host.HostOn(server, 0); guest.JoinOn(client, 0);
            foreach (var s in new[] { host, guest })
            {
                typeof(NetSession).GetField("_phase", hidden).SetValue(s, NetPhase.Active);
                typeof(NetSession).GetProperty("WorldSynchronized").SetValue(s, true);
            }
            typeof(NetSession).GetField("_worldReadySent", hidden).SetValue(guest, true);
            int orders = 0, receipts = 0, applied = 0;
            long orderAt = 0, receiptAt = 0;
            guest.ApplyPendingWorld = dt => { applied++; return true; };
            host.OnCommand = m => { orders++; orderAt = m.ReceivedAt; host.SendTo(NetCmd.EncResult(1, true, "ok")); };
            guest.OnCmdResult = m => { receipts++; receiptAt = m.ReceivedAt; };
            guest.Tick(.01f); host.Tick(.01f);
            guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 1));
            long before = System.Diagnostics.Stopwatch.GetTimestamp();
            b.OnNextPump = a.Sent[0];
            host.PumpEarlyInput(); host.PumpEarlyInput();
            if (b.Sent.Count > 0) a.OnNextPump = b.Sent[0];
            guest.PumpEarlyInput(); guest.PumpEarlyInput();
            check("WebRTC early input: the first poll dispatches the order and its receipt without rerunning game work",
                orders == 1 && receipts == 1 && applied == 1 && b.Pumps == 2 && a.Pumps == 2
                && orderAt >= before && receiptAt >= orderAt, "orders=" + orders + " receipts=" + receipts + " applied=" + applied);
            guest.Tick(.01f); host.Tick(.01f);
            a.Sent.Clear(); b.Sent.Clear();
            for (int i = 0; i < 20; i++) host.SendTo(new NetMessage(NetMsg.Snapshot, new byte[] { (byte)i }));
            host.PumpLateInput(); host.PumpLateInput();
            bool sameFrame = b.Sent.Count == 8;
            host.Tick(.01f);
            check("WebRTC late output: state generated after Update uses one bounded window, then resumes in order",
                sameFrame && b.Sent.Count == 20 && b.Sent[19][WebRtcDataChannelLink.ChunkHeader + 1] == 19,
                "sameFrame=" + sameFrame + " total=" + b.Sent.Count);
            b.Sent.Clear();
            guest.Tick(.01f);
            for (int i = 0; i < 32; i++) guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, (ushort)(10 + i)));
            guest.Tick(.01f); guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 50));
            foreach (var packet in a.Sent) b.Push(packet);
            int start = orders;
            host.PumpEarlyInput(); host.PumpEarlyInput();
            bool early = orders == start + 8 && b.Sent.Count == 8;
            host.Tick(.53f); host.PumpLateInput();
            bool bounded = orders == start + 32 && b.Sent.Count == 32;
            host.PumpEarlyInput();
            check("WebRTC three polls: a hitch still allows only eight early dispatches and 32 total orders/replies per frame",
                early && bounded && orders == start + 33 && b.Sent.Count == 33,
                "early=" + early + " bounded=" + bounded + " orders=" + (orders - start) + " sent=" + b.Sent.Count);
            // One order was handled in this frame's early window. Spend the
            // remaining 31 dispatch slots without spending the send slots.
            host.OnCommand = m => orders++;
            a.Sent.Clear(); b.Sent.Clear();
            guest.Tick(.01f);
            for (int i = 0; i < 32; i++) guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, (ushort)(60 + i)));
            foreach (var packet in a.Sent) b.Push(packet);
            host.Tick(.04f);
            host.SendTo(new NetMessage(NetMsg.Snapshot, new byte[] { 99 }));
            host.PumpLateInput();
            bool sent = b.Sent.Count == 1 && b.Sent[0][WebRtcDataChannelLink.ChunkHeader] == NetMsg.Snapshot;
            bool held = orders == start + 64 && server.HasPendingMessages;
            host.PumpEarlyInput();
            check("WebRTC late output: exhausted dispatch slots preserve a pending order without blocking post-Update state",
                sent && held && orders == start + 65 && !server.HasPendingMessages,
                "sent=" + sent + " held=" + held + " orders=" + (orders - start));
        }
    }

    private static void SlowBaselineReceiver(Action<string, bool, string> check, bool legacy, int total = 9000, int guestRate = 30)
    {
        var a = new FakeChannel(); var b = new FakeChannel();
        using (var sender = new WebRtcDataChannelLink(a, "host", 93))
        using (var receiver = new WebRtcDataChannelLink(b, "host", 93))
        using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
        using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
        {
            host.HostOn(sender, 0); guest.JoinOn(receiver, 0);
            var phase = typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic);
            phase.SetValue(host, NetPhase.Active); phase.SetValue(guest, NetPhase.Active);
            int built = 0, received = 0, peak = 0, maxDispatch = 0; bool ordered = true;
            IEnumerable<NetMessage> Stream()
            {
                while (built < total) yield return new NetMessage(NetMsg.Snapshot, new NetWriter().I32(++built).Build());
            }
            host.OnWorldReady = () => host.BeginBaseline(Stream());
            guest.OnSnapshot = m => { if (new NetReader(m.Payload).I32() != ++received) ordered = false; };
            guest.SendTo(new NetMessage(NetMsg.WorldReady, new byte[0]));
            for (int tick = 0; tick < total / 24 + 725 && host.Active && guest.Active && !guest.WorldSynchronized; tick++)
            {
                int before = received;
                if (legacy || tick < 8 || tick >= 55) guest.Tick(1f / guestRate);
                maxDispatch = Math.Max(maxDispatch, received - before);
                foreach (var packet in b.Sent)
                {
                    byte type = packet[WebRtcDataChannelLink.ChunkHeader];
                    if (!legacy || type == NetMsg.WorldReady || type == NetMsg.Ping || type == NetMsg.Pong) a.Push(packet);
                }
                b.Sent.Clear();
                for (int i = 0; i < 120 / guestRate; i++) host.Tick(1f / 120);
                foreach (var packet in a.Sent) b.Push(packet);
                a.Sent.Clear(); peak = Math.Max(peak, built - received);
            }
            check("WebRTC baseline: 120 Hz host completes " + total + " ordered messages for a " + guestRate
                + (legacy ? " Hz legacy guest" : " Hz guest that stops pumping and resumes"),
                ordered && maxDispatch <= 32 && peak <= 1024 && received == total && host.WorldSynchronized && guest.WorldSynchronized,
                "received=" + received + " peak=" + peak + " perTick=" + maxDispatch + " " + guest.Reason);
        }
    }

    private static void LateOrderDuringWorldTransfer(Action<string, bool, string> check)
    {
        var wire = new FakeChannel();
        var clientWire = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(wire, "host", 0x94UL))
        using (var client = new WebRtcDataChannelLink(clientWire, "host", 0x94UL))
        using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
        {
            host.HostOn(link, 0);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(host, NetPhase.Active);
            typeof(NetSession).GetProperty("WorldSynchronized").SetValue(host, true);
            host.OnCommand = cmd => host.SendTo(NetCmd.EncResult(new NetReader(cmd.Payload).U16(), true, "ok"));
            byte[] data = new byte[70 * 1024];
            data[data.Length - 1] = 123;
            host.SendTo(new NetMessage(NetMsg.Snapshot, data));
            host.Tick(.01f);
            client.Send(NetCmd.EncSquadMove(77, 2, 3, 51));
            client.Tick(.01f);
            wire.OnNextPump = clientWire.Sent[0];
            host.PumpLateInput();
            foreach (var packet in wire.Sent) clientWire.Push(packet);
            client.Tick(.01f);
            NetMessage received;
            bool immediate = client.TryReceive(out received) && received.Type == NetMsg.CmdResult
                && new NetReader(received.Payload).U16() == 51;
            check("WebRTC lag: a late order gets its receipt this frame even during a large world transfer",
                immediate && wire.Sent.Count <= 32, "sameFrame=" + immediate + " chunks=" + wire.Sent.Count);
            wire.Sent.Clear();
            host.Tick(.01f);
            host.PumpLateInput();
            bool fullBudget = wire.Sent.Count == 32;
            host.Tick(.01f);
            host.PumpLateInput();
            foreach (var packet in wire.Sent) clientWire.Push(packet);
            client.Tick(.01f);
            check("WebRTC lag: an unused late slot still advances the transfer without losing world data",
                fullBudget && client.TryReceive(out received) && received.Type == NetMsg.Snapshot
                    && received.Payload.Length == data.Length && received.Payload[data.Length - 1] == 123
                    && !client.HasPendingMessages, "fullBudget=" + fullBudget + " tailChunks=" + wire.Sent.Count);
        }
    }

    private static void LateOrderDispatch(Action<string, bool, string> check)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var a = new FakeChannel(); var b = new FakeChannel();
        using (var guestLink = new WebRtcDataChannelLink(a, "host", 0x93UL))
        using (var hostLink = new WebRtcDataChannelLink(b, "host", 0x93UL))
        using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
        using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
        {
            host.HostOn(hostLink, 0); guest.JoinOn(guestLink, 0);
            foreach (var s in new[] { host, guest })
            {
                typeof(NetSession).GetField("_phase", hidden).SetValue(s, NetPhase.Active);
                typeof(NetSession).GetProperty("WorldSynchronized").SetValue(s, true);
            }
            typeof(NetSession).GetField("_worldReadySent", hidden).SetValue(guest, true);
            int applied = 0, orders = 0, receipts = 0;
            guest.ApplyPendingWorld = dt => { applied++; return true; };
            host.OnCommand = m => { orders++; host.SendTo(NetCmd.EncResult(1, true, "ok")); };
            guest.OnCmdResult = m => receipts++;
            guest.Tick(.01f); host.Tick(.01f);
            guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 1));
            b.OnNextPump = a.Sent[0];
            host.PumpLateInput();
            if (b.Sent.Count > 0) a.OnNextPump = b.Sent[0];
            guest.PumpLateInput();
            check("Late input: WebRTC command and receipt finish before the next Update without reapplying the world",
                orders == 1 && receipts == 1 && applied == 1, "orders=" + orders + " receipts=" + receipts + " world=" + applied);
            guest.Tick(.01f); host.Tick(.01f);
            int before = receipts;
            b.Sent.Clear();
            host.SendSaveNotice(true);
            host.SendTo(NetCmd.EncResult(2, true, "after save"));
            host.Tick(.01f);
            foreach (var packet in b.Sent) a.Push(packet);
            guest.PumpLateInput();
            bool held = receipts == before && applied == 2;
            guest.Tick(.01f);
            check("Late input: a save notice remains a FIFO barrier to a later receipt",
                held && receipts == before + 1 && applied == 3, "held=" + held + " receipts=" + receipts);
            a.Sent.Clear();
            for (int i = 0; i < 32; ++i) guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, (ushort)(i + 10)));
            foreach (var packet in a.Sent) b.Push(packet);
            int sentBefore = b.Sent.Count;
            int beforeOrders = orders;
            host.Tick(.01f);
            guest.Tick(.01f); guest.SendCommand(NetCmd.EncSquadMove(77, 2, 3, 56));
            b.OnNextPump = a.Sent[a.Sent.Count - 1];
            host.PumpLateInput();
            bool bounded = orders == beforeOrders + 32 && b.Sent.Count == sentBefore + 32;
            host.Tick(.01f);
            check("Late input: a full 32-message update defers overflow, with no second write allowance",
                bounded && orders == beforeOrders + 33 && b.Sent.Count == sentBefore + 33,
                "bounded=" + bounded + " received=" + (orders - beforeOrders));
        }
    }

    private static void NoExtraFrameForNetworkDispatch(Action<string, bool, string> check)
    {
        var probes = new FakeChannel();
        using (var probe = new WebRtcDataChannelLink(probes, "host", 0x90UL))
        {
            probe.Tick(.91f);
            bool quiet = probes.Sent.Count == 0;
            probe.Tick(.21f); probe.Tick(.91f);
            int regular = probes.Sent.Count;
            probe.Tick(3.95f); probe.Tick(.08f);
            check("WebRTC: uneven frames retain both heartbeat deadlines; a long stall sends only one probe",
                quiet && regular == 2 && probes.Sent.Count == 3
                && probes.Sent[2][WebRtcDataChannelLink.ChunkHeader] == NetMsg.Ping,
                "before stall=" + regular + " total=" + probes.Sent.Count);
        }
        var wire = new FakeChannel();
        var peer = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(wire, "host", 0x91UL))
        using (var other = new WebRtcDataChannelLink(peer, "host", 0x91UL))
        using (var host = new NetSession(NetRole.Host, "1.4.2") { Diagnostic = true })
        {
            other.Tick(1.01f);
            check("WebRTC latency: a due ping leaves in the same pump",
                peer.Sent.Count == 1 && peer.Sent[0][WebRtcDataChannelLink.ChunkHeader] == NetMsg.Ping,
                "sent=" + peer.Sent.Count);
            other.Tick(.01f);
            host.HostOn(link, 0);
            wire.OnNextPump = peer.Sent[0];
            host.Tick(.01f);
            check("WebRTC latency: a received ping is answered before the next frame",
                wire.Pumps == 1 && wire.Sent.Count == 1 && wire.Sent[0][WebRtcDataChannelLink.ChunkHeader] == NetMsg.Pong,
                "pumps=" + wire.Pumps + " sent=" + wire.Sent.Count);
        }

        var guestWire = new FakeChannel();
        var hostWire = new FakeChannel();
        using (var guestLink = new WebRtcDataChannelLink(guestWire, "host", 0x92UL))
        using (var hostLink = new WebRtcDataChannelLink(hostWire, "host", 0x92UL))
        using (var host = new NetSession(NetRole.Host, "1.4.2") { Diagnostic = true })
        using (var guest = new NetSession(NetRole.Client, "1.4.2") { Diagnostic = true })
        {
            host.HostOn(hostLink, 0);
            guest.JoinOn(guestLink, 0);
            // Isolate live traffic from identity setup; the packet path itself is real.
            var phase = typeof(NetSession).GetField("_phase", BindingFlags.NonPublic | BindingFlags.Instance);
            phase.SetValue(host, NetPhase.Active);
            phase.SetValue(guest, NetPhase.Active);
            int commands = 0, receipts = 0;
            host.OnCommand = cmd => { commands++; host.SendTo(new NetMessage(NetMsg.CmdResult, cmd.Payload)); };
            guest.OnCmdResult = msg => { if (msg.Payload[0] == 42) receipts++; };
            guest.SendCommand(new NetMessage(NetMsg.Command, new byte[] { 42 }));
            check("WebRTC latency: a player order after Update can leave before the next game frame",
                guestWire.Sent.Count == 1 && guestWire.Pumps == 0, "sent=" + guestWire.Sent.Count);
            guest.Tick(.02f);
            hostWire.OnNextPump = guestWire.Sent[0];
            host.Tick(.02f);
            if (hostWire.Sent.Count > 0) guestWire.OnNextPump = hostWire.Sent[0];
            guest.Tick(.02f);
            check("WebRTC latency: command and receipt dispatch on their first respective receive frames",
                commands == 1 && receipts == 1 && hostWire.Pumps == 1 && guestWire.Pumps == 2,
                "commands=" + commands + " receipts=" + receipts);
            guestWire.Sent.Clear();
            for (int i = 0; i < 36; i++) guest.SendCommand(new NetMessage(NetMsg.Command, new byte[] { 43 }));
            check("WebRTC latency: immediate player orders share the existing per-frame send budget",
                guestWire.Sent.Count == 32 && guestLink.PendingFrameCount == 4, "sent=" + guestWire.Sent.Count);
            guest.Tick(.01f);
            check("WebRTC latency: overflow after immediate orders drains once next frame",
                guestWire.Sent.Count == 36 && guestLink.PendingFrameCount == 0, "sent=" + guestWire.Sent.Count);
        }
    }

    private static void FastChannelContract(Action<string, bool, string> check)
    {
        MethodInfo method = typeof(LibDataChannelPeer).GetMethod(
            "DataChannelReliability", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        bool unordered = false, unreliable = false, lifetime = false, noRetransmit = false;
        if (method != null)
        {
            object value = method.Invoke(null, new object[] { true });
            Type type = value.GetType();
            unordered = (bool)type.GetField("Unordered").GetValue(value);
            unreliable = (bool)type.GetField("Unreliable").GetValue(value);
            uint ms = (uint)type.GetField("MaxPacketLifeTime").GetValue(value);
            uint retries = (uint)type.GetField("MaxRetransmits").GetValue(value);
            lifetime = ms >= 100 && ms <= 200;
            noRetransmit = retries == 0;
        }
        check("WebRTC fast channel: unordered partial reliability never blocks later position packets",
            method != null && unordered && unreliable && lifetime && noRetransmit,
            "unordered=" + unordered + " unreliable=" + unreliable
                + " lifetime=" + lifetime + " noRetransmit=" + noRetransmit);
    }

    private static void FastChannelSeparatesTraffic(Action<string, bool, string> check)
    {
        var reliable = new FakeChannel { MaxMessageSize = 1024 };
        var fast = new FakeChannel { MaxMessageSize = 1024 };
        var peerReliable = new FakeChannel { MaxMessageSize = 1024 };
        var peerFast = new FakeChannel { MaxMessageSize = 1024 };
        ConstructorInfo constructor = typeof(WebRtcDataChannelLink).GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new[] { typeof(IWebRtcDataChannel), typeof(IWebRtcDataChannel), typeof(string), typeof(ulong) }, null);
        FieldInfo preferFast = typeof(NetMessage).GetField("PreferFast",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        FieldInfo sequence = typeof(NetMessage).GetField("FastSequence",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        FieldInfo timestamp = typeof(NetMessage).GetField("FastTimestamp",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        bool separated = false, delivered = false, ordered = false, stamped = false;
        if (constructor != null && preferFast != null && sequence != null && timestamp != null)
        {
            using (var sender = (WebRtcDataChannelLink)constructor.Invoke(
                new object[] { reliable, fast, "host", 0x41UL }))
            using (var receiver = (WebRtcDataChannelLink)constructor.Invoke(
                new object[] { peerReliable, peerFast, "host", 0x41UL }))
            {
                var live = new NetMessage(NetMsg.Groups, new byte[] { 1, 2, 3, 4 });
                preferFast.SetValue(live, true);
                bool queued = sender.TrySend(live);
                sender.Tick(.01f);
                separated = queued && fast.Sent.Count == 1 && reliable.Sent.Count == 0;
                if (separated)
                {
                    for (int i = 0; i < fast.Sent.Count; i++) peerFast.Push(fast.Sent[i]);
                    receiver.Tick(.01f);
                    NetMessage got;
                    delivered = receiver.TryReceive(out got)
                        && got.Type == NetMsg.Groups;
                    if (delivered)
                        stamped = (uint)sequence.GetValue(got) > 0 && (ulong)timestamp.GetValue(got) > 0;
                }
                bool commandQueued = sender.TrySend(new NetMessage(NetMsg.Chat, new byte[] { 9 }));
                sender.Tick(.01f);
                ordered = commandQueued && reliable.Sent.Count == 1 && fast.Sent.Count == 1;
                fast.Drop("fast path lost");
                var fallback = new NetMessage(NetMsg.Groups, new byte[] { 7, 8, 9 });
                preferFast.SetValue(fallback, true);
                bool fallbackQueued = sender.TrySend(fallback);
                sender.Tick(.01f);
                ordered &= fallbackQueued && sender.Connected
                    && reliable.Sent.Count == 3 && fast.Sent.Count == 1;
            }
        }
        check("WebRTC fast channel: live positions use fast while commands stay ordered reliable",
            separated && delivered && ordered && stamped,
            "separated=" + separated + " delivered=" + delivered
                + " reliable=" + ordered + " stamped=" + stamped);
        bool independentUnderReliableBackpressure = false;
        if (constructor != null && preferFast != null)
        {
            var blockedReliable = new FakeChannel { MaxMessageSize = 1024, BufferedAmount = 512 * 1024 };
            var availableFast = new FakeChannel { MaxMessageSize = 1024 };
            using (var sender = (WebRtcDataChannelLink)constructor.Invoke(
                new object[] { blockedReliable, availableFast, "host", 0x47UL }))
            {
                bool commandQueued = sender.TrySend(new NetMessage(NetMsg.Chat, new byte[] { 9 }));
                var live = new NetMessage(NetMsg.Groups, new byte[] { 1, 2, 3 }) { PreferFast = true };
                bool liveQueued = sender.TrySend(live);
                sender.Tick(.01f);
                independentUnderReliableBackpressure = commandQueued && liveQueued
                    && blockedReliable.Sent.Count == 0 && availableFast.Sent.Count == 1 && sender.Connected;
                blockedReliable.BufferedAmount = 0;
                sender.Tick(.01f);
                independentUnderReliableBackpressure &= blockedReliable.Sent.Count == 1;
            }
        }
        check("WebRTC fast channel: reliable backpressure does not stall fresh fast state",
            independentUnderReliableBackpressure,
            "independent=" + independentUnderReliableBackpressure);
        bool lossIndependent = false;
        if (constructor != null && preferFast != null)
        {
            var lossReliable = new FakeChannel { MaxMessageSize = 1024 };
            var lossFast = new FakeChannel { MaxMessageSize = 1024 };
            var peerLossReliable = new FakeChannel { MaxMessageSize = 1024 };
            var peerLossFast = new FakeChannel { MaxMessageSize = 1024 };
            using (var sender = (WebRtcDataChannelLink)constructor.Invoke(
                new object[] { lossReliable, lossFast, "host", 0x43UL }))
            using (var receiver = (WebRtcDataChannelLink)constructor.Invoke(
                new object[] { peerLossReliable, peerLossFast, "host", 0x43UL }))
            {
                var lostPosition = new NetMessage(NetMsg.Groups, new byte[] { 1, 3, 5 });
                preferFast.SetValue(lostPosition, true);
                sender.TrySend(lostPosition);
                sender.TrySend(new NetMessage(NetMsg.Chat, new byte[] { 9 }));
                sender.Tick(.01f);
                // The fast packet is deliberately never delivered. The reliable
                // command must still be consumed on its own channel immediately.
                if (lossReliable.Sent.Count > 0) peerLossReliable.Push(lossReliable.Sent[0]);
                receiver.Tick(.01f);
                NetMessage got;
                lossIndependent = lossFast.Sent.Count == 1 && lossReliable.Sent.Count == 1
                    && receiver.Connected && receiver.TryReceive(out got) && got.Type == NetMsg.Chat;
            }
        }
        check("WebRTC fast channel: a lost position packet cannot head-of-line block a command",
            lossIndependent, "lossIndependent=" + lossIndependent);
        bool largeReliable = false;
        if (constructor != null && preferFast != null)
        {
            var bigReliable = new FakeChannel { MaxMessageSize = 1024 };
            var bigFast = new FakeChannel { MaxMessageSize = 1024 };
            using (var sender = (WebRtcDataChannelLink)constructor.Invoke(
                new object[] { bigReliable, bigFast, "host", 0x42UL }))
            {
                var large = new NetMessage(NetMsg.Groups, new byte[2000]);
                preferFast.SetValue(large, true);
                bool queued = sender.TrySend(large);
                sender.Tick(.01f);
                largeReliable = queued && bigFast.Sent.Count == 0 && bigReliable.Sent.Count > 0;
            }
        }
        check("WebRTC fast channel: oversized state falls back intact to reliable framing",
            largeReliable, "largeReliable=" + largeReliable);
    }

    private static void FastFailuresStayNonBlocking(Action<string, bool, string> check)
    {
        bool rejected = false, thrown = false, dropped = false;
        foreach (bool throwSend in new[] { false, true })
        {
            var reliable = new FakeChannel { MaxMessageSize = 1024 };
            var fast = new FakeChannel { MaxMessageSize = 1024, RejectSends = !throwSend, ThrowSend = throwSend };
            using (var sender = new WebRtcDataChannelLink(reliable, fast, "host", 0x45UL))
            {
                var live = new NetMessage(NetMsg.Groups, new byte[] { 1, 2, 3 }) { PreferFast = true };
                var commandState = new NetMessage(NetMsg.Buildings, new byte[] { 4, 5, 6 });
                bool queuedLive = sender.TrySend(live);
                bool queuedReliable = sender.TrySend(commandState);
                sender.Tick(.01f);
                bool good = queuedLive && queuedReliable && sender.Connected
                    && reliable.Sent.Count == 1 && fast.Sent.Count == 0;
                if (throwSend) good &= fast.Closed;
                if (throwSend) thrown = good; else rejected = good;
            }
        }
        var fullReliable = new FakeChannel { MaxMessageSize = 1024 };
        var fullFast = new FakeChannel { MaxMessageSize = 1024 };
        using (var sender = new WebRtcDataChannelLink(fullReliable, fullFast, "host", 0x46UL))
        {
            for (int i = 0; i < 256; i++)
                sender.TrySend(new NetMessage(NetMsg.Buildings, new byte[] { (byte)i }));
            var fast = new NetMessage(NetMsg.Groups, new byte[] { 9 }) { PreferFast = true };
            dropped = sender.TrySend(fast) && sender.Connected;
        }
        check("WebRTC fast channel: rejected/throwing fast sends and full fast queues never block reliable or kick the room",
            rejected && thrown && dropped,
            "rejected=" + rejected + " thrown=" + thrown + " fullDropHandled=" + dropped);
    }

    private static void ReliableBarrierFencesDelayedFastState(Action<string, bool, string> check)
    {
        var reliable = new FakeChannel { MaxMessageSize = 1024 };
        var fast = new FakeChannel { MaxMessageSize = 1024 };
        var peerReliable = new FakeChannel { MaxMessageSize = 1024 };
        var peerFast = new FakeChannel { MaxMessageSize = 1024 };
        using (var sender = new WebRtcDataChannelLink(reliable, fast, "host", 0x47UL))
        using (var receiver = new WebRtcDataChannelLink(peerReliable, peerFast, "host", 0x47UL))
        {
            var delayed = new NetMessage(NetMsg.Units, new byte[] { 1, 2, 3 }) { PreferFast = true };
            var correction = new NetMessage(NetMsg.Units, new byte[] { 4, 5, 6 });
            bool queued = sender.TrySend(delayed) && sender.TrySend(correction);
            sender.Tick(.01f);
            for (int i = 0; i < reliable.Sent.Count; i++) peerReliable.Push(reliable.Sent[i]);
            receiver.Tick(.01f);
            NetMessage corrected;
            bool gotCorrection = receiver.TryReceive(out corrected)
                && corrected.Payload.Length == 3 && corrected.Payload[0] == 4
                && corrected.FastWatermark == 1U;
            bool barrierConsumed = !receiver.HasPendingMessages;
            for (int i = 0; i < fast.Sent.Count; i++) peerFast.Push(fast.Sent[i]);
            receiver.Tick(.01f);
            NetMessage delayedMessage;
            bool acceptedDelayed = receiver.TryReceive(out delayedMessage);
            bool delayedStamped = acceptedDelayed && delayedMessage.FastSequence == 1U
                && delayedMessage.FastTimestamp > 0UL;
            check("WebRTC fast channel: reliable correction carries the sender watermark for entity filtering",
                queued && reliable.Sent.Count >= 2 && fast.Sent.Count == 1
                    && barrierConsumed && gotCorrection && delayedStamped,
                "reliablePackets=" + reliable.Sent.Count + " fast=" + fast.Sent.Count
                    + " correction=" + gotCorrection + " delayed=" + delayedStamped
                    + " barrierConsumed=" + barrierConsumed);
        }
        bool closedBarrier = false;
        var closedReliable = new FakeChannel { MaxMessageSize = 1024 };
        var closedFast = new FakeChannel { MaxMessageSize = 1024 };
        var peerClosedReliable = new FakeChannel { MaxMessageSize = 1024 };
        var peerClosedFast = new FakeChannel { MaxMessageSize = 1024 };
        using (var sender = new WebRtcDataChannelLink(closedReliable, closedFast, "host", 0x48UL))
        using (var receiver = new WebRtcDataChannelLink(peerClosedReliable, peerClosedFast, "host", 0x48UL))
        {
            var live = new NetMessage(NetMsg.Units, new byte[] { 1, 2, 3 }) { PreferFast = true };
            sender.TrySend(live);
            sender.Tick(.01f);
            closedFast.Drop("fast disabled");
            sender.TrySend(new NetMessage(NetMsg.Units, new byte[] { 4, 5, 6 }));
            sender.Tick(.01f);
            for (int i = 0; i < closedReliable.Sent.Count; i++) peerClosedReliable.Push(closedReliable.Sent[i]);
            receiver.Tick(.01f);
            NetMessage corrected;
            closedBarrier = closedReliable.Sent.Count >= 2
                && receiver.TryReceive(out corrected) && corrected.FastWatermark == 1U;
        }
        check("WebRTC fast channel: reliable updates keep advancing the watermark after fast closes",
            closedBarrier, "closedBarrier=" + closedBarrier);
    }

    private static void StreamIdsStayIsolatedAcrossChannels(Action<string, bool, string> check)
    {
        var reliable = new FakeChannel { MaxMessageSize = 1024 };
        var fast = new FakeChannel { MaxMessageSize = 1024 };
        var peerReliable = new FakeChannel { MaxMessageSize = 1024 };
        var peerFast = new FakeChannel { MaxMessageSize = 1024 };
        using (var sender = new WebRtcDataChannelLink(reliable, fast, "host", 0x44UL))
        using (var receiver = new WebRtcDataChannelLink(peerReliable, peerFast, "host", 0x44UL))
        {
            byte[] body = new byte[40 * 1000];
            for (int i = 0; i < body.Length; i++) body[i] = (byte)(i * 7 + 3);
            sender.TrySend(new NetMessage(NetMsg.Snapshot, body));
            sender.Tick(.01f);
            int reliableSeen = 0;
            for (int i = 0; i < reliable.Sent.Count; i++) peerReliable.Push(reliable.Sent[i]);
            reliableSeen = reliable.Sent.Count;
            receiver.Tick(.01f);
            int fastSeen = 0;
            for (int i = 0; i < byte.MaxValue; i++)
            {
                var live = new NetMessage(NetMsg.Groups, new byte[] { (byte)i, 4, 5 });
                live.PreferFast = true;
                sender.TrySend(live);
                if ((i + 1) % 32 != 0 && i + 1 != byte.MaxValue) continue;
                sender.Tick(.01f);
                for (; fastSeen < fast.Sent.Count; fastSeen++) peerFast.Push(fast.Sent[fastSeen]);
                receiver.Tick(.01f);
            }
            var wrap = new NetMessage(NetMsg.Groups, new byte[] { 9, 9, 9 });
            wrap.PreferFast = true;
            sender.TrySend(wrap);
            sender.Tick(.01f);
            for (; fastSeen < fast.Sent.Count; fastSeen++) peerFast.Push(fast.Sent[fastSeen]);
            receiver.Tick(.01f);
            int expectedChunks = (reliable.Sent[0][3] << 8) | reliable.Sent[0][4];
            for (int tick = 0; tick < 100 && reliableSeen < expectedChunks; tick++)
            {
                sender.Tick(.01f);
                for (; reliableSeen < reliable.Sent.Count; reliableSeen++)
                    peerReliable.Push(reliable.Sent[reliableSeen]);
                receiver.Tick(.01f);
            }
            bool same = false;
            NetMessage message;
            while (receiver.TryReceive(out message))
            {
                if (message.Type != NetMsg.Snapshot || message.Payload.Length != body.Length) continue;
                same = true;
                for (int i = 0; i < body.Length; i++)
                    if (message.Payload[i] != body[i]) { same = false; break; }
            }
            check("WebRTC fast channel: wrapping fast stream ids cannot destroy an in-flight reliable frame",
                same && reliableSeen == expectedChunks && fastSeen == byte.MaxValue + 1
                    && fast.Sent[fastSeen - 1][0] == reliable.Sent[0][0],
                "reliableChunks=" + reliableSeen + "/" + expectedChunks + " fast=" + fastSeen + " same=" + same);
        }
    }

    private static void ReliableStreamIdsSurviveControlWrap(Action<string, bool, string> check)
    {
        var wire = new FakeChannel { MaxMessageSize = 1024 };
        var peer = new FakeChannel { MaxMessageSize = 1024 };
        using (var sender = new WebRtcDataChannelLink(wire, "host", 0x45UL))
        using (var receiver = new WebRtcDataChannelLink(peer, "host", 0x45UL))
        {
            byte[] body = new byte[80 * 1000];
            for (int i = 0; i < body.Length; i++) body[i] = (byte)(i * 11 + 5);
            sender.TrySend(new NetMessage(NetMsg.Snapshot, body));
            sender.Tick(.01f);
            int seen = 0, receipts = 0;
            Action deliver = () =>
            {
                for (; seen < wire.Sent.Count; seen++) peer.Push(wire.Sent[seen]);
                receiver.Tick(0f);
            };
            deliver();
            bool accepted = true;
            for (int i = 0; i < 255; i++)
            {
                accepted &= sender.TrySend(new NetMessage(NetMsg.ChatReceipt, new byte[] { (byte)i }));
                sender.PumpIncoming();
                sender.FlushPlayerInput();
                deliver();
                NetMessage control;
                while (receiver.TryReceive(out control))
                    if (control.Type == NetMsg.ChatReceipt) receipts++;
            }
            bool same = false;
            for (int i = 0; i < 10 && sender.PendingFrameCount > 0; i++)
            {
                sender.Tick(.01f);
                deliver();
            }
            NetMessage message;
            while (receiver.TryReceive(out message))
            {
                if (message.Type != NetMsg.Snapshot || message.Payload.Length != body.Length) continue;
                same = true;
                for (int i = 0; i < body.Length; i++)
                    if (message.Payload[i] != body[i]) { same = false; break; }
            }
            check("WebRTC reliable stream: control id wrap preserves an unfinished snapshot and every receipt",
                accepted && same && receipts == 255 && sender.Connected && receiver.Connected,
                "same=" + same + " receipts=" + receipts + " error=" + receiver.LastError);
        }
    }

    private static void LargeFrameRoundTrip(Action<string, bool, string> check)
    {
        var senderChannel = new FakeChannel { MaxMessageSize = 1024 };
        var receiverChannel = new FakeChannel { MaxMessageSize = 1024 };
        using (var sender = new WebRtcDataChannelLink(senderChannel, "host", 0x11UL))
        using (var receiver = new WebRtcDataChannelLink(receiverChannel, "srflx", 0x11UL))
        {
            byte[] body = new byte[48 * 1024 + 37];
            for (int i = 0; i < body.Length; i++) body[i] = (byte)(i * 31 + 7);
            check("WebRTC link: one large game frame is split below negotiated DataChannel size",
                sender.TrySend(new NetMessage(NetMsg.Snapshot, body))
                    && sender.PendingFrameCount == 1,
                "queued=" + sender.PendingFrameCount);
            sender.Tick(.01f);
            check("WebRTC link: one Unity tick sends at most 32 native chunks of a large frame",
                sender.PendingFrameCount == 1 && senderChannel.Sent.Count == 32,
                "pending=" + sender.PendingFrameCount + " sent=" + senderChannel.Sent.Count);
            for (int i = 0; i < 200 && sender.PendingFrameCount > 0; i++) sender.Tick(.01f);
            List<byte[]> chunks = senderChannel.Sent;
            for (int i = 0; i < chunks.Count; i++)
                if (chunks[i].Length > senderChannel.MaxMessageSize)
                    check("WebRTC link: every chunk respects channel max", false,
                        "chunk=" + chunks[i].Length);

            for (int i = chunks.Count - 1; i >= 0; i--)
            {
                receiverChannel.Push(chunks[i]);
                if (i == chunks.Count / 2) receiverChannel.Push(chunks[i]);
            }
            receiver.Tick(.01f);
            NetMessage message;
            bool got = receiver.TryReceive(out message);
            bool same = got && message.Type == NetMsg.Snapshot
                && message.Payload.Length == body.Length;
            if (same)
                for (int i = 0; i < body.Length; i++)
                    if (message.Payload[i] != body[i]) { same = false; break; }
            check("WebRTC link: reordered and duplicate chunks reassemble exactly once",
                same && !receiver.HasPendingMessages,
                "received=" + (got ? message.Payload.Length : 0) + " chunks=" + chunks.Count);
            check("WebRTC link: selected candidate metadata distinguishes P2P from relay",
                sender.TransportKind == "webrtc-p2p" && sender.CandidateType == "host"
                    && receiver.TransportKind == "webrtc-p2p"
                    && receiver.CandidateType == "srflx",
                sender.TransportKind + "/" + receiver.CandidateType);
        }
    }

    private static void MalformedAndBudgetFailures(Action<string, bool, string> check)
    {
        var channel = new FakeChannel { MaxMessageSize = 256 };
        string dropped = null;
        using (var link = new WebRtcDataChannelLink(channel, "relay", 0x33UL))
        {
            link.OnDropped += reason => dropped = reason;
            channel.Push(WebRtcDataChannelLink.BuildTestChunk(7, 3, 3, 0x44UL, new byte[] { NetMsg.Chat }));
            link.Tick(.01f);
            check("WebRTC link: an epoch mismatch is rejected without accepting a frame",
                !link.Connected && dropped != null && dropped.Contains("epoch"),
                dropped ?? "not dropped");
        }

        var badChannel = new FakeChannel { MaxMessageSize = 256 };
        using (var bad = new WebRtcDataChannelLink(badChannel, "host", 0x55UL))
        {
            badChannel.Push(WebRtcDataChannelLink.BuildTestChunk(1, 3, 2, 0x55UL,
                new byte[] { NetMsg.Chat }));
            bad.Tick(.01f);
            check("WebRTC link: an impossible chunk index closes the link",
                !bad.Connected && bad.LastError.Contains("chunk"),
                bad.LastError);
        }

        var floodChannel = new FakeChannel { MaxMessageSize = 256 };
        using (var flood = new WebRtcDataChannelLink(floodChannel, "host", 0x66UL))
        {
            bool closed = false;
            flood.OnDropped += _ => closed = true;
            byte[] huge = new byte[WebRtcDataChannelLink.MaxFrameBytes + 1];
            check("WebRTC link: frames above the hard cap never enter the send queue",
                !flood.TrySend(new NetMessage(NetMsg.Snapshot, huge))
                    && closed && flood.PendingFrameCount == 0,
                flood.LastError);
        }

        var countChannel = new FakeChannel { MaxMessageSize = 1024 };
        using (var countLink = new WebRtcDataChannelLink(countChannel, "host", 0x67UL))
        {
            int impossible = (int)((WebRtcDataChannelLink.MaxFrameBytes + (1024 - 13) - 1) / (1024 - 13)) + 1;
            countChannel.Push(WebRtcDataChannelLink.BuildTestChunk(1, 0, (ushort)impossible, 0x67UL,
                new byte[1024 - 13]));
            countLink.Tick(.01f);
            check("WebRTC link: chunk count is bounded by the negotiated frame budget before allocation",
                !countLink.Connected && countLink.LastError.Contains("chunk"),
                countLink.LastError);
        }
    }

    private static void BackpressureAndTransportMetadata(Action<string, bool, string> check)
    {
        var channel = new FakeChannel { MaxMessageSize = 512, RejectSends = true };
        using (var link = new WebRtcDataChannelLink(channel, "relay", 0x77UL))
        {
            bool queued = link.TrySend(new NetMessage(NetMsg.Chat, new byte[1024]));
            link.Tick(.01f);
            check("WebRTC link: native backpressure keeps a queued frame without spinning or dropping",
                queued && link.Connected && link.PendingFrameCount == 1,
                "pending=" + link.PendingFrameCount + " connected=" + link.Connected);
            channel.RejectSends = false;
            for (int i = 0; i < 20 && link.PendingFrameCount > 0; i++) link.Tick(.01f);
            check("WebRTC link: a recovered channel drains the same queued frame",
                link.PendingFrameCount == 0 && channel.Sent.Count > 0,
                "pending=" + link.PendingFrameCount + " sent=" + channel.Sent.Count);
            channel.Drop("native data channel closed");
            check("WebRTC link: native close enters the existing dropped lifecycle",
                !link.Connected && link.LastError.Contains("closed"),
                link.LastError);
            check("WebRTC link: relay candidate is exposed as relay transport",
                link.TransportKind == "webrtc-relay" && link.CandidateType == "relay",
                link.TransportKind + "/" + link.CandidateType);

        }
        var abortChannel = new FakeChannel();
        string aborted = null;
        using (var abortLink = new WebRtcDataChannelLink(abortChannel, "host", 0x78UL))
        {
            abortLink.OnDropped += reason => aborted = reason;
            abortLink.Abort("ICE failed");
            check("WebRTC link: native ICE failure enters the game drop lifecycle",
                !abortLink.Connected && aborted == "ICE failed" && abortChannel.Closed,
                aborted ?? "no drop");
        }
    }

    private static void SessionPumpsHandshake(Action<string, bool, string> check)
    {
        var channel = new FakeChannel { MaxMessageSize = 1024 };
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x79UL))
        using (var session = new NetSession(NetRole.Client, "1.3.9"))
        {
            session.PlayerLabelSource = delegate { return "audit"; };
            session.JoinOn(link, 0);
            session.Tick(.01f);
            check("WebRTC link: NetSession pumps queued Hello during Linking/Handshaking",
                session.Phase == NetPhase.Handshaking
                    && link.PendingFrameCount == 0 && channel.Sent.Count > 0,
                "phase=" + session.Phase + " pending=" + link.PendingFrameCount
                    + " sent=" + channel.Sent.Count);
            link.UpdateCandidateType("relay");
            session.Tick(.01f);
            check("WebRTC link: late ICE path changes reach the active NetSession UI model",
                session.SelectedTransport == "webrtc-relay"
                    && session.SelectedCandidateType == "relay",
                session.SelectedTransport + "/" + session.SelectedCandidateType);
        }
    }

    private static void ControlCapacityUnderBackpressure(Action<string, bool, string> check)
    {
        const ulong epoch = 0x87UL;
        var wire = new FakeChannel { RejectSends = true };
        var fast = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(wire, fast, "host", epoch))
        using (var host = new NetSession(NetRole.Host, ModPackInfo.Version) { Diagnostic = true })
        {
            host.HostOn(link, 0);
            int bulk = 0;
            while (bulk < 300 && link.TrySend(new NetMessage(NetMsg.Buildings,
                new byte[] { (byte)bulk }))) bulk++;
            wire.Push(WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, epoch,
                new byte[] { NetMsg.Ping, 42, 0 }));
            host.Tick(1.01f);
            link.OnPong(1);
            bool held = link.Connected && wire.Sent.Count == 0 && link.PendingFrameCount == bulk + 2
                && link.RttMs < 0f;
            wire.RejectSends = false;
            for (int i = 0; i < 10 && link.PendingFrameCount > 0; i++) host.Tick(.01f);
            int h = WebRtcDataChannelLink.ChunkHeader;
            bool ordered = bulk > 0 && wire.Sent.Count == bulk + 2
                && wire.Sent[0][h] == NetMsg.Pong && wire.Sent[0][h + 1] == 42
                && wire.Sent[1][h] == NetMsg.Ping;
            for (int i = 0; ordered && i < bulk; i++)
                ordered = wire.Sent[i + 2][h] == NetMsg.Buildings && wire.Sent[i + 2][h + 1] == (byte)i;
            link.OnPong(1);
            check("WebRTC backlog: a full frame queue preserves Ping, Pong and reliable FIFO after recovery",
                held && ordered && link.Connected && link.PendingFrameCount == 0 && link.RttMs >= 0f,
                "held=" + held + " bulk=" + bulk + " sent=" + wire.Sent.Count + " error=" + link.LastError);
        }

        var bytesWire = new FakeChannel { MaxMessageSize = 16 * 1024 + WebRtcDataChannelLink.ChunkHeader,
            RejectSends = true };
        var bytesFast = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(bytesWire, bytesFast, "host", epoch))
        {
            int queued = 0;
            if (link.TrySend(new NetMessage(NetMsg.Snapshot, new byte[WebRtcDataChannelLink.MaxFrameBytes - 1]))) queued++;
            if (link.TrySend(new NetMessage(NetMsg.Snapshot,
                new byte[WebRtcDataChannelLink.MaxFrameBytes - 2049]))) queued++;
            bool blockedBulk = !link.TrySend(new NetMessage(NetMsg.Snapshot, new byte[2048]));
            for (int i = 0; i < 40; i++) link.Tick(1.01f);
            bool held = queued == 2 && blockedBulk && link.Connected && bytesWire.Sent.Count == 0
                && link.PendingFrameCount == queued + 1;
            bytesWire.RejectSends = false;
            for (int i = 0; i < 40 && link.PendingFrameCount > 0; i++) link.Tick(.01f);
            int h = WebRtcDataChannelLink.ChunkHeader;
            int snapshots = 0, pings = 0, bytes = 0;
            foreach (byte[] packet in bytesWire.Sent)
            {
                if (packet[1] == 0 && packet[2] == 0)
                {
                    if (packet[h] == NetMsg.Ping) { pings++; continue; }
                    if (packet[h] == NetMsg.Snapshot) snapshots++;
                }
                bytes += packet.Length - h;
            }
            check("WebRTC backlog: byte pressure and repeated heartbeats do not disconnect or discard reliable frames",
                held && link.Connected && link.PendingFrameCount == 0 && pings > 0 && snapshots == 2
                    && bytes == (16 * 1024 * 1024) - 2048,
                "held=" + held + " pings=" + pings + " snapshots=" + snapshots + " bytes=" + bytes);
        }

        var reliable = new FakeChannel { RejectSends = true };
        var latest = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(reliable, latest, "host", epoch))
        {
            for (int i = 0; i < 260; i++)
                link.Send(new NetMessage(NetMsg.Groups, new byte[] { (byte)(i >> 8), (byte)i }) { PreferFast = true });
            link.Tick(1.01f);
            reliable.RejectSends = false;
            for (int i = 0; i < 10 && link.PendingFrameCount > 0; i++) link.Tick(.01f);
            byte[] last = latest.Sent.Count == 0 ? null : latest.Sent[latest.Sent.Count - 1];
            int h = WebRtcDataChannelLink.FastChunkHeader;
            check("WebRTC backlog: fast state evicts old updates without sacrificing the latest update or heartbeat",
                link.Connected && link.PendingFrameCount == 0 && reliable.Sent.Count == 1
                    && reliable.Sent[0][WebRtcDataChannelLink.ChunkHeader] == NetMsg.Ping
                    && latest.Sent.Count > 0 && latest.Sent.Count < 260
                    && last[h + 1] == 1 && last[h + 2] == 3,
                "reliable=" + reliable.Sent.Count + " fast=" + latest.Sent.Count + " error=" + link.LastError);
        }

        var saturated = new FakeChannel { RejectSends = true };
        using (var link = new WebRtcDataChannelLink(saturated, "host", epoch))
        {
            int queued = 0;
            while (queued < 257 && link.TrySend(new NetMessage(NetMsg.ChatReceipt, new byte[] { 1 }))) queued++;
            link.Send(NetMessage.Pong(7));
            link.Tick(1.01f);
            check("WebRTC backlog: if short controls use every slot, heartbeats skip without growing the queue or dropping the link",
                queued == 256 && link.Connected && link.PendingFrameCount == queued,
                "queued=" + queued + " pending=" + link.PendingFrameCount + " error=" + link.LastError);
        }
    }

    private static void GracefulByeDelivery(Action<string, bool, string> check)
    {
        var senderChannel = new FakeChannel { MaxMessageSize = 256 };
        var receiverChannel = new FakeChannel { MaxMessageSize = 256 };
        using (var sender = new WebRtcDataChannelLink(senderChannel, "host", 0x7AUL))
        using (var receiver = new WebRtcDataChannelLink(receiverChannel, "host", 0x7AUL))
        {
            sender.Send(new NetMessage(NetMsg.Chat, new byte[] { 1, 2, 3, 4 }));
            sender.Send(new NetMessage(NetMsg.Bye, Encoding.UTF8.GetBytes("closing")));
            sender.CloseAfterFlush();
            int sent = senderChannel.Sent.Count;
            for (int i = 0; i < sent; i++) receiverChannel.Push(senderChannel.Sent[i]);
            receiver.Tick(.01f);
            NetMessage message;
            bool received = receiver.TryReceive(out message);
            check("WebRTC link: graceful shutdown sends only the latest Bye ahead of older game traffic",
                sent == 1 && received && message.Type == NetMsg.Bye
                    && Encoding.UTF8.GetString(message.Payload) == "closing",
                "sent=" + sent + " type=" + (received ? message.Type.ToString() : "none"));
        }
    }

    private static void SessionDrainsClosedChannel(Action<string, bool, string> check)
    {
        var outbound = new FakeChannel();
        var inbound = new FakeChannel();
        using (var sender = new WebRtcDataChannelLink(outbound, "host", 0x81UL))
        using (var receiver = new WebRtcDataChannelLink(inbound, "host", 0x81UL))
        using (var guest = new NetSession(NetRole.Client, ModPackInfo.Version) { Diagnostic = true })
        {
            guest.JoinOn(receiver, 0);
            typeof(NetSession).GetField("_phase", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(guest, NetPhase.Active);
            int receipts = 0, drops = 0, left = 0;
            bool ordered = true;
            string reason = "";
            receiver.OnDropped += _ => drops++;
            guest.OnCmdResult = msg =>
            {
                var reader = new NetReader(msg.Payload);
                receipts++;
                ordered &= reader.U16() == receipts && reader.Bool() && left == 0;
            };
            guest.OnPeerLeft = text => { left++; reason = text; };
            for (ushort i = 1; i <= 33; i++) sender.Send(NetCmd.EncResult(i, true, "done"));
            sender.Send(new NetMessage(NetMsg.Bye, new NetWriter().Text("finished").Build()));
            sender.Tick(.01f);
            sender.Tick(.01f);
            foreach (byte[] packet in outbound.Sent) inbound.Push(packet);
            inbound.Drop("native data channel closed");
            bool signalled = drops == 1 && !receiver.Connected && receiver.HasPendingMessages
                && !receiver.TrySend(NetMessage.Ping(4));
            guest.Tick(.01f);
            guest.PumpLateInput();
            bool bounded = guest.Active && receipts == 32 && left == 0;
            guest.Tick(.01f);
            guest.Tick(.01f);
            check("WebRTC close: pending receipts drain within the session budget before graceful Bye",
                signalled && bounded && ordered && receipts == 33 && left == 1 && drops == 1
                    && reason == "peer left: finished" && guest.Phase == NetPhase.Dropped,
                "signalled=" + signalled + " bounded=" + bounded + " receipts=" + receipts
                    + " left=" + left + " drops=" + drops + " reason=" + reason);
        }
    }

    private static void ClosedTailHonorsBudget(Action<string, bool, string> check)
    {
        var channel = new FakeChannel { MaxMessageSize = 256 };
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x82UL))
        {
            int drops = 0;
            link.OnDropped += _ => drops++;
            byte[] head = new byte[256 - WebRtcDataChannelLink.ChunkHeader];
            head[0] = NetMsg.Snapshot;
            for (ushort i = 0; i < 256; i++)
                channel.Push(WebRtcDataChannelLink.BuildTestChunk(1, i, 257, 0x82UL, head));
            link.Tick(.01f);
            channel.Push(WebRtcDataChannelLink.BuildTestChunk(1, 256, 257, 0x82UL, new byte[] { 99 }));
            // An unfinished second frame must neither be exposed nor keep the link alive.
            channel.Push(WebRtcDataChannelLink.BuildTestChunk(2, 0, 2, 0x82UL, head));
            channel.Drop("native data channel closed");
            channel.Push(WebRtcDataChannelLink.BuildTestChunk(2, 1, 2, 0x82UL, new byte[] { 100 }));
            link.PumpIncoming(8);
            NetMessage message;
            bool held = link.ReceiveRevision == 256 && !link.TryReceive(out message)
                && link.HasPendingMessages && drops == 1;
            link.Tick(.01f);
            bool complete = link.TryReceive(out message) && message.Type == NetMsg.Snapshot
                && message.Payload.Length == 256 * head.Length && message.Payload[message.Payload.Length - 1] == 99;
            check("WebRTC close: reassembly survives EOF without extra fragment budget or post-close input",
                held && complete && !link.HasPendingMessages && !link.TryReceive(out message) && drops == 1,
                "held=" + held + " complete=" + complete + " revision=" + link.ReceiveRevision + " drops=" + drops);
        }
    }

    private static void BurstDoesNotOverrunInbox(Action<string, bool, string> check, bool close)
    {
        var channel = new FakeChannel();
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x85UL))
        {
            for (int i = 0; i < 1280; i++)
                channel.Push(WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, 0x85UL,
                    new byte[] { NetMsg.CmdResult, (byte)(i >> 8), (byte)i }));
            if (close) channel.Drop("native data channel closed");
            int received = 0;
            bool ordered = true;
            for (int frame = 0; frame < 40; frame++)
            {
                link.Tick(.01f);
                NetMessage m;
                for (int n = 0; n < 32 && link.TryReceive(out m); n++)
                {
                    ordered &= ((m.Payload[0] << 8) | m.Payload[1]) == received;
                    received++;
                }
            }
            check(close ? "WebRTC close: a bounded consumer drains a tail larger than the decoded inbox"
                        : "WebRTC live: a burst larger than the decoded inbox drains in order without disconnecting",
                ordered && received == 1280 && !link.HasPendingMessages && link.Connected == !close,
                "received=" + received + " error=" + link.LastError);
        }
    }

    private static void ClosedTailCanBeAborted(Action<string, bool, string> check)
    {
        foreach (string failure in new[] { "Abort", "Dispose", "wrong epoch" })
        {
            var channel = new FakeChannel();
            using (var link = new WebRtcDataChannelLink(channel, "host", 0x83UL))
            {
                int drops = 0;
                link.OnDropped += _ => drops++;
                byte[] packet = WebRtcDataChannelLink.BuildTestChunk(1, 0, 1, 0x83UL, new byte[] { NetMsg.Chat });
                channel.Push(packet);
                link.Tick(.01f);
                channel.Push(packet);
                if (failure == "wrong epoch")
                    channel.Push(WebRtcDataChannelLink.BuildTestChunk(2, 0, 1, 0x84UL, new byte[] { NetMsg.Bye }));
                channel.Drop("native data channel closed");
                if (failure == "Dispose") link.Dispose();
                else if (failure == "Abort") link.Abort("ICE failed");
                link.Tick(.01f);
                NetMessage message;
                check("WebRTC close: " + failure + " invalidates both stages of the receive tail",
                    drops == 1 && !link.HasPendingMessages && !link.TryReceive(out message),
                    "drops=" + drops + " pending=" + link.HasPendingMessages);
            }
        }
    }

    private static void CloseAfterFlushDisposeRace(Action<string, bool, string> check)
    {
        var channel = new FakeChannel { MaxMessageSize = 256 };
        var link = new WebRtcDataChannelLink(channel, "host", 0x7BUL);
        bool disposedDuringFlush = false;
        channel.SendObserved = delegate
        {
            if (disposedDuringFlush) return;
            disposedDuringFlush = true;
            link.Dispose();
        };
        link.Send(new NetMessage(NetMsg.Bye, Encoding.UTF8.GetBytes("closing")));
        link.CloseAfterFlush();
        FieldInfo field = typeof(WebRtcDataChannelLink).GetField("_closeTimer",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var leaked = field == null ? null : field.GetValue(link) as Timer;
        bool orphanedTimer = leaked != null;
        if (leaked != null) leaked.Dispose();
        link.Dispose();
        check("WebRTC link: Dispose during Bye flush cannot create an orphaned close timer",
            disposedDuringFlush && !orphanedTimer,
            !disposedDuringFlush ? "Dispose callback did not run"
                : orphanedTimer ? "timer remained after Dispose" : "timer was released");
    }

    private static void NativeCallbackCanReenterDuringSend(Action<string, bool, string> check)
    {
        var channel = new FakeChannel { MaxMessageSize = 256 };
        using (var link = new WebRtcDataChannelLink(channel, "host", 0x7CUL))
        using (var callbackDone = new ManualResetEventSlim(false))
        {
            channel.SendObserved = delegate
            {
                var callback = new Thread(delegate()
                {
                    channel.Push(new byte[] { 1, 2, 3, 4 });
                    callbackDone.Set();
                });
                callback.IsBackground = true;
                callback.Start();
            };
            link.Send(new NetMessage(NetMsg.Chat, new byte[] { 1, 2, 3 }));
            link.Tick(.01f);
            bool entered = callbackDone.Wait(1000);
            check("WebRTC link: native send callbacks can enter the receive queue without deadlocking",
                entered, entered ? "callback completed" : "callback blocked on link state");
        }
    }
}
