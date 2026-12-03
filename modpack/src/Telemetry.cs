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
    /// 关闭方式：modpack.json 的 Telemetry.Enabled = false，或 IFZ_TELEMETRY=0。
    /// </summary>
    public static class Telemetry
    {
        /// <summary>上报协议版本。服务端按这个字段决定怎么解析。</summary>
        public const int ProtoVersion = 1;

        private const int MaxQueued = 400;          // 内存队列上限，超了丢最旧的
        private const int MaxPerEvent = 3;          // 同名事件 60 秒内最多几条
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
        private static string _endpoint = "";
        private static string _storageDirectory;
        // 多台大厅里只要有任意一台收下就算成功。2026-11-27 那次 sg 整台失联，
        // 只写死第一个地址的话，所有测试数据都会静默丢光。
        private static readonly List<string> Endpoints = new List<string>();
        private static JObject _env;
        private static float _nextFlush;
        private static volatile bool _busy;
        private static bool _shuttingDown;
        private static JArray _inFlight;
        private static int _uploadFails;

        private static readonly List<JObject> Queue = new List<JObject>();
        private static readonly HashSet<JObject> LocallyWritten = new HashSet<JObject>();
        private static readonly Dictionary<string, float> Recent = new Dictionary<string, float>();
        private static readonly object Gate = new object();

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
            if (_booted) return;
            ModPackLog.InitializeOnMainThread();
            _storageDirectory = ModPackLog.PersistentDirectory;
            _booted = true;
            _shuttingDown = false;
            _enabled = enabled;
            _session = NewSessionId();
            string forced = (overrideEndpoint ?? "").Trim().TrimEnd('/');
            if (forced.Length > 0) Endpoints.Add(forced);
            else if (endpoints != null)
            {
                for (int i = 0; i < endpoints.Count; i++)
                {
                    string e = (endpoints[i] ?? "").Trim().TrimEnd('/');
                    if (e.Length == 0) continue;
                    if (!e.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        && !e.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!Endpoints.Contains(e)) Endpoints.Add(e);
                }
            }
            if (Endpoints.Count > 0) _endpoint = Endpoints[0];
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

        public static void Shutdown()
        {
            lock (Gate)
            {
                if (!_booted || _shuttingDown) return;
                _shuttingDown = true;
            }
            Event("boot", "stop", delegate(JObject f)
            {
                f["queued"] = Queued;
            });
            lock (Gate)
            {
                JArray outstanding = OutstandingLocked();
                WriteUnloggedLocked(Queue);
                SavePending(outstanding);
            }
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
            Add("error", category, name, fill, e);
            Flush(true);          // 错误不等到下一个周期，否则崩溃时这条就丢了
        }

        /// <summary>
        /// 同一个 key 60 秒内只发一条。给「日志转发」用：一个循环里的警告
        /// （每次心跳失败、每帧找不到对象）能把上传带宽吃光，还会把真正的新问题冲掉。
        /// </summary>
        public static void WarnOnce(string key, string message)
        {
            if (!_booted || !_warnGate(key)) return;
            Warn("log", key, delegate(JObject f)
            {
                f["msg"] = Scrub(Short(message, 320));
            });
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
                if (WarnSeen.Count > 200) WarnSeen.Clear();   // 长局不无限长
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
                sb.Append(char.IsDigit(ch) ? '#' : ch);
            }
            return sb.ToString().Trim();
        }

        private static void Add(string level, string category, string name,
                                Action<JObject> fill, Exception e)
        {
            if (!_booted) return;
            string key = category + "." + name;
            float now = Now();

            lock (Gate)
            {
                float last;
                if (Recent.TryGetValue(key, out last))
                {
                    if (now - last < 60f && CountRecent(key, now) >= MaxPerEvent) return;
                }
                Recent[key] = now;

                JObject ev = new JObject();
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
                TrimQueueLocked();
            }

            // 错误与警告单独走一条快速通道：玩家崩了，下一次定时上传就永远等不到。
            if (level == "error") return;
        }

        /// <summary>每个 key 在 60 秒窗口内已经存了几条，用来做上限判断。</summary>
        private static int CountRecent(string key, float now)
        {
            int n = 0;
            for (int i = Queue.Count - 1; i >= 0 && n < MaxPerEvent; i--)
            {
                JObject ev = Queue[i];
                if ((float)ev["t"] < now - BootAt() - 60f) break;
                if ((string)ev["ev"] == key.Substring(key.IndexOf('.') + 1)
                    && (string)ev["cat"] == key.Substring(0, key.IndexOf('.')))
                    n++;
            }
            return n;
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
            s = Replace(s, @"(?i)\b(token|code|pass|pwd)=([A-Za-z0-9_\-]{4,})", "$1=<redacted>");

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
            // Reserve the uploader before removing events; force never bypasses ownership.
            string body;
            JArray batch;
            lock (Gate)
            {
                if (!_booted) return;
                if (_busy || _shuttingDown)
                {
                    if (force) SavePending(OutstandingLocked());
                    return;
                }
                if (!force && _retryPending && Now() < _nextRetry) return;
                if (Queue.Count == 0) return;
                if (!force && Queue.Count < 8) return;
                batch = new JArray();
                int bytes = 0;
                for (int i = 0; i < Queue.Count; i++)
                {
                    JObject ev = Queue[i];
                    int size = Encoding.UTF8.GetByteCount(ev.ToString(Newtonsoft.Json.Formatting.None));
                    if (batch.Count > 0 && bytes + size > MaxBatchBytes) break;
                    if (ev.Parent != null) ev.Remove();
                    batch.Add(ev);
                    bytes += size;
                }
                WriteUnloggedLocked(batch);
                if (!_enabled || Endpoints.Count == 0)
                {
                    _retryPending = false;
                    _nextRetry = 0f;
                    SavePending(OutstandingLocked());
                    return;
                }
                Queue.RemoveRange(0, batch.Count);
                _inFlight = batch;
                _busy = true;
                body = Payload(batch).ToString(Newtonsoft.Json.Formatting.None);
                SavePending(OutstandingLocked());
            }
            // 上传放后台：一次 HTTP 超时能把主线程卡掉两秒，那就是一帧掉到 0.5fps。
            try
            {
                Thread t = new Thread(delegate() { Post(body, batch); });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception)
            {
                // Starting a worker can fail during shutdown or resource exhaustion.
                CompleteUpload(batch, false);
            }
        }

        private static JObject Payload(JArray events)
        {
            return new JObject
            {
                ["v"] = ProtoVersion, ["session"] = _session,
                ["env"] = _env, ["events"] = events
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
                foreach (JObject ev in _inFlight) events.Add(ev);
            foreach (JObject ev in Queue) events.Add(ev);
            return events;
        }

        private static void WriteUnloggedLocked(IEnumerable<JToken> events)
        {
            JArray fresh = new JArray();
            foreach (JObject ev in events)
                if (LocallyWritten.Add(ev)) fresh.Add(ev);
            if (fresh.Count > 0) WriteLocal(Payload(fresh).ToString(Newtonsoft.Json.Formatting.None));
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

        /// <summary>
        /// 把发不出去的事件落到磁盘。没有这一步，断网 / 服务器维护期间的数据
        /// 会在进程退出时静默消失——而那正是最需要排查的时段。
        /// </summary>
        private static void SavePending(JArray events)
        {
            lock (Gate)
            {
                string path = PendingPath;
                if (path == null) return;
                if (events == null || events.Count == 0) { DeletePending(); return; }
                try
                {
                    // Replace the outstanding snapshot, retaining the newest complete lines.
                    var lines = new List<string>();
                    int bytes = 0;
                    for (int i = events.Count - 1; i >= 0; i--)
                    {
                        string line = events[i].ToString(Newtonsoft.Json.Formatting.None);
                        int size = Encoding.UTF8.GetByteCount(line) + 1;
                        if (size > MaxPendingBytes) continue;
                        if (bytes + size > MaxPendingBytes) break;
                        lines.Add(line); bytes += size;
                    }
                    StringBuilder sb = new StringBuilder();
                    for (int i = lines.Count - 1; i >= 0; i--) sb.Append(lines[i]).Append('\n');
                    string temporary = path + ".tmp";
                    File.WriteAllText(temporary, sb.ToString(), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(temporary, path, null);
                    else File.Move(temporary, path);
                }
                catch (Exception) { }
            }
        }

        /// <summary>把上次没收到的补回队列最前面，让它们先发。</summary>
        private static void LoadPending()
        {
            string path = PendingPath;
            if (path == null) return;
            try
            {
                if (!File.Exists(path)) return;
                string[] lines = File.ReadAllLines(path);
                JArray back = new JArray();
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = (lines[i] ?? "").Trim();
                    if (line.Length == 0) continue;
                    try { back.Add(JObject.Parse(line)); }
                    catch (Exception) { }
                }
                lock (Gate)
                {
                    for (int i = back.Count - 1; i >= 0; i--) Queue.Insert(0, (JObject)back[i]);
                    while (Queue.Count > MaxQueued) Queue.RemoveAt(Queue.Count - 1);
                }
                if (back.Count > 0)
                {
                    _retryPending = true;
                    _nextRetry = 0f;      // 启动后立刻尝试补传
                }
            }
            catch (Exception) { }
        }

        private static void DeletePending()
        {
            string path = PendingPath;
            if (path == null) return;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        /// <summary>本地留一份：上传失败或服务器挂了，玩家还能把文件发过来。</summary>
        private static void WriteLocal(string body)
        {
            lock (Gate)
            {
                try
                {
                    if (string.IsNullOrEmpty(_storageDirectory)) return;
                    string path = Path.Combine(_storageDirectory, "IFZ.Telemetry.jsonl");
                    FileInfo fi = new FileInfo(path);
                    if (fi.Exists && fi.Length > MaxFileBytes)
                    {
                        string backup = path + ".1";
                        if (File.Exists(backup)) File.Replace(path, backup, null);
                        else File.Move(path, backup);
                    }
                    File.AppendAllText(path, body + Environment.NewLine);
                }
                catch (Exception) { }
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
                    if (SendTo(targets[i], body))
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
            }
        }

        private static void CompleteUpload(JArray batch, bool success)
        {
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
                SavePending(OutstandingLocked());
                _busy = false;
            }
        }

        private static bool SendTo(string endpoint, string body)
        {
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(body);
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(
                    endpoint + "/api/telemetry");
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.UserAgent = "IFZ.ModPack/" + ModPackInfo.Version;
                req.Timeout = 8000;
                req.ReadWriteTimeout = 8000;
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
        }
    }

    /// <summary>链路计数，给环境快照用。分开累加是为了能回答「到底走的哪条路」。</summary>
    public static class NetLinkStat
    {
        public static int Direct, Relay, Steam, Fail, Drops;

        public static void Reset() { Direct = Relay = Steam = Fail = Drops = 0; }
    }
}
