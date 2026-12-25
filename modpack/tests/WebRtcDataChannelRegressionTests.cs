using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using IFZ.ModPack;

internal static class WebRtcDataChannelRegressionTests
{
    private sealed class FakeChannel : IWebRtcDataChannel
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
        FastChannelSeparatesTraffic(check);
        FastFailuresStayNonBlocking(check);
        ReliableBarrierFencesDelayedFastState(check);
        StreamIdsStayIsolatedAcrossChannels(check);
        LargeFrameRoundTrip(check);
        MalformedAndBudgetFailures(check);
        BackpressureAndTransportMetadata(check);
        GracefulByeDelivery(check);
        CloseAfterFlushDisposeRace(check);
        NativeCallbackCanReenterDuringSend(check);
        SessionPumpsHandshake(check);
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
            for (int i = 0; i < 254; i++)
            {
                var live = new NetMessage(NetMsg.Groups, new byte[] { (byte)i, 4, 5 });
                live.PreferFast = true;
                sender.TrySend(live);
            }
            int fastSeen = 0;
            for (int tick = 0; tick < 100 && fastSeen < 254; tick++)
            {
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
                same && reliableSeen == expectedChunks,
                "reliableChunks=" + reliableSeen + "/" + expectedChunks + " same=" + same);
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
