using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

#if NET8_0_OR_GREATER
#pragma warning disable SYSLIB0014   // HttpWebRequest: intentional, net472 runtime target
#endif

namespace IFZ.ModPack
{
    /// <summary>
    /// 联机大厅（目录服务）客户端。
    ///
    /// 服务器只保存「房间名 / 房间号 -> 房主公网地址:端口」的映射，让客人在主菜单
    /// 就能搜到朋友开的房。**游戏数据不经过服务器**：客人拿到地址后仍走原有的
    /// TCP 直连房主，所以 347ms 的大厅延迟只影响查房间，不影响战斗手感。
    ///
    /// 所有网络操作 fail-open：服务器不可达、返回垃圾、超时，都只得到空结果，
    /// 绝不影响原有的局域网发现与手动 IP 兜底。
    /// </summary>
    public static class NetLobby
    {
        private static readonly HttpClient SearchClient = new HttpClient();
        /// <summary>大厅地址。可在 modpack.json 的 Multiplayer.LobbyUrl 覆盖。</summary>
        /// <summary>
        /// 默认大厅：两台同时在线，房主往两台都登记，客人按空位和往返自动分流。
        /// 一台挂了不影响另一台。配置里的 LobbyUrl 可以用逗号写自己的组合，覆盖这里。
        /// </summary>
        public const string DefaultUrl =
            "http://host.noblehost.cc:30811,http://de3.nodaroo.fun:28068";
        /// <summary>房主保活间隔（秒）。服务端 TTL 默认 90 秒，留 3 倍余量。</summary>
        public const int HeartbeatSeconds = 30;
        /// <summary>房间号字符表，去掉 O/0/I/1 等易混字符，与服务端一致。</summary>
        public const string CodeChars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        public const int CodeLength = 6;
        public const int MaxNameLength = 24;

        public sealed class Room
        {
            public string Code = "";
            public string WorldId = "", RoomId = "";
            public string Name = "";
            public string Ip = "";
            public int Port;
            public string City = "";
            public int Players;
            public int Age;
            /// <summary>那次搜索到这台的往返毫秒；-1 = 没量到（局域网信标/旧服务端）。</summary>
            public int Ping = -1;
            /// <summary>
            /// Host SteamID when the room can be reached over Steam P2P. Steam punches the
            /// hole and relays when it cannot, so the host needs no port forward - the same
            /// reason a Steam game's "open room" works without router setup.
            /// </summary>
            public string SteamId = "";
            /// <summary>
            /// 房主的中转码。没有 Steam、也不能开端口时的兜底：数据经大厅服务器转发，
            /// 一台 4 个座位，两台一起跑能到 8 人。代价是多绕一程，所以排在 Steam 之后、IP 之前。
            /// </summary>
            public string Relay = "";

            internal float ObservedAt = -1f;
            public string Address { get { return Ip + ":" + Port; } }
            public bool HasSteam { get { return !string.IsNullOrEmpty(SteamId); } }
            public bool HasRelay { get { return !string.IsNullOrEmpty(Relay); } }
            /// <summary>Best dial string: Steam id, then the relay code, then ip:port.</summary>
            public string DialTarget
            {
                get
                {
                    if (HasSteam) return SteamId;
                    if (HasRelay) return Relay;
                    return Address;
                }
            }
            /// <summary>一行玩家可读的列表项。</summary>
            public string Line
            {
                get
                {
                    // 5 字封顶：房间名是玩家自填的，不截断会把「选」按钮挤出去。
                    string name = Name ?? "";
                    if (name.Length > 4) name = name.Substring(0, 4) + "…";
                    string ping = Ping < 0 ? ""
                        : " " + Ping + "ms" + (Ping > 200 ? "慢" : "");
                    // 空格分隔而不是「·」：每去掉一个分隔就省两列，430px 的框装得下
                    // 「码 名 3人 46ms 中转」这一整行。
                    return Code + " " + name + " " + Players + "人" + ping
                        + (HasSteam ? " Steam" : (HasRelay ? " 中转" : ""));
                }
            }
        }

