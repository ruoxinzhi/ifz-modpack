using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        NativeLoopbackCarriesGameFrame(check);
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

    private static void NativeLoopbackCarriesGameFrame(Action<string, bool, string> check)
    {
        bool ok = false;
        string detail = "";
        try
        {
            using (var host = new LibDataChannelPeer(new List<string>()))
            using (var guest = new LibDataChannelPeer(new List<string>()))
            using (LibDataChannelDataChannel hostChannel = host.CreateDataChannel("ifz-game"))
            using (LibDataChannelDataChannel hostFast = host.CreateFastDataChannel("ifz-fast"))
            {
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

                    using (var sender = new WebRtcDataChannelLink(hostChannel, hostFast, hostPair.CandidateType,
                               WebRtcDataChannelLink.ProtocolEpoch))
                    using (var receiver = new WebRtcDataChannelLink(guestChannel, guestFast, guestPair.CandidateType,
                               WebRtcDataChannelLink.ProtocolEpoch))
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
                    }
                }
                else detail = "native DataChannel did not open before deadline";
            }
        }
        catch (Exception e) { detail = e.GetType().Name + ": " + e.Message; }
        check("WebRTC native: local SDP/ICE loopback carries reliable and fast channels together",
            ok, detail);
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
