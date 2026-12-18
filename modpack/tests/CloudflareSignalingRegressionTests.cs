using System;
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
            + "\"username\":\"user+name\",\"password\":\"p@ss:/\"}]}";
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

        check("Cloudflare signalling: authenticated WebSocket endpoint requires WSS and a valid room code",
            CloudflareSignalingClient.IsValidSignalEndpoint(
                "wss://lobby.example.test/v1/rooms/ABC234/signal")
                && !CloudflareSignalingClient.IsValidSignalEndpoint(
                    "ws://lobby.example.test/v1/rooms/ABC234/signal")
                && !CloudflareSignalingClient.IsValidSignalEndpoint(
                    "wss://lobby.example.test/v1/rooms/bad/signal"),
            "endpoint policy");
    }
}