        internal sealed class SearchResult
        {
            internal readonly List<Room> Rooms;
            internal readonly bool Answered;
            internal readonly int Ping;

            internal SearchResult(List<Room> rooms, bool answered, int ping)
            {
                Rooms = rooms;
                Answered = answered;
                Ping = ping;
            }
        }

        public sealed class Registration
        {
            public string Code = "";
            public string Token = "";
            public string Ip = "";
            public int Port;
            /// <summary>Steam id the room was registered with, when it had one.</summary>
            public string SteamId = "";
            /// <summary>Relay code the room was registered with, when it had one.</summary>
            public string Relay = "";
        }

        // ---------------------------------------------------------- 纯函数（离线断言）

        /// <summary>房间名：去空格后 1..24 字，无控制字符。</summary>
        public static bool ValidRoomName(string name)
        {
            if (name == null) return false;
            string s = name.Trim();
            if (s.Length < 1 || s.Length > MaxNameLength) return false;
            for (int i = 0; i < s.Length; i++)
                if (s[i] < ' ' || s[i] == '\x7f') return false;
            return true;
        }

        /// <summary>房间号：6 位、字符必须在 CodeChars 里、且必须大写。</summary>
        public static bool ValidCode(string code)
        {
            if (code == null || code.Length != CodeLength) return false;
            for (int i = 0; i < code.Length; i++)
                if (CodeChars.IndexOf(code[i]) < 0) return false;
            return true;
        }

        /// <summary>拼 API URL。baseUrl 是否带尾斜杠都行。</summary>
        public static string BuildApi(string baseUrl, string path)
        {
            if (string.IsNullOrEmpty(baseUrl)) return "";
            string b = baseUrl.Trim();
            while (b.EndsWith("/", StringComparison.Ordinal)) b = b.Substring(0, b.Length - 1);
            if (string.IsNullOrEmpty(path)) return b;
            return b + (path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path);
        }

        /// <summary>按房间号或房间名过滤；空关键词返回全部。不区分大小写。</summary>
        public static List<Room> Filter(List<Room> rooms, string query)
        {
            var result = new List<Room>();
            if (rooms == null) return result;
            string q = query == null ? "" : query.Trim();
            for (int i = 0; i < rooms.Count; i++)
            {
                Room r = rooms[i];
                if (r == null) continue;
                if (q.Length == 0)
                {
                    result.Add(r);
                    continue;
                }
                if (IndexOfNoCase(r.Code, q) >= 0 || IndexOfNoCase(r.Name, q) >= 0)
                    result.Add(r);
            }
            return result;
        }

