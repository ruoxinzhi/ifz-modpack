using System;
using System.Collections.Generic;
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
        public event Action<byte[], int> Message;
        public event Action<string> ClosedEvent;

        public bool TrySend(byte[] buffer, int offset, int count)
        {
            if (!IsOpen || RejectSends || count > MaxMessageSize) return false;
            byte[] copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            Sent.Add(copy);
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
}
