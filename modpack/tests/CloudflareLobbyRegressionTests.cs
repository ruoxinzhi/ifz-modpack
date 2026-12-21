using System;
using System.Reflection;
using IFZ.ModPack;

internal static class CloudflareLobbyRegressionTests
{
    public static void Run(Action<string, bool, string> check)
    {
        string original = UnityEngine.Application.version;
        try
        {
            foreach (string build in new[] { "0.26.12.2 14 BETA", "0.26.12.15 3 BETA", "0.26.12.20 1 BETA" })
            {
                UnityEngine.Application.version = build;
                VersionGuard.Check(null);
                UnityEngine.Application.version = "";
                var request = NetLobby.CloudflareRegistrationPayload("Branch", "world", "room");
                check("Cloudflare lobby: registration uses captured game build " + build,
                    (string)request["gameBuild"] == build, (string)request["gameBuild"]);
            }
        }
        finally
        {
            UnityEngine.Application.version = original;
            VersionGuard.Check(null);
        }

        string rooms = "{\"ok\":true,\"rooms\":[{\"code\":\"ABC234\",\"name\":\"North Harbor\","
            + "\"modVersion\":\"1.3.9\",\"protocol\":\"9\",\"gameBuild\":\"0.26.12.2 14 BETA\","
            + "\"players\":2,\"maxPlayers\":8,\"transport\":\"webrtc\","
            + "\"signalUrl\":\"wss://lobby.example.test/v1/rooms/ABC234/signal\","
            + "\"worldId\":\"world-1\",\"roomId\":\"room-1\",\"age\":4}]}";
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
                && parsed[0].WorldId == "world-1" && parsed[0].RoomId == "room-1"
                && parsed[0].IsCloudflare,
            parsed.Count == 0 ? "no room" : parsed[0].SignalUrl);

        var mismatchedRooms = NetLobby.ParseRooms(rooms.Replace(
            "/v1/rooms/ABC234/signal", "/v1/rooms/ZZZ999/signal"));
        check("Cloudflare lobby: search drops a signal route belonging to another room",
            mismatchedRooms.Count == 0,
            "rows=" + mismatchedRooms.Count);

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

        NetLobby.Registration mismatched = NetLobby.ParseRegistration(registration.Replace(
            "/v1/rooms/ABC234/signal", "/v1/rooms/ZZZ999/signal"));
        check("Cloudflare lobby: registration rejects a signal route belonging to another room",
            mismatched == null,
            mismatched == null ? "rejected" : mismatched.SignalUrl);

        check("Cloudflare lobby: protocol 9 advertises all supported transport modes",
            NetSession.ProtoVersion == 9
                && NetSession.TransportCapabilities.Contains("tcp")
                && NetSession.TransportCapabilities.Contains("webrtc-p2p")
                && NetSession.TransportCapabilities.Contains("webrtc-relay"),
            "protocol=" + NetSession.ProtoVersion + " caps=" + NetSession.TransportCapabilities);

        var defaults = NetLobby.ParseCloudflareUrls(
            "https://lobby.ifz.example,https://ifz-lobby.example.workers.dev,http://not-cloudflare");
        check("Cloudflare lobby: built-in bootstrap accepts only HTTPS control-plane origins",
            defaults.Count == 2 && defaults[0] == "https://lobby.ifz.example"
                && defaults[1].EndsWith(".workers.dev", StringComparison.Ordinal),
            string.Join(",", defaults.ToArray()));
        check("Cloudflare lobby: ordinary HTTPS lobbies keep the legacy self-hosted API",
            NetLobby.IsCloudflareUrl("https://lobby.ifz.example.workers.dev")
                && !NetLobby.IsCloudflareUrl("https://self-hosted.example.test"),
            "workers.dev and configured origins only");

        NetMenuConfig.RememberRoom("ABC234", 7777, parsed[0]);
        NetLobby.Room remembered = NetMenuConfig.SelectedRoomFor("ABC234", 7777);
        check("Cloudflare lobby: title-room selection retains its private signal route for join",
            remembered != null && remembered.IsCloudflare
                && remembered.Code == "ABC234"
                && remembered.SignalUrl == parsed[0].SignalUrl,
            remembered == null ? "selection lost" : remembered.SignalUrl);

        MethodInfo target = typeof(MenuInject).GetMethod("TitleRoomTarget",
            BindingFlags.Static | BindingFlags.NonPublic);
        object[] targetArgs = { parsed[0], null };
        string selected = target == null ? null : target.Invoke(null, targetArgs) as string;
        check("Cloudflare lobby: native title row exposes a Cloudflare P2P join action",
            selected == "ABC234" && (string)targetArgs[1] == "Cloudflare P2P",
            selected + "/" + targetArgs[1]);

        MethodInfo titlePort = typeof(MenuInject).GetMethod("TitleJoinPort",
            BindingFlags.Static | BindingFlags.NonPublic);
        int resolvedPort = titlePort == null ? 0 : (int)titlePort.Invoke(null, new object[] { parsed[0] });
        check("Cloudflare lobby: code-addressed rooms use a non-zero draft placeholder instead of TCP port 0",
            resolvedPort == 7777, resolvedPort.ToString());

        var registrationPayload = NetLobby.CloudflareRegistrationPayload(
            "Audit Room", "world-audit", "room-audit");
        check("Cloudflare lobby: room registration carries both world and room identity",
            (string)registrationPayload["worldId"] == "world-audit"
                && (string)registrationPayload["roomId"] == "room-audit"
                && (string)registrationPayload["protocol"] == "9",
            registrationPayload.ToString(Newtonsoft.Json.Formatting.None));

        MethodInfo signalMatch = typeof(NetLobby).GetMethod("SignalUrlMatchesRoom",
            BindingFlags.Static | BindingFlags.NonPublic);
        bool matched = (bool)signalMatch.Invoke(null, new object[]
        {
            "wss://lobby.example.test/v1/rooms/ABC234/signal", "ABC234",
            "https://lobby.example.test/v1",
        });
        bool crossOrigin = (bool)signalMatch.Invoke(null, new object[]
        {
            "wss://attacker.example.test/v1/rooms/ABC234/signal", "ABC234",
            "https://lobby.example.test/v1",
        });
        check("Cloudflare lobby: join response signaling route is bound to this room and API origin",
            matched && !crossOrigin,
            "matched=" + matched + " crossOrigin=" + crossOrigin);
    }
}
