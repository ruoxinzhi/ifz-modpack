using System;
using IFZ.ModPack;

internal static class CloudflareLobbyRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        string rooms = "{\"ok\":true,\"rooms\":[{\"code\":\"ABC234\",\"name\":\"North Harbor\","
            + "\"modVersion\":\"1.3.9\",\"protocol\":\"9\",\"gameBuild\":\"0.26.12.2 14 BETA\","
            + "\"players\":2,\"maxPlayers\":8,\"transport\":\"webrtc\","
            + "\"signalUrl\":\"wss://lobby.example.test/v1/rooms/ABC234/signal\","
            + "\"age\":4}]}";
        var parsed = NetLobby.ParseRooms(rooms);
        check("Cloudflare lobby: v1 rooms preserve protocol, build, capacity and signaling endpoint",
            parsed.Count == 1
                && parsed[0].Code == "ABC234"
                && parsed[0].Players == 2
                && parsed[0].MaxPlayers == 8
                && parsed[0].Protocol == "9"
                && parsed[0].ModVersion == "1.3.9"
                && parsed[0].GameBuild == "0.26.12.2 14 BETA"
                && parsed[0].SignalUrl == "wss://lobby.example.test/v1/rooms/ABC234/signal"
                && parsed[0].IsCloudflare,
            parsed.Count == 0 ? "no room" : parsed[0].SignalUrl);

        string registration = "{\"ok\":true,\"code\":\"ABC234\",\"hostToken\":\""
            + new string('a', 48)
            + "\",\"signalUrl\":\"wss://lobby.example.test/v1/rooms/ABC234/signal\","
            + "\"expiresAt\":1734300000000,\"heartbeatSeconds\":30,\"transport\":\"webrtc\"}";
        NetLobby.Registration created = NetLobby.ParseRegistration(registration);
        check("Cloudflare lobby: v1 registration preserves host token, signal route and lease cadence",
            created != null
                && created.Code == "ABC234"
                && created.HostToken == new string('a', 48)
                && created.SignalUrl.EndsWith("/v1/rooms/ABC234/signal", StringComparison.Ordinal)
                && created.HeartbeatSeconds == 30
                && created.IsCloudflare,
            created == null ? "registration rejected" : created.SignalUrl);

        check("Cloudflare lobby: protocol 9 advertises all supported transport modes",
            NetSession.ProtoVersion == 9
                && NetSession.TransportCapabilities.Contains("tcp")
                && NetSession.TransportCapabilities.Contains("webrtc-p2p")
                && NetSession.TransportCapabilities.Contains("webrtc-relay"),
            "protocol=" + NetSession.ProtoVersion + " caps=" + NetSession.TransportCapabilities);
    }
}
