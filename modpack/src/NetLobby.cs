using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
        /// <summary>大厅地址。可在 modpack.json 的 Multiplayer.LobbyUrl 覆盖。</summary>
        public const string DefaultUrl = "http://sg-sgp12.tryaltare.ai:31531";
        /// <summary>房主保活间隔（秒）。服务端 TTL 默认 90 秒，留 3 倍余量。</summary>
        public const int HeartbeatSeconds = 30;
        /// <summary>房间号字符表，去掉 O/0/I/1 等易混字符，与服务端一致。</summary>
        public const string CodeChars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        public const int CodeLength = 6;
        public const int MaxNameLength = 24;

        public sealed class Room
        {
            public string Code = "";
            public string Name = "";
            public string Ip = "";
            public int Port;
            public string City = "";
            public int Players;
            public int Age;
            /// <summary>
            /// Host SteamID when the room can be reached over Steam P2P. Steam punches the
            /// hole and relays when it cannot, so the host needs no port forward - the same
            /// reason a Steam game's "open room" works without router setup.
            /// </summary>
            public string SteamId = "";
            /// <summary>
            /// 房主的中转码。没有 Steam、也不能开端口时的兜底：数据经大厅服务器转发，
            /// 4 人以内可用。代价是多绕一程，所以排在 Steam 之后、IP 之前。
            /// </summary>
            public string Relay = "";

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
                    return Code + "  " + Name + "  (" + Players + "人"
                        + (string.IsNullOrEmpty(City) ? "" : " · " + City)
                        + (HasSteam ? " · Steam" : (HasRelay ? " · 可中转" : "")) + ")";
                }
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
        public static string LastError = "";

        private static string Request(string url, string method, string body)
        {
            if (string.IsNullOrEmpty(url)) { LastError = "no lobby url"; return null; }
            HttpWebRequest req = null;
            try
            {
                LastError = "";
                req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = method;
                req.Timeout = 2000;
                req.ReadWriteTimeout = 2000;
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "IFZ.ModPack/1.2.9";
                if (!string.IsNullOrEmpty(body))
                {
                    byte[] data = Encoding.UTF8.GetBytes(body);
                    req.ContentLength = data.Length;
                    using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (Exception e)
            {
                // 大厅不可达是常态（离线 / 服务器维护），只记一行日志，不打断游戏。
                LastError = e.Message;
                ModPackLog.Warn("lobby request failed: " + e.Message);
                return null;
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
                                            int players, string ip, string steamId, string relayCode)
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
            string json = Request(BuildApi(url, "/api/room/" + code + "/heartbeat"),
                                  "POST", payload.ToString());
            return IsOk(json);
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
            string q = string.IsNullOrEmpty(query) ? "" : Uri.EscapeDataString(query.Trim());
            return ParseRooms(Request(BuildApi(url, "/api/rooms?q=" + q), "GET", null));
        }

        // ---------------------------------------------------------- 后台心跳

        private static Thread _hbThread;
        private static volatile bool _hbRunning;
        private static string _hbUrl = "", _hbCode = "", _hbToken = "";
        private static Func<int> _hbPlayers;
        private static volatile string _hbLastError = "";

        /// <summary>当前心跳状态行，给状态栏/自检页显示。</summary>
        public static string HeartbeatLine
        {
            get
            {
                if (!_hbRunning || string.IsNullOrEmpty(_hbCode)) return "大厅：未注册";
                return "大厅：房间号 " + _hbCode
                    + (string.IsNullOrEmpty(_hbLastError) ? " · 保活正常" : " · " + _hbLastError);
            }
        }

        public static void StartHeartbeat(string url, Registration reg, Func<int> players)
        {
            StopHeartbeat();
            if (reg == null || string.IsNullOrEmpty(reg.Code)
                || string.IsNullOrEmpty(reg.Token) || string.IsNullOrEmpty(url)) return;
            _hbUrl = url;
            _hbCode = reg.Code;
            _hbToken = reg.Token;
            _hbPlayers = players;
            _hbLastError = "";
            _hbRunning = true;
            _hbThread = new Thread(HeartbeatLoop);
            _hbThread.IsBackground = true;
            _hbThread.Start();
            ModPackLog.Info("lobby heartbeat started | code=" + reg.Code);
        }

        public static void StopHeartbeat()
        {
            _hbRunning = false;
            Thread t = _hbThread;
            _hbThread = null;
            _hbLastError = "";
            // Let an in-flight POST finish before the caller DELETEs the room; otherwise
            // a slow heartbeat can land after the delete and resurrect a ghost room.
            if (t != null && t != Thread.CurrentThread)
            {
                try { t.Join(200); } catch (Exception) { }
            }
        }

        private static void HeartbeatLoop()
        {
            // 分段 sleep：停服后最多 1 秒退出，不会吊着一个 30 秒的后台线程。
            for (int tick = 0; tick < HeartbeatSeconds && _hbRunning; tick++)
            {
                for (int s = 0; s < 10 && _hbRunning; s++) Thread.Sleep(100);
            }
            while (_hbRunning)
            {
                int players = _hbPlayers == null ? 1 : _hbPlayers();
                bool ok = Heartbeat(_hbUrl, _hbCode, _hbToken, players);
                _hbLastError = ok ? "" : "暂时联系不上大厅（会重试）";
                for (int tick = 0; tick < HeartbeatSeconds && _hbRunning; tick++)
                {
                    for (int s = 0; s < 10 && _hbRunning; s++) Thread.Sleep(100);
                }
            }
        }
    }
}
