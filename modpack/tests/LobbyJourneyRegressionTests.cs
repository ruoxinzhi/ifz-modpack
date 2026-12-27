using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using IFZ.ModPack;

internal static class LobbyJourneyRegressionTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private static void Set(Type type, string name, object value) { type.GetField(name, Hidden).SetValue(null, value); }
    private static void SetLobbyUrls(IEnumerable<string> urls)
    {
        var list = new List<string>(urls);
        Set(typeof(NetServers), "_known", new List<string>(list));
        Set(typeof(MenuInject), "_lobbyUrlOverride", new List<string>(list));
    }
    private static object Call(string name, params object[] args)
    {
        MethodInfo method = typeof(NetPatches).GetMethod(name, Hidden);
        if (method == null) throw new MissingMethodException(typeof(NetPatches).FullName, name);
        ParameterInfo[] parameters = method.GetParameters();
        if (args.Length < parameters.Length)
        {
            object[] filled = new object[parameters.Length];
            Array.Copy(args, filled, args.Length);
            for (int i = args.Length; i < parameters.Length; i++)
            {
                if (!parameters[i].IsOptional) throw new TargetParameterCountException(name);
                filled[i] = parameters[i].DefaultValue;
            }
            args = filled;
        }
        return method.Invoke(null, args);
    }
    private static bool WaitUntil(Func<bool> ready, int timeoutMs = 4000)
    {
        Stopwatch watch = Stopwatch.StartNew();
        do { Call("DrainMainThreadWork"); if (ready()) return true; Thread.Sleep(1); } while (watch.ElapsedMilliseconds < timeoutMs);
        return false;
    }

    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly Thread _thread;
        private readonly List<TcpClient> _clients = new List<TcpClient>();
        private readonly string _delay;
        private readonly bool _expireFirstHeartbeat;
        private readonly string _registrationCode, _registrationToken;
        public readonly ManualResetEvent Seen = new ManualResetEvent(false);
        public readonly ManualResetEvent Release = new ManualResetEvent(false);
        public readonly ConcurrentQueue<string> Requests = new ConcurrentQueue<string>();
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        public int Deletes, Beats, Registrations;
        public int Seats = -1, SearchDelay, Connects;
        public int GameRttMs = -1, Probes, ClosedTunnels;
        public bool KeepOpen, RefuseTunnel, FailRegistration;
        public int Connections { get { lock (_clients) return _clients.Count; } }
        public string Url;
        public volatile string SearchBody;
        public int BeatCount { get { return Volatile.Read(ref Beats); } }
        public Server(string delay, bool expireFirstHeartbeat = false,
                      string registrationCode = "DEF456", string registrationToken = "fresh-token")
        {
            _delay = delay; _expireFirstHeartbeat = expireFirstHeartbeat;
            _registrationCode = registrationCode; _registrationToken = registrationToken;
            _listener.Start(); Url = "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port;
            _thread = new Thread(delegate()
            {
                while (!_stop.WaitOne(0))
                {
                    try
                    {
                        TcpClient client = _listener.AcceptTcpClient();
                        lock (_clients) _clients.Add(client);
                        // A paused reply must not occupy the client's thread pool.
                        new Thread(() => Handle(client)) { IsBackground = true }.Start();
                    }
                    catch (SocketException) { return; }
                    catch (ObjectDisposedException) { return; }
                }
            });
            _thread.IsBackground = true; _thread.Start();
        }
        private void Handle(TcpClient client)
        {
            try
            {
                NetworkStream stream = client.GetStream(); stream.ReadTimeout = 4000;
                do { Serve(stream); } while (KeepOpen && !_stop.WaitOne(0));
            }
            catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException) { }
            finally { client.Close(); }
        }
        private void Serve(NetworkStream stream)
        {
                var header = new StringBuilder();
                while (header.Length < 16384)
                {
                    int next = stream.ReadByte(); if (next < 0) throw new EndOfStreamException(); header.Append((char)next);
                    if (header.Length >= 4 && header.ToString(header.Length - 4, 4) == "\r\n\r\n") break;
                }
                string request = header.ToString();
                if (request.IndexOf("Expect: 100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    byte[] interim = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                    stream.Write(interim, 0, interim.Length);
                }
                var completeRequest = new StringBuilder(request);
                foreach (string line in request.Split(new[] { "\r\n" }, StringSplitOptions.None))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    {
                        int remaining = int.Parse(line.Substring(15).Trim());
                        while (remaining-- > 0)
                        {
                            int next = stream.ReadByte(); if (next < 0) return;
                            completeRequest.Append((char)next);
                        }
                    }
                Requests.Enqueue(completeRequest.ToString());
                if (request.StartsWith(_delay, StringComparison.Ordinal))
                { Seen.Set(); Release.WaitOne(4000); }
                if (request.StartsWith("CONNECT ", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref Connects);
                    if (RefuseTunnel)
                    {
                        byte[] refusal = Encoding.ASCII.GetBytes("HTTP/1.1 404 no host waiting\r\nContent-Length: 0\r\n\r\n");
                        stream.Write(refusal, 0, refusal.Length); return;
                    }
                    byte[] accepted = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    stream.Write(accepted, 0, accepted.Length);
                    if (GameRttMs >= 0)
                    {
                        try
                        {
                            byte[] packet = new byte[7];
                            while (!_stop.WaitOne(0))
                            {
                                stream.ReadExactly(packet);
                                if (packet[3] != 3 || packet[4] != NetMsg.Ping) return;
                                Interlocked.Increment(ref Probes);
                                if (_stop.WaitOne(GameRttMs)) return;
                                packet[4] = NetMsg.Pong;
                                stream.Write(packet, 0, packet.Length);
                            }
                        }
                        finally { Interlocked.Increment(ref ClosedTunnels); }
                    }
                    else _stop.WaitOne(4000);
                    return;
                }
                if (request.StartsWith("DELETE ", StringComparison.Ordinal)) Interlocked.Increment(ref Deletes);
                bool heartbeat = request.StartsWith("POST /api/room/", StringComparison.Ordinal)
                    && request.Contains("/heartbeat ");
                if (heartbeat) Interlocked.Increment(ref Beats);
                bool expired = heartbeat && _expireFirstHeartbeat && Volatile.Read(ref Beats) == 1;
                if (request.StartsWith("POST /api/room ", StringComparison.Ordinal))
                    Interlocked.Increment(ref Registrations);
                bool directory = request.StartsWith("GET /api/servers ", StringComparison.Ordinal);
                string status = directory ? "503 Service Unavailable" : expired ? "404 Not Found" : "200 OK";
                if (FailRegistration && request.StartsWith("POST /api/room ", StringComparison.Ordinal))
                    status = "503 Service Unavailable";
                if (SearchDelay > 0 && request.StartsWith("GET /api/rooms")) Thread.Sleep(SearchDelay);
                string seats = Seats < 0 ? "" : ",\"relay\":\"ABC234\",\"relay_free\":" + Seats
                    + ",\"world_id\":\"world-a\",\"room_id\":\"opening-a\"";
                string body = request.StartsWith("GET /api/rooms", StringComparison.Ordinal)
                    ? SearchBody ?? "{\"ok\":true,\"rooms\":[{\"code\":\"ABC234\",\"name\":\"journey-room\",\"ip\":\"10.0.0.5\",\"port\":7777,\"players\":1" + seats + "}]}"
                    : request.StartsWith("POST /api/room ", StringComparison.Ordinal)
                    ? "{\"ok\":true,\"code\":\"" + _registrationCode
                        + "\",\"token\":\"" + _registrationToken
                        + "\",\"ip\":\"198.51.100.20\",\"port\":7778}"
                    : expired ? "{\"ok\":false,\"error\":\"no such room\"}"
                    : "{\"ok\":true,\"free\":" + (Seats < 0 ? 7 : Seats) + "}";
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 " + status
                    + "\r\nContent-Type: application/json\r\nConnection: " + (KeepOpen ? "keep-alive" : "close")
                    + "\r\nContent-Length: " + bytes.Length + "\r\n\r\n");
                stream.Write(response, 0, response.Length); stream.Write(bytes, 0, bytes.Length);
        }
        public void Dispose()
        {
            Release.Set(); _stop.Set(); _listener.Stop();
            lock (_clients) foreach (TcpClient client in _clients) client.Close();
            _thread.Join(1000);
        }
        public bool ClientClosed()
        {
            lock (_clients)
                foreach (TcpClient client in _clients)
                    try { if (client.Client == null || client.Client.Poll(1000, SelectMode.SelectRead) && client.Available == 0) return true; }
                    catch (ObjectDisposedException) { return true; }
                    catch (SocketException) { return true; }
            return false;
        }
    }

    private static void RelayGameLatency(Action<string, bool, string> check)
    {
        using (var nearDirectory = new Server("never") { GameRttMs = 125 })
        using (var nearPlayer = new Server("never") { GameRttMs = 5 })
        using (var full = new Server("never") { GameRttMs = 0 })
        {
            SetLobbyUrls(new[] { nearDirectory.Url, full.Url, nearPlayer.Url });
            Set(typeof(NetPatches), "_s", new MultiplayerSection { HostIp = "ABC234", Port = 7777 });
            var room = new NetLobby.Room { WorldId = "world-a", RoomId = "opening-a", Relay = "ABC234",
                RelayHints = new Dictionary<string, NetLobby.RelayHint> {
                    [nearDirectory.Url] = new NetLobby.RelayHint(7, 2),
                    [nearPlayer.Url] = new NetLobby.RelayHint(1, 55),
                    [full.Url] = new NetLobby.RelayHint(0, 1) } };
            NetMenuConfig.RememberRoom("ABC234", 7777, room);
            Call("JoinRoom");
            bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden)
                .GetValue(null))?.Phase == NetPhase.Linking, 2500);
            bool released = WaitUntil(() => nearDirectory.ClosedTunnels == 1, 500);
            check("Relay route: real game RTT overrides faster HTTP and releases the slow tunnel",
                joined && released && nearDirectory.Probes > 0 && nearPlayer.Probes > 0
                && nearPlayer.ClosedTunnels == 0 && full.Connects == 0,
                "joined=" + joined + " probes=" + nearDirectory.Probes + "/" + nearPlayer.Probes + " released=" + released);
            Call("Leave", "probe cleanup", true, false);
            NetMenuConfig.ClearLobbySelection();
        }
        using (var listed = new Server("never") { Seats = 7, GameRttMs = 120 })
        using (var unlisted = new Server("GET /api/relay") { Seats = 1, GameRttMs = 5 })
        using (var stalled = new Server("GET /api/relay"))
        {
            SetLobbyUrls(new[] { listed.Url, unlisted.Url, stalled.Url });
            NetLobby.Room partial = NetLobby.Search(listed.Url, "")[0];
            NetMenuConfig.RememberRoom("ABC234", 7777, partial);
            Call("JoinRoom");
            bool dialed = WaitUntil(() => listed.Connects == 1, 1500);
            unlisted.Release.Set();
            bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden)
                .GetValue(null))?.Phase == NetPhase.Linking, 1500);
            check("Relay route: partial room results compare a missing fast seat and cancel stalled lookups",
                dialed && joined && unlisted.Probes == 2 && unlisted.ClosedTunnels == 0
                && listed.Requests.Count == 2 && listed.Probes > 0 && WaitUntil(() => listed.ClosedTunnels == 1, 500)
                && stalled.Connects == 0 && WaitUntil(stalled.ClientClosed, 500),
                "joined=" + joined + " listed/fast requests=" + listed.Requests.Count + "/" + unlisted.Requests.Count
                + " probes=" + listed.Probes + "/" + unlisted.Probes + " closed=" + listed.ClosedTunnels
                + "/" + unlisted.ClosedTunnels + " stalled=" + stalled.Requests.Count);
            Call("Leave", "partial search cleanup", true, false);
        }
        using (var lost = new Server("never") { RefuseTunnel = true })
        using (var full = new Server("never") { Seats = 0, RefuseTunnel = true })
        using (var available = new Server("never") { Seats = 1 })
        {
            SetLobbyUrls(new[] { lost.Url, full.Url, available.Url });
            NetMenuConfig.RememberRoom("ABC234", 7777, new NetLobby.Room { Relay = "ABC234",
                RelayHints = new Dictionary<string, NetLobby.RelayHint> {
                    [lost.Url] = new NetLobby.RelayHint(1, 15),
                    [full.Url] = new NetLobby.RelayHint(0, 1),
                    [available.Url] = new NetLobby.RelayHint(0, 10) } });
            Call("JoinRoom");
            bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden)
                .GetValue(null))?.Phase == NetPhase.Linking, 1500);
            check("Relay route: losing the last advertised seat refreshes previously full nodes",
                joined && lost.Connects == 1 && full.Connects == 0 && available.Connects == 1
                && available.Requests.Count == 2,
                "joined=" + joined + " full connects=" + full.Connects + " available requests=" + available.Requests.Count);
            Call("Leave", "full hint cleanup", true, false);
        }
        using (var first = new Server("never") { GameRttMs = 105 })
        using (var second = new Server("GET /api/relay") { GameRttMs = 5 })
        {
            SetLobbyUrls(new[] { first.Url, second.Url });
            Call("JoinRoom");
            bool dialed = WaitUntil(() => first.Connects == 1, 1500);
            second.Release.Set();
            bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden)
                .GetValue(null))?.Phase == NetPhase.Linking, 2500);
            check("Relay route: manual code compares late seat replies while probing the first tunnel",
                dialed && joined && first.Probes >= 1 && second.Probes == 2 && WaitUntil(() => first.ClosedTunnels == 1, 500)
                && second.ClosedTunnels == 0, "probes=" + first.Probes + "/" + second.Probes);
            Call("Leave", "manual measurement cleanup", true, false);
        }
        foreach (bool refused in new[] { false, true })
        using (var silent = new Server("never"))
        {
            SetLobbyUrls(new[] { silent.Url });
            var settings = new MultiplayerSection { HostIp = "ABC234", Port = 7777 };
            Set(typeof(NetPatches), "_s", settings);
            var room = new NetLobby.Room { Code = "DEF456", WorldId = "original-world", RoomId = "original-room",
                Relay = "ABC234", SignalUrl = "wss://example.test/v1/rooms/DEF456/signal", Transport = "webrtc" };
            NetMenuConfig.RememberRoom(settings.HostIp, settings.Port, room);
            Call("JoinRoom");
            NetSession session = null;
            bool joined = WaitUntil(() => (session = (NetSession)typeof(NetPatches).GetField("_session", Hidden)
                .GetValue(null))?.Phase == NetPhase.Linking, 1500);
            if (joined)
            {
                if (refused) Call("HandlePeerLeft", session, "peer left: room full");
                else { session.Tick(.01f); session.Tick(60f); Call("DrainMainThreadWork"); }
            }
            bool retry = (bool)typeof(NetPatches).GetField("_reconnectAllowed", Hidden).GetValue(null);
            check("Relay route: only an unanswered handshake may retry the same cloud room, refused=" + refused,
                joined && (refused ? !retry && settings.HostIp == "ABC234" : retry && settings.HostIp == "DEF456"
                    && NetMenuConfig.SelectedRoomFor(settings.HostIp, 7777)?.RoomId == "original-room"
                    && (string)typeof(NetPatches).GetField("_joinWorldId", Hidden).GetValue(null) == "original-world"),
                "target=" + settings.HostIp + " retry=" + retry);
            Call("Leave", "silent tunnel cleanup", true, false);
        }
        Set(typeof(NetPatches), "_s", new MultiplayerSection { HostIp = "ABC234", Port = 7777 });
    }

    private static void Latency(Action<string, bool, string> check)
    {
        using (var server = new Server("never") { KeepOpen = true })
        using (var cancel = new CancellationTokenSource())
        {
            List<NetLobby.Room> hits = NetLobby.Search(server.Url, "", cancel.Token);
            check("Lobby HTTP: the room carries this search's elapsed time",
                hits.Count == 1 && hits[0].Ping >= 0 && hits[0].Ping == NetLobby.LastRoundTripMs,
                "search ms=" + NetLobby.LastRoundTripMs);
            int seats = NetLobby.RelaySeats(server.Url, "ABC234");
            var reg = NetLobby.Register(server.Url, "journey", 7777, "", 1, "", "", "");
            bool renewed = reg != null && NetLobby.Heartbeat(server.Url, reg.Code, reg.Token, 2);
            bool removed = reg != null && NetLobby.Unregister(server.Url, reg.Code, reg.Token);
            check("Lobby HTTP: search, seat lookup and lease lifecycle reuse one connection",
                hits.Count == 1 && seats == 7 && renewed && removed && server.Connections == 1 && server.Requests.Count == 5,
                "connections=" + server.Connections + " requests=" + server.Requests.Count);
            bool versioned = server.Requests.Count == 5;
            foreach (string request in server.Requests)
                versioned &= request.IndexOf("\r\nUser-Agent: IFZ.ModPack/" + ModPackInfo.Version + "\r\n",
                    StringComparison.OrdinalIgnoreCase) >= 0;
            check("Lobby HTTP: every request advertises the current mod version", versioned, ModPackInfo.Version);
            NetLobby.LastError = "search feedback"; NetLobby.LastRoundTripMs = 127;
            check("Lobby HTTP: a failed directory refresh preserves search feedback and timing",
                NetServers.Fetch(server.Url).Count == 0 && server.Requests.Count == 6
                && NetLobby.LastError == "search feedback" && NetLobby.LastRoundTripMs == 127,
                "HTTP 503 must not overwrite the previous search");
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Set(typeof(NetServers), "_knownAt", now); Set(typeof(NetServers), "_lastTry", now);
        Set(typeof(NetServers), "_path", NetServers.CachePath(NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot())));
        Set(typeof(NetPatches), "_s", new MultiplayerSection { HostIp = "ABC234", Port = 7777 });
        using (var directory = new Server("never"))
        using (var broken = new Server("never") { SearchBody = "<html>Service unavailable</html>" })
        {
            var rows = (List<NetLobby.Room>)typeof(MenuInject).GetField("_lobbyRooms", Hidden).GetValue(null);
            SetLobbyUrls(new[] { directory.Url, broken.Url });
            Func<bool> refresh = () => { MenuInject.SearchLobby(); return WaitUntil(() =>
                !(bool)typeof(MenuInject).GetField("_searchPending", Hidden).GetValue(null)); };
            bool found = refresh() && rows.Count == 1;
            string summary = (string)typeof(MenuInject).GetField("_titleSearchSummary", Hidden).GetValue(null);
            check("Lobby search: a 200 error page is a failed directory, not an empty result",
                found && summary.Contains("部分大厅"), summary);
            directory.SearchBody = "{\"ok\":false,\"rooms\":[]}";
            bool kept = refresh() && rows.Count == 1;
            check("Lobby search: a failed refresh preserves the last known room for rechecking", kept, "rows=" + rows.Count);
            directory.SearchBody = "{\"ok\":true,\"rooms\":[]}";
            check("Lobby search: a confirmed closure disappears despite an unrelated outage",
                refresh() && rows.Count == 0, "rows=" + rows.Count);
            MenuInject.Hide();
        }
        {
            string cloudflare = "https://ifz-lobby.example.workers.dev";
            SetLobbyUrls(new[] { cloudflare, "http://127.0.0.1:31001" });
            List<string> telemetryUrls = MenuInject.TelemetryUrls();
            check("Telemetry routes exclude Cloudflare control-plane endpoints",
                telemetryUrls.Count == 1 && telemetryUrls[0] == "http://127.0.0.1:31001",
                string.Join(",", telemetryUrls.ToArray()));
        }
        using (var only = new Server("GET /api/relay"))
        {
            SetLobbyUrls(new[] { only.Url });
            Call("JoinRoom");
            check("Lobby route: a single directory needs only CONNECT, no seat preflight",
                WaitUntil(() => Volatile.Read(ref only.Connects) == 1, 1000) && only.Requests.Count == 1,
                "connects=" + only.Connects + " requests=" + only.Requests.Count);
            Call("Leave", "single route cleanup", true, false); Call("DrainMainThreadWork");
        }
        foreach (bool stale in new[] { false, true })
        using (var slow = new Server("never") { Seats = 7, SearchDelay = 150 })
        using (var fast = new Server("never") { Seats = 1, SearchDelay = 25, RefuseTunnel = stale, GameRttMs = 1 })
        using (var full = new Server("never") { Seats = 0 })
        {
            SetLobbyUrls(new[] { slow.Url, full.Url, fast.Url });
            var rows = new List<NetLobby.Room>();
            foreach (Server node in new[] { fast, full, slow })
                foreach (NetLobby.Room room in NetLobby.Search(node.Url, ""))
                    typeof(MenuInject).GetMethod("MergeRoom", Hidden).Invoke(null, new object[] { rows, room });
            NetMenuConfig.RememberRoom("ABC234", 7777, rows[0]);
            Call("JoinRoom");
            bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden).GetValue(null))?.Phase == NetPhase.Linking);
            int lookups = 0;
            foreach (Server node in new[] { slow, fast, full })
                foreach (string request in node.Requests) if (request.StartsWith("GET /api/relay")) lookups++;
            check(stale ? "Lobby route: a lost seat retries the other advertised relay"
                        : "Lobby route: the lowest latency available seat wins without a second lookup",
                joined && rows.Count == 1 && full.Connects == 0 && fast.Connects == 1 && slow.Connects == (stale ? 1 : 0) && lookups == 0,
                "joined=" + joined + " fast=" + fast.Connects + " slow=" + slow.Connects + " full=" + full.Connects + " lookups=" + lookups);
            Call("Leave", "route cleanup", true, false);
        }
        using (var slow = new Server("GET /api/relay"))
        using (var fast = new Server("GET /api/relay"))
        {
            SetLobbyUrls(new[] { slow.Url, fast.Url });
            Call("JoinRoom");
            bool arrived = slow.Seen.WaitOne(2000) && fast.Seen.WaitOne(2000);
            var timer = Stopwatch.StartNew(); fast.Release.Set();
            bool connected = WaitUntil(() => Volatile.Read(ref fast.Connects) == 1, 1000);
            timer.Stop(); slow.Release.Set();
            check("Lobby route: manual code dials immediately on the first positive seat response",
                arrived && connected && timer.ElapsedMilliseconds < 300 && slow.Connects == 0, "ms=" + timer.ElapsedMilliseconds);
            Call("Leave", "manual cleanup", true, false); Call("DrainMainThreadWork");
        }
        using (var stalled = new Server("GET /api/relay"))
        using (var first = new Server("GET /api/relay") { RefuseTunnel = true })
        using (var backup = new Server("GET /api/relay"))
        {
            SetLobbyUrls(new[] { stalled.Url, first.Url, backup.Url });
            Call("JoinRoom");
            bool arrived = stalled.Seen.WaitOne(2000) && first.Seen.WaitOne(2000) && backup.Seen.WaitOne(2000);
            first.Release.Set();
            bool refused = WaitUntil(() => Volatile.Read(ref first.Connects) == 1, 1000);
            backup.Release.Set();
            bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden).GetValue(null))?.Phase == NetPhase.Linking, 1200);
            check("Lobby route: a refused first seat uses the next live reply before a stalled node",
                arrived && refused && joined && backup.Connects == 1 && stalled.Connects == 0
                && backup.Requests.Count == 2 && WaitUntil(stalled.ClientClosed, 500),
                "first=" + first.Connects + " backup=" + backup.Connects + " stalled=" + stalled.Connects);
            Call("Leave", "manual fallback cleanup", true, false); Call("DrainMainThreadWork");
        }
        using (var sick = new Server("GET /api/rooms"))
        using (var working = new Server("never"))
        {
            SetLobbyUrls(new[] { sick.Url, working.Url });
            for (int i = 0; i < 2; i++) NetLobby.Request(sick.Url + "/api/rooms", "GET", null, 150, false);
            MenuInject.SearchLobby();
            object search = typeof(MenuInject).GetField("_lobbySearch", Hidden).GetValue(null);
            var ordered = (List<string>)search.GetType().GetField("Urls").GetValue(search);
            bool skipped = ordered.Count == 1 && ordered[0] == working.Url;
            sick.Release.Set(); WaitUntil(() => !(bool)typeof(MenuInject).GetField("_searchPending", Hidden).GetValue(null));
            NetLobby.Request(sick.Url + "/api/rooms", "GET", null, 400, true);
            MenuInject.SearchLobby();
            search = typeof(MenuInject).GetField("_lobbySearch", Hidden).GetValue(null);
            ordered = (List<string>)search.GetType().GetField("Urls").GetValue(search);
            bool recovered = ordered.Count == 2 && ordered.Contains(sick.Url) && ordered.Contains(working.Url);
            check("Lobby route: consecutive timeouts demote a node until it answers again",
                skipped && recovered, "skipped=" + skipped + " recovered=" + recovered);
            MenuInject.Hide(); Call("DrainMainThreadWork");
        }
    }

    private static void HeartbeatShutdown(Action<string, bool, string> check)
    {
        using (var server = new Server("POST /api/room/ABC234/heartbeat ", true,
                   "ABC234", "heartbeat-token"))
        {
            var lease = new NetLobby.Lease
            {
                Url = server.Url,
                Code = "ABC234",
                Token = "heartbeat-token",
                HeartbeatSeconds = 1
            };
            NetLobby.StartHeartbeat(new List<NetLobby.Lease> { lease }, delegate { return 1; });
            NetLobby.UpdatePlayers(2);
            bool inFlight = server.Seen.WaitOne(2500);
            Thread heartbeat = NetLobby.StopHeartbeat();
            bool stopped = heartbeat != null && heartbeat.Join(1000);
            server.Release.Set();
            if (heartbeat != null && heartbeat.IsAlive) heartbeat.Join(2000);
            check("Lobby heartbeat shutdown: stopping an in-flight heartbeat cancels it without renewing the retired lease",
                inFlight && stopped && server.Registrations == 0
                    && lease.Code == "ABC234" && lease.Token == "heartbeat-token",
                "inFlight=" + inFlight + " stopped=" + stopped
                    + " registrations=" + server.Registrations);
        }
    }

    private static void PostedWorkCleanup(Action<string, bool, string> check)
    {
        int ran = 0;
        Call("OpenPostedWork");
        NetPatches.Post(delegate { Interlocked.Increment(ref ran); });
        Call("ClosePostedWork");
        NetPatches.Post(delegate { Interlocked.Increment(ref ran); });
        Call("OpenPostedWork");
        int nested = 0;
        NetPatches.Post(delegate
        {
            Interlocked.Increment(ref ran);
            NetPatches.Post(delegate { Interlocked.Increment(ref nested); });
        });
        Call("DrainMainThreadWork");
        bool queueEmpty = ((Queue<Action>)typeof(NetPatches)
            .GetField("_mainThreadWork", Hidden).GetValue(null)).Count == 0;

        Call("OpenLobbyWorkGate");
        Call("CloseLobbyWorkGate");
        bool rejected = !(bool)Call("QueueLobbyWork",
            new WaitCallback(delegate { Interlocked.Increment(ref ran); }));
        Call("OpenLobbyWorkGate");
        bool accepted = (bool)Call("QueueLobbyWork",
            new WaitCallback(delegate { Interlocked.Increment(ref ran); }));
        bool completed = WaitUntil(() => Volatile.Read(ref ran) == 2);

        using (var rejectedRelease = new ManualResetEvent(false))
        using (var acceptedRelease = new ManualResetEvent(false))
        {
            NetLobby.OpenBackgroundReleases();
            NetLobby.CloseBackgroundReleases();
            NetLobby.QueueBackgroundRelease(delegate { rejectedRelease.Set(); });
            bool releaseRejected = !rejectedRelease.WaitOne(150);
            NetLobby.OpenBackgroundReleases();
            NetLobby.QueueBackgroundRelease(delegate { acceptedRelease.Set(); });
            bool releaseAccepted = acceptedRelease.WaitOne(2000);

            check("Lifecycle cleanup: unload drops queued main-thread work and rejects late background work",
                ran == 2 && nested == 1 && queueEmpty && rejected && accepted && completed
                    && releaseRejected && releaseAccepted,
                "ran=" + ran + " nested=" + nested + " empty=" + queueEmpty + " rejected=" + rejected
                    + " accepted=" + accepted + " completed=" + completed
                    + " releaseRejected=" + releaseRejected
                    + " releaseAccepted=" + releaseAccepted);
        }
    }

    public static void Run(Action<string, bool, string> check)
    {
        RegressionLifecycle.OpenNetworkWork();
        TitleLobbyRegressionTests.Run(check);
        string oldPath = UnityEngine.Application.dataPath, oldPersistent = UnityEngine.Application.persistentDataPath;
        string directory = Path.Combine(Path.GetTempPath(), "ifz-lobby-journey-" + Guid.NewGuid().ToString("N"));
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetServers) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        FieldInfo lobbyUrlOverride = typeof(MenuInject).GetField("_lobbyUrlOverride", Hidden);
        saved[lobbyUrlOverride] = lobbyUrlOverride.GetValue(null);
        Set(typeof(MenuInject), "_lobbyUrlOverride", null);
        var rooms = (List<NetLobby.Room>)typeof(MenuInject).GetField("_lobbyRooms", Hidden).GetValue(null);
        var oldRooms = new List<NetLobby.Room>(rooms);
        string oldError = NetLobby.LastError; int oldRtt = NetLobby.LastRoundTripMs;
        try
        {
            Directory.CreateDirectory(directory); UnityEngine.Application.dataPath = Path.Combine(directory, "Game_Data");
            UnityEngine.Application.persistentDataPath = directory;
            Set(typeof(NetPatches), "_hosting", false); Set(typeof(NetPatches), "_session", null);
            Set(typeof(NetPatches), "_reconnectAllowed", false);
            Latency(check);
            RelayGameLatency(check);
            HeartbeatShutdown(check);
            PostedWorkCleanup(check);
            using (var socket = new TcpClient(AddressFamily.InterNetwork))
            using (var client = new NetSession(NetRole.Client, "early-eof") { Diagnostic = true })
            {
                socket.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var link = NetLink.Connect("127.0.0.1", ((IPEndPoint)socket.Client.LocalEndPoint).Port);
                bool refused = WaitUntil(() => !string.IsNullOrEmpty(link.LastError));
                client.JoinOn(link, 42); client.Tick(0.01f);
                check("TCP join: a refusal before the session attaches is reported immediately",
                    refused && client.Phase == NetPhase.Dropped && client.Reason == link.LastError,
                    "refused=" + refused + " phase=" + client.Phase);
            }
            foreach (string mode in new[] { "search", "join", "register", "unregister", "cancel-search", "cancel-join", "cancel-register", "cancel-tunnel", "steam-fallback" })
            {
                string operation = mode.Replace("cancel-", ""); bool cancel = mode.StartsWith("cancel-");
                if (mode == "steam-fallback") operation = "join";
                bool tunnel = mode == "cancel-tunnel";
                if (tunnel) operation = "join";
                using (var server = new Server(operation == "search" ? "GET /api/rooms" : operation == "join" ? "CONNECT " : operation == "register" ? "POST /api/room " : "DELETE "))
                using (var timer = new Timer(delegate { server.Release.Set(); }, null, tunnel ? Timeout.Infinite : 700, Timeout.Infinite))
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    SetLobbyUrls(new[] { server.Url });
                    Set(typeof(NetServers), "_knownAt", now); Set(typeof(NetServers), "_lastTry", now);
                    Set(typeof(NetServers), "_path", NetServers.CachePath(NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot())));
                    Set(typeof(NetPatches), "_s", new MultiplayerSection { HostIp = "ABC234", RoomName = "journey-room" });
                    if (mode == "steam-fallback")
                    {
                        Set(typeof(NetPatches), "_s", new MultiplayerSection { HostIp = "76561198000000123", RoomName = "journey-room" });
                        NetMenuConfig.RememberLobbyRoute("76561198000000123", "ABC234");
                    }
                    Set(typeof(NetPatches), "_relayCode", "ABC234");
                    Set(typeof(NetPatches), "_hosting", operation == "register" || operation == "unregister");
                    if (operation == "search") { rooms.Clear(); NetLobby.LastError = "keep-ui-state"; MenuInject.SearchLobby(); }
                    if (operation == "join") Call("JoinRoom");
                    if (operation == "register") Call("LobbyRegister");
                    if (operation == "unregister")
                    {
                        var leases = (List<NetLobby.Lease>)typeof(NetPatches).GetField("_lobbyLeases", Hidden).GetValue(null);
                        leases.Add(new NetLobby.Lease(server.Url, "ABC234", "journey-token")); Call("LobbyUnregister", false);
                    }
                    bool returnedBeforeResponse = !server.Release.WaitOne(0);
                    bool arrived = server.Seen.WaitOne(2000);
                    if (mode == "join")
                        check("Relay join: waiting for a route does not claim the city has loaded",
                            NetPatches.ConnectionStageLine().Contains("中转"), NetPatches.ConnectionStageLine());
                    if (cancel)
                    {
                        if (operation == "search") MenuInject.Hide();
                        else Call("Leave", "left by player", true, false);
                        if (operation == "search")
                            check("联机全流程：取消搜索后再次打开面板不会永远停在搜索中",
                                !(bool)typeof(MenuInject).GetField("_searchPending", Hidden).GetValue(null),
                                "a cancelled request must release the loading feedback hold");
                        if (tunnel)
                            check("联机全流程：客人取消已发出的中转请求会中断仍在等待响应的socket",
                                WaitUntil(server.ClientClosed, 500), "cancellation must reach the join worker while it is blocked in CONNECT");
                    }
                    server.Release.Set();
                    check("联机全流程：" + mode + "遇到慢服务器时不阻塞玩家界面",
                        returnedBeforeResponse && arrived, "returnedBeforeResponse=" + returnedBeforeResponse + " requestArrived=" + arrived);
                    if (cancel)
                    {
                        if (operation == "register")
                            check("联机全流程：登记期间关房会注销迟到租约且不恢复旧房间",
                                WaitUntil(() => Volatile.Read(ref server.Deletes) > 0)
                                && typeof(NetPatches).GetField("_lobbyReg", Hidden).GetValue(null) == null,
                                "a late successful POST must be followed by DELETE");
                        else
                        {
                            // Consume the delayed HTTP response and its posted callback before checking state.
                            WaitUntil(() => server.ClientClosed()); Call("DrainMainThreadWork");
                            check("联机全流程：" + operation + "取消后迟到回调不重新入房或填充旧列表",
                                operation == "search" ? rooms.Count == 0 : typeof(NetPatches).GetField("_session", Hidden).GetValue(null) == null,
                                "cancelled work stays cancelled");
                        }
                    }
                    else if (mode == "search")
                    {
                        bool applied = WaitUntil(() => rooms.Exists(r => r.Code == "ABC234"));
                        check("联机全流程：后台搜房完成后仍在主线程展示可加入的房间", applied, "rooms=" + rooms.Count);
                        check("联机全流程：后台大厅请求不会覆盖调用线程保存的错误状态",
                            NetLobby.LastError == "keep-ui-state", "request status belongs to its own operation thread");
                    }
                    if (mode == "join" || mode == "steam-fallback")
                    {
                        bool joined = WaitUntil(() => ((NetSession)typeof(NetPatches).GetField("_session", Hidden).GetValue(null))?.Phase == NetPhase.Linking);
                        check("联机全流程：异步中转成功后接回正式会话链路", joined, "relay transport must reach NetSession.Begin");
                    }
                    if (mode == "register")
                    {
                        bool registered = WaitUntil(() => typeof(NetPatches).GetField("_lobbyReg", Hidden).GetValue(null) != null);
                        check("联机全流程：后台登记完成后房主获得真实房间号", registered, "registration is published only on the active room");
                    }
                    if (mode == "unregister")
                        check("联机全流程：关房确实注销远端租约",
                            WaitUntil(() => Volatile.Read(ref server.Deletes) > 0), "remote DELETE must finish after the local UI returns");
                    Call("Leave", "lobby journey cleanup", true, false); Call("DrainMainThreadWork");
                    NetMenuConfig.RememberLobbyRoute("76561198000000123", "");
                }
            }
            using (var server = new Server("CONNECT "))
            {
                var uri = new Uri(server.Url);
                var link = NetLink.Tunnel(uri.Host, uri.Port, "CONNECT /relay?room=ABC234&role=host HTTP/1.1");
                bool pending = server.Seen.WaitOne(2000); link.Dispose();
                check("联机全流程：取消仍在等待中转握手的连接立即关闭真实socket",
                    pending && WaitUntil(server.ClientClosed), "Dispose must reach the pending transport before Attach");
            }
            using (var fast = new Server("never", false, "ABC234", "fast-token"))
            using (var slow = new Server("POST /api/room ", false, "DEF456", "slow-token"))
            {
                SetLobbyUrls(new[] { slow.Url, fast.Url });
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Set(typeof(NetServers), "_knownAt", now); Set(typeof(NetServers), "_lastTry", now);
                Set(typeof(NetServers), "_path", NetServers.CachePath(NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot())));
                Set(typeof(NetPatches), "_s", new MultiplayerSection { LobbyEnabled = true, RoomName = "host", Port = 7777 });
                Set(typeof(NetPatches), "_hosting", true);
                Call("LobbyRegister");
                bool early = slow.Seen.WaitOne(3000) && WaitUntil(() =>
                    ((NetLobby.Registration)typeof(NetPatches).GetField("_lobbyReg", Hidden).GetValue(null))?.Code == "ABC234", 2500)
                    && slow.Registrations == 0;
                NetLobby.UpdateRelay("ABC456");
                bool routed = WaitUntil(() => Array.Exists(fast.Requests.ToArray(), r => r.Contains("/ABC234/heartbeat ")
                    && r.Contains("ABC456")), 1500) && slow.Registrations == 0;
                slow.Release.Set();
                check("Lobby host: first working invite is visible while a second directory is stalled", early, "early=" + early);
                check("Lobby host: the first invite gets the relay before the stalled directory responds", routed, "routed=" + routed);
                string registration = Array.Find(fast.Requests.ToArray(), r => r.StartsWith("POST /api/room "));
                var posted = registration == null ? new Newtonsoft.Json.Linq.JObject()
                    : Newtonsoft.Json.Linq.JObject.Parse(registration.Substring(registration.IndexOf("\r\n\r\n") + 4));
                string lan = (string)typeof(NetPatches).GetField("_hostLanAddress", Hidden).GetValue(null);
                check("Lobby host: registration sends the captured address and current room description",
                    (string)posted["name"] == "host" && (int)posted["port"] == 7777 && posted["relay"] == null
                    && (string)posted["room_id"] == (string)typeof(NetPatches).GetField("_roomId", Hidden).GetValue(null)
                    && (string)posted["ip"] == (NetLobby.DialableIp(lan) ? lan : null), "POST body");
                Call("Leave", "left by player", true, false);
                check("Lobby host: closing during partial registration removes both leases",
                    WaitUntil(() => fast.Deletes == 1 && slow.Deletes == 1), "fast=" + fast.Deletes + " slow=" + slow.Deletes);
                var failed = new NetLobby.Lease { Url = fast.Url, Name = "host", Port = 7777 };
                NetLobby.Registration retry;
                int previousBeats = fast.BeatCount;
                check("Lobby host: a failed initial registration can recover on the heartbeat loop",
                    NetLobby.HeartbeatOrRecover(failed, 2, out retry) && failed.Code == "ABC234" && fast.BeatCount == previousBeats,
                    "registrations=" + fast.Registrations);
                int players = 2;
                NetLobby.StartHeartbeat(new List<NetLobby.Lease> { failed }, () => Volatile.Read(ref players));
                NetLobby.UpdateRelay("DEF456");
                check("Lobby host: working relay is published on the same lease without waiting a heartbeat interval",
                    WaitUntil(() => Array.Exists(fast.Requests.ToArray(), r => r.Contains("/ABC234/heartbeat ") && r.Contains("DEF456"))),
                    "beats=" + fast.Beats);
                Volatile.Write(ref players, 1);
                NetLobby.UpdatePlayers(1);
                check("Lobby host: the last guest leaving updates the public count immediately",
                    WaitUntil(() => Array.Exists(fast.Requests.ToArray(), r => r.Contains("/ABC234/heartbeat ") && r.Contains("DEF456")
                        && (int)Newtonsoft.Json.Linq.JObject.Parse(r.Substring(r.IndexOf("\r\n\r\n") + 4))["players"] == 1)),
                    "beats=" + fast.Beats);
                NetLobby.StopHeartbeat()?.Join(1000);
            }
            using (var retrying = new Server("never", false, "RET234", "retry-token")
            {
                FailRegistration = true
            })
            {
                SetLobbyUrls(new[] { retrying.Url });
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Set(typeof(NetServers), "_knownAt", now); Set(typeof(NetServers), "_lastTry", now);
                Set(typeof(NetServers), "_path",
                    NetServers.CachePath(NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot())));
                Set(typeof(NetPatches), "_s",
                    new MultiplayerSection { LobbyEnabled = true, RoomName = "retrying", Port = 7777 });
                Set(typeof(NetPatches), "_hosting", true);
                Set(typeof(NetPatches), "_lobbyReg", null);
                Call("LobbyRegister");
                var leases = (List<NetLobby.Lease>)typeof(NetPatches)
                    .GetField("_lobbyLeases", Hidden).GetValue(null);
                bool retained = WaitUntil(() => leases.Count == 1 && !leases[0].Registered
                    && retrying.Registrations == 1, 3000);
                retrying.FailRegistration = false;
                NetLobby.UpdateRelay("RET234");
                NetLobby.UpdatePlayers(2);
                bool recovered = WaitUntil(() =>
                    typeof(NetPatches).GetField("_lobbyReg", Hidden).GetValue(null) != null
                    && leases.Count == 1 && leases[0].Registered
                    && retrying.Registrations >= 2, 5000);
                check("Lobby host: a failed first registration stays leased and recovers through heartbeat wake-up",
                    retained && recovered,
                    "retained=" + retained + " recovered=" + recovered
                        + " registrations=" + retrying.Registrations + " leases=" + leases.Count);
                Call("Leave", "retry test done", true, false);
                Call("DrainMainThreadWork");
            }
            using (var first = new Server("never", false, "ABC234", "first-host-token"))
            using (var second = new Server("POST /api/room/DEF456/heartbeat ", false,
                       "DEF456", "second-host-token"))
            using (var fresh = new Server("never", false, "GHJ567", "fresh-token"))
            {
                string cachePath = NetServers.CachePath(NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot()));
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SetLobbyUrls(new[] { second.Url, first.Url });
                Set(typeof(NetServers), "_knownAt", now); Set(typeof(NetServers), "_lastTry", now);
                Set(typeof(NetServers), "_path", cachePath);
                Set(typeof(NetPatches), "_hosting", true);
                Set(typeof(NetPatches), "_s", new MultiplayerSection
                    { LobbyEnabled = true, RoomName = "two-host-room", PlayerName = "journey-host", Port = 7777 });
                Set(typeof(NetPatches), "_roomId", Guid.NewGuid().ToString("N"));
                Set(typeof(NetPatches), "_relayCode", "");
                int generation = (int)typeof(NetPatches).GetField("_roomGeneration", Hidden).GetValue(null);
                Set(typeof(NetPatches), "_roomGeneration", generation + 1);
                ((List<NetLobby.Lease>)typeof(NetPatches).GetField("_lobbyLeases", Hidden).GetValue(null)).Clear();
                Set(typeof(NetPatches), "_lobbyReg", null);

                Call("LobbyRegister");
                bool registered = WaitUntil(() =>
                    ((List<NetLobby.Lease>)typeof(NetPatches).GetField("_lobbyLeases", Hidden).GetValue(null)).Count == 2);
                List<NetLobby.Lease> leases = new List<NetLobby.Lease>(
                    (List<NetLobby.Lease>)typeof(NetPatches).GetField("_lobbyLeases", Hidden).GetValue(null));
                bool distinctLeases = registered && leases.Count == 2
                    && leases.Exists(lease => lease.Url == first.Url && lease.Code == "ABC234" && lease.Token == "first-host-token")
                    && leases.Exists(lease => lease.Url == second.Url && lease.Code == "DEF456" && lease.Token == "second-host-token");
                string timing = " register1=" + first.Registrations + " register2=" + second.Registrations;
                check("联机大厅：房主的实际登记流程为每台大厅保存独立房间号和令牌",
                    distinctLeases && first.Registrations == 1 && second.Registrations == 1, timing);

                bool secondInFlight = second.Seen.WaitOne((NetLobby.HeartbeatSeconds + 15) * 1000);
                bool firstBeat = WaitUntil(() => first.Beats == 1, 1500);
                check("Lobby host: a blocked first directory does not delay another directory's heartbeat",
                    secondInFlight && firstBeat && second.Beats == 0, "live=" + first.Beats + " held=" + second.Beats);
                Thread previous = (Thread)typeof(NetLobby).GetField("_hbThread", Hidden).GetValue(null);
                Stopwatch requestWatch = Stopwatch.StartNew();
                Call("LobbyUnregister", false);
                requestWatch.Stop();
                bool noEarlyDelete = first.Deletes == 0 && second.Deletes == 0;
                NetLobby.StartHeartbeat(new List<NetLobby.Lease> {
                    new NetLobby.Lease(fresh.Url, "GHJ567", "fresh-token") }, () => 3);
                second.Release.Set();
                bool ended = previous.Join(2000);
                bool deleted = WaitUntil(() => first.Deletes == 1 && second.Deletes == 1);
                string firstRequest = string.Join("\n", first.Requests.ToArray());
                string secondRequest = string.Join("\n", second.Requests.ToArray());
                bool perHostHeartbeat = firstRequest.Contains("POST /api/room/ABC234/heartbeat")
                    && firstRequest.Contains("first-host-token")
                    && secondRequest.Contains("POST /api/room/DEF456/heartbeat")
                    && secondRequest.Contains("second-host-token");
                check("联机大厅：两台真实登记大厅都收到各自租约的心跳", distinctLeases
                    && perHostHeartbeat && first.Beats == 1 && second.Beats == 1,
                    "firstBeats=" + first.Beats + " secondBeats=" + second.Beats
                        + " firstToken=" + firstRequest.Contains("first-host-token")
                        + " secondToken=" + secondRequest.Contains("second-host-token"));
                check("联机全流程：关房停止心跳不等待正在响应的服务器",
                    firstBeat && secondInFlight && requestWatch.ElapsedMilliseconds < 100,
                    "stopMs=" + requestWatch.ElapsedMilliseconds + " firstBeat=" + firstBeat + " secondInFlight=" + secondInFlight);
                check("联机全流程：新房间启动后旧心跳不复活且不触碰下一份旧租约",
                    firstBeat && secondInFlight && ended && first.Beats == 1 && second.Beats == 1,
                    "oldThreadEnded=" + ended + " firstBeats=" + first.Beats + " secondBeats=" + second.Beats);
                check("联机全流程：远端注销等待最后一条旧心跳结束后再删除所有租约",
                    firstBeat && secondInFlight && noEarlyDelete && deleted,
                    "earlyDelete=" + !noEarlyDelete + " allDeleted=" + deleted);
                NetLobby.StopHeartbeat();
            }

            using (var expired = new Server("POST /api/room/ABC234/heartbeat ", true))
            {
                var lease = new NetLobby.Lease(expired.Url, "ABC234", "stale-token")
                {
                    Name = "recovered-room", Port = 7777, City = "city", Relay = "ABC234",
                    WorldId = "11111111111111111111111111111111",
                    RoomId = "22222222222222222222222222222222"
                };
                MethodInfo recover = typeof(NetLobby).GetMethod("HeartbeatOrRecover",
                    BindingFlags.Static | BindingFlags.NonPublic);
                bool recovered = false;
                Exception recoveryError = null;
                NetLobby.Registration renewed = null;
                Thread recoveryWorker = new Thread(delegate()
                {
                    try
                    {
                        object[] args = { lease, 2, null };
                        recovered = recover != null && (bool)recover.Invoke(null, args);
                        renewed = args[2] as NetLobby.Registration;
                    }
                    catch (Exception e) { recoveryError = e; }
                });
                recoveryWorker.IsBackground = true;
                recoveryWorker.Start();
                bool requestArrived = expired.Seen.WaitOne(2000);
                expired.Release.Set();
                recoveryWorker.Join(6000);
                check("联机大厅：404 租约使用原房间描述重新登记并替换 code/token",
                    requestArrived && !recoveryWorker.IsAlive && recoveryError == null
                        && recovered && expired.Beats == 1 && expired.Registrations == 1
                        && lease.Code == "DEF456" && lease.Token == "fresh-token"
                        && lease.Ip == "198.51.100.20" && lease.Port == 7778
                        && renewed != null && renewed.Code == lease.Code,
                    "recovered=" + recovered + " registrations=" + expired.Registrations
                        + " code=" + lease.Code + " error=" + recoveryError);
            }
        }
        finally
        {
            Call("Leave", "lobby journey cleanup", true, false); Call("DrainMainThreadWork");
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            rooms.Clear(); rooms.AddRange(oldRooms); NetLobby.LastError = oldError; NetLobby.LastRoundTripMs = oldRtt;
            UnityEngine.Application.dataPath = oldPath; UnityEngine.Application.persistentDataPath = oldPersistent;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
