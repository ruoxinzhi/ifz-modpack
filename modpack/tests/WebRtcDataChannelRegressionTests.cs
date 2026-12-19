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
        public int BufferedAmount { get; set; }
        public bool IsOpen { get; set; } = true;
        public bool RejectSends;
        public bool Closed;
        public Action SendObserved;
        public event Action<byte[], int> Message;
        public event Action<string> ClosedEvent;

        public bool TrySend(byte[] buffer, int offset, int count)
        {
            if (!IsOpen || RejectSends || count > MaxMessageSize) return false;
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
        LargeFrameRoundTrip(check);
        MalformedAndBudgetFailures(check);
        BackpressureAndTransportMetadata(check);
        GracefulByeDelivery(check);
        CloseAfterFlushDisposeRace(check);
        NativeCallbackCanReenterDuringSend(check);
        SessionPumpsHandshake(check);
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
