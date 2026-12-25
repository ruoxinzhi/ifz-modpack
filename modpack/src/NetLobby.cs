using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    /// <summary>
    /// 联机大厅（目录服务）客户端。
    ///
    /// 搜索和房间租约共用 HTTP 连接。Steam、直连和中转隧道另行建立游戏连接。
    ///
    /// 所有网络操作 fail-open：服务器不可达、返回垃圾、超时，都只得到空结果，
    /// 绝不影响原有的局域网发现与手动 IP 兜底。
    /// </summary>
    public static class NetLobby
    {
        private static readonly HttpClient LobbyClient;

        static NetLobby()
        {
            EnableTls12();
            LobbyClient = new HttpClient(new HttpClientHandler { UseCookies = false });
            LobbyClient.DefaultRequestHeaders.ExpectContinue = false;
            LobbyClient.DefaultRequestHeaders.UserAgent.ParseAdd("IFZ.ModPack/" + ModPackInfo.Version);
        }

        internal static void EnableTls12()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch (Exception) { }
        }
        /// <summary>大厅地址。可在 modpack.json 的 Multiplayer.LobbyUrl 覆盖。</summary>
        /// <summary>
        /// 默认大厅：两台同时在线，房主往两台都登记，客人按空位和往返自动分流。
        /// 一台挂了不影响另一台。配置里的 LobbyUrl 可以用逗号写自己的组合，覆盖这里。
        /// </summary>
        public const string DefaultUrl =
            "http://host.noblehost.cc:30811,http://5.175.222.202:31037";
        /// <summary>
        /// Built-in Cloudflare HTTPS origins (formal custom domain plus workers.dev fallback).
        /// Release packaging refuses an empty value: a protocol-9 build without an
        /// independent control plane would falsely depend on self-hosted lobbies.
        /// </summary>
        public const string CloudflareDefaultUrl =
            "https://ifz-lobby.xyz.ci,https://ifz-cloudflare-lobby.studentageqqai.workers.dev";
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
            public List<string> DirectRoutes = new List<string>();
            public int Port;
            public string City = "";
            public int Players;
            public int Age;
            public int MaxPlayers = 8;
            public string ModVersion = "", Protocol = "", GameBuild = "";
            public string SignalUrl = "", Transport = "";
            public string JoinToken = "";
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
            /// 优先使用 Steam，其次是中转，最后是 IP 直连。
            /// </summary>
            public string Relay = "";
            internal int RelayFree = -1;
            internal Dictionary<string, RelayHint> RelayHints;
            internal HashSet<string> Directories;
            internal bool NeedsRecheck;

            internal void MergeSources(Room other)
            {
                if (other.DirectRoutes != null)
                    for (int i = 0; i < other.DirectRoutes.Count; i++)
                        if (!string.IsNullOrEmpty(other.DirectRoutes[i]) && !DirectRoutes.Contains(other.DirectRoutes[i]))
                            DirectRoutes.Add(other.DirectRoutes[i]);
                if (!string.IsNullOrEmpty(other.Ip) && !DirectRoutes.Contains(other.Ip)) DirectRoutes.Add(other.Ip);
                NetDiscovery.SortRoutes(DirectRoutes);
                if (other.Directories != null)
                {
                    if (Directories == null) Directories = new HashSet<string>();
                    Directories.UnionWith(other.Directories);
                }
                if (other.RelayHints == null || other.Relay != Relay || other.RoomId != RoomId
                    || other.WorldId != WorldId || ReferenceEquals(RelayHints, other.RelayHints)) return;
                if (RelayHints == null) RelayHints = new Dictionary<string, RelayHint>();
                foreach (var pair in other.RelayHints)
                {
                    RelayHint old;
                    if (!RelayHints.TryGetValue(pair.Key, out old) || old.At < pair.Value.At)
                        RelayHints[pair.Key] = pair.Value;
                }
            }

            internal float ObservedAt = -1f;
            public string Address { get { return Ip + ":" + Port; } }
            public bool HasSteam { get { return !string.IsNullOrEmpty(SteamId); } }
            public bool HasRelay { get { return !string.IsNullOrEmpty(Relay); } }
            public bool IsCloudflare
            {
                get { return !string.IsNullOrEmpty(SignalUrl)
                    || string.Equals(Transport, "webrtc", StringComparison.OrdinalIgnoreCase); }
            }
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

        internal sealed class RelayHint
        {
            internal readonly int Free, Ping;
            internal readonly long At = Stopwatch.GetTimestamp();
            internal RelayHint(int free, int ping) { Free = free; Ping = ping; }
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
            public string HostToken = "";
            public string Ip = "";
            public int Port;
            public string SignalUrl = "", Transport = "";
            public long ExpiresAt;
            public int HeartbeatSeconds;
            /// <summary>Steam id the room was registered with, when it had one.</summary>
            public string SteamId = "";
            /// <summary>Relay code the room was registered with, when it had one.</summary>
            public string Relay = "";
            public bool IsCloudflare
            {
                get { return !string.IsNullOrEmpty(HostToken)
                    || !string.IsNullOrEmpty(SignalUrl)
                    || string.Equals(Transport, "webrtc", StringComparison.OrdinalIgnoreCase); }
            }
        }

        public sealed class JoinTicket
        {
            public string Code = "", JoinToken = "", PeerId = "";
            public string SignalUrl = "";
            public string ReservationNonce = "";
            public string WorldId = "", RoomId = "";
            public long ExpiresAt;
        }

        public sealed class JoinResult
        {
            public JoinTicket Ticket;
            public string ErrorCode = "";
            public string Message = "";
            public int Status;
            public bool Ok { get { return Ticket != null; } }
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

        public static bool IsCloudflareUrl(string url)
        {
            Uri endpoint;
            if (!Uri.TryCreate(url, UriKind.Absolute, out endpoint)
                || endpoint.Scheme != Uri.UriSchemeHttps) return false;
            string path = endpoint.AbsolutePath.TrimEnd('/');
            if (path != "" && path != "/v1" && !path.StartsWith("/v1/", StringComparison.Ordinal))
                return false;
            string normalized = url.Trim().TrimEnd('/');
            string[] configured = (CloudflareDefaultUrl ?? "").Split(',');
            for (int i = 0; i < configured.Length; i++)
                if (string.Equals(configured[i].Trim().TrimEnd('/'), normalized,
                    StringComparison.OrdinalIgnoreCase)) return true;
            return endpoint.Host.EndsWith(".workers.dev", StringComparison.OrdinalIgnoreCase)
                || string.Equals(endpoint.Host, "workers.dev", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHttpsControlPlane(string url)
        {
            Uri endpoint;
            if (!Uri.TryCreate(url, UriKind.Absolute, out endpoint)
                || endpoint.Scheme != Uri.UriSchemeHttps) return false;
            string path = endpoint.AbsolutePath.TrimEnd('/');
            return path == "" || path == "/v1" || path.StartsWith("/v1/", StringComparison.Ordinal);
        }

        public static List<string> CloudflareUrls()
        {
            return ParseCloudflareUrls(CloudflareDefaultUrl);
        }

        internal static List<string> ParseCloudflareUrls(string raw)
        {
            var result = new List<string>();
            string[] parts = (raw ?? "").Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string value = parts[i].Trim().TrimEnd('/');
                if (IsHttpsControlPlane(value) && !result.Contains(value)) result.Add(value);
            }
            return result;
        }

        public static string BuildCloudflareApi(string baseUrl, string path)
        {
            if (string.IsNullOrEmpty(baseUrl)) return "";
            string b = baseUrl.Trim().TrimEnd('/');
            if (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return b + (path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path);
            return b + "/v1" + (path.StartsWith("/", StringComparison.Ordinal) ? path : "/" + path);
        }

        private static string CloudflareApiFromSignal(string signalUrl)
        {
            Uri signal;
            if (!Uri.TryCreate(signalUrl, UriKind.Absolute, out signal)
                || signal.Scheme != "wss") return "";
            const string marker = "/v1/rooms/";
            int at = signal.AbsolutePath.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return "";
            return "https://" + signal.Authority + signal.AbsolutePath.Substring(0, at);
        }

        private static bool SignalUrlMatchesRoom(string signalUrl, string code, string api)
        {
            Uri signal;
            Uri expected;
            return ValidCode(code)
                && CloudflareSignalingClient.IsValidSignalEndpoint(signalUrl)
                && Uri.TryCreate(signalUrl, UriKind.Absolute, out signal)
                && Uri.TryCreate(api, UriKind.Absolute, out expected)
                && string.Equals(signal.Authority, expected.Authority,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(signal.AbsolutePath,
                    "/v1/rooms/" + code + "/signal", StringComparison.Ordinal);
        }

        internal static string NewReservationNonce()
        {
            byte[] bytes = new byte[32];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
        }

        private sealed class ReservationRelease
        {
            public string Endpoint, Body;
            public int Attempt = 1;
            public bool Retry;
        }
        private sealed class BackgroundReleaseBatch
        {
            public readonly CancellationTokenSource Cancellation =
                new CancellationTokenSource();
            public int Workers;
            public bool Retired;
            public bool Disposed;
        }
        private static readonly object BackgroundReleaseGate = new object();
        private static readonly HashSet<Task> BackgroundReleases = new HashSet<Task>();
        private static BackgroundReleaseBatch _backgroundReleaseBatch =
            new BackgroundReleaseBatch();
        private static bool _backgroundReleasesOpen = true;

        private static CancellationTokenSource ReleaseBackgroundWorkerLocked(
            BackgroundReleaseBatch batch)
        {
            if (batch == null) return null;
            if (batch.Workers > 0) batch.Workers--;
            if (!batch.Retired || batch.Workers != 0 || batch.Disposed) return null;
            batch.Disposed = true;
            return batch.Cancellation;
        }

        internal static void QueueBackgroundRelease(Action<CancellationToken> work)
        {
            if (work == null) return;
            CancellationToken token;
            BackgroundReleaseBatch batch;
            TaskCompletionSource<bool> finished =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (BackgroundReleaseGate)
            {
                if (!_backgroundReleasesOpen) return;
                batch = _backgroundReleaseBatch;
                batch.Workers++;
                token = batch.Cancellation.Token;
                BackgroundReleases.Add(finished.Task);
            }
            WaitCallback run = delegate
            {
                CancellationTokenSource dispose = null;
                try { work(token); }
                catch (Exception) { }
                finally
                {
                    lock (BackgroundReleaseGate)
                    {
                        BackgroundReleases.Remove(finished.Task);
                        dispose = ReleaseBackgroundWorkerLocked(batch);
                    }
                    finished.TrySetResult(true);
                    if (dispose != null) dispose.Dispose();
                }
            };
            bool queued = false;
            try { queued = ThreadPool.QueueUserWorkItem(run); }
            catch (Exception) { }
            if (queued) return;
            try
            {
                var fallback = new Thread(delegate() { run(null); });
                fallback.IsBackground = true;
                fallback.Name = "ifz-seat-release";
                fallback.Start();
                return;
            }
            catch (Exception) { }
            CancellationTokenSource failed = null;
            lock (BackgroundReleaseGate)
            {
                BackgroundReleases.Remove(finished.Task);
                failed = ReleaseBackgroundWorkerLocked(batch);
            }
            finished.TrySetResult(true);
            if (failed != null) failed.Dispose();
        }

        internal static void CancelBackgroundReleases()
        {
            BackgroundReleaseBatch previous;
            lock (BackgroundReleaseGate)
            {
                _backgroundReleasesOpen = false;
                previous = _backgroundReleaseBatch;
                _backgroundReleaseBatch = new BackgroundReleaseBatch();
                if (previous != null)
                {
                    // Keep the source alive until Cancel has finished invoking callbacks.
                    previous.Retired = true;
                    previous.Workers++;
                }
            }
            if (previous == null) return;
            try { previous.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            catch (AggregateException) { }
            finally
            {
                CancellationTokenSource dispose;
                lock (BackgroundReleaseGate)
                    dispose = ReleaseBackgroundWorkerLocked(previous);
                if (dispose != null) dispose.Dispose();
            }
        }

        internal static void OpenBackgroundReleases()
        {
            lock (BackgroundReleaseGate) _backgroundReleasesOpen = true;
        }

        internal static void CloseBackgroundReleases()
        {
            lock (BackgroundReleaseGate) _backgroundReleasesOpen = false;
        }

        internal static void WaitForBackgroundReleases(int timeoutMs)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < timeoutMs)
            {
                Task[] pending;
                lock (BackgroundReleaseGate)
                {
                    if (BackgroundReleases.Count == 0) return;
                    pending = new Task[BackgroundReleases.Count];
                    BackgroundReleases.CopyTo(pending);
                }
                int remaining = timeoutMs - (int)elapsed.ElapsedMilliseconds;
                if (remaining <= 0) return;
                try { Task.WaitAll(pending, remaining); }
                catch (Exception) { }
            }
        }

        private static void QueueReservationRelease(string api, string code,
                                                    string reservation, bool retry)
        {
            if (string.IsNullOrEmpty(api) || !ValidCode(code)
                || string.IsNullOrEmpty(reservation)) return;
            JObject payload = new JObject();
            payload["reservation"] = reservation;
            var state = new ReservationRelease
            {
                Endpoint = BuildCloudflareApi(api, "/rooms/" + code + "/release"),
                Body = payload.ToString(),
                Retry = retry,
            };
            SendReservationRelease(state);
        }

        private static void SendReservationRelease(ReservationRelease state)
        {
            QueueBackgroundRelease(delegate(CancellationToken cancellationToken)
            {
                int attempts = state.Retry ? 3 : 1;
                for (int attempt = state.Attempt; attempt <= attempts; attempt++)
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    LobbyReply reply = RequestAsync(state.Endpoint, "POST", state.Body,
                        cancellationToken, 3000).GetAwaiter().GetResult();
                    if (reply.Status == 204 || attempt == attempts) return;
                    int delay = attempt == 1 ? 2000 : 10000;
                    for (int wait = 0; wait < delay && !cancellationToken.IsCancellationRequested; wait += 100)
                        Thread.Sleep(100);
                }
            });
        }

        internal static void ReleaseReservation(JoinTicket ticket)
        {
            if (ticket == null) return;
            string api = CloudflareApiFromSignal(ticket.SignalUrl);
            if (!string.IsNullOrEmpty(ticket.ReservationNonce) && api.Length > 0)
            {
                QueueReservationRelease(api, ticket.Code, ticket.ReservationNonce, false);
                return;
            }
            CloudflareSignalingClient.ReleaseReservation(ticket.SignalUrl, ticket.JoinToken);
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
        { return ParseRooms(json, out _); }

        private static List<Room> ParseRooms(string json, out bool answered)
        {
            answered = false;
            var list = new List<Room>();
            if (string.IsNullOrEmpty(json)) return list;
            try
            {
                JObject root = JObject.Parse(json);
                JArray arr = root["rooms"] as JArray;
                if (arr == null || root["ok"] != null && !root.Value<bool>("ok")) return list;
                for (int i = 0; i < arr.Count; i++)
                {
                    JObject o = arr[i] as JObject;
                    if (o == null) continue;
                    try
                    {
                        Room r = new Room();
                        r.Code = o.Value<string>("code") ?? "";
                        r.Name = o.Value<string>("name") ?? "";
                        r.Players = o.Value<int>("players");
                        r.MaxPlayers = o.Value<int?>("maxPlayers") ?? 8;
                        r.ModVersion = o.Value<string>("modVersion") ?? "";
                        r.Protocol = o.Value<string>("protocol") ?? "";
                        r.GameBuild = o.Value<string>("gameBuild") ?? "";
                        r.SignalUrl = o.Value<string>("signalUrl") ?? "";
                        r.Transport = o.Value<string>("transport") ?? "";
                        r.WorldId = o.Value<string>("worldId") ?? "";
                        r.RoomId = o.Value<string>("roomId") ?? "";
                        r.Age = o.Value<int?>("age") ?? 0;
                        bool cloudflare = !string.IsNullOrEmpty(r.SignalUrl)
                            || !string.IsNullOrEmpty(r.Transport)
                            || !string.IsNullOrEmpty(r.ModVersion)
                            || !string.IsNullOrEmpty(r.Protocol);
                        if (cloudflare)
                        {
                            if (!ValidCode(r.Code) || r.Players < 1 || r.Players > r.MaxPlayers
                                || r.MaxPlayers < 1 || r.MaxPlayers > 8
                                || !Uri.TryCreate(r.SignalUrl, UriKind.Absolute, out Uri signal)
                                || signal.Scheme != "wss"
                                || !string.Equals(signal.AbsolutePath,
                                    "/v1/rooms/" + r.Code + "/signal", StringComparison.Ordinal))
                                continue;
                        }
                        else
                        {
                            r.Ip = o.Value<string>("ip") ?? "";
                            r.Port = o.Value<int>("port");
                            r.City = o.Value<string>("city") ?? "";
                            r.SteamId = o.Value<string>("steam") ?? "";
                            r.Relay = o.Value<string>("relay") ?? "";
                            r.RelayFree = ParseFree(o["relay_free"]);
                            r.WorldId = o.Value<string>("world_id") ?? "";
                            r.RoomId = o.Value<string>("room_id") ?? "";
                            if (!ValidCode(r.Code) || r.Port < 1 || r.Port > 65535) continue;
                        }
                        list.Add(r);
                    }
                    catch (Exception) { }
                }
                answered = arr.Count == 0 || list.Count > 0;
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
                r.HostToken = o.Value<string>("hostToken") ?? "";
                r.Ip = o.Value<string>("ip") ?? "";
                r.Port = o.Value<int?>("port") ?? 0;
                r.SignalUrl = o.Value<string>("signalUrl") ?? "";
                r.Transport = o.Value<string>("transport") ?? "";
                r.ExpiresAt = o.Value<long?>("expiresAt") ?? 0L;
                r.HeartbeatSeconds = o.Value<int?>("heartbeatSeconds") ?? 0;
                if (r.IsCloudflare)
                {
                    if (!ValidCode(r.Code) || r.HostToken.Length < 40
                        || r.HostToken.Length > 128
                        || !Uri.TryCreate(r.SignalUrl, UriKind.Absolute, out Uri signal)
                        || signal.Scheme != "wss"
                        || !string.Equals(signal.AbsolutePath,
                            "/v1/rooms/" + r.Code + "/signal", StringComparison.Ordinal)
                        || r.ExpiresAt <= 0
                        || r.HeartbeatSeconds < 1 || r.HeartbeatSeconds > 60) return null;
                    r.Token = r.HostToken;
                    return r;
                }
                if (!ValidCode(r.Code) || string.IsNullOrEmpty(r.Token) || r.Port < 1) return null;
                return r;
            }
            catch (Exception) { return null; }
        }

        // ---------------------------------------------------------- HTTP 调用（短超时 / fail-open）

        private sealed class NodeTimeouts
        {
            internal long Last;
            internal int Count;
        }

        private static readonly Dictionary<string, NodeTimeouts> Timeouts =
            new Dictionary<string, NodeTimeouts>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, NodeLatency> Latencies =
            new Dictionary<string, NodeLatency>(StringComparer.OrdinalIgnoreCase);
        private sealed class NodeLatency
        {
            internal int Milliseconds;
            internal long At;
        }

        // One missed request is common on a long route. A second within 90s lowers
        // priority for 60s. A response immediately restores the node's position.
        private static void RecordResponse(string origin, bool timedOut, int milliseconds = -1)
        {
            lock (Latencies)
            {
                if (timedOut) Latencies.Remove(origin);
                else if (milliseconds >= 0)
                {
                    if (Latencies.Count >= 64) Latencies.Clear();
                    Latencies[origin] = new NodeLatency
                    {
                        Milliseconds = milliseconds, At = Stopwatch.GetTimestamp()
                    };
                }
            }
            lock (Timeouts)
            {
                if (!timedOut) { Timeouts.Remove(origin); return; }
                long now = Stopwatch.GetTimestamp();
                NodeTimeouts state;
                if (!Timeouts.TryGetValue(origin, out state))
                {
                    if (Timeouts.Count >= 64) Timeouts.Clear();
                    Timeouts[origin] = state = new NodeTimeouts();
                }
                state.Count = now - state.Last < 90L * Stopwatch.Frequency ? state.Count + 1 : 1;
                state.Last = now;
            }
        }

        internal static bool Deprioritized(string url)
        {
            Uri endpoint;
            if (!Uri.TryCreate(url, UriKind.Absolute, out endpoint)) return false;
            string origin = endpoint.GetLeftPart(UriPartial.Authority);
            lock (Timeouts)
            {
                NodeTimeouts state;
                return Timeouts.TryGetValue(origin, out state) && state.Count >= 2
                    && Stopwatch.GetTimestamp() - state.Last < 60L * Stopwatch.Frequency;
            }
        }

        internal static void PreferResponsive(List<string> urls)
        {
            // Preserve the configured order within each tier, including custom nodes.
            int next = 0;
            for (int i = 0; i < urls.Count; i++)
            {
                string url = urls[i];
                if (Deprioritized(url)) continue;
                if (i != next) { urls.RemoveAt(i); urls.Insert(next, url); }
                next++;
            }
        }

        internal static void PreferLowestLatency(List<string> urls)
        {
            if (urls == null || urls.Count < 2) return;
            long now = Stopwatch.GetTimestamp();
            for (int i = 1; i < urls.Count; i++)
            {
                string url = urls[i];
                int score = LatencyScore(url, now);
                int at = i;
                while (at > 0 && score < LatencyScore(urls[at - 1], now))
                {
                    urls[at] = urls[at - 1];
                    at--;
                }
                urls[at] = url;
            }
        }

        private static int LatencyScore(string url, long now)
        {
            Uri endpoint;
            if (!Uri.TryCreate(url, UriKind.Absolute, out endpoint)) return int.MaxValue;
            if (Deprioritized(url)) return int.MaxValue;
            string origin = endpoint.GetLeftPart(UriPartial.Authority);
            lock (Latencies)
            {
                NodeLatency latency;
                if (!Latencies.TryGetValue(origin, out latency)
                    || now - latency.At >= 5L * 60L * Stopwatch.Frequency)
                    return int.MaxValue;
                return latency.Milliseconds;
            }
        }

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
        /// timeoutMs 默认 4 秒。查座、更新节点列表和降权节点的搜索可用更短的时限。
        ///
        /// track=false 是给后台线程用的：LastError / LastRoundTripMs 是面板显示的状态，
        /// 一个后台的节点列表刷新不该把「刚才搜索失败」的提示抹掉。
        /// </summary>
        internal static string Request(string url, string method, string body,
                                       int timeoutMs = 4000, bool track = true)
        {
            return RequestCore(url, method, body, timeoutMs, track, CancellationToken.None, out _);
        }

        internal static string RequestCancelable(string url, string method, string body,
                                                 CancellationToken cancellationToken,
                                                 int timeoutMs = 4000, bool track = true)
        {
            return RequestCore(url, method, body, timeoutMs, track, cancellationToken, out _);
        }

        private sealed class LobbyReply
        {
            public int Status, Ping = -1;
            public string Body, Error = "";
        }

        private static string RequestCore(string url, string method, string body,
                                          int timeoutMs, bool track, CancellationToken cancellationToken, out int status)
        {
            return RequestCore(url, method, body, timeoutMs, track, cancellationToken, null, out status);
        }

        private static string RequestCore(string url, string method, string body,
                                          int timeoutMs, bool track, CancellationToken cancellationToken,
                                          string authorization, out int status)
        {
            LobbyReply reply = RequestAsync(url, method, body, cancellationToken, timeoutMs,
                authorization).GetAwaiter().GetResult();
            status = reply.Status;
            // The status fields belong to the caller's thread, never an HTTP continuation.
            if (track)
            {
                LastError = reply.Error;
                LastRoundTripMs = reply.Ping;
                if (reply.Status == 0 && reply.Error != "cancelled")
                    ModPackLog.Warn("lobby request failed: " + reply.Error);
            }
            return reply.Body;
        }

        private static async Task<LobbyReply> RequestAsync(string url, string method, string body,
                                                         CancellationToken cancellationToken, int timeoutMs,
                                                         string authorization = null)
        {
            Uri endpoint;
            if (!Uri.TryCreate(url, UriKind.Absolute, out endpoint)
                || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps))
                return new LobbyReply { Error = "no lobby url" };
            if (cancellationToken.IsCancellationRequested)
                return new LobbyReply { Error = "cancelled" };
            string origin = endpoint.GetLeftPart(UriPartial.Authority);
            Stopwatch watch = Stopwatch.StartNew();
            using (CancellationTokenSource requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (timeoutMs >= 0) requestTimeout.CancelAfter(timeoutMs);
                try
                {
                    using (var request = new HttpRequestMessage(new HttpMethod(method), endpoint))
                    {
                        if (!string.IsNullOrEmpty(body))
                            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        if (!string.IsNullOrEmpty(authorization))
                            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + authorization);
                        using (HttpResponseMessage response = await LobbyClient.SendAsync(request,
                            HttpCompletionOption.ResponseContentRead, requestTimeout.Token).ConfigureAwait(false))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            RecordResponse(origin, false, (int)watch.ElapsedMilliseconds);
                            int status = (int)response.StatusCode;
                            if (!response.IsSuccessStatusCode)
                            {
                                string failureBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                                return new LobbyReply { Status = status, Error = "HTTP " + status, Body = failureBody };
                            }
                            string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            return new LobbyReply { Status = status, Body = text, Ping = (int)watch.ElapsedMilliseconds };
                        }
                    }
                }
                catch (Exception e)
                {
                    if (cancellationToken.IsCancellationRequested)
                        return new LobbyReply { Error = "cancelled" };
                    var socket = e.GetBaseException() as System.Net.Sockets.SocketException;
                    bool timedOut = requestTimeout.IsCancellationRequested || e is OperationCanceledException
                        || e.GetBaseException() is TimeoutException
                        || socket != null && socket.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut;
                    if (timedOut) RecordResponse(origin, true);
                    return new LobbyReply { Error = timedOut ? "request timed out" : e.Message };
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
            return RegisterCancelable(url, name, port, city, players, ip, steamId, relayCode,
                worldId, roomId, CancellationToken.None);
        }

        private static Registration RegisterCancelable(string url, string name, int port, string city,
                                                       int players, string ip, string steamId, string relayCode,
                                                       string worldId, string roomId,
                                                       CancellationToken cancellationToken)
        {
            if (!ValidRoomName(name)) return null;
            if (cancellationToken.IsCancellationRequested) return null;
            if (IsCloudflareUrl(url))
            {
                JObject cloudflare = CloudflareRegistrationPayload(name, worldId, roomId);
                int status;
                string cloudflareJson = RequestAuthorizedWithStatus(BuildCloudflareApi(url, "/rooms"),
                    "POST", cloudflare.ToString(), "", out status, cancellationToken);
                Registration result = status >= 200 && status < 300
                    ? ParseRegistration(cloudflareJson) : null;
                if (result != null)
                {
                    result.Ip = ip ?? "";
                    result.Port = port;
                }
                return result;
            }
            if (port < 1 || port > 65535) return null;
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
            int directStatus;
            string json = RequestWithStatus(BuildApi(url, "/api/room"), "POST", payload.ToString(),
                out directStatus, cancellationToken);
            return directStatus == 200 ? ParseRegistration(json) : null;
        }

        internal static JObject CloudflareRegistrationPayload(string name, string worldId, string roomId)
        {
            JObject payload = new JObject();
            payload["name"] = (name ?? "").Trim();
            payload["modVersion"] = ModPackInfo.Version;
            payload["protocol"] = NetSession.ProtoVersion.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            payload["gameBuild"] = VersionGuard.RunningBuild;
            payload["worldId"] = worldId ?? "";
            payload["roomId"] = roomId ?? "";
            return payload;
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

        private static bool Heartbeat(Lease lease, int players, out bool expired,
                                      CancellationToken cancellationToken = default(CancellationToken))
        {
            expired = false;
            if (cancellationToken.IsCancellationRequested) return false;
            if (lease == null || string.IsNullOrEmpty(lease.Code)
                || string.IsNullOrEmpty(lease.Token) && string.IsNullOrEmpty(lease.HostToken)) return false;
            JObject payload = new JObject();
            payload["token"] = lease.Token;
            payload["players"] = players < 1 ? 1 : players;
            payload["relay"] = lease.Relay;
            int status;
            string json;
            if (lease.IsCloudflare)
            {
                payload.Remove("token");
                payload.Remove("relay");
                json = RequestAuthorizedWithStatus(BuildCloudflareApi(lease.Url,
                    "/rooms/" + lease.Code + "/heartbeat"), "POST", payload.ToString(),
                    string.IsNullOrEmpty(lease.HostToken) ? lease.Token : lease.HostToken,
                    out status, cancellationToken);
            }
            else
            {
                json = RequestWithStatus(BuildApi(lease.Url,
                    "/api/room/" + lease.Code + "/heartbeat"), "POST", payload.ToString(), out status,
                    cancellationToken);
            }
            expired = status == 404;
            return status == 200 && IsOk(json);
        }

        private static string RequestWithStatus(string url, string method, string body, out int status,
                                                CancellationToken cancellationToken = default(CancellationToken))
        {
            return RequestCore(url, method, body, 4000, false, cancellationToken, out status);
        }

        private static string RequestAuthorizedWithStatus(string url, string method, string body,
                                                         string authorization, out int status,
                                                         CancellationToken cancellationToken = default(CancellationToken))
        {
            return RequestCore(url, method, body, 4000, false, cancellationToken,
                authorization, out status);
        }

        internal static bool HeartbeatOrRecover(Lease lease, int players, out Registration renewed)
        {
            return HeartbeatOrRecoverCancelable(lease, players, out renewed, CancellationToken.None);
        }

        internal static bool HeartbeatOrRecoverCancelable(Lease lease, int players,
                                                           out Registration renewed,
                                                           CancellationToken cancellationToken)
        {
            renewed = null;
            if (lease == null || cancellationToken.IsCancellationRequested) return false;
            if (lease.Registered)
            {
                bool expired;
                if (Heartbeat(lease, players, out expired, cancellationToken)) return true;
                if (!expired || cancellationToken.IsCancellationRequested) return false;
                lease.Code = lease.Token = "";
            }
            if (!ValidRoomName(lease.Name)
                || lease.Port < 1 || lease.Port > 65535
                || cancellationToken.IsCancellationRequested) return false;
            // A registration POST can create server state before its response arrives.
            // Let that bounded request finish so a cancelled room still has the token
            // needed for an exact DELETE instead of becoming an unreachable ghost.
            Registration registration = RegisterCancelable(lease.Url, lease.Name, lease.Port, lease.City,
                players, lease.Ip, lease.SteamId, lease.Relay, lease.WorldId, lease.RoomId,
                CancellationToken.None);
            if (registration == null) return false;
            if (cancellationToken.IsCancellationRequested)
            {
                bool removed = Unregister(lease.Url, registration.Code, registration.Token);
                ModPackLog.Info("cancelled lobby registration "
                                + (removed ? "removed" : "could not be removed")
                                + " | " + lease.Url);
                return false;
            }
            lease.Code = registration.Code;
            lease.Token = registration.Token;
            lease.HostToken = registration.HostToken;
            lease.SignalUrl = registration.SignalUrl;
            lease.Transport = registration.Transport;
            lease.HeartbeatSeconds = registration.HeartbeatSeconds;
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
            if (IsCloudflareUrl(url))
            {
                int status;
                RequestAuthorizedWithStatus(BuildCloudflareApi(url, "/rooms/" + code),
                    "DELETE", null, token, out status);
                return status == 204;
            }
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
                                                    CancellationToken cancellationToken, int timeoutMs = 4000)
        {
            string q = string.IsNullOrEmpty(query) ? "" : Uri.EscapeDataString(query.Trim());
            Stopwatch watch = Stopwatch.StartNew();
            string endpoint = IsCloudflareUrl(url)
                ? BuildCloudflareApi(url, "/rooms?q=" + q
                    + "&version=" + Uri.EscapeDataString(ModPackInfo.Version)
                    + "&protocol=" + Uri.EscapeDataString(NetSession.ProtoVersion.ToString(
                        System.Globalization.CultureInfo.InvariantCulture))
                    + "&game=" + Uri.EscapeDataString(VersionGuard.RunningBuild))
                : BuildApi(url, "/api/rooms?q=" + q);
            string json = RequestCancelable(endpoint, "GET", null,
                cancellationToken, timeoutMs, false);
            watch.Stop();
            List<Room> rooms = ParseRooms(json, out bool answered);
            if (cancellationToken.IsCancellationRequested) return new SearchResult(new List<Room>(), false, -1);
            int ping = answered ? (int)watch.ElapsedMilliseconds : -1;
            // 这次问了多久就写进这批房间：同一台的房间延迟一样，玩家按它挑近的。
            foreach (Room room in rooms)
            {
                room.Ping = ping;
                room.Directories = new HashSet<string> { url };
                if (answered && room.RelayFree >= 0 && ValidCode(room.Relay))
                    room.RelayHints = new Dictionary<string, RelayHint> { [url] = new RelayHint(room.RelayFree, ping) };
            }
            return new SearchResult(rooms, answered, ping);
        }

        private static int ParseFree(JToken value)
        {
            int seats;
            return value != null && value.Type == JTokenType.Integer && int.TryParse(value.ToString(), out seats)
                && seats >= 0 ? seats : -1;
        }

        /// <summary>
        /// Reserve one Cloudflare room seat and obtain the single-room signalling ticket.
        /// The ticket is never appended to a URL or written to logs.
        /// </summary>
        public static JoinResult Join(Room room, CancellationToken cancellationToken = default(CancellationToken))
        {
            var result = new JoinResult();
            if (room == null || !room.IsCloudflare || !ValidCode(room.Code))
            {
                result.ErrorCode = "invalid_room";
                result.Message = "房间信息无效，请刷新列表后重试。";
                return result;
            }
            string api = CloudflareApiFromSignal(room.SignalUrl);
            if (string.IsNullOrEmpty(api))
            {
                result.ErrorCode = "invalid_signal_url";
                result.Message = "房间的信令地址无效，请刷新列表后重试。";
                return result;
            }
            JObject body = new JObject();
            body["modVersion"] = ModPackInfo.Version;
            body["protocol"] = NetSession.ProtoVersion.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            body["gameBuild"] = VersionGuard.RunningBuild;
            string reservation = NewReservationNonce();
            body["reservation"] = reservation;
            LobbyReply reply = RequestAsync(BuildCloudflareApi(api, "/rooms/" + room.Code + "/join"),
                "POST", body.ToString(), cancellationToken, 4000).GetAwaiter().GetResult();
            result.Status = reply.Status;
            if (reply.Status != 201 || string.IsNullOrEmpty(reply.Body))
            {
                if (reply.Status == 0 || reply.Status >= 500 || reply.Status == 201)
                    QueueReservationRelease(api, room.Code, reservation, true);
                string code = "";
                try
                {
                    JObject error = JObject.Parse(reply.Body ?? "");
                    code = error.Value<string>("error") ?? "";
                }
                catch (Exception) { }
                result.ErrorCode = code.Length > 0 ? code : reply.Error ?? "join_failed";
                result.Message = JoinErrorMessage(result.ErrorCode, reply.Status);
                return result;
            }
            try
            {
                JObject value = JObject.Parse(reply.Body);
                string token = value.Value<string>("joinToken") ?? "";
                string peer = value.Value<string>("peerId") ?? "";
                string worldId = value.Value<string>("worldId") ?? "";
                string roomId = value.Value<string>("roomId") ?? "";
                string responseSignal = value.Value<string>("signalUrl") ?? "";
                string transport = value.Value<string>("transport") ?? "";
                long expires = value.Value<long?>("expiresAt") ?? 0;
                if (!value.Value<bool?>("ok").GetValueOrDefault()
                    || token.Length < 40 || token.Length > 128
                    || peer.Length < 4 || peer.Length > 32 || expires <= 0
                    || transport != "webrtc"
                    || !SignalUrlMatchesRoom(responseSignal, room.Code, api))
                {
                    QueueReservationRelease(api, room.Code, reservation, true);
                    result.ErrorCode = "invalid_join_response";
                    result.Message = "房间加入凭据无效，请刷新列表后重试。";
                    return result;
                }
                if (!string.IsNullOrEmpty(room.WorldId) && worldId != room.WorldId
                    || !string.IsNullOrEmpty(room.RoomId) && roomId != room.RoomId)
                {
                    result.ErrorCode = "room_changed";
                    result.Message = "房间已更换存档或重新开放，请刷新列表后重新加入。";
                    // The Worker has already reserved a seat for this ticket. Return it
                    // to avoid leaving a 180-second ghost reservation after the mismatch.
                    QueueReservationRelease(api, room.Code, reservation, false);
                    return result;
                }
                result.Ticket = new JoinTicket
                {
                    Code = room.Code, JoinToken = token, PeerId = peer,
                    SignalUrl = responseSignal, ReservationNonce = reservation,
                    WorldId = worldId, RoomId = roomId,
                    ExpiresAt = expires
                };
                return result;
            }
            catch (Exception)
            {
                QueueReservationRelease(api, room.Code, reservation, true);
                result.ErrorCode = "invalid_join_response";
                result.Message = "房间加入凭据无效，请刷新列表后重试。";
                return result;
            }
        }

        public static string JoinErrorMessage(string code, int status)
        {
            switch (code ?? "")
            {
                case "room_not_found":
                case "room_expired":
                    return "房间已过期或已关闭，请刷新列表后重试。";
                case "client_incompatible":
                case "room_incompatible":
                    return "房主与你的模组或游戏版本不一致，无法加入。";
                case "room_full":
                    return "房间已经满员，请选择其他房间。";
                case "host_not_ready":
                case "host_offline":
                    return "房主当前不在线或尚未准备好，请稍后重试。";
                case "join_cancelled":
                    return "这次加入已经取消，请重新加入。";
                case "invalid_join_request":
                    return "加入请求被大厅拒绝，请刷新列表后重试。";
                case "rate_limited":
                    return "加入请求过于频繁，请稍候片刻再试。";
            }
            if (status == 401 || status == 403) return "加入凭据已失效，请重新加入房间。";
            if (status == 409) return "房间状态已经变化，请刷新列表后重试。";
            if (status >= 500) return "Cloudflare 大厅暂时不可用，请稍后重试或使用手动连接。";
            return "Cloudflare 大厅不可达，请检查网络或使用手动连接。";
        }

        /// <summary>
        /// 手填码、旧大厅或空位提示过期时实时查询。-1 表示未知，仍可作为备选。
        /// </summary>
        public static int RelaySeats(string url, string room)
        {
            return RelaySeatsAsync(url, room, CancellationToken.None).GetAwaiter().GetResult().Free;
        }

        internal static async Task<RelayHint> RelaySeatsAsync(string url, string room, CancellationToken cancellation)
        {
            try
            {
                if (!string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(room))
                {
                    string path = "/api/relay?room=" + Uri.EscapeDataString(room.Trim().ToUpperInvariant());
                    LobbyReply reply = await RequestAsync(BuildApi(url, path), "GET", null, cancellation, 2000).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(reply.Body))
                    {
                        JObject o = JObject.Parse(reply.Body);
                        if (o.Value<bool>("ok")) return new RelayHint(ParseFree(o["free"]), reply.Ping);
                    }
                }
            }
            catch (Exception) { }
            return new RelayHint(-1, int.MaxValue);
        }

        // ---------------------------------------------------------- 后台心跳

        private static Thread _hbThread;
        private static ManualResetEvent _hbStop;
        private static AutoResetEvent _routeChanged;
        private static CancellationTokenSource _hbCancel;
        private static volatile string _publishedRelay = "";
        private static int _publishedPlayers;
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
            public string Name = "", City = "", Ip = "", SteamId = "";
            public volatile string Relay = "";
            public string HostToken = "", SignalUrl = "", Transport = "";
            public int HeartbeatSeconds;
            public string WorldId = "", RoomId = "";
            public int Port, Players = 1;
            internal int ReleaseClaimed;
            public bool IsCloudflare
            {
                get { return !string.IsNullOrEmpty(HostToken)
                    || !string.IsNullOrEmpty(SignalUrl)
                    || string.Equals(Transport, "webrtc", StringComparison.OrdinalIgnoreCase); }
            }
            internal bool Registered { get { return !string.IsNullOrEmpty(Code)
                && (!string.IsNullOrEmpty(Token) || !string.IsNullOrEmpty(HostToken)); } }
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
                string where = string.IsNullOrEmpty(_hbCodes) ? "等待重新登记" : "房间号 " + _hbCodes;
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
                                          Action<Lease, Registration> onRenewed = null,
                                          Action<List<Registration>, int> onAvailable = null)
        {
            StopHeartbeat();
            if (leases == null || leases.Count == 0) return;
            _hbLeases.Clear();
            List<string> codes = new List<string>();
            for (int i = 0; i < leases.Count; i++)
            {
                Lease l = leases[i];
                if (l == null || string.IsNullOrEmpty(l.Url)
                    || !l.Registered && (!ValidRoomName(l.Name) || l.Port < 1 || l.Port > 65535)) continue;
                _hbLeases.Add(l);
                if (l.Registered && !codes.Contains(l.Code)) codes.Add(l.Code);
            }
            if (_hbLeases.Count == 0) return;
            _hbCodes = string.Join("/", codes.ToArray());
            _hbLastError = codes.Count == 0 ? "尚未登记成功（会重试）" : "";
            _hbRunning = true;
            int generation = Volatile.Read(ref _hbGeneration);
            var stop = new ManualResetEvent(false);
            var routes = new AutoResetEvent(false);
            var cancel = new CancellationTokenSource();
            Thread thread = null;
            try
            {
                thread = new Thread(delegate()
                {
                    try
                    {
                        HeartbeatLoop(generation, players, new WaitHandle[] { stop, routes },
                            onRenewed, onAvailable, cancel.Token);
                    }
                    finally
                    {
                        lock (HeartbeatGate)
                        {
                            if (ReferenceEquals(_hbStop, stop)) _hbStop = null;
                            if (ReferenceEquals(_routeChanged, routes)) _routeChanged = null;
                            if (ReferenceEquals(_hbCancel, cancel)) _hbCancel = null;
                            routes.Dispose();
                            stop.Dispose();
                        }
                        cancel.Dispose();
                    }
                });
                thread.IsBackground = true;
                lock (HeartbeatGate)
                {
                    _publishedRelay = _hbLeases[0].Relay;
                    _publishedPlayers = _hbLeases[0].Players;
                    _routeChanged = routes;
                    _hbStop = stop;
                    _hbCancel = cancel;
                    _hbThread = thread;
                    try { thread.Start(); }
                    catch
                    {
                        _hbThread = null;
                        _hbRunning = false;
                        Interlocked.Increment(ref _hbGeneration);
                        _hbLastError = "";
                        _hbCodes = "";
                        _hbLeases.Clear();
                        if (ReferenceEquals(_hbStop, stop)) _hbStop = null;
                        if (ReferenceEquals(_routeChanged, routes)) _routeChanged = null;
                        if (ReferenceEquals(_hbCancel, cancel)) _hbCancel = null;
                        throw;
                    }
                }
            }
            catch (Exception e)
            {
                lock (HeartbeatGate)
                {
                    if (ReferenceEquals(_hbThread, thread))
                    {
                        _hbThread = null;
                        _hbRunning = false;
                        Interlocked.Increment(ref _hbGeneration);
                        _hbLastError = "";
                        _hbCodes = "";
                        _hbLeases.Clear();
                    }
                    if (ReferenceEquals(_hbStop, stop)) _hbStop = null;
                    if (ReferenceEquals(_routeChanged, routes)) _routeChanged = null;
                    if (ReferenceEquals(_hbCancel, cancel)) _hbCancel = null;
                }
                try { routes.Dispose(); } catch (Exception) { }
                try { stop.Dispose(); } catch (Exception) { }
                try { cancel.Dispose(); } catch (Exception) { }
                ModPackLog.Warn("lobby heartbeat could not start: " + e.Message);
                return;
            }
            ModPackLog.Info("lobby heartbeat started | " + _hbLeases.Count
                            + " lease(s) codes=" + _hbCodes);
        }

        internal static void AddHeartbeatLease(Lease lease, int position)
        {
            lock (HeartbeatGate)
            {
                if (!_hbRunning || _routeChanged == null) return;
                _hbLeases.Insert(position, lease);
                if (lease.Registered)
                {
                    _hbCodes = _hbCodes.Length == 0 ? lease.Code : _hbCodes + "/" + lease.Code;
                    _hbLastError = "";
                }
                if (lease.Relay == _publishedRelay && lease.Players == _publishedPlayers) return;
                lease.Relay = _publishedRelay;
                _routeChanged.Set();
            }
        }

        internal static void UpdatePlayers(int count)
        {
            lock (HeartbeatGate)
            {
                if (!_hbRunning || _routeChanged == null || _publishedPlayers == count) return;
                _publishedPlayers = count;
                _routeChanged.Set();
            }
        }

        internal static void UpdateRelay(string code)
        {
            if (!_hbRunning || _publishedRelay == code) return;
            lock (HeartbeatGate)
            {
                if (!_hbRunning || _routeChanged == null) return;
                _publishedRelay = code;
                foreach (Lease lease in _hbLeases) lease.Relay = code;
                _routeChanged.Set();
            }
        }

        public static Thread StopHeartbeat()
        {
            CancellationTokenSource cancel;
            Thread thread;
            lock (HeartbeatGate)
            {
                _hbRunning = false;
                Interlocked.Increment(ref _hbGeneration);
                if (_hbStop != null) _hbStop.Set();
                cancel = _hbCancel;
                _hbCancel = null;
                thread = _hbThread;
                _hbThread = null;
                _hbLastError = "";
                _hbCodes = "";
                _hbLeases.Clear();
            }
            if (cancel != null)
                try { cancel.Cancel(); }
                catch (ObjectDisposedException) { }
            // The unregister worker drains this request before the final DELETE.
            return thread;
        }

        private static void HeartbeatLoop(int generation, Func<int> playerCount,
                                          WaitHandle[] wake, Action<Lease, Registration> onRenewed,
                                          Action<List<Registration>, int> onAvailable,
                                          CancellationToken cancellationToken)
        {
            while (WaitHandle.WaitAny(wake, HeartbeatSeconds * 1000) != 0 && Volatile.Read(ref _hbGeneration) == generation)
            {
                Lease[] snapshot;
                lock (HeartbeatGate)
                {
                    if (generation != _hbGeneration) return;
                    snapshot = _hbLeases.ToArray();
                }
                int players = playerCount == null ? 1 : playerCount();
                // Wait for all lease writes before unregistering, but do not serialize
                // working directories behind a slow one. Keep callbacks in directory order.
                var renewed = new Registration[snapshot.Length];
                var liveLeases = new bool[snapshot.Length];
                Parallel.For(0, snapshot.Length, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
                {
                    if (Volatile.Read(ref _hbGeneration) == generation
                        && !cancellationToken.IsCancellationRequested)
                        liveLeases[i] = HeartbeatOrRecoverCancelable(snapshot[i], players,
                            out renewed[i], cancellationToken);
                });
                var available = new List<Registration>();
                for (int i = 0; i < snapshot.Length && Volatile.Read(ref _hbGeneration) == generation; i++)
                {
                    if (!liveLeases[i]) continue;
                    Lease lease = snapshot[i];
                    available.Add(renewed[i] ?? new Registration { Code = lease.Code, Token = lease.Token,
                        Ip = lease.Ip, Port = lease.Port, SteamId = lease.SteamId, Relay = lease.Relay });
                    if (renewed[i] != null && onRenewed != null
                        && Volatile.Read(ref _hbGeneration) == generation)
                        try { onRenewed(snapshot[i], renewed[i]); }
                        catch (Exception e) { ModPackLog.Warn("lobby renewed callback failed: " + e.Message); }
                }
                lock (HeartbeatGate)
                {
                    if (Volatile.Read(ref _hbGeneration) != generation) return;
                    if (_hbLeases.Count != snapshot.Length) { _routeChanged.Set(); continue; }
                    List<string> codes = new List<string>();
                    foreach (Registration live in available)
                        if (!codes.Contains(live.Code)) codes.Add(live.Code);
                    _hbCodes = string.Join("/", codes.ToArray());
                    int ok = available.Count;
                    _hbLastError = snapshot.Length == 0 || ok == snapshot.Length
                        ? ""
                        : (ok == 0 ? "暂时联系不上大厅（会重试）"
                                   : (snapshot.Length - ok) + "/" + snapshot.Length + " 台掉线（会重试）");
                }
                if (onAvailable != null && Volatile.Read(ref _hbGeneration) == generation)
                    try { onAvailable(available, snapshot.Length); }
                    catch (Exception e) { ModPackLog.Warn("lobby availability callback failed: " + e.Message); }
            }
        }
    }
}