        private static int IndexOfNoCase(string hay, string needle)
        {
            if (string.IsNullOrEmpty(hay)) return -1;
            return hay.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>响应里的 ok 是否为 true。垃圾输入返回 false。</summary>
        public static bool IsOk(string json)
        {
            if (string.IsNullOrEmpty(json)) return false;
            try { return JObject.Parse(json).Value<bool>("ok"); }
            catch (Exception) { return false; }
        }

        /// <summary>解析房间列表。坏数据整条跳过，绝不抛到 UI 线程。</summary>
        public static List<Room> ParseRooms(string json)
        {
            var list = new List<Room>();
            if (string.IsNullOrEmpty(json)) return list;
            try
            {
                JObject root = JObject.Parse(json);
                JArray arr = root["rooms"] as JArray;
                if (arr == null) return list;
                for (int i = 0; i < arr.Count; i++)
                {
                    JObject o = arr[i] as JObject;
                    if (o == null) continue;
                    try
                    {
                        Room r = new Room();
                        r.Code = o.Value<string>("code") ?? "";
                        r.Name = o.Value<string>("name") ?? "";
                        r.Ip = o.Value<string>("ip") ?? "";
                        r.Port = o.Value<int>("port");
                        r.City = o.Value<string>("city") ?? "";
                        r.SteamId = o.Value<string>("steam") ?? "";
                        r.Relay = o.Value<string>("relay") ?? "";
                        r.WorldId = o.Value<string>("world_id") ?? "";
                        r.RoomId = o.Value<string>("room_id") ?? "";
                        r.Players = o.Value<int>("players");
                        r.Age = o.Value<int>("age");
                        if (!ValidCode(r.Code) || r.Port < 1 || r.Port > 65535) continue;
                        list.Add(r);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { return new List<Room>(); }
            return list;
        }

        /// <summary>解析注册响应。ok/code/token/port 任一不对即视为失败。</summary>
        public static Registration ParseRegistration(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                JObject o = JObject.Parse(json);
                if (!o.Value<bool>("ok")) return null;
                Registration r = new Registration();
                r.Code = o.Value<string>("code") ?? "";
                r.Token = o.Value<string>("token") ?? "";
                r.Ip = o.Value<string>("ip") ?? "";
                r.Port = o.Value<int>("port");
                if (!ValidCode(r.Code) || string.IsNullOrEmpty(r.Token) || r.Port < 1) return null;
                return r;
            }
            catch (Exception) { return null; }
        }

        // ---------------------------------------------------------- HTTP 调用（短超时 / fail-open）

        /// <summary>
        /// Why the last request failed, or empty on success. The UI needs this to tell
        /// "the lobby is unreachable" from "the lobby answered and has no such room" -
        /// both used to render as the same "no rooms found" line.
        /// </summary>
        [ThreadStatic] private static string _requestError;
        public static string LastError { get { return _requestError ?? ""; } set { _requestError = value; } }
        /// <summary>最近一次成功请求的往返毫秒。搜索列表拿它显示延迟。</summary>
        [ThreadStatic] private static int _requestRtt;
        [ThreadStatic] private static bool _requestTimed;
        public static int LastRoundTripMs
        {
            get { return _requestTimed ? _requestRtt : -1; }
            set { _requestRtt = value; _requestTimed = true; }
        }

        /// <summary>
        /// timeoutMs 是这条请求最多等多久。默认 4 秒：跨境到新加坡实测在 1.1~2.1 秒之间
        /// 波动，原来卡 2 秒会让晚高峰的注册和搜索偶发失败——玩家看到的是「大厅连不上」，
        /// 而不是「有点慢」。只有空位查询会传更短的值，因为它只是排序参考。
        ///
        /// track=false 是给后台线程用的：LastError / LastRoundTripMs 是面板显示的状态，
        /// 一个后台的节点列表刷新不该把「刚才搜索失败」的提示抹掉。
        /// </summary>
        internal static string Request(string url, string method, string body,
                                       int timeoutMs = 4000, bool track = true)
        {
            return RequestCore(url, method, body, timeoutMs, track, CancellationToken.None);
        }

        internal static string RequestCancelable(string url, string method, string body,
                                                 CancellationToken cancellationToken,
                                                 int timeoutMs = 4000, bool track = true)
        {
            return RequestCore(url, method, body, timeoutMs, track, cancellationToken);
        }

        private static string RequestCore(string url, string method, string body,
                                          int timeoutMs, bool track, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(url))
            {
                if (track) LastError = "no lobby url";
                return null;
            }
            if (cancellationToken.IsCancellationRequested)
            {
                if (track) LastError = "cancelled";
                return null;
            }
            if (cancellationToken.CanBeCanceled)
                return RequestCancelableCore(url, method, body, timeoutMs, track, cancellationToken);
            HttpWebRequest req = null;
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                if (track) LastError = "";
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "IFZ.ModPack/" + ModPackInfo.Version;
                if (!string.IsNullOrEmpty(body))
                {
                    byte[] data = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = data.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    string text = sr.ReadToEnd();
                    watch.Stop();
                    if (track) LastRoundTripMs = (int)watch.ElapsedMilliseconds;
                    return text;
                }
            }
            catch (Exception e)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    if (track) LastError = "cancelled";
                    return null;
                }
                // 大厅不可达是常态（离线 / 服务器维护），只记一行日志，不打断游戏。
                if (track) LastError = e.Message;
                if (track) ModPackLog.Warn("lobby request failed: " + e.Message);
                return null;
            }
        }

