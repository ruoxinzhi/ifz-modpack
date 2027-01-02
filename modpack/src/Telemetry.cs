using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    /// <summary>
    /// 运行时遥测：把「发生了什么」变成结构化事件，脱敏后批量上传到大厅服务器。
    ///
    /// 三条原则，任何一条破了这个系统就比没有更糟：
    ///
    /// 1. **绝不拖慢游戏**。采集只在内存里拼一行对象；写盘与上传都在后台线程，
    ///    失败静默。网络断了、磁盘满了、服务器挂了，游戏照常跑。
    /// 2. **绝不泄漏隐私**。用户目录、IP、SteamID、房间号、token 在**入队时**就被
    ///    擦掉，不依赖服务器再处理一遍——日志一旦发出去就收不回来。
    /// 3. **绝不刷屏**。同一个事件 60 秒内最多 3 条，队列有上限，上传有大小上限。
    ///    一次尸潮刷出来的几万条同步日志不会把有用的那条冲掉。
    ///
    /// 关闭上传：modpack.json 的 Telemetry.Enabled = false；本地诊断记录仍保留。
    /// </summary>
    public static class Telemetry
    {
        /// <summary>上报协议版本。服务端按这个字段决定怎么解析。</summary>
        public const int ProtoVersion = 1;

        private const int MaxQueued = 400;          // 内存队列上限，超了丢最旧的
        private const int MaxPerEvent = 3;          // 同名事件 60 秒内最多几条
        private const int MaxHistoryKeys = 2048;
        private const float FlushEvery = 60f;       // 常态上传间隔
        private const int MaxBatchBytes = 96 * 1024; // 单次上传上限
        private const long MaxFileBytes = 2 * 1024 * 1024;
        private const int MaxPendingBytes = 512 * 1024;   // 断网时最多攒这么多，再多就丢最旧

        // 失败退避：5s → 15s → 60s → 300s，之后固定 5 分钟，不再更久。
        // 冷启动 / 服务器维护 / 玩家没开联机都会走到这里，不能因为它们把队列丢了。
        private static readonly float[] RetryDelays = { 5f, 15f, 60f, 300f };
        private static int _retryStep;
        private static float _nextRetry;
        private static bool _retryPending;

        private static bool _enabled;
        private static bool _booted;
        private static string _session = "";
        private static long _eventSequence;
        private static string _endpoint = "";
        private static string _storageDirectory;
        // 多台大厅里只要有任意一台收下就算成功。2026-11-27 那次 sg 整台失联，
        // 只写死第一个地址的话，所有测试数据都会静默丢光。
        private static readonly List<string> Endpoints = new List<string>();
        private static JObject _env;
        private static float _nextFlush;
        private static volatile bool _busy;
        private static volatile bool _shuttingDown;
        private static JArray _inFlight;
        private static HttpWebRequest _activeUploadRequest;
        private static int _uploadFails;

        private static readonly List<JObject> Queue = new List<JObject>();
        private static readonly List<JObject> PendingLocal = new List<JObject>();
        private static readonly HashSet<JObject> LocallyWritten = new HashSet<JObject>();
        private static readonly Dictionary<string, Queue<float>> Recent =
            new Dictionary<string, Queue<float>>(StringComparer.Ordinal);
        private static readonly object Gate = new object();
        private static readonly object DiskGate = new object();
        private static bool _diskBusy;
        private static bool _shutdownSnapshotBusy;
        private static bool _persistRequested, _flushRequested, _forceRequested;
        private static Thread _diskThread;
        private static Thread _uploadThread;
        private static bool _recoverLocalPending;

        public static bool Enabled { get { return _enabled; } }
        /// <summary>配置读过了。没读过之前 Enabled 恒为 false，不能当成「玩家关了」。</summary>
        public static bool Booted { get { return _booted; } }
        public static string SessionId { get { return _session; } }
        public static int Queued { get { lock (Gate) return Queue.Count; } }

        // ------------------------------------------------------------- boot

        /// <summary>
        /// 启动采集。endpoints 是联机大厅地址列表，取第一个能用的；传空表示只写本地。
        /// </summary>
        public static void Boot(List<string> endpoints, string overrideEndpoint, bool enabled)
        {
            lock (Gate)
            {
                if (_booted)
                {
                    ConfigureUploadLocked(endpoints, overrideEndpoint, enabled);
                    _shuttingDown = false;
                    return;
                }
            }
            ModPackLog.InitializeOnMainThread();
            _storageDirectory = ModPackLog.PersistentDirectory;
            _booted = true;
            _shuttingDown = false;
            _session = NewSessionId();
            lock (Gate) ConfigureUploadLocked(endpoints, overrideEndpoint, enabled);
            _env = BuildEnv();
            LoadPending();          // 上一次没发出去的事件先回到队列最前面
            _nextFlush = Now() + FlushEvery;
            Event("boot", "start", delegate(JObject f)
            {
                f["session"] = _session;
                f["endpoints"] = Endpoints.Count;
                f["endpoint"] = _endpoint.Length == 0 ? "none" : _endpoint;
                f["enabled"] = _enabled;
            });
        }

        private static void ConfigureUploadLocked(List<string> endpoints, string overrideEndpoint, bool enabled)
        {
            var configured = new List<string>();
            string forced = (overrideEndpoint ?? "").Trim().TrimEnd('/');
            if (forced.Length > 0) configured.Add(forced);
            else if (endpoints != null)
            {
                for (int i = 0; i < endpoints.Count; i++)
                {
                    string e = (endpoints[i] ?? "").Trim().TrimEnd('/');
                    if (e.Length == 0) continue;
                    if (!e.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        && !e.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!configured.Contains(e)) configured.Add(e);
                }
            }
#if IFZ_OFFLINE_HARNESS
            // Bootstrap reloads reconfigure upload even after the harness boots offline.
            configured.RemoveAll(e => !Uri.TryCreate(e, UriKind.Absolute, out Uri uri) || !uri.IsLoopback);
            if (configured.Count == 0) enabled = false;
#endif
            bool changed = _enabled != enabled || Endpoints.Count != configured.Count;
            for (int i = 0; !changed && i < configured.Count; i++)
                changed = !string.Equals(Endpoints[i], configured[i], StringComparison.Ordinal);
            if (changed) AbortActiveUploadLocked();
            _enabled = enabled && configured.Count > 0;
            Endpoints.Clear(); Endpoints.AddRange(configured);
            _endpoint = Endpoints.Count == 0 ? "" : Endpoints[0];
        }

        private static void AbortActiveUploadLocked()
        {
            HttpWebRequest request = _activeUploadRequest;
            _activeUploadRequest = null;
            if (request == null) return;
            try { request.Abort(); }
            catch (Exception) { }
        }

        public static void Shutdown()
        {
            Thread disk, upload;
            bool first;
            lock (Gate)
            {
                if (!_booted) return;
                first = !_shuttingDown;
                if (first)
                {
                    _shuttingDown = true;
                    AbortActiveUploadLocked();
                }
            }
            if (first)
            {
                Add("info", "boot", "stop", delegate(JObject f)
                {
                    f["queued"] = Queued;
                }, null, true);
            }
            lock (Gate)
            {
                if (first) RequestPersistenceLocked(true);
                disk = _diskThread;
                upload = _uploadThread;
            }
            JoinThread(disk, 250);
            JoinThread(upload, 500);
        }

        private static void JoinThread(Thread thread, int timeoutMs)
        {
            if (thread == null || ReferenceEquals(thread, Thread.CurrentThread)) return;
            try { thread.Join(timeoutMs); }
            catch (ThreadStateException) { }
            catch (ThreadInterruptedException) { Thread.CurrentThread.Interrupt(); }
        }

        // ------------------------------------------------------------ events

        /// <summary>一条普通事件。fill 里只放可判定的字段（数字、枚举名、布尔）。</summary>
        public static void Event(string category, string name, Action<JObject> fill = null)
        {
            Add("info", category, name, fill, null);
        }

        /// <summary>值得为它单独上传一条的事件：用户被挡住、链路断了、功能没生效。</summary>
        public static void Warn(string category, string name, Action<JObject> fill = null)
        {
            Add("warn", category, name, fill, null);
        }

        public static void Error(string category, string name, Exception e,
                                 Action<JObject> fill = null)
        {
            if (Add("error", category, name, fill, e))
                Flush(true);      // 被限流拦下的错误不再触发写盘或上传
        }

        /// <summary>
        /// 同一个 key 60 秒内只发一条。给「日志转发」用：一个循环里的警告
        /// （每次心跳失败、每帧找不到对象）能把上传带宽吃光，还会把真正的新问题冲掉。
        /// </summary>
        public static void WarnOnce(string key, string message)
        {
            if (!_booted || _shuttingDown || !_warnGate(key)) return;
            Warn("log", key, delegate(JObject f)
            {
                f["msg"] = Scrub(Short(message, 320));
            });
        }

        /// <summary>
        /// Same 60-second key gate as WarnOnce, for errors that arrive from a loop.
        /// The first event still flushes immediately; repeats are counted by the logger
        /// and cannot spin the disk/upload workers.
        /// </summary>
        public static void ErrorOnce(string key, string category, string name, Exception e,
                                     Action<JObject> fill = null)
        {
            if (!_booted || _shuttingDown || !_warnGate(key)) return;
            Error(category, name, e, fill);
        }

        private static readonly Dictionary<string, float> WarnSeen =
            new Dictionary<string, float>();

        private static bool _warnGate(string key)
        {
            float now = Now();
            lock (Gate)
            {
                float last;
                if (WarnSeen.TryGetValue(key, out last) && now - last < 60f) return false;
                if (!WarnSeen.ContainsKey(key))
                {
                    List<string> expired = null;
                    foreach (var pair in WarnSeen)
                        if (now - pair.Value >= 60f)
                        {
                            if (expired == null) expired = new List<string>();
                            expired.Add(pair.Key);
                        }
                    if (expired != null) foreach (string old in expired) WarnSeen.Remove(old);
                    if (WarnSeen.Count >= MaxHistoryKeys) return false;
                }
                WarnSeen[key] = now;
                return true;
            }
        }

        internal static string Short(string text, int max)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
            return text.Substring(0, max) + "…";
        }

        /// <summary>把一条日志消息压成稳定的 key：去掉数字，避免「port 7777/7778」算两条。</summary>
        internal static string Tag(string message)
        {
            if (string.IsNullOrEmpty(message)) return "empty";
            string head = message.Length > 48 ? message.Substring(0, 48) : message;
            StringBuilder sb = new StringBuilder(head.Length);
            for (int i = 0; i < head.Length; i++)
            {
                char ch = head[i];
                if (!char.IsDigit(ch)) { sb.Append(ch); continue; }
                sb.Append('#');
                while (i + 1 < head.Length && char.IsDigit(head[i + 1])) i++;
            }
            return sb.ToString().Trim();
        }

        private static bool Add(string level, string category, string name,
                                Action<JObject> fill, Exception e,
                                bool allowDuringShutdown = false)
        {
            if (!_booted) return false;
            string key = category + "\0" + name;
            float now = Now();

            lock (Gate)
            {
                if (!_booted || !allowDuringShutdown && _shuttingDown) return false;
                Queue<float> times;
                if (!Recent.TryGetValue(key, out times))
                {
                    List<string> expired = null;
                    foreach (var pair in Recent)
                    {
                        ExpireTimes(pair.Value, now);
                        if (pair.Value.Count != 0) continue;
                        if (expired == null) expired = new List<string>();
                        expired.Add(pair.Key);
                    }
                    if (expired != null) foreach (string old in expired) Recent.Remove(old);
                    if (Recent.Count >= MaxHistoryKeys) return false;
                    times = new Queue<float>(MaxPerEvent); Recent.Add(key, times);
                }
                ExpireTimes(times, now);
                if (times.Count >= MaxPerEvent) return false;
                times.Enqueue(now);

                JObject ev = new JObject();
                ev["id"] = _session + ":" + (++_eventSequence).ToString(CultureInfo.InvariantCulture);
                ev["t"] = Math.Round(now - BootAt(), 3);
                ev["lvl"] = level;
                ev["cat"] = category;
                ev["ev"] = name;
                if (fill != null)
                {
                    try
                    {
                        JObject fields = new JObject();
                        fill(fields);
                        if (fields.HasValues) ev["f"] = fields;
                    }
                    catch (Exception) { /* 采集失败绝不能影响主流程 */ }
                }
                if (e != null)
                {
                    ev["err"] = Scrub(ModPackLog.Detail(e));
                    ev["err_type"] = e.GetType().Name;
                }
                Queue.Add(ev);
                QueueLocalLocked(new[] { ev });
                TrimQueueLocked();
            }

            return true;
        }

        private static void ExpireTimes(Queue<float> times, float now)
        {
            while (times.Count > 0 && now - times.Peek() >= 60f) times.Dequeue();
        }

        private static float _bootAt = -1f;

        private static float BootAt()
        {
            if (_bootAt < 0f) _bootAt = Now();
            return _bootAt;
        }

        private static float Now()
        {
            // Upload workers must never enter Unity, including during scene teardown.
            return ManagedClock.Seconds;
        }

        private static string NewSessionId()
        {
            byte[] raw = Guid.NewGuid().ToByteArray();
            StringBuilder sb = new StringBuilder(16);
            for (int i = 0; i < 8; i++) sb.Append(raw[i].ToString("x2"));
            return sb.ToString();
        }

        // --------------------------------------------------------------- env

        /// <summary>
        /// 环境快照：出问题时第一个要看的东西，而且它们不随日志变化，所以只发一次。
        /// 全部走反射——UnityEngine.SystemInfo 在离线桩里不存在。
        /// </summary>
        private static JObject BuildEnv()
        {
            JObject env = new JObject();
            Put(env, "os", Stat("UnityEngine.SystemInfo", "operatingSystem"));
            Put(env, "os_family", Stat("UnityEngine.SystemInfo", "operatingSystemFamily"));
            Put(env, "cpu", Stat("UnityEngine.SystemInfo", "processorType"));
            Put(env, "cores", Stat("UnityEngine.SystemInfo", "processorCount"));
            Put(env, "mem_mb", Stat("UnityEngine.SystemInfo", "systemMemorySize"));
            Put(env, "gpu", Stat("UnityEngine.SystemInfo", "graphicsDeviceName"));
            Put(env, "gpu_mb", Stat("UnityEngine.SystemInfo", "graphicsMemorySize"));
            Put(env, "device", Stat("UnityEngine.SystemInfo", "deviceModel"));
            Put(env, "unity", Stat("UnityEngine.Application", "unityVersion"));
            Put(env, "game", Stat("UnityEngine.Application", "version"));
            Put(env, "lang", Stat("UnityEngine.Application", "systemLanguage"));
            Put(env, "platform", Stat("UnityEngine.Application", "platform"));
            Put(env, "64bit", Stat("IntPtr", "Size"));
            Put(env, "screen", Screen());
            Put(env, "screen_dpi", Stat("UnityEngine.Screen", "dpi"));
            Put(env, "fullscreen", Stat("UnityEngine.Screen", "fullScreen"));
            Put(env, "mod", "IFZ.ModPack " + ModPackInfo.Version);
            Put(env, "proto", ProtoVersion);
            Put(env, "net", LinkStats());
            return env;
        }

        private static JObject BuildPayloadEnv()
        {
            JObject env = _env == null ? BuildEnv() : (JObject)_env.DeepClone();
            env["net"] = LinkStats();
            return env;
        }

        private static string Screen()
        {
            string w = Stat("UnityEngine.Screen", "width");
            string h = Stat("UnityEngine.Screen", "height");
            if (string.IsNullOrEmpty(w) || string.IsNullOrEmpty(h)) return null;
            return w + "x" + h;
        }

        /// <summary>连过几次、失败几次、走过直连/中转/Steam 哪条路——环境里最有诊断价值的部分。</summary>
        private static JObject LinkStats()
        {
            JObject n = new JObject();
            n["epoch"] = NetLinkStat.Epoch;
            n["direct"] = NetLinkStat.Direct;
            n["relay"] = NetLinkStat.Relay;
            n["steam"] = NetLinkStat.Steam;
            n["fail"] = NetLinkStat.Fail;
            n["drops"] = NetLinkStat.Drops;
            return n;
        }

        private static void Put(JObject o, string key, object value)
        {
            if (value == null) return;
            string text = value as string;
            if (text != null)
            {
                if (text.Length > 0) o[key] = text;
                return;
            }
            try { o[key] = JToken.FromObject(value); }
            catch (Exception) { }
        }

        private static string Stat(string type, string member)
        {
            try
            {
                Type t = ReflectionUtil.FindType(type);
                if (t == null) return null;
                PropertyInfo p = t.GetProperty(member,
                    BindingFlags.Public | BindingFlags.Static);
                object v = p == null ? null : p.GetValue(null, null);
                return v == null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
            }
            catch (Exception) { return null; }
        }

        // ----------------------------------------------------------- scrubbing

        /// <summary>
        /// 入队前擦掉能定位到人的东西。宁可少一条线索，也不要让玩家的用户名和 IP
        /// 躺在别人的服务器上。
        /// </summary>
        public static string Scrub(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string s = text;

            // Windows / macOS / Linux 的用户目录
            s = Replace(s, @"[A-Za-z]:\\Users\\[^\\/\s]+", "%USERPROFILE%");
            s = Replace(s, @"/Users/[^/\s]+", "/Users/<user>");
            s = Replace(s, @"/home/[^/\s]+", "/home/<user>");

            // IPv4：保留前两段，够定位运营商/地区，不足以定位到机器
            s = Replace(s, @"\b(\d{1,3})\.(\d{1,3})\.\d{1,3}\.\d{1,3}\b", "$1.$2.x.x");

            // Steam64
            s = Replace(s, @"\b7656119\d{10}\b", "steam:<id>");

            // 令牌与房间号：形如 token=abc / code=ABCDEF
            // Key/value secrets. The key must END in a secret word (optionally followed by _suffix
            // segments) so "author=bob" or "passenger=3" stay readable while "access_token=",
            // "password=", "api_key=" and "error_code=" are redacted. Only '=' separates: a
            // colon rule would eat ordinary diagnostics such as "exit code: 1".
            s = Replace(s, @"(?i)\b([A-Za-z0-9_\-]*(?:token|secret|pass(?:word|wd)?|pwd|api[_\-]?key|auth(?:orization|orized)?|code)(?:[_\-][A-Za-z0-9_\-]+)*)=([^\s&;,]+)", "$1=<redacted>");

            // Authorization headers and bearer/basic credentials. The credential must contain a
            // digit or a token symbol so prose like "basic authentication failed" is preserved.
            s = Replace(s, @"(?i)\b(authorization\s*:\s*)(?:bearer|basic)?\s*(?=[A-Za-z0-9._\-+/=]*[0-9._\-+/=])[A-Za-z0-9._\-+/=]{8,}", "$1<redacted>");
            s = Replace(s, @"(?i)\b(bearer|basic)\s+(?=[A-Za-z0-9._\-+/=]*[0-9._\-+/=])[A-Za-z0-9._\-+/=]{8,}", "$1 <redacted>");

            // JWTs (header.payload.signature) survive every key=value rule above
            s = Replace(s, @"\beyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}", "<jwt>");

            return s;
        }

        /// <summary>System.Text.RegularExpressions 只在需要时才载入，省一次程序集绑定。</summary>
        private static string Replace(string input, string pattern, string replacement)
        {
            try
            {
                return System.Text.RegularExpressions.Regex.Replace(
                    input, pattern, replacement);
            }
            catch (Exception) { return input; }
        }

        // -------------------------------------------------------------- flush

        /// <summary>主线程每帧调用；只在到点时做一次工作。</summary>
        public static void Tick()
        {
            bool retryDue;
            lock (Gate)
            {
                if (!_booted || _shuttingDown) return;
                float now = Now();
                retryDue = _retryPending && now >= _nextRetry;
                if (!retryDue && now < _nextFlush) return;
                if (now >= _nextFlush) _nextFlush = now + FlushEvery;
            }
            Flush(retryDue);
        }

        /// <summary>把队列打包上传。force=true 时即使队列小也立即发。</summary>
        public static void Flush(bool force)
        {
            lock (Gate)
            {
                if (!_booted || _shuttingDown) return;
                if (!force && _retryPending && Now() < _nextRetry) return;
                if (!force && Queue.Count < 8 && PendingLocal.Count == 0) return;
                _flushRequested = true;
                _forceRequested |= force;
                RequestPersistenceLocked();
            }
        }

        private static void RequestPersistenceLocked(bool allowDuringShutdown = false)
        {
            if (_shuttingDown && !allowDuringShutdown) return;
            _persistRequested = true;
            if (_diskBusy || _shutdownSnapshotBusy) return;
            _diskBusy = true;
            try
            {
                _diskThread = new Thread(Persist);
                _diskThread.IsBackground = true;
                _diskThread.Start();
            }
            catch (Exception)
            {
                _diskThread = null;
                _diskBusy = false;
            }
        }

        private static void Persist()
        {
            try { PersistLoop(); }
            catch (Exception)
            {
                lock (Gate)
                {
                    _persistRequested = true;
                    _diskBusy = false; _diskThread = null;
                }
            }
        }

        private static void PersistLoop()
        {
            while (true)
            {
                JArray outstanding;
                List<JObject> fresh;
                bool recoverLocal;
                JArray batch = null;
                string body = null;
                lock (Gate)
                {
                    if (!_persistRequested)
                    {
                        _diskBusy = false; _diskThread = null;
                        return;
                    }
                    _persistRequested = false;
                    // Freeze upload ownership before writing; later arrivals wait for another snapshot.
                    if (_flushRequested)
                    {
                        bool force = _forceRequested;
                        _flushRequested = false; _forceRequested = false;
                        if (!_busy && !_shuttingDown && _enabled && Endpoints.Count > 0
                            && Queue.Count > 0 && (force || Queue.Count >= 8))
                        {
                            batch = new JArray();
                            int bytes = 0;
                            for (int i = 0; i < Queue.Count; i++)
                            {
                                JObject ev = Queue[i];
                                int size = Encoding.UTF8.GetByteCount(ev.ToString(Newtonsoft.Json.Formatting.None));
                                if (batch.Count > 0 && bytes + size > MaxBatchBytes) break;
                                if (ev.Parent != null) ev.Remove();
                                batch.Add(ev); bytes += size;
                            }
                            Queue.RemoveRange(0, batch.Count);
                            _inFlight = batch; _busy = true;
                            body = Payload(batch).ToString(Newtonsoft.Json.Formatting.None);
                        }
                        else if (!_enabled || Endpoints.Count == 0)
                        {
                            _retryPending = false; _nextRetry = 0f;
                        }
                    }
                    outstanding = OutstandingLocked();
                    QueueLocalLocked(Queue);
                    if (_inFlight != null) QueueLocalLocked(_inFlight);
                    fresh = new List<JObject>(PendingLocal);
                    recoverLocal = _recoverLocalPending;
                }

                SavePendingFile(LocalPendingPath, new JArray(fresh));
                List<JObject> unwritten = fresh;
                bool checkedLocal = !recoverLocal || TryExcludeWrittenLocal(fresh, out unwritten);
                bool localSaved = checkedLocal && (unwritten.Count == 0
                    || WriteLocal(Payload(new JArray(unwritten)).ToString(Newtonsoft.Json.Formatting.None)));
                SavePending(outstanding);

                JArray remainingLocal = null;
                lock (Gate)
                {
                    if (localSaved)
                    {
                        _recoverLocalPending = false;
                        foreach (JObject ev in fresh)
                        {
                            PendingLocal.Remove(ev);
                            if (Queue.Contains(ev) || InFlightContainsLocked(ev)) LocallyWritten.Add(ev);
                        }
                        remainingLocal = new JArray(PendingLocal);
                    }
                    else if (fresh.Count > 0) _recoverLocalPending = true;
                }
                if (localSaved) SavePendingFile(LocalPendingPath, remainingLocal);
                if (batch == null) continue;
                Thread uploader = null;
                lock (Gate)
                {
                    if (!_shuttingDown)
                    {
                        uploader = new Thread(delegate() { Post(body, batch); });
                        uploader.IsBackground = true;
                        _uploadThread = uploader;
                        try { uploader.Start(); }
                        catch (Exception)
                        {
                            if (ReferenceEquals(_uploadThread, uploader)) _uploadThread = null;
                            uploader = null;
                        }
                    }
                }
                if (uploader == null)
                {
                    CompleteUpload(batch, false);
                    continue;
                }
            }
        }

        private static bool InFlightContainsLocked(JObject ev)
        {
            if (_inFlight == null) return false;
            foreach (JObject sent in _inFlight) if (ReferenceEquals(ev, sent)) return true;
            return false;
        }

        private static void QueueLocalLocked(IEnumerable<JToken> events)
        {
            foreach (JObject ev in events)
                if (!LocallyWritten.Contains(ev) && !PendingLocal.Contains(ev)) PendingLocal.Add(ev);
            while (PendingLocal.Count > MaxQueued) PendingLocal.RemoveAt(0);
        }

        private static JObject Payload(JArray events)
        {
            return new JObject
            {
                ["v"] = ProtoVersion, ["session"] = _session,
                ["env"] = BuildPayloadEnv(), ["events"] = events
            };
        }

        private static void TrimQueueLocked()
        {
            int capacity = Math.Max(0, MaxQueued - (_inFlight == null ? 0 : _inFlight.Count));
            while (Queue.Count > capacity)
            {
                LocallyWritten.Remove(Queue[0]);
                Queue.RemoveAt(0);
            }
        }

        private static JArray OutstandingLocked()
        {
            JArray events = new JArray();
            if (_inFlight != null)
                foreach (JObject ev in _inFlight) events.Add(ev.DeepClone());
            foreach (JObject ev in Queue) events.Add(ev.DeepClone());
            return events;
        }

        private static string PendingPath
        {
            get
            {
                try
                {
                    return string.IsNullOrEmpty(_storageDirectory) ? null
                        : Path.Combine(_storageDirectory, "IFZ.Telemetry.pending.jsonl");
                }
                catch (Exception) { return null; }
            }
        }

        private static string LocalPendingPath
        {
            get
            {
                try
                {
                    return string.IsNullOrEmpty(_storageDirectory) ? null
                        : Path.Combine(_storageDirectory, "IFZ.Telemetry.local.pending.jsonl");
                }
                catch (Exception) { return null; }
            }
        }

        /// <summary>
        /// 把发不出去的事件落到磁盘。没有这一步，断网 / 服务器维护期间的数据
        /// 会在进程退出时静默消失——而那正是最需要排查的时段。
        /// </summary>
        private static void SavePending(JArray events)
        {
            SavePendingFile(PendingPath, events);
        }

        private static void SavePendingFile(string path, JArray events)
        {
            if (path == null) return;
            lock (DiskGate)
            {
                string temporary = path + ".tmp";
                try
                {
                    if (events == null || events.Count == 0)
                    {
                        if (File.Exists(path)) File.Delete(path);
                        return;
                    }
                    // Replace the outstanding snapshot, retaining the newest complete lines.
                    var lines = new List<string>();
                    int bytes = 0;
                    for (int i = events.Count - 1; i >= 0 && lines.Count < MaxQueued; i--)
                    {
                        string line = events[i].ToString(Newtonsoft.Json.Formatting.None);
                        int size = Encoding.UTF8.GetByteCount(line) + 1;
                        if (size > MaxPendingBytes) continue;
                        if (bytes + size > MaxPendingBytes) break;
                        lines.Add(line); bytes += size;
                    }
                    StringBuilder sb = new StringBuilder();
                    for (int i = lines.Count - 1; i >= 0; i--) sb.Append(lines[i]).Append('\n');
                    File.WriteAllText(temporary, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(temporary, path, null);
                    else File.Move(temporary, path);
                }
                catch (Exception)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception) { }
                }
            }
        }

        /// <summary>把上次没收到的补回队列最前面，让它们先发。</summary>
        private static void LoadPending()
        {
            List<JObject> local = ReadPendingFile(LocalPendingPath);
            List<JObject> upload = ReadPendingFile(PendingPath);
            lock (Gate)
            {
                QueueLocalLocked(local);
                // Upload retries may already exist in the local log even when local cleanup completed.
                _recoverLocalPending |= local.Count > 0 || upload.Count > 0;
                bool[] matched = new bool[local.Count];
                for (int i = 0; i < upload.Count; i++)
                {
                    // Each occurrence is distinct, even when its JSON value is identical.
                    for (int j = 0; j < local.Count; j++)
                        if (!matched[j] && JToken.DeepEquals(upload[i], local[j]))
                        {
                            matched[j] = true; upload[i] = local[j]; break;
                        }
                }
                Queue.InsertRange(0, upload);
                while (Queue.Count > MaxQueued) Queue.RemoveAt(Queue.Count - 1);
                QueueLocalLocked(Queue);
                if (upload.Count > 0)
                {
                    _retryPending = true;
                    _nextRetry = 0f;      // 启动后立刻尝试补传
                }
            }
        }

        private static List<JObject> ReadPendingFile(string path)
        {
            var events = new List<JObject>();
            if (path == null) return events;
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    int length = (int)Math.Min(file.Length, MaxPendingBytes);
                    bool partial = file.Length > length;
                    if (partial) file.Seek(-length, SeekOrigin.End);
                    byte[] data = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int n = file.Read(data, read, length - read);
                        if (n == 0) break;
                        read += n;
                    }
                    using (var reader = new StreamReader(new MemoryStream(data, 0, read), Encoding.UTF8))
                    {
                        if (partial) reader.ReadLine();
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            try { events.Add(JObject.Parse(line)); }
                            catch (Exception) { }
                            if (events.Count > MaxQueued) events.RemoveAt(0);
                        }
                    }
                }
            }
            catch (Exception) { }
            return events;
        }

        private static bool TryExcludeWrittenLocal(List<JObject> pending, out List<JObject> unwritten)
        {
            unwritten = pending;
            var targets = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (JObject ev in pending)
            {
                string id = EventId(ev);
                if (id != null) targets[id] = ev;
            }
            if (targets.Count == 0) return true;
            if (string.IsNullOrEmpty(_storageDirectory)) return false;
            string path = Path.Combine(_storageDirectory, "IFZ.Telemetry.jsonl");
            var recorded = new HashSet<string>(StringComparer.Ordinal);
            lock (DiskGate)
            {
                if (!ReadRecordedLocal(path, targets, recorded)) return false;
                if (recorded.Count != targets.Count
                    && !ReadRecordedLocal(path + ".1", targets, recorded)) return false;
            }
            if (recorded.Count == 0) return true;
            unwritten = new List<JObject>();
            foreach (JObject ev in pending)
            {
                string id = EventId(ev);
                if (id == null || !recorded.Contains(id)) unwritten.Add(ev);
            }
            return true;
        }

        private static string EventId(JObject ev)
        {
            JToken token = ev["id"];
            if (token == null || token.Type != JTokenType.String) return null;
            string id = (string)token;
            return string.IsNullOrEmpty(id) || id.Length > 64 ? null : id;
        }

        private static bool ReadRecordedLocal(string path, Dictionary<string, JObject> targets, HashSet<string> recorded)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    // Recovery only: at most 2.5 MiB per retained log, never an unbounded history scan.
                    int length = (int)Math.Min(file.Length, MaxFileBytes + MaxPendingBytes);
                    bool partial = file.Length > length;
                    if (partial) file.Seek(-length, SeekOrigin.End);
                    byte[] data = new byte[length];
                    int read = 0;
                    while (read < length)
                    {
                        int n = file.Read(data, read, length - read);
                        if (n == 0) break;
                        read += n;
                    }
                    using (var reader = new StreamReader(new MemoryStream(data, 0, read), Encoding.UTF8))
                    {
                        if (partial) reader.ReadLine();
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            try
                            {
                                JArray events = JObject.Parse(line)["events"] as JArray;
                                if (events == null) continue;
                                foreach (JToken token in events)
                                {
                                    JObject ev = token as JObject;
                                    if (ev == null) continue;
                                    string id = EventId(ev); JObject target;
                                    if (id != null && targets.TryGetValue(id, out target) && JToken.DeepEquals(ev, target)) recorded.Add(id);
                                }
                            }
                            catch (Exception) { }
                        }
                    }
                }
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception) { return false; }
        }

        /// <summary>本地留一份：上传失败或服务器挂了，玩家还能把文件发过来。</summary>
        private static bool WriteLocal(string body)
        {
            lock (DiskGate)
            {
                try
                {
                    if (string.IsNullOrEmpty(_storageDirectory)) return false;
                    string path = Path.Combine(_storageDirectory, "IFZ.Telemetry.jsonl");
                    FileInfo fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxFileBytes)
                    {
                        string backup = path + ".1";
                        if (File.Exists(backup)) File.Replace(path, backup, null);
                        else File.Move(path, backup);
                    }
                    using (FileStream file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
                    {
                        if (file.Length > 0)
                        {
                            file.Seek(-1, SeekOrigin.End);
                            int last = file.ReadByte();
                            // A previous interrupted append must not swallow the next complete JSON line.
                            if (last != '\n' && last != '\r')
                            {
                                byte[] separator = Encoding.UTF8.GetBytes(Environment.NewLine);
                                file.Write(separator, 0, separator.Length);
                            }
                        }
                        byte[] record = Encoding.UTF8.GetBytes(body + Environment.NewLine);
                        file.Write(record, 0, record.Length);
                    }
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        private static void Post(string body, JArray batch)
        {
            // 逐台尝试：只要有一台收下就行。全部失败才计入失败次数，
            // 下一次 Flush 会把没发出去的队列继续带着。
            bool success = false;
            try
            {
                string[] targets;
                lock (Gate) targets = Endpoints.ToArray();
                for (int i = 0; i < targets.Length; i++)
                {
                    HttpWebRequest request = PrepareUploadRequest(targets[i]);
                    if (request != null && SendTo(request, body))
                    {
                        success = true;
                        break;
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                // 复位必须在最外层：放在内层会让「成功」那条路径永远不解锁，
                // 之后所有上传都会被 _busy 挡住，等于遥测静默死亡。
                CompleteUpload(batch, success);
                lock (Gate)
                    if (ReferenceEquals(_uploadThread, Thread.CurrentThread)) _uploadThread = null;
            }
        }

        private static void CompleteUpload(JArray batch, bool success)
        {
            JArray shutdownSnapshot = null;
            bool idle = false;
            lock (Gate)
            {
                if (ReferenceEquals(_inFlight, batch)) _inFlight = null;
                if (success)
                {
                    foreach (JObject ev in batch) LocallyWritten.Remove(ev);
                    _retryPending = false;
                    _retryStep = 0;
                    _nextRetry = 0f;
                }
                else
                {
                    Interlocked.Increment(ref _uploadFails);
                    for (int i = batch.Count - 1; i >= 0; i--)
                    {
                        JObject ev = (JObject)batch[i];
                        if (!Queue.Contains(ev)) Queue.Insert(0, ev);
                    }
                    TrimQueueLocked();
                    _retryPending = true;
                    _nextRetry = Now() + RetryDelays[Math.Min(_retryStep, RetryDelays.Length - 1)];
                    if (_retryStep < RetryDelays.Length) _retryStep++;
                }
                if (_shuttingDown)
                {
                    // Shutdown may already have stopped the disk worker. Reuse that
                    // worker when it is still draining; otherwise update the durable
                    // snapshot synchronously instead of starting a thread after quit.
                    if (_diskBusy)
                    {
                        _persistRequested = true;
                        idle = true;
                    }
                    else
                    {
                        _shutdownSnapshotBusy = true;
                        shutdownSnapshot = OutstandingLocked();
                    }
                }
                else
                {
                    RequestPersistenceLocked();
                    idle = true;
                }
                if (idle) _busy = false;
            }
            if (shutdownSnapshot == null) return;
            try { SavePending(shutdownSnapshot); }
            finally
            {
                lock (Gate)
                {
                    _shutdownSnapshotBusy = false;
                    _busy = false;
                    // A hot re-enable can arrive while the final snapshot is being
                    // replaced. Start its persistence only after this writer is done.
                    if (!_shuttingDown) RequestPersistenceLocked();
                }
            }
        }

        private static HttpWebRequest PrepareUploadRequest(string endpoint)
        {
            lock (Gate)
            {
                if (!_enabled || _shuttingDown || !Endpoints.Contains(endpoint)) return null;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(
                    endpoint + "/api/telemetry");
                request.Method = "POST";
                request.ContentType = "application/json; charset=utf-8";
                request.UserAgent = "IFZ.ModPack/" + ModPackInfo.Version;
                request.Timeout = 8000;
                request.ReadWriteTimeout = 8000;
                _activeUploadRequest = request;
                return request;
            }
        }

        private static bool SendTo(HttpWebRequest req, string body)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    using (StreamReader sr = new StreamReader(
                        resp.GetResponseStream(), Encoding.UTF8))
                        sr.ReadToEnd();
                }
                int fails = Interlocked.Exchange(ref _uploadFails, 0);
                if (fails > 0) WarnOnce("telemetry.upload-recovered", "上传恢复，之前失败 " + fails + " 次");
                return true;
            }
            catch (Exception)
            {
                // 单台失败不算失败：换下一台。这里绝不能写 ModPackLog——
                // Warn 会转发成遥测事件，下次又失败就成了自己喂自己。
                return false;
            }
            finally
            {
                lock (Gate)
                    if (ReferenceEquals(_activeUploadRequest, req)) _activeUploadRequest = null;
            }
        }
    }

    /// <summary>链路计数，给环境快照用。分开累加是为了能回答「到底走的哪条路」。</summary>
    public static class NetLinkStat
    {
        public static int Epoch, Direct, Relay, Steam, Fail, Drops;

        public static void Reset() { Epoch++; Direct = Relay = Steam = Fail = Drops = 0; }
    }
}
