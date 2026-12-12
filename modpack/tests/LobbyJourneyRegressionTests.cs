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
    private static object Call(string name, params object[] args)
    { return typeof(NetPatches).GetMethod(name, Hidden).Invoke(null, args); }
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
        public string Url;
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
                        ThreadPool.QueueUserWorkItem(delegate { Handle(client); });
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
                var header = new StringBuilder();
                while (header.Length < 16384)
                {
                    int next = stream.ReadByte(); if (next < 0) return; header.Append((char)next);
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
                    byte[] accepted = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    stream.Write(accepted, 0, accepted.Length); _stop.WaitOne(4000); return;
                }
                if (request.StartsWith("DELETE ", StringComparison.Ordinal)) Interlocked.Increment(ref Deletes);
                bool heartbeat = request.StartsWith("POST /api/room/", StringComparison.Ordinal)
                    && request.Contains("/heartbeat ");
                if (heartbeat) Interlocked.Increment(ref Beats);
                bool expired = heartbeat && _expireFirstHeartbeat && Volatile.Read(ref Beats) == 1;
                if (request.StartsWith("POST /api/room ", StringComparison.Ordinal))
                    Interlocked.Increment(ref Registrations);
                int status = expired ? 404 : 200;
                string body = request.StartsWith("GET /api/rooms", StringComparison.Ordinal)
                    ? "{\"ok\":true,\"rooms\":[{\"code\":\"ABC234\",\"name\":\"journey-room\",\"ip\":\"10.0.0.5\",\"port\":7777,\"players\":1}]}"
                    : request.StartsWith("POST /api/room ", StringComparison.Ordinal)
                    ? "{\"ok\":true,\"code\":\"" + _registrationCode
                        + "\",\"token\":\"" + _registrationToken
                        + "\",\"ip\":\"198.51.100.20\",\"port\":7778}"
                    : expired ? "{\"ok\":false,\"error\":\"no such room\"}"
                    : "{\"ok\":true,\"free\":7}";
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + (expired ? " Not Found" : " OK")
                    + "\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + bytes.Length + "\r\n\r\n");
                stream.Write(response, 0, response.Length); stream.Write(bytes, 0, bytes.Length);
            }
            catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException) { }
            finally { client.Close(); }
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

    public static void Run(Action<string, bool, string> check)
    {
        TitleLobbyRegressionTests.Run(check);
        string oldPath = UnityEngine.Application.dataPath, oldPersistent = UnityEngine.Application.persistentDataPath;
        string directory = Path.Combine(Path.GetTempPath(), "ifz-lobby-journey-" + Guid.NewGuid().ToString("N"));
        var saved = new Dictionary<FieldInfo, object>();
        foreach (Type type in new[] { typeof(NetPatches), typeof(NetServers) })
            foreach (FieldInfo field in type.GetFields(Hidden))
                if (!field.IsInitOnly && !field.IsLiteral) saved[field] = field.GetValue(null);
        var rooms = (List<NetLobby.Room>)typeof(MenuInject).GetField("_lobbyRooms", Hidden).GetValue(null);
        var oldRooms = new List<NetLobby.Room>(rooms);
        string oldError = NetLobby.LastError; int oldRtt = NetLobby.LastRoundTripMs;
        try
        {
            Directory.CreateDirectory(directory); UnityEngine.Application.dataPath = Path.Combine(directory, "Game_Data");
            UnityEngine.Application.persistentDataPath = directory;
            Set(typeof(NetPatches), "_hosting", false); Set(typeof(NetPatches), "_session", null);
            Set(typeof(NetPatches), "_reconnectAllowed", false);
            foreach (string mode in new[] { "search", "join", "register", "unregister", "cancel-search", "cancel-join", "cancel-register", "cancel-tunnel", "steam-fallback" })
            {
                string operation = mode.Replace("cancel-", ""); bool cancel = mode.StartsWith("cancel-");
                if (mode == "steam-fallback") operation = "join";
                bool tunnel = mode == "cancel-tunnel";
                if (tunnel) operation = "join";
                using (var server = new Server(tunnel ? "CONNECT " : operation == "search" ? "GET /api/rooms" : operation == "join" ? "GET /api/relay" : operation == "register" ? "POST /api/room " : "DELETE "))
                using (var timer = new Timer(delegate { server.Release.Set(); }, null, tunnel ? Timeout.Infinite : 700, Timeout.Infinite))
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    Set(typeof(NetServers), "_known", new List<string> { server.Url });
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
                        leases.Add(new NetLobby.Lease(server.Url, "ABC234", "journey-token")); Call("LobbyUnregister");
                    }
                    bool returnedBeforeResponse = !server.Release.WaitOne(0);
                    bool arrived = server.Seen.WaitOne(2000);
                    if (cancel)
                    {
                        if (operation == "search") MenuInject.Hide();
                        else Call("Leave", "left by player", true);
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
                    Call("Leave", "lobby journey cleanup", true); Call("DrainMainThreadWork");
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
            using (var first = new Server("never", false, "ABC234", "first-host-token"))
            using (var second = new Server("POST /api/room/DEF456/heartbeat ", false,
                       "DEF456", "second-host-token"))
            using (var fresh = new Server("never", false, "GHJ567", "fresh-token"))
            {
                string cachePath = NetServers.CachePath(NetMenuConfig.ConfigPath(EmbeddedResources.GameRoot()));
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                Set(typeof(NetServers), "_known", new List<string> { first.Url, second.Url });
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

                Stopwatch watch = Stopwatch.StartNew();
                bool firstBeat = WaitUntil(() => first.Beats == 1, (NetLobby.HeartbeatSeconds + 15) * 1000);
                bool secondInFlight = firstBeat && second.Seen.WaitOne(6000);
                Stopwatch requestWatch = Stopwatch.StartNew();
                Thread previous = (Thread)typeof(NetLobby).GetField("_hbThread", Hidden).GetValue(null);
                Call("LobbyUnregister");
                bool noEarlyDelete = first.Deletes == 0 && second.Deletes == 0;
                NetLobby.StartHeartbeat(new List<NetLobby.Lease> {
                    new NetLobby.Lease(fresh.Url, "GHJ567", "fresh-token") }, () => 3);
                second.Release.Set();
                bool ended = previous.Join(2000);
                bool deleted = WaitUntil(() => first.Deletes == 1 && second.Deletes == 1);
                requestWatch.Stop(); watch.Stop();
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
            Call("Leave", "lobby journey cleanup", true); Call("DrainMainThreadWork");
            foreach (var field in saved) field.Key.SetValue(null, field.Value);
            rooms.Clear(); rooms.AddRange(oldRooms); NetLobby.LastError = oldError; NetLobby.LastRoundTripMs = oldRtt;
            UnityEngine.Application.dataPath = oldPath; UnityEngine.Application.persistentDataPath = oldPersistent;
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
