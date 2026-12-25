using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    /// <summary>
    /// 大厅节点列表：远端下发 + 本地缓存 + 内置兜底。
    ///
    /// 客户端只内置一个「引导地址」，真正有哪些大厅由服务端 GET /api/servers 说了算。
    /// 加一台机器＝改服务端那份 servers.json，不用重新编译、不用发版，也不用管玩家
    /// 本地那份 modpack.json —— 这一点很重要，安装器「配置已存在就保留」意味着
    /// 已装过的玩家永远不会刷新配置文件。
    ///
    /// 这份列表决定玩家把房间登记到哪、把中转隧道开向哪，等于能改流量去向，所以远端
    /// 内容一律从严：
    ///   1. 只接受 http / https 绝对地址；
    ///   2. 只留主机名和可选端口，路径、查询串、用户信息一律拒绝；
    ///   3. 域名必须挂在自家后缀下（<see cref="AllowedDomains"/>），或精确匹配已登记的面板 IP:端口；
    ///   4. 条数、单条长度、主机名与端口都限死。
    /// 任何一处不对就**丢掉那一条**；整份都不可用时回退磁盘缓存，再回退内置常量。
    /// 下发坏了最多是「列表旧了一点」，绝不能变成「联机不可用」。
    ///
    /// 取列表在后台线程做，<see cref="Resolve"/> 永不阻塞：主菜单的一次点击不能被
    /// 一次跨境请求拖住（大厅请求本身已经有这个毛病，别再往里加）。
    /// </summary>
    public static class NetServers
    {
        private const string ApprovedPanelEndpoint = "http://5.175.222.202:31037";

        /// <summary>允许下发的域名后缀。加新后缀＝必须发一次版，这是刻意的代价。</summary>
        public static readonly string[] AllowedDomains =
        {
            "nodaroo.fun", "noblehost.cc", "tryaltare.ai",
            // 2026-12-04：Altare 重置后新机器只给 altare.global 域名，
            // tryaltare.ai 的子域解析不出来了。旧客户端会直接丢掉这条。
            "altare.global",
            "yqst.top",
        };

        public const int MaxCount = 8;
        public const int MaxUrlLength = 200;
        /// <summary>缓存多久算旧（秒）。旧了照用，只是顺手让后台去刷新。</summary>
        public const int RefreshAfterSeconds = 6 * 3600;
        /// <summary>缓存超过这个年龄就彻底不用了（秒），回退内置常量。</summary>
        public const int CacheUsableSeconds = 14 * 24 * 3600;
        /// <summary>两次尝试之间的最小间隔（秒）：首发失败后 60 秒内不再重试。</summary>
        public const int RetryAfterSeconds = 60;
        /// <summary>取列表的超时。它只是拿几十字节，等不起 4 秒。</summary>
        public const int FetchTimeoutMs = 2500;

        private static readonly object _lock = new object();
        private static List<string> _known;      // 内存里当前最好的一份
        private static long _knownAt;            // 它是什么时候从网络拿到的（0 = 内置）
        private static long _lastTry;            // 上次尝试刷新的时刻，用来限流
        private static bool _refreshing;
        private static int _refreshGeneration;
        private static CancellationTokenSource _refreshCancel;
        private static Thread _refreshThread;
        private static readonly List<Thread> _retiredRefreshThreads = new List<Thread>();
        private static bool _closed;
        private static string _path;             // 缓存文件路径，第一次调用时确定

        /// <summary>
        /// 内置兜底列表。直接从 NetLobby.DefaultUrl 拆，不另写一份地址——两处各写一次
        /// 一定会有一处忘了改。
        /// </summary>
        public static List<string> Builtin()
        {
            var list = new List<string>();
            string[] parts = (NetLobby.DefaultUrl ?? "").Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                string one = Normalize(parts[i]);
                if (one != null && !list.Contains(one)) list.Add(one);
            }
            if (list.Count == 0) list.Add("http://host.noblehost.cc:30811");
            return list;
        }

        /// <summary>引导地址：内置列表的第一台，用它问「现在有哪些大厅」。</summary>
        public static string Bootstrap() { return Builtin()[0]; }

        /// <summary>
        /// 目前已知的大厅地址，永不返回空、永不阻塞。第一次调用会顺手把后台刷新拉起来。
        /// </summary>
        public static List<string> Resolve(string cachePath)
        {
            if (cachePath != null && cachePath != _path)
            {
                lock (_lock)
                {
                    // 只在拿到真实路径时丢掉内存里那份：启动早期游戏根目录可能还取不到，
                    // 传进来一个空串不该把刚拉到的列表扔了（扔了要等 60 秒才重试）。
                    if (!string.IsNullOrEmpty(cachePath))
                    {
                        _known = null;
                        _knownAt = 0;
                    }
                    _path = cachePath;
                }
            }
            long now = Now();
            List<string> answer;
            bool needRefresh;
            lock (_lock)
            {
                if (_known == null)
                {
                    Cache disk = Load(_path);
                    // 太旧的缓存不再代表现状：那台机器可能早就下线了，回退内置更安全。
                    if (disk != null && disk.Urls.Count > 0
                        && now - disk.FetchedAt <= CacheUsableSeconds)
                    {
                        _known = disk.Urls;
                        _knownAt = disk.FetchedAt;
                    }
                }
                answer = _known != null ? new List<string>(_known) : Builtin();
                needRefresh = !_closed && !IsFresh(_knownAt, now)
                    && now - _lastTry >= RetryAfterSeconds;
            }
            if (needRefresh) RefreshAsync();
            return answer;
        }

        private static bool IsFresh(long at, long now)
        {
            // 0 表示「只有内置常量」，那永远算不新鲜：还没问过服务器。
            return at > 0 && now - at < RefreshAfterSeconds;
        }

        private static void RefreshAsync()
        {
            int generation;
            CancellationTokenSource cancel;
            lock (_lock)
            {
                if (_refreshing || _closed) return;
                _refreshing = true;
                _lastTry = Now();
                generation = ++_refreshGeneration;
                cancel = new CancellationTokenSource();
                _refreshCancel = cancel;
            }
            Thread t = new Thread(() => RefreshLoop(generation, cancel));
            t.IsBackground = true;
            t.Name = "ifz-lobby-servers";
            Exception startFailure = null;
            lock (_lock)
            {
                if (generation != _refreshGeneration || _closed)
                {
                    cancel.Dispose();
                    return;
                }
                _refreshThread = t;
                try { t.Start(); }
                catch (Exception e)
                {
                    if (generation == _refreshGeneration)
                    {
                        _refreshing = false;
                        if (ReferenceEquals(_refreshCancel, cancel)) _refreshCancel = null;
                        if (ReferenceEquals(_refreshThread, t)) _refreshThread = null;
                    }
                    startFailure = e;
                }
            }
            if (startFailure != null)
            {
                cancel.Dispose();
                ModPackLog.Warn("lobby servers: cannot start refresh thread: "
                                + startFailure.Message);
            }
        }

        private static void RefreshLoop(int generation, CancellationTokenSource cancel)
        {
            try
            {
                List<string> candidates = Candidates();
                NetLobby.PreferResponsive(candidates);
                for (int i = 0; i < candidates.Count; i++)
                {
                    if (cancel.IsCancellationRequested) return;
                    List<string> got = Fetch(candidates[i], cancel.Token);
                    if (got == null || got.Count == 0) continue;
                    long at = Now();
                    string path;
                    lock (_lock)
                    {
                        if (cancel.IsCancellationRequested || generation != _refreshGeneration
                            || _closed) return;
                        _known = got; _knownAt = at;
                        path = _path;
                    }
                    Save(path, got, at, generation, cancel);
                    ModPackLog.Info("lobby servers: " + got.Count + " node(s) from "
                                    + candidates[i]);
                    return;
                }
                // 全都没答不算错误：缓存 / 内置还在，玩家照常能开房。
                ModPackLog.Info("lobby servers: nobody answered, keeping the known list");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("lobby servers: refresh failed: " + e.Message);
            }
            finally
            {
                lock (_lock)
                {
                    if (generation == _refreshGeneration)
                    {
                        _refreshing = false;
                        if (ReferenceEquals(_refreshCancel, cancel)) _refreshCancel = null;
                        if (ReferenceEquals(_refreshThread, Thread.CurrentThread)) _refreshThread = null;
                    }
                    for (int i = _retiredRefreshThreads.Count - 1; i >= 0; i--)
                        if (ReferenceEquals(_retiredRefreshThreads[i], Thread.CurrentThread))
                            _retiredRefreshThreads.RemoveAt(i);
                }
                cancel.Dispose();
            }
        }

        /// <summary>问过的顺序：已知的（可能是上次下发的）优先，然后内置，去重。</summary>
        private static List<string> Candidates()
        {
            var list = new List<string>();
            lock (_lock)
            {
                if (_known != null)
                    for (int i = 0; i < _known.Count; i++)
                        if (!list.Contains(_known[i])) list.Add(_known[i]);
            }
            List<string> builtin = Builtin();
            for (int i = 0; i < builtin.Count; i++)
                if (!list.Contains(builtin[i])) list.Add(builtin[i]);
            if (list.Count > MaxCount) list.RemoveRange(MaxCount, list.Count - MaxCount);
            return list;
        }

        /// <summary>问一台大厅要节点列表。失败返回空表，绝不抛。</summary>
        public static List<string> Fetch(string baseUrl)
        {
            return Fetch(baseUrl, CancellationToken.None);
        }

        private static List<string> Fetch(string baseUrl, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(baseUrl)) return new List<string>();
            // 走「安静」通道：后台线程不能改 LastError / LastRoundTripMs，
            // 那两个字段是给面板显示用的，被后台请求写会让玩家看到假报错。
            string json = NetLobby.RequestCancelable(
                NetLobby.BuildApi(baseUrl, "/api/servers"),
                "GET", null, cancel, FetchTimeoutMs, false);
            return ParseServers(json);
        }

        /// <summary>解析 {"ok":true,"servers":[...]}；坏数据返回空表，不部分采信。</summary>
        public static List<string> ParseServers(string json)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(json)) return list;
            try
            {
                JObject o = JObject.Parse(json);
                if (o["ok"] != null && !o.Value<bool>("ok")) return list;
                JArray arr = o["servers"] as JArray;
                if (arr == null) return list;
                for (int i = 0; i < arr.Count && list.Count < MaxCount; i++)
                {
                    JToken t = arr[i];
                    if (t == null || t.Type != JTokenType.String) continue;
                    string one = Normalize((string)t);
                    if (one == null) continue;
                    if (!list.Contains(one)) list.Add(one);
                }
            }
            catch (Exception e)
            {
                ModPackLog.Warn("lobby servers: bad payload: " + e.Message);
                list.Clear();
            }
            return list;
        }

        /// <summary>
        /// 归一化并校验一条地址。不合格返回 null。
        /// 只允许 http(s)://主机[:端口]，主机必须是多段域名且落在自家后缀下。
        /// </summary>
        public static string Normalize(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            string u = raw.Trim().TrimEnd('/');
            if (u.Length < 8 || u.Length > MaxUrlLength) return null;
            string scheme;
            string rest;
            if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                scheme = "http://";
                rest = u.Substring(7);
            }
            else if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                scheme = "https://";
                rest = u.Substring(8);
            }
            else return null;

            // 先把字符集卡死：路径 、? 、@ 、# 、空白、引号都不该出现在这里。
            for (int i = 0; i < rest.Length; i++)
            {
                char c = rest[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == ':';
                if (!ok) return null;
            }

            string host;
            string port = "";
            int colon = rest.IndexOf(':');
            if (colon < 0)
            {
                host = rest;
            }
            else
            {
                host = rest.Substring(0, colon);
                port = rest.Substring(colon + 1);
                if (port.Length < 1 || port.Length > 5) return null;
                for (int i = 0; i < port.Length; i++)
                    if (port[i] < '0' || port[i] > '9') return null;
                int p;
                if (!int.TryParse(port, out p) || p < 1 || p > 65535) return null;
            }
            host = host.ToLowerInvariant();
            // Retired provider address can still appear in older disk caches and directories.
            if (host == "de3.nodaroo.fun") return null;
            string normalized = scheme + host + (port.Length > 0 ? ":" + port : "");
            bool approvedIpEndpoint = string.Equals(normalized, ApprovedPanelEndpoint,
                StringComparison.Ordinal);
            if (!ValidHost(host) && !approvedIpEndpoint) return null;
            if (!OwnDomain(host) && !approvedIpEndpoint) return null;
            return normalized;
        }

        /// <summary>多段域名，每段 1..63 字符，首尾不能是连字符，TLD 至少两个字母。</summary>
        public static bool ValidHost(string host)
        {
            if (string.IsNullOrEmpty(host) || host.Length > 253) return false;
            string[] labels = host.Split('.');
            if (labels.Length < 2) return false;
            for (int i = 0; i < labels.Length; i++)
            {
                string s = labels[i];
                if (s.Length < 1 || s.Length > 63) return false;
                if (s[0] == '-' || s[s.Length - 1] == '-') return false;
                for (int k = 0; k < s.Length; k++)
                {
                    char c = s[k];
                    bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-';
                    if (!ok) return false;
                }
            }
            string tld = labels[labels.Length - 1];
            if (tld.Length < 2) return false;
            for (int i = 0; i < tld.Length; i++)
                if (tld[i] < 'a' || tld[i] > 'z') return false;
            return true;
        }

        /// <summary>
        /// 地址是否落在自家域名下。远端下发只认自家域名（别人换一份列表就能把玩家
        /// 导向自己的机器），配置里判断「是不是出厂值」也用同一把尺子。
        /// </summary>
        public static bool OwnDomain(string urlOrHost)
        {
            string host = HostOf(urlOrHost);
            if (string.IsNullOrEmpty(host)) return false;
            for (int i = 0; i < AllowedDomains.Length; i++)
            {
                string d = AllowedDomains[i];
                if (host == d) return true;
                if (host.EndsWith("." + d, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        public static bool IsApprovedEndpoint(string url)
        {
            string normalized = Normalize(url);
            return string.Equals(normalized, ApprovedPanelEndpoint, StringComparison.Ordinal);
        }

        /// <summary>从 http://host:port 里取 host，取不到返回空串。</summary>
        public static string HostOf(string urlOrHost)
        {
            if (string.IsNullOrEmpty(urlOrHost)) return "";
            string s = urlOrHost.Trim();
            int sep = s.IndexOf("://", StringComparison.Ordinal);
            if (sep >= 0) s = s.Substring(sep + 3);
            int slash = s.IndexOf('/');
            if (slash >= 0) s = s.Substring(0, slash);
            int colon = s.IndexOf(':');
            if (colon >= 0) s = s.Substring(0, colon);
            return s.ToLowerInvariant();
        }

        private sealed class Cache
        {
            public List<string> Urls = new List<string>();
            public long FetchedAt;
        }

        /// <summary>缓存文件和 modpack.json 放同一目录，卸载时一起清掉，不散落文件。</summary>
        public static string CachePath(string configPath)
        {
            if (string.IsNullOrEmpty(configPath)) return "";
            try
            {
                string dir = Path.GetDirectoryName(configPath);
                return string.IsNullOrEmpty(dir) ? "" : Path.Combine(dir, "lobby-servers.json");
            }
            catch (Exception) { return ""; }
        }

        private static Cache Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try
            {
                JObject o = JObject.Parse(File.ReadAllText(path, Encoding.UTF8));
                Cache c = new Cache();
                c.FetchedAt = o.Value<long>("fetched_at");
                if (c.FetchedAt <= 0) return null;
                JArray arr = o["urls"] as JArray;
                if (arr == null) return null;
                for (int i = 0; i < arr.Count && c.Urls.Count < MaxCount; i++)
                {
                    JToken t = arr[i];
                    if (t == null || t.Type != JTokenType.String) continue;
                    // 磁盘上的东西也过一遍校验：缓存文件在玩家机器上，不能默认它干净。
                    string one = Normalize((string)t);
                    if (one == null) continue;
                    if (!c.Urls.Contains(one)) c.Urls.Add(one);
                }
                return c.Urls.Count == 0 ? null : c;
            }
            catch (Exception) { return null; }
        }

        private static void Save(string path, List<string> urls, long at,
                                 int generation, CancellationTokenSource cancel)
        {
            if (string.IsNullOrEmpty(path) || urls == null || urls.Count == 0) return;
            string tmp = "";
            try
            {
                JObject o = new JObject();
                JArray arr = new JArray();
                for (int i = 0; i < urls.Count; i++) arr.Add(urls[i]);
                o["urls"] = arr;
                o["fetched_at"] = at;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                tmp = path + ".tmp-" + generation + "-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, o.ToString(), new UTF8Encoding(false));
                lock (_lock)
                {
                    if (cancel.IsCancellationRequested || generation != _refreshGeneration || _closed)
                        return;
                    if (File.Exists(path)) File.Replace(tmp, path, null, true);
                    else File.Move(tmp, path);
                    tmp = "";
                }
            }
            catch (Exception e)
            {
                // 缓存写不进去只是「下次启动要重新问一遍」，不值得打扰玩家。
                ModPackLog.Warn("lobby servers: cache write failed: " + e.Message);
            }
            finally
            {
                if (tmp.Length > 0)
                    try { File.Delete(tmp); }
                    catch (Exception) { }
            }
        }

        private static long Now()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .TotalSeconds;
        }

        /// <summary>测试/诊断用：清掉进程内状态，下次 Resolve 重新读盘。</summary>
        public static void Reset()
        {
            CancellationTokenSource cancel;
            Thread retired = null;
            lock (_lock)
            {
                _closed = false;
                _refreshGeneration++;
                cancel = _refreshCancel;
                _refreshCancel = null;
                retired = _refreshThread;
                _refreshThread = null;
                if (retired != null)
                {
                    bool tracked = false;
                    for (int i = 0; i < _retiredRefreshThreads.Count; i++)
                        if (ReferenceEquals(_retiredRefreshThreads[i], retired))
                        { tracked = true; break; }
                    if (!tracked) _retiredRefreshThreads.Add(retired);
                }
                _refreshing = false;
                _known = null;
                _knownAt = 0;
                _lastTry = 0;
                _path = null;
            }
            if (cancel != null)
            {
                try { cancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }

        public static void Shutdown()
        {
            CancellationTokenSource cancel;
            var threads = new List<Thread>();
            lock (_lock)
            {
                _closed = true;
                _refreshGeneration++;
                cancel = _refreshCancel;
                _refreshCancel = null;
                if (_refreshThread != null) threads.Add(_refreshThread);
                _refreshThread = null;
                for (int i = 0; i < _retiredRefreshThreads.Count; i++)
                    if (_retiredRefreshThreads[i] != null
                        && !threads.Contains(_retiredRefreshThreads[i]))
                        threads.Add(_retiredRefreshThreads[i]);
                _retiredRefreshThreads.Clear();
                _refreshing = false;
                _known = null;
                _knownAt = 0;
                _lastTry = 0;
                _path = null;
            }
            if (cancel != null)
            {
                try { cancel.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < threads.Count; i++)
            {
                Thread thread = threads[i];
                if (thread == null || ReferenceEquals(thread, Thread.CurrentThread)) continue;
                int remaining = 1200 - (int)elapsed.ElapsedMilliseconds;
                if (remaining <= 0) break;
                try { thread.Join(remaining); }
                catch (Exception) { }
            }
        }
    }
}
