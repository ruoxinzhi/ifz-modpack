using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json.Linq;
using IFZ.ModPack;

internal static class CloudflareSignalingRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        CloudflareSignalMessage offer;
        string error;
        bool offerOk = CloudflareSignalMessage.TryParse(
            "{\"type\":\"offer\",\"peerId\":\"peer-123\",\"sdp\":\"v=0\\r\\no=- 1 1 IN IP4 127.0.0.1\\r\\n\"}",
            out offer, out error);
        bool answerOk = CloudflareSignalMessage.TryParse(
            "{\"type\":\"answer\",\"sdp\":\"v=0\\r\\no=- 2 2 IN IP4 127.0.0.1\\r\\n\"}",
            out CloudflareSignalMessage answer, out error);
        bool hostAnswerOk = CloudflareSignalMessage.TryParse(
            "{\"type\":\"answer\",\"peerId\":\"peer-123\",\"sdp\":\"v=0\\r\\no=- 2 2 IN IP4 127.0.0.1\\r\\n\"}",
            out CloudflareSignalMessage hostAnswer, out error);
        check("Cloudflare signalling: bounded SDP offer and answer messages parse strictly",
            offerOk && answerOk && hostAnswerOk && offer.PeerId == "peer-123"
                && hostAnswer.PeerId == "peer-123"
                && offer.Sdp.StartsWith("v=0", StringComparison.Ordinal)
                && answer.Sdp.StartsWith("v=0", StringComparison.Ordinal),
            error);

        string credentials = "{\"type\":\"turn-credentials\",\"iceServers\":[{"
            + "\"urls\":[\"turn:turn.cloudflare.com:3478?transport=udp\","
            + "\"turns:turn.cloudflare.com:5349?transport=tcp\"],"
            + "\"username\":\"user+name\",\"credential\":\"p@ss:/\"}]}";
        CloudflareSignalMessage turn;
        bool turnOk = CloudflareSignalMessage.TryParse(credentials, out turn, out error);
        string iceError = "";
        var uris = turnOk ? turn.BuildIceServerUris(out iceError) : null;
        check("Cloudflare signalling: short-lived TURN credentials become encoded native ICE URIs",
            turnOk && uris != null && uris.Count == 2
                && uris[0] == "turn:user%2Bname:p%40ss%3A%2F@turn.cloudflare.com:3478?transport=udp"
                && uris[1] == "turns:user%2Bname:p%40ss%3A%2F@turn.cloudflare.com:5349"
                && !uris[0].Contains("p@ss"),
            iceError);

        bool legacy = CloudflareSignalMessage.TryParse(
            "{\"type\":\"turn-credentials\",\"iceServers\":[{\"urls\":["
                + "\"turn:turn.cloudflare.com:3478?transport=udp\"],"
                + "\"username\":\"legacy\",\"password\":\"legacy-secret\"}]}",
            out CloudflareSignalMessage legacyTurn, out error);
        check("Cloudflare signalling: legacy password field remains readable without weakening strict fields",
            legacy && legacyTurn.IceServers.Count == 1
                && legacyTurn.IceServers[0].Password == "legacy-secret", error);

        bool partialTurn = CloudflareSignalMessage.TryParse(
            "{\"type\":\"turn-credentials\",\"iceServers\":["
                + "{\"urls\":[\"stun:stun.cloudflare.com:3478\"]},"
                + "{\"urls\":[\"turn:turn.cloudflare.com:3478?transport=udp\"]}]}",
            out CloudflareSignalMessage partial, out error);
        string partialError = "";
        var partialUris = partialTurn ? partial.BuildIceServerUris(out partialError) : new List<string>();
        check("Cloudflare signalling: an invalid TURN group discards the entire partial ICE configuration",
            partialTurn && partialUris.Count == 0 && partialError.Length > 0,
            "uris=" + partialUris.Count + " error=" + partialError);

        CloudflareSignalMessage rejected;
        bool extraField = !CloudflareSignalMessage.TryParse(
            "{\"type\":\"host-offline\",\"sdp\":\"v=0\"}", out rejected, out error);
        bool wrongHost = !CloudflareSignalMessage.TryParse(
            "{\"type\":\"turn-credentials\",\"iceServers\":[{\"urls\":[\"turn:evil.example:3478\"]}]}",
            out rejected, out error);
        bool badIndex = !CloudflareSignalMessage.TryParse(
            "{\"type\":\"ice\",\"candidate\":\"candidate:1 1 udp 1 192.0.2.1 1 typ host\","
                + "\"sdpMLineIndex\":999}", out rejected, out error);
        check("Cloudflare signalling: unknown fields, foreign ICE hosts and invalid media indexes are rejected",
            extraField && wrongHost && badIndex, error);

        bool peerLeft = CloudflareSignalMessage.TryParse(
            "{\"type\":\"peer-left\",\"peerId\":\"peer-123\",\"code\":1001}",
            out CloudflareSignalMessage left, out error);
        check("Cloudflare signalling: guest departure notification stays allowlisted",
            peerLeft && left.CloseCode == 1001 && left.PeerId == "peer-123", error);
        check("Cloudflare signalling: guest negotiation has a bounded overall deadline",
            CloudflareWebRtcGuest.NegotiationTimeoutMs == 30000,
            CloudflareWebRtcGuest.NegotiationTimeoutMs.ToString());

        using (var signal = new CloudflareSignalingClient(
            "wss://lobby.example.test/v1/rooms/ABC234/signal", new string('s', 48)))
        {
            FieldInfo open = typeof(CloudflareSignalingClient).GetField("_open",
                BindingFlags.Instance | BindingFlags.NonPublic);
            open.SetValue(signal, true);
            bool queued = true;
            for (int i = 0; i < 512; i++)
                queued &= signal.Enqueue(new JObject { ["type"] = "ice", ["candidate"] = "" });
            bool queueOverflow = signal.Enqueue(new JObject { ["type"] = "ice", ["candidate"] = "" });
            check("Cloudflare signalling: a full seven-guest negotiation fits the outgoing queue",
                queued && !queueOverflow,
                "queued=" + queued + " overflowRejected=" + queueOverflow);
        }

        CloudflareSignalMessage blocking;
        bool blockingOk = CloudflareSignalMessage.TryParse(
            "{\"type\":\"offer\",\"peerId\":\"peer-123\",\"sdp\":\"v=0\\r\\no=- 1 1 IN IP4 127.0.0.1\\r\\n\"}",
            out blocking, out error);
        var callbackEntered = new ManualResetEventSlim(false);
        var releaseCallback = new ManualResetEventSlim(false);
        bool disposeReturned = false;
        bool callbackExited = false;
        if (blockingOk)
        {
            using (var signal = new CloudflareSignalingClient(
                "wss://lobby.example.test/v1/rooms/ABC234/signal", new string('s', 48)))
            {
                signal.Message += delegate
                {
                    callbackEntered.Set();
                    releaseCallback.Wait();
                };
                MethodInfo dispatch = typeof(CloudflareSignalingClient).GetMethod(
                    "DispatchMessage", BindingFlags.Instance | BindingFlags.NonPublic);
                Thread callback = new Thread(new ThreadStart(delegate()
                {
                    try { dispatch.Invoke(signal, new object[] { blocking }); }
                    catch (Exception) { }
                }));
                callback.IsBackground = true;
                callback.Start();
                callbackEntered.Wait(1000);
                Thread disposer = new Thread(new ThreadStart(delegate { signal.Dispose(); }));
                disposer.IsBackground = true;
                disposer.Start();
                disposeReturned = disposer.Join(900);
                releaseCallback.Set();
                callbackExited = callback.Join(1000);
                disposer.Join(1000);
            }
        }
        check("Cloudflare signalling: a stuck callback cannot hold Dispose forever",
            blockingOk && callbackEntered.IsSet && disposeReturned && callbackExited,
            "entered=" + callbackEntered.IsSet + " disposeReturned=" + disposeReturned
                + " callbackExited=" + callbackExited);

        var iceQueue = new CloudflareIceQueue();
        bool queuedAll = true;
        for (int i = 0; i < CloudflareIceQueue.MaxCandidates; i++)
            queuedAll &= iceQueue.TryAdd("candidate:" + i + " 1 udp 1 192.0.2.1 5000 typ host", "0");
        bool overflow = !iceQueue.TryAdd("candidate:overflow 1 udp 1 192.0.2.1 5000 typ host", "0");
        var drained = iceQueue.TakeAll();
        check("Cloudflare signalling: pre-connection guest ICE is retained in a bounded ordered queue",
            queuedAll && overflow && drained.Count == CloudflareIceQueue.MaxCandidates
                && drained[0].Key.StartsWith("candidate:0 ", StringComparison.Ordinal)
                && drained[95].Key.StartsWith("candidate:95 ", StringComparison.Ordinal),
            "queued=" + drained.Count + " overflowRejected=" + overflow);

        CloudflareSignalMessage ice;
        bool iceOk = CloudflareSignalMessage.TryParse(
            "{\"type\":\"ice\",\"candidate\":\"candidate:1 1 udp 1 192.0.2.1 5000 typ host\","
                + "\"sdpMid\":\"0\",\"sdpMLineIndex\":0}", out ice, out error);
        CloudflareSignalMessage replacementOffer;
        bool replacementOfferOk = CloudflareSignalMessage.TryParse(
            "{\"type\":\"offer\",\"sdp\":\"v=0\\r\\no=- 9 9 IN IP4 192.0.2.9\\r\\n\"}",
            out replacementOffer, out error);
        var ticket = new NetLobby.JoinTicket
        {
            Code = "ABC234", SignalUrl = "wss://lobby.example.test/v1/rooms/ABC234/signal",
            JoinToken = new string('j', 48), PeerId = "peer-audit", ExpiresAt = 1
        };
        using (var guest = new CloudflareWebRtcGuest(ticket))
        {
            MethodInfo deliver = typeof(CloudflareWebRtcGuest).GetMethod("OnMessage",
                BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo pendingField = typeof(CloudflareWebRtcGuest).GetField("_pendingIce",
                BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo pendingOfferField = typeof(CloudflareWebRtcGuest).GetField("_pendingOffer",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (iceOk && deliver != null && pendingField != null)
                deliver.Invoke(guest, new object[] { ice });
            var pending = pendingField == null ? null : pendingField.GetValue(guest) as CloudflareIceQueue;
            check("Cloudflare signalling: guest message handler actually enqueues host ICE before offer",
                iceOk && pending != null && pending.Count == 1,
                "pending=" + (pending == null ? -1 : pending.Count));
            bool keptBeforeFirstOffer = pending != null && pending.Count == 1;
            if (offerOk && deliver != null) deliver.Invoke(guest, new object[] { offer });
            bool retainedForFirstOffer = pending != null && pending.Count == 1;
            if (replacementOfferOk && deliver != null)
                deliver.Invoke(guest, new object[] { replacementOffer });
            string pendingOffer = pendingOfferField == null
                ? null : pendingOfferField.GetValue(guest) as string;
            check("Cloudflare signalling: a replacement offer drops ICE from the abandoned negotiation",
                replacementOfferOk && keptBeforeFirstOffer && retainedForFirstOffer
                    && pending != null && pending.Count == 0
                    && pendingOffer == replacementOffer.Sdp,
                "before=" + (keptBeforeFirstOffer ? 1 : 0)
                    + " first=" + (retainedForFirstOffer ? 1 : 0)
                    + " after=" + (pending == null ? -1 : pending.Count)
                    + " offer=" + (pendingOffer ?? ""));
        }

        check("Cloudflare signalling: authenticated WebSocket endpoint requires WSS and a valid room code",
            CloudflareSignalingClient.IsValidSignalEndpoint(
                "wss://lobby.example.test/v1/rooms/ABC234/signal")
                && !CloudflareSignalingClient.IsValidSignalEndpoint(
                    "ws://lobby.example.test/v1/rooms/ABC234/signal")
                && !CloudflareSignalingClient.IsValidSignalEndpoint(
                    "wss://lobby.example.test/v1/rooms/signal")
                && !CloudflareSignalingClient.IsValidSignalEndpoint(
                    "wss://lobby.example.test/v1/rooms/bad/signal"),
            "endpoint policy");

        using (var host = new CloudflareWebRtcHost(
                   "wss://lobby.example.test/v1/rooms/ABC234/signal", "host-token"))
        {
            bool exposed = typeof(CloudflareWebRtcHost).GetEvent("SignallingOpened") != null
                && typeof(CloudflareWebRtcHost).GetEvent("SignallingClosed") != null;
            check("Cloudflare signalling: invite publication waits for an explicit open signal",
                !host.SignallingReady && exposed, "ready=" + host.SignallingReady + " event=" + exposed);
        }

        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        MethodInfo createSignal = typeof(CloudflareWebRtcHost).GetMethod("CreateSignal", Hidden);
        MethodInfo scheduleTurn = typeof(CloudflareWebRtcHost).GetMethod("ScheduleTurnRefresh", Hidden);
        MethodInfo dispatchOpened = typeof(CloudflareSignalingClient).GetMethod("DispatchOpened", Hidden);
        FieldInfo hostSignal = typeof(CloudflareWebRtcHost).GetField("_signal", Hidden);
        FieldInfo hostIceServers = typeof(CloudflareWebRtcHost).GetField("_iceServers", Hidden);
        FieldInfo hostRefreshAt = typeof(CloudflareWebRtcHost).GetField("_nextTurnRequestAt", Hidden);
        FieldInfo hostRefreshTimer = typeof(CloudflareWebRtcHost).GetField("_turnRefresh", Hidden);
        FieldInfo clientOpen = typeof(CloudflareSignalingClient).GetField("_open", Hidden);
        bool turnRefreshRetained = false;
        string turnRefreshDetail = "reflection unavailable";
        if (createSignal != null && scheduleTurn != null && dispatchOpened != null
            && hostSignal != null && hostIceServers != null && hostRefreshAt != null
            && hostRefreshTimer != null && clientOpen != null)
        {
            using (var host = new CloudflareWebRtcHost(
                       "wss://lobby.example.test/v1/rooms/ABC234/signal", new string('h', 48)))
            {
                var first = (CloudflareSignalingClient)createSignal.Invoke(host, null);
                hostSignal.SetValue(host, first);
                hostIceServers.SetValue(host, new[] { "stun:stun.cloudflare.com:3478" });
                hostRefreshAt.SetValue(host, Stopwatch.GetTimestamp() + Stopwatch.Frequency);
                scheduleTurn.Invoke(host, new object[] { first, TimeSpan.FromHours(1) });
                var oldTimer = hostRefreshTimer.GetValue(host) as Timer;

                var resumed = (CloudflareSignalingClient)createSignal.Invoke(host, null);
                hostSignal.SetValue(host, resumed);
                clientOpen.SetValue(first, true);
                clientOpen.SetValue(resumed, true);
                dispatchOpened.Invoke(resumed, null);
                var newTimer = hostRefreshTimer.GetValue(host) as Timer;
                turnRefreshRetained = oldTimer != null && newTimer != null
                    && !ReferenceEquals(oldTimer, newTimer);
                turnRefreshDetail = "old=" + (oldTimer != null) + " new=" + (newTimer != null)
                    + " replaced=" + !ReferenceEquals(oldTimer, newTimer);
                first.Dispose();
            }
        }
        check("Cloudflare signalling: reconnecting the host re-arms its pending TURN refresh",
            turnRefreshRetained, turnRefreshDetail);

        check("Cloudflare signalling: worker close codes become player-safe Chinese feedback",
            CloudflareSignalingClient.PlayerCloseReason("room closed") == "房间已关闭"
                && CloudflareSignalingClient.PlayerCloseReason(
                    "invalid or excessive TURN request").Contains("Cloudflare")
                && !CloudflareSignalingClient.PlayerCloseReason(
                    "new internal implementation detail").Contains("implementation"),
            "close reason mapping");

        string reservation = NetLobby.NewReservationNonce();
        bool reservationShape = reservation.Length == 43
            && reservation.IndexOfAny(new[] { '+', '/', '=' }) < 0;
        string secondReservation = NetLobby.NewReservationNonce();
        check("Cloudflare lobby: seat release uses a fresh URL-safe 256-bit reservation nonce",
            reservationShape && reservation != secondReservation,
            "length=" + reservation.Length);
    }
}