        private static string RequestCancelableCore(string url, string method, string body,
                                                    int timeoutMs, bool track, CancellationToken cancellationToken)
        {
            if (track) LastError = "";
            Stopwatch watch = Stopwatch.StartNew();
            using (CancellationTokenSource requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (timeoutMs >= 0) requestTimeout.CancelAfter(timeoutMs);
                try
                {
                    using (var request = new HttpRequestMessage(new HttpMethod(method), url))
                    {
                        request.Headers.UserAgent.ParseAdd("IFZ.ModPack/" + ModPackInfo.Version);
                        if (!string.IsNullOrEmpty(body))
                            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        using (HttpResponseMessage response = SearchClient.SendAsync(request,
                            HttpCompletionOption.ResponseContentRead, requestTimeout.Token).GetAwaiter().GetResult())
                        {
                            response.EnsureSuccessStatusCode();
                            string text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                            if (cancellationToken.IsCancellationRequested)
                            {
                                if (track) LastError = "cancelled";
                                return null;
                            }
                            watch.Stop();
                            if (track) LastRoundTripMs = (int)watch.ElapsedMilliseconds;
                            return text;
                        }
                    }
                }
                catch (OperationCanceledException e)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        if (track) LastError = "cancelled";
                        return null;
                    }
                    if (track) LastError = "request timed out";
                    if (track) ModPackLog.Warn("lobby request failed: " + ModPackLog.Detail(e));
                    return null;
                }
                catch (Exception e)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        if (track) LastError = "cancelled";
                        return null;
                    }
                    if (track) LastError = e.Message;
                    if (track) ModPackLog.Warn("lobby request failed: " + e.Message);
                    return null;
                }
            }
        }

        /// <summary>房主开房后注册。返回 null 表示大厅没用上，但房间本身照常开。</summary>
        /// <summary>只有可 dial 的 IPv4 才能上报；回环地址会把客人引向他自己。</summary>
        public static bool DialableIp(string ip)
        {
            if (string.IsNullOrEmpty(ip)) return false;
            IPAddress parsed;
            if (!IPAddress.TryParse(ip, out parsed)) return false;
            if (parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
            return !IPAddress.IsLoopback(parsed);
        }

        public static Registration Register(string url, string name, int port, string city,
                                            int players, string ip, string steamId, string relayCode,
                                            string worldId = "", string roomId = "")
        {
            if (!ValidRoomName(name) || port < 1 || port > 65535) return null;
            JObject payload = new JObject();
            payload["name"] = name.Trim();
            payload["port"] = port;
            payload["city"] = string.IsNullOrEmpty(city) ? "" : city;
            payload["players"] = players < 1 ? 1 : players;
            // 走隧道时来源地址是回环，服务端靠这个字段拿房主地址；
            // 它只在来源为回环时采信，不会覆盖真实直连的访客地址。
            if (DialableIp(ip)) payload["ip"] = ip;
            // Steam id 让客人走 Steam P2P（打洞/中继），不用房主开端口。
            if (!string.IsNullOrEmpty(steamId)) payload["steam"] = steamId;
            // 中转码：没有 Steam 也能零配置，代价是数据经大厅服务器转发。
            if (!string.IsNullOrEmpty(relayCode)) payload["relay"] = relayCode;
            payload["world_id"] = worldId ?? "";
            payload["room_id"] = roomId ?? "";
            string json = Request(BuildApi(url, "/api/room"), "POST", payload.ToString());
            return ParseRegistration(json);
        }

        /// <summary>保活，顺带更新人数与城市。返回 false 不注销房间（网络抖动不该赶走房主）。</summary>
        public static bool Heartbeat(string url, string code, string token, int players)
        {
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(token)) return false;
            JObject payload = new JObject();
            payload["token"] = token;
            payload["players"] = players < 1 ? 1 : players;
            int status;
            string json = RequestWithStatus(BuildApi(url, "/api/room/" + code + "/heartbeat"),
                "POST", payload.ToString(), out status);
            return status == 200 && IsOk(json);
        }

        private static bool Heartbeat(Lease lease, int players, out bool expired)
        {
            expired = false;
            if (lease == null || string.IsNullOrEmpty(lease.Code) || string.IsNullOrEmpty(lease.Token)) return false;
            JObject payload = new JObject();
            payload["token"] = lease.Token;
            payload["players"] = players < 1 ? 1 : players;
            int status;
            string json = RequestWithStatus(BuildApi(lease.Url,
                "/api/room/" + lease.Code + "/heartbeat"), "POST", payload.ToString(), out status);
            expired = status == 404;
            return status == 200 && IsOk(json);
        }

        private static string RequestWithStatus(string url, string method, string body, out int status)
        {
            status = 0;
            if (string.IsNullOrEmpty(url)) return null;
            HttpWebRequest req = null;
            try
            {
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = 4000;
                req.ReadWriteTimeout = 4000;
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "IFZ.ModPack/" + ModPackInfo.Version;
                if (!string.IsNullOrEmpty(body))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = bytes.Length;
                    using (Stream stream = req.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
                }
                using (HttpWebResponse response = (HttpWebResponse)req.GetResponse())
                using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    status = (int)response.StatusCode;
                    return reader.ReadToEnd();
                }
            }
            catch (WebException error)
            {
                HttpWebResponse response = error.Response as HttpWebResponse;
                if (response != null)
                {
                    using (response)
                    using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        status = (int)response.StatusCode;
                        return reader.ReadToEnd();
                    }
                }
                ModPackLog.VerboseInfo("lobby heartbeat request failed: " + error.Message);
                return null;
            }
            catch (Exception error)
            {
                ModPackLog.VerboseInfo("lobby heartbeat request failed: " + error.Message);
                return null;
            }
        }

        internal static bool HeartbeatOrRecover(Lease lease, int players, out Registration renewed)
        {
            renewed = null;
            bool expired;
            if (Heartbeat(lease, players, out expired)) return true;
            if (!expired || lease == null || !ValidRoomName(lease.Name)
                || lease.Port < 1 || lease.Port > 65535) return false;
            Registration registration = Register(lease.Url, lease.Name, lease.Port, lease.City,
                players, lease.Ip, lease.SteamId, lease.Relay, lease.WorldId, lease.RoomId);
            if (registration == null) return false;
            lease.Code = registration.Code;
            lease.Token = registration.Token;
            lease.Ip = registration.Ip;
            lease.Port = registration.Port;
            lease.Players = players;
            renewed = registration;
            ModPackLog.Info("lobby lease renewed at " + lease.Url + " | code=" + lease.Code);
            return true;
        }

        /// <summary>关房时注销，让列表里不留幽灵房间。</summary>
        public static bool Unregister(string url, string code, string token)
        {
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(token)) return false;
            string path = "/api/room/" + code + "?token=" + Uri.EscapeDataString(token);
            return IsOk(Request(BuildApi(url, path), "DELETE", null));
        }

        /// <summary>按房间号或名字搜索。服务器不可达返回空列表。</summary>
        public static List<Room> Search(string url, string query)
        {
            return Search(url, query, CancellationToken.None);
        }

        internal static List<Room> Search(string url, string query, CancellationToken cancellationToken)
        {
            SearchResult result = SearchDetailed(url, query, cancellationToken);
            LastError = result.Answered ? "" : "lobby request failed";
            LastRoundTripMs = result.Ping;
            return result.Rooms;
        }

        internal static SearchResult SearchDetailed(string url, string query,
                                                    CancellationToken cancellationToken)
        {
            string q = string.IsNullOrEmpty(query) ? "" : Uri.EscapeDataString(query.Trim());
            Stopwatch watch = Stopwatch.StartNew();
            string json = RequestCore(BuildApi(url, "/api/rooms?q=" + q), "GET", null,
                4000, false, cancellationToken);
            watch.Stop();
            bool answered = json != null && !cancellationToken.IsCancellationRequested;
            List<Room> rooms = ParseRooms(json);
            int ping = answered ? (int)watch.ElapsedMilliseconds : -1;
            // 这次问了多久就写进这批房间：同一台的房间延迟一样，玩家按它挑近的。
            for (int i = 0; i < rooms.Count; i++) rooms[i].Ping = ping;
            return new SearchResult(rooms, answered, ping);
        }

        /// <summary>
        /// 这个中转码在某台大厅上还剩几个空座位。返回 -1 表示这台问不到
        /// （离线、版本太老、房间还没起来），调用方应当把它当成「别选它」。
        /// 客人选台靠这个数：两台都问，谁空位多就去谁那儿，满了自动换台。
        /// </summary>
        public static int RelaySeats(string url, string room)
        {
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(room)) return -1;
            string path = "/api/relay?room=" + Uri.EscapeDataString(room.Trim().ToUpperInvariant());
            // 只用来排序：宁可这台上报「问不到」也不要让加入流程等四秒。
            // 问不到会排到最后，但仍然会被试一次。
            string json = Request(BuildApi(url, path), "GET", null, 2000);
            if (string.IsNullOrEmpty(json)) return -1;
            try
            {
                JObject o = JObject.Parse(json);
                if (o["ok"] == null || !(bool)o["ok"]) return -1;
                return o["free"] == null ? -1 : (int)o["free"];
            }
            catch (Exception) { return -1; }
        }

        // ---------------------------------------------------------- 后台心跳

        private static Thread _hbThread;
        private static ManualResetEvent _hbStop;
        private static volatile bool _hbRunning;
        private static int _hbGeneration;
        private static readonly object HeartbeatGate = new object();
        private static readonly List<Lease> _hbLeases = new List<Lease>();
        private static volatile string _hbLastError = "";
        private static volatile string _hbCodes = "";

        /// <summary>
        /// 一条大厅租约。房间号和 token 都是那一台服务器发的，跨台不能混用，
        /// 所以每台各存一份；两台都在时房间会在两个列表里各出现一次。
        /// </summary>
        public sealed class Lease
        {
            public string Url = "";
            public string Code = "";
            public string Token = "";
            public string Name = "", City = "", Ip = "", SteamId = "", Relay = "";
            public string WorldId = "", RoomId = "";
            public int Port, Players = 1;
            public Lease() { }
            public Lease(string url, string code, string token)
            {
                Url = url;
                Code = code;
                Token = token;
            }
        }

        /// <summary>当前心跳状态行，给状态栏/自检页显示。</summary>
        public static string HeartbeatLine
        {
            get
            {
                if (!_hbRunning || _hbLeases.Count == 0) return "大厅：未注册";
                string where = _hbLeases.Count > 1
                    ? _hbLeases.Count + " 台 · " + _hbCodes
                    : "房间号 " + _hbCodes;
                return "大厅：" + where
                    + (string.IsNullOrEmpty(_hbLastError) ? " · 保活正常" : " · " + _hbLastError);
            }
        }

        /// <summary>
        /// 只在「保活确实出问题」时非空。正常、未注册（玩家关了大厅）都返回空字符串，
        /// 所以调用方可以无条件追加，不会给单机或正常房间添一行噪音。
        /// </summary>
        public static string HeartbeatProblem
        {
            get
            {
                if (!_hbRunning || _hbLeases.Count == 0) return "";
                if (string.IsNullOrEmpty(_hbLastError)) return "";
                return "大厅 " + _hbLastError;
            }
        }

        public static void StartHeartbeat(List<Lease> leases, Func<int> players,
                                          Action<Lease, Registration> onRenewed = null)
        {
            StopHeartbeat();
            if (leases == null || leases.Count == 0) return;
            _hbLeases.Clear();
            List<string> codes = new List<string>();
            for (int i = 0; i < leases.Count; i++)
            {
                Lease l = leases[i];
                if (l == null || string.IsNullOrEmpty(l.Url)
                    || string.IsNullOrEmpty(l.Code) || string.IsNullOrEmpty(l.Token)) continue;
                _hbLeases.Add(l);
                if (!codes.Contains(l.Code)) codes.Add(l.Code);
            }
            if (_hbLeases.Count == 0) return;
            _hbCodes = string.Join("/", codes.ToArray());
            _hbLastError = "";
            _hbRunning = true;
            int generation = Volatile.Read(ref _hbGeneration);
            Lease[] snapshot = _hbLeases.ToArray();
            var stop = new ManualResetEvent(false);
            _hbStop = stop;
            _hbThread = new Thread(delegate()
            {
                try { HeartbeatLoop(generation, snapshot, players, stop, onRenewed); }
                finally
                {
                    lock (HeartbeatGate)
                    {
                        if (ReferenceEquals(_hbStop, stop)) _hbStop = null;
                        stop.Dispose();
                    }
                }
            });
            _hbThread.IsBackground = true;
            _hbThread.Start();
            ModPackLog.Info("lobby heartbeat started | " + _hbLeases.Count
                            + " lease(s) codes=" + _hbCodes);
        }

        public static Thread StopHeartbeat()
        {
            lock (HeartbeatGate)
            {
                _hbRunning = false;
                Interlocked.Increment(ref _hbGeneration);
                if (_hbStop != null) _hbStop.Set();
                Thread t = _hbThread;
                _hbThread = null;
                _hbLastError = "";
                _hbCodes = "";
                _hbLeases.Clear();
                // The unregister worker drains this request before the final DELETE.
                return t;
            }
        }

        private static void HeartbeatLoop(int generation, Lease[] snapshot, Func<int> playerCount,
                                          WaitHandle stop, Action<Lease, Registration> onRenewed)
        {
            // One cancelable interval avoids accumulating scheduler delay across 300 sleeps.
            while (!stop.WaitOne(HeartbeatSeconds * 1000) && Volatile.Read(ref _hbGeneration) == generation)
            {
                int players = playerCount == null ? 1 : playerCount();
                int ok = 0;
                for (int i = 0; i < snapshot.Length && Volatile.Read(ref _hbGeneration) == generation; i++)
                {
                    Registration renewed;
                    if (HeartbeatOrRecover(snapshot[i], players, out renewed)) ok++;
                    if (renewed != null && onRenewed != null
                        && Volatile.Read(ref _hbGeneration) == generation)
                        try { onRenewed(snapshot[i], renewed); }
                        catch (Exception e) { ModPackLog.Warn("lobby renewed callback failed: " + e.Message); }
                }
                lock (HeartbeatGate)
                {
                    if (Volatile.Read(ref _hbGeneration) != generation) return;
                    List<string> codes = new List<string>();
                    for (int i = 0; i < snapshot.Length; i++)
                        if (!codes.Contains(snapshot[i].Code)) codes.Add(snapshot[i].Code);
                    _hbCodes = string.Join("/", codes.ToArray());
                    _hbLastError = snapshot.Length == 0 || ok == snapshot.Length
                        ? ""
                        : (ok == 0 ? "暂时联系不上大厅（会重试）"
                                   : (snapshot.Length - ok) + "/" + snapshot.Length + " 台掉线（会重试）");
                }
            }
        }
    }
}
