using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Cache;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace IFZ.ModPack
{
    /// <summary>
    /// 自动检查更新：主菜单里向 GitHub Releases 问一次「最新版是什么」，比当前版本新就
    /// 用游戏自己的弹窗问玩家要不要下。下载、校验、落盘都在后台线程做，主线程只负责
    /// 弹窗。
    ///
    /// 为什么不能在游戏里直接替换：DLL 已经被 Mono 加载并锁住，进程活着就写不进去。
    /// 所以下载完只做「装好一半」——把新 DLL 放进 IFZ.ModPack/update/staged，再生成一个
    /// 等到进程退出后才 copy 的批处理。玩家退出游戏的那一刻文件被替换，下次启动生效。
    ///
    /// 安全边界：
    ///   · 只走 https，且只认 GitHub 的几个下载域名（含重定向，最多 3 跳）；
    ///   · 只从压缩包里取 IFZ.ModPack.dll 这一个条目，名字必须精确匹配；
    ///   · 落盘后用 AssemblyName.GetAssemblyName 验一遍程序集名，不是我们的就丢弃；
    ///   · 下载内容永远不执行，只被 copy。
    /// </summary>
    public static class AutoUpdate
    {
        private const string DllName = "IFZ.ModPack.dll";
        private const string ScriptName = "apply-update.cmd";
        private const string TargetName = "target.txt";
        private const string SkipFile = "skipped.txt";
        private const long MaxDownloadBytes = 24L * 1024 * 1024;
        private const long MaxDllBytes = 8L * 1024 * 1024;
        private static readonly KeyValuePair<string, string>[] NativePayloads =
        {
            new KeyValuePair<string, string>("datachannel.dll",
                "2c80edaf1900e09d62a8cc71c5495f91c2a2b4606565a49b4c0c248ddf5bf2bc"),
            new KeyValuePair<string, string>("msvcp140.dll",
                "0f885b509a685d2bbfa652fed26b5fb31d88fbdab0a978c641d1c7b8aa460aa9"),
            new KeyValuePair<string, string>("vcruntime140.dll",
                "d5e4d9a3e835fa679450145d6a7d94e36573a509317111904d9b3712c30d9066"),
            new KeyValuePair<string, string>("vcruntime140_1.dll",
                "1f2d41c4aa5db0bc33ebf7b66d72943a817d7ce6cbe880502a9403823633093f")
        };
        /// <summary>批处理每 3 秒试一次，最长等 6 小时；玩家开着游戏挂机也不会白丢。</summary>
        private const int ScriptRetries = 7200;

        /// <summary>
        /// 下载链路会经过的域名，逐个列出来而不是后缀匹配——"*.githubusercontent.com"
        /// 会让任何人的 pages 站点都能塞一个 DLL 进来。2026-11 实测：附件地址是
        /// github.com/releases/download/…，302 到 release-assets.githubusercontent.com。
        /// </summary>
        private static readonly string[] DownloadHosts =
        {
            "github.com",
            "api.github.com",
            "objects.githubusercontent.com",          // 老式附件跳转
            "release-assets.githubusercontent.com",   // 2025 起的附件跳转，实测走这个
            "codeload.github.com",
            "raw.githubusercontent.com"
        };

        private static readonly object Gate = new object();
        private static int _generation;
        private static volatile bool _enabled = true;
        private static string _repo = "ruoxinzhi/ifz-modpack";
        private static float _delay = 6f;

        private static volatile bool _booted;       // 配置读过才允许联网，别在默认值上偷偷发请求
        private static float _elapsed;
        private static bool _checked;      // 这次启动是否已经问过服务器
        private static volatile int _state;         // 0 空闲 1 待询问 2 下载中 3 已就绪 4 失败
        private static bool _offerTried;   // 这一轮主菜单里已经问过（或问不出来）
        private static bool _gameTold;     // 游戏里那一行提示只提一次
        private static bool _wasInGame;    // 上一帧是否在一局里，用来认「刚回到主菜单」
        private static bool _notified;     // 结果已经告知
        private static bool _playerAsked;  // 玩家点过「现在下载」：失败必须告诉他
        private static bool _cleaned;      // 退出收尾只做一次，热重载不能删掉已下载的包
        private static int _busy;          // 后台线程互斥
        private static Thread _workerThread;
        internal static Func<string> ActiveAssemblyLocation = delegate
        { return typeof(ModPackInfo).Assembly.Location; };
        private static string _remote = "";
        private static string _assetName = "";
        private static string _assetUrl = "";
        private static string _error = "";
        private static long _bytes;
        private static HttpWebRequest _activeRequest;

        private sealed class Work
        {
            internal int Generation;
            internal string Repo, Remote, AssetName, AssetUrl, Directory, InstallTarget;
            internal long Bytes;
        }

        /// <summary>发现新版但玩家正在玩：这只是通知，不是问题，占 HUD 一行就够。</summary>
        private const float TellSeconds = 20f;

        /// <summary>
        /// 一行状态，进 ready 行。更新器是「静默失败」的典型：没开、网不通、被跳过，
        /// 表现都是「什么也没发生」，只有这一行能回答它到底在不在。
        /// </summary>
        public static string Status
        {
            get
            {
                if (!_booted || !_enabled) return "未启用";
                switch (_state)
                {
                    case 1: return "有新版 v" + _remote;
                    case 2: return "正在下载 v" + _remote;
                    case 3: return "v" + _remote + " 已就绪，退出后安装";
                    case 4: return "检查失败：" + _error;
                    default: return _checked ? "已是最新" : "待检查";
                }
            }
        }

        public static void Boot(UpdateSection cfg)
        {
            UpdateSection c = cfg ?? new UpdateSection();
            bool changed;
            lock (Gate)
            {
                string repo = string.IsNullOrEmpty(c.Repo) ? _repo : c.Repo.Trim();
                changed = !_booted || _enabled != c.Enabled || !string.Equals(repo, _repo, StringComparison.Ordinal);
                if (changed) RetireWork();
                _enabled = c.Enabled;
                _repo = repo;
                _delay = c.DelaySeconds > 0f ? c.DelaySeconds : 0f;
                _booted = true;
            }
            if (changed) DecisionPanel.RemoveByIdPrefix("update_");
            CleanupPreviousRun();
        }

        /// <summary>mod 整个被关掉时调用：之后不再发任何请求。</summary>
        public static void Disable()
        {
            Thread worker;
            lock (Gate)
            {
                RetireWork();
                _enabled = false;
                _booted = false;
                worker = _workerThread;
            }
            if (worker != null && worker != Thread.CurrentThread) worker.Join(500);
            DecisionPanel.RemoveByIdPrefix("update_");
        }

        private static void RetireWork()
        {
            _generation++;
            HttpWebRequest request = _activeRequest;
            _activeRequest = null;
            if (request != null)
                try { request.Abort(); }
                catch (Exception) { }
            _elapsed = 0f; _checked = false; _offerTried = false;
            _gameTold = false; _notified = false; _playerAsked = false;
            _error = "";
            // A successfully launched installer already owns the ready package.
            if (_state != 3) _state = 0;
        }

        private static bool Current(Work work)
        { return _booted && _enabled && work.Generation == _generation; }

        private static void RequireCurrent(Work work)
        { lock (Gate) if (!Current(work)) throw new OperationCanceledException(); }

        private static void TrackRequest(Work work, HttpWebRequest request)
        {
            lock (Gate)
            {
                if (!Current(work))
                {
                    try { request.Abort(); } catch (Exception) { }
                    throw new OperationCanceledException();
                }
                _activeRequest = request;
            }
        }

        private static void UntrackRequest(HttpWebRequest request)
        {
            lock (Gate)
                if (ReferenceEquals(_activeRequest, request)) _activeRequest = null;
        }

        private static Work CaptureWork()
        {
            return new Work { Generation = _generation, Repo = _repo, Remote = _remote,
                AssetName = _assetName, AssetUrl = _assetUrl, Directory = UpdateDir() };
        }

        /// <summary>
        /// 从一局回到主菜单时清掉一次性状态，延迟过后重新查一次。下载中、已下载待装
        /// 这两种状态直接跳过：staged 里那份已经校验好了，重查只会让它再问一遍、
        /// 再下一遍，而玩家退出时本来就会装上。
        /// </summary>
        public static void Reset()
        {
            if (!CanRearm(_state)) return;
            _elapsed = 0f;
            _checked = false;
            _offerTried = false;
            _gameTold = false;
            _notified = false;
            _state = 0;
            _error = "";
        }

        /// <summary>
        /// 下载中（2）和已下载待装（3）不能被重新武装：前者会叠出第二个下载线程，
        /// 后者会重新问一遍、再下一遍，而 staged 里那一份已经校验好了。
        /// </summary>
        internal static bool CanRearm(int state)
        {
            return state != 2 && state != 3;
        }

        /// <summary>
        /// 上一次退出时的收尾。替换脚本只有两种结果：装上了（staged 已被删掉）或者
        /// 等到超时放弃（staged 还在）。后者不能留着——能安装的时机已经过去，下一次
        /// 检查会重新下载当时的最新版，而不是把一个几周前的旧包偷偷换上。
        /// </summary>
        private static void CleanupPreviousRun()
        {
            // 只在进程起来时做一次：Reload 也会走到 Boot，把刚下好的暂存包删掉，
            // 玩家就会看到「已就绪」而退出时什么也没装上。
            if (_cleaned) return;
            _cleaned = true;
            try
            {
                string dir = UpdateDir();
                string result = Path.Combine(dir, "last-result.txt");
                if (File.Exists(result))
                {
                    string text = File.ReadAllText(result).Trim();
                    if (text.StartsWith("ok", StringComparison.Ordinal))
                        ModPackLog.Info("update: 上次退出时已装好新版本");
                    else
                        ModPackLog.Warn("update: 上次退出时没装成（" + Telemetry.Short(text, 60)
                                        + "），这次重新检查");
                    TryDelete(result);
                }
                string staged = Path.Combine(dir, "staged", DllName);
                string nativeStage = Path.Combine(dir, "staged", "native", "win-x64");
                bool leftover = File.Exists(staged);
                for (int i = 0; i < NativePayloads.Length; i++)
                    leftover |= File.Exists(Path.Combine(nativeStage, NativePayloads[i].Key));
                if (leftover)
                {
                    ModPackLog.Warn("update: 丢掉上次没装上的暂存包");
                    TryDeleteStaged(dir);
                }
            }
            catch (Exception e) { ModPackLog.VerboseInfo("update cleanup: " + e.Message); }
        }

        /// <summary>主线程每帧调用。廉价：多数帧只累加一个 float。</summary>
        public static void Tick()
        {
            if (!_booted || !_enabled) return;

            // GameStarted() 是一次反射静态字段读，一帧只取一次，下面各分支共用。
            bool inGame = ModPackRunner.GameStarted();
            if (!inGame && !NativeMount.MainMenuActive())
            {
                DecisionPanel.RemoveByIdPrefix("update_");
                _offerTried = false;
                return;
            }
            if (inGame)
            {
                if (!_wasInGame) DecisionPanel.RemoveByIdPrefix("update_");
                _wasInGame = true;
            }
            else if (_wasInGame)
            {
                // 从一局退回来：重新武装，delay 过后再问一次 GitHub。玩家不重启游戏
                // 连着打好几局，主菜单里也该看到这期间发出去的新版本。
                _wasInGame = false;
                Reset();
            }

            if (!_checked)
            {
                // 只在主菜单检查：游戏里弹更新框既打断节奏，也可能在尸潮中间被忽略。
                if (inGame) return;
                _elapsed += Time.unscaledDeltaTime;
                // 起点是主菜单真正建好的那一刻。从进程起来算的话，慢启动时的「6 秒」
                // 还停在 loading 屏上，弹窗玩家看不见，场景一重建还会把它吞掉。
                float waited = MenuInject.MenuAwakeAt > 0f
                    ? Time.unscaledTime - MenuInject.MenuAwakeAt
                    : _elapsed;
                if (waited < _delay) return;
                StartCheck();
                return;
            }
            if (_state == 1)
            {
                // 玩家没等提示就开打了：算这一轮问过，回到主菜单时再问。
                // 一个没有期限的问题带进游戏，会把后面真正的诉求堵在队列里。
                if (inGame)
                {
                    _offerTried = false;
                    if (!_gameTold)
                    {
                        _gameTold = true;
                        ModPackHud.SetStatus("有新版本 v" + _remote + " · 回主菜单再更新", TellSeconds);
                    }
                    return;
                }
                _gameTold = false;
                if (_offerTried) return;
                // 隐私说明还开着就等它收起来：主菜单里两个弹窗叠在一起，玩家只会点掉上面那个。
                if (TelemetryNotice.Pending) return;
                _offerTried = true;
                if (!DecisionPanel.NativeReady)
                {
                    // 只记一次：BindPopup 会放弃重试，这里再逐帧刷就成噪音了。
                    ModPackLog.Warn("update: 决策弹窗不可用，这次的更新提示跳过");
                    return;
                }
                Offer();
            }
            else if (_state == 3 && !_notified)
            {
                // 下载完成不是问题，是一句通知：玩家在游戏里就别打断他，
                // 反正退出时会装好，下次启动自然就是新版。
                _notified = true;
                if (inGame)
                {
                    ModPackHud.SetStatus("v" + _remote + " 已下载 · 退出游戏后自动安装", TellSeconds);
                    return;
                }
                if (!CanPrompt())
                {
                    ModPackLog.Info("update: v" + _remote + " 已就绪，退出后安装");
                    return;
                }
                NotifyStaged();
            }
            else if (_state == 4 && !_notified)
            {
                _notified = true;
                NotifyFailed();
            }
        }

        /// <summary>
        /// 主菜单里没有 HUD 画布，唯一能显示问题的就是游戏自己的弹窗。弹不出来就
        /// 别假装问过了——玩家看不到的问题不会消失，只会一直占着队列。
        /// </summary>
        private static bool CanPrompt()
        {
            if (TelemetryNotice.Pending) return false;   // 隐私说明还开着，别盖上去
            return DecisionPanel.NativeReady;
        }

        // --------------------------------------------------------------- check

        private static void StartCheck()
        {
            lock (Gate)
            {
                if (!_booted || !_enabled || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
                try
                {
                    Work work = CaptureWork();
                    _checked = true;
                    Thread t = new Thread(delegate() { CheckWorker(work); });
                    t.IsBackground = true;
                    t.Name = "IFZ.UpdateCheck";
                    _workerThread = t;
                    t.Start();
                }
                catch (Exception e)
                {
                    _checked = false;
                    _workerThread = null;
                    Interlocked.Exchange(ref _busy, 0);
                    ModPackLog.VerboseInfo("update check could not start: " + e.Message);
                }
            }
        }

        private static void CheckWorker(Work work)
        {
            try
            {
                RequireCurrent(work);
                string url = "https://api.github.com/repos/" + work.Repo + "/releases/latest";
                JObject release = JObject.Parse(HttpGetJson(url, 8000, work));
                RequireCurrent(work);
                string tag = (string)release["tag_name"];
                if (string.IsNullOrEmpty(tag)) throw new InvalidOperationException("release 没有 tag_name");
                bool pre = release["prerelease"] != null && (bool)release["prerelease"];
                if (pre)
                {
                    ModPackLog.Info("update: 最新 release 是预发布，跳过");
                    return;
                }
                string remote = NormalizeVersion(tag);
                if (!IsNewer(ModPackInfo.Version, remote))
                {
                    Telemetry.Event("update", "current", delegate(JObject f) { f["v"] = remote; });
                    return;
                }
                if (IsSkipped(remote, work.Directory))
                {
                    ModPackLog.Info("update: v" + remote + " 被玩家跳过，本次不再询问");
                    return;
                }
                JArray assets = release["assets"] as JArray;
                string assetName, assetUrl;
                if (!PickAsset(assets, out assetName, out assetUrl, remote))
                {
                    ModPackLog.Warn("update: v" + remote + " 没有可下载的附件");
                    return;
                }
                lock (Gate)
                {
                    if (!Current(work)) return;
                    _remote = remote; _assetName = assetName; _assetUrl = assetUrl;
                    _state = 1;
                }
                Telemetry.Event("update", "found", delegate(JObject f)
                {
                    f["from"] = ModPackInfo.Version;
                    f["to"] = remote;
                });
                ModPackLog.Info("update: 发现 v" + remote + "（当前 " + ModPackInfo.Version + "）");
            }
            catch (Exception e)
            {
                lock (Gate)
                {
                    if (!Current(work)) return;
                    TryDeleteStaged(work.Directory);
                    _error = ModPackLog.Detail(e);
                    _state = 4;
                }
                ModPackLog.VerboseInfo("update check: " + ModPackLog.Detail(e));
            }
            finally
            {
                lock (Gate)
                    if (ReferenceEquals(_workerThread, Thread.CurrentThread)) _workerThread = null;
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        /// <summary>
        /// Protocol 9 carries native WebRTC binaries, so an update must come from the
        /// complete release zip. A bare managed DLL would leave old players without them.
        /// </summary>
        internal static bool PickAsset(JArray assets, out string selectedName, out string selectedUrl)
        {
            return PickAsset(assets, out selectedName, out selectedUrl, "");
        }

        internal static bool PickAsset(JArray assets, out string selectedName, out string selectedUrl,
                                       string targetVersion)
        {
            selectedName = selectedUrl = "";
            if (assets == null) return false;
            for (int i = 0; i < assets.Count; i++)
            {
                JToken a = assets[i];
                if (a == null) continue;
                string name = (string)a["name"] ?? "";
                string url = (string)a["browser_download_url"] ?? "";
                if (url.Length == 0) continue;
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                    || name.IndexOf("IFZ.ModPack", StringComparison.OrdinalIgnoreCase) < 0
                    || !AssetMatchesVersion(name, targetVersion)
                    || !IsTrustedDownload(url)) continue;
                selectedName = name;
                selectedUrl = url;
                return true;
            }
            return false;
        }

        private static bool AssetMatchesVersion(string name, string version)
        {
            string expected = NormalizeVersion(version);
            if (expected.Length == 0) return true;
            string candidate = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? name.Substring(0, name.Length - 4) : name;
            int at = candidate.IndexOf(expected, StringComparison.OrdinalIgnoreCase);
            while (at >= 0)
            {
                int afterIndex = at + expected.Length;
                char before = at > 0 ? candidate[at - 1] : '\0';
                char after = afterIndex < candidate.Length ? candidate[afterIndex] : '\0';
                if (!char.IsDigit(before) && before != '.' && !char.IsDigit(after) && after != '.')
                    return true;
                at = candidate.IndexOf(expected, at + 1, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        // --------------------------------------------------------------- prompt

        private static void Offer()
        {
            int generation = _generation;
            Decision d = new Decision
            {
                Id = "update_" + _remote,
                Title = "有新版本 v" + _remote,
                Body = "现在是 v" + ModPackInfo.Version + "。现在下载的话，退出游戏时会自动装好，"
                     + "下次启动生效；正在进行的这一局不受影响。\n\n"
                     + "检查只在主菜单做，游戏里不会打断你。",
                ExpiresOnDay = -1,           // 不设期限：这不是必须回答的问题
                OnExpire = null
            };
            d.Options.Add(new DecisionOption
            {
                Label = "现在下载 v" + _remote,
                Resolve = delegate { if (generation == _generation) StartDownload(); }
            });
            d.Options.Add(new DecisionOption
            {
                Label = "这个版本先不更新",
                Resolve = delegate { if (_booted && _enabled && generation == _generation) Skip(); }
            });
            DecisionPanel.Push(d);
            // 「弹了没」必须留痕：这一条原来没有日志，出问题时只能从「后面什么都没有」
            // 反推，分不清是没弹、弹了被清掉、还是弹了没人点。
            ModPackLog.Info("update: 已弹出更新提示 v" + _remote);
        }

        private static void Skip()
        {
            _state = 0;
            try
            {
                string dir = UpdateDir();
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, SkipFile), _remote ?? "");
                ModPackLog.Info("update: 玩家跳过 v" + _remote);
                Telemetry.Event("update", "skipped", delegate(JObject f) { f["v"] = _remote; });
            }
            catch (Exception e) { ModPackLog.VerboseInfo("update skip: " + e.Message); }
        }

        private static bool IsSkipped(string version, string directory)
        {
            try
            {
                string path = Path.Combine(directory, SkipFile);
                if (!File.Exists(path)) return false;
                // 只跳过同一个版本：下一版仍然要问。
                return string.Equals(File.ReadAllText(path).Trim(), version, StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        // ------------------------------------------------------------- download

        private static void StartDownload()
        {
            lock (Gate)
            {
                if (!_booted || !_enabled || _state == 2 || _state == 3) return;
                if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
                try
                {
                    Work work = CaptureWork();
                    work.InstallTarget = InstallTargetRelativePath(EmbeddedResources.GameRoot(),
                        ActiveAssemblyLocation());
                    _state = 2; _playerAsked = true;
                    Thread t = new Thread(delegate() { DownloadWorker(work); });
                    t.IsBackground = true;
                    t.Name = "IFZ.UpdateDownload";
                    _workerThread = t;
                    t.Start();
                }
                catch (Exception e)
                {
                    _error = "无法确定当前安装位置：" + ModPackLog.Detail(e);
                    _state = 4; _playerAsked = true;
                    _workerThread = null;
                    Interlocked.Exchange(ref _busy, 0);
                }
            }
        }

        private static void DownloadWorker(Work work)
        {
            string tmp = Path.Combine(work.Directory, "download-" + work.Generation + ".tmp");
            string candidate = Path.Combine(work.Directory, "candidate-" + work.Generation + ".dll");
            bool staging = false, committed = false;
            try
            {
                RequireCurrent(work);
                string dir = work.Directory;
                Directory.CreateDirectory(dir);
                TryDelete(tmp);
                Download(work, tmp, MaxDownloadBytes);
                RequireCurrent(work);
                byte[][] native = new byte[NativePayloads.Length][];
                if (work.AssetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] archive = File.ReadAllBytes(tmp);
                    byte[] inner = ReadZipEntry(archive, DllName);
                    if (inner == null) throw new InvalidOperationException("压缩包里没有 " + DllName);
                    File.WriteAllBytes(candidate, inner);
                    for (int i = 0; i < NativePayloads.Length; i++)
                    {
                        string entry = "native/win-x64/" + NativePayloads[i].Key;
                        native[i] = ReadZipEntry(archive, entry);
                        if (native[i] == null || !string.Equals(Sha256Hex(native[i]),
                            NativePayloads[i].Value, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("更新包里的 WebRTC native 校验失败：" + entry);
                    }
                }
                else
                {
                    throw new InvalidOperationException("协议 9 更新必须使用完整发布 zip");
                }
                if (!LooksLikeMod(candidate))
                    throw new InvalidOperationException("下载到的文件不是 IFZ.ModPack 程序集");
                if (!AssemblyVersionMatches(candidate, work.Remote))
                    throw new InvalidOperationException("下载到的程序集版本与目标版本不一致：" + work.Remote);
                lock (Gate)
                    if (!Current(work)) return;
                string staged = Path.Combine(dir, "staged");
                Directory.CreateDirectory(staged);
                staging = true;
                File.Copy(candidate, Path.Combine(staged, DllName), true);
                RequireCurrent(work);
                string nativeStage = Path.Combine(staged, "native", "win-x64");
                Directory.CreateDirectory(nativeStage);
                for (int i = 0; i < NativePayloads.Length; i++)
                {
                    RequireCurrent(work);
                    File.WriteAllBytes(Path.Combine(nativeStage, NativePayloads[i].Key), native[i]);
                }
                RequireCurrent(work);
                WriteApplyScript(dir, work.InstallTarget);
                lock (Gate)
                {
                    if (!Current(work)) return;
                    using (Process installer = LaunchInstaller(dir)) { }
                    _bytes = work.Bytes;
                    _state = 3;
                    committed = true;
                }
                Telemetry.Event("update", "staged", delegate(JObject f)
                {
                    f["to"] = work.Remote;
                    f["bytes"] = work.Bytes;
                });
                ModPackLog.Info("update: v" + work.Remote + " 已下载并校验，等待退出安装");
            }
            catch (Exception e)
            {
                lock (Gate)
                {
                    if (!Current(work)) return;
                    _error = ModPackLog.Detail(e);
                    _state = 4;
                }
                ModPackLog.Warn("update download failed: " + ModPackLog.Detail(e));
            }
            finally
            {
                if (staging && !committed) TryDeleteStaged(work.Directory);
                TryDelete(tmp); TryDelete(candidate);
                lock (Gate)
                    if (ReferenceEquals(_workerThread, Thread.CurrentThread)) _workerThread = null;
                Interlocked.Exchange(ref _busy, 0);
            }
        }

        private static void NotifyStaged()
        {
            Decision d = new Decision
            {
                Id = "update_ready_" + _remote,
                Title = "更新已下载",
                Body = "v" + _remote + " 已校验，退出游戏时会自动替换，下次启动就是新版。",
                ExpiresOnDay = -1,
                OnExpire = null
            };
            d.Options.Add(new DecisionOption { Label = "知道了", Resolve = null });
            DecisionPanel.Push(d);
        }

        private static void NotifyFailed()
        {
            ModPackLog.Warn("update: 检查/下载失败 - " + _error);
            Telemetry.Event("update", "failed", delegate(JObject f)
            {
                f["why"] = Telemetry.Short(_error, 120);
                f["state"] = _state;
            });
            // 只是「这次没查到」就安静点：断网的人不需要再被弹一次窗。
            // 但玩家点过「现在下载」，那是一次明确的请求，失败必须说出来。
            if (!_playerAsked) return;
            if (ModPackRunner.GameStarted())
            {
                ModPackHud.SetStatus("更新没成功，下次启动再试一次", TellSeconds);
                return;
            }
            if (!CanPrompt()) return;
            Decision d = new Decision
            {
                Id = "update_failed_" + _remote,
                Title = "更新没成功",
                Body = "下载或者校验没通过，没有动到现在的版本。下次启动会再试一次；"
                     + "急着要新版的话，去 Releases 手动下 zip 重装也一样。",
                ExpiresOnDay = -1,
                OnExpire = null
            };
            d.Options.Add(new DecisionOption { Label = "知道了", Resolve = null });
            DecisionPanel.Push(d);
        }

        // -------------------------------------------------------------- install

        /// <summary>
        /// 等到游戏进程退出再替换 DLL。路径全部用 %~dp0 相对展开，所以 .cmd 本身可以
        /// 写成纯 ASCII——中文用户名/中文安装目录不会让批处理乱码，游戏文件夹改过名
        /// 也不受影响（数据目录按 *_Data 现找）。
        /// </summary>
        internal static string ApplyScript(string targetRelativePath)
        {
            targetRelativePath = ValidateTargetRelativePath(targetRelativePath);
            return string.Join("\r\n", new[]
            {
                "@echo off",
                "setlocal DisableDelayedExpansion",
                "rem IFZ.ModPack updater: waits for the game to exit, then swaps the loaded dll.",
                "rem The selected loader target is stored beside the staged assembly.",
                "set \"ROOT=%~dp0..\\..\"",
                "set \"STAGE=%~dp0staged\\" + DllName + "\"",
                "set \"STAGENATIVE=%~dp0staged\\native\\win-x64\"",
                "set \"NATIVEDST=%ROOT%\\IFZ.ModPack\\native\\win-x64\"",
                "set \"ROLLBACK=%~dp0rollback\"",
                "set \"BAKDLL=%ROLLBACK%\\IFZ.ModPack.dll\"",
                "set \"BAKNATIVE=%ROLLBACK%\\native\"",
                "set \"TARGETFILE=%~dp0" + TargetName + "\"",
                "set \"RESULT=%~dp0last-result.txt\"",
                "set \"DST=\"",
                "set \"RELDST=\"",
                "if not exist \"%TARGETFILE%\" goto nodst",
                "set \"RELDST=%IFZ_UPDATE_TARGET%\"",
                "if not defined RELDST goto nodst",
                "set \"DST=%ROOT%\\%RELDST%\"",
                "for %%F in (\"%DST%\") do set \"DSTDIR=%%~dpF\"",
                "if not exist \"%DSTDIR%\" goto nodst",
                "if not exist \"%STAGE%\" goto nostage",
                "if not exist \"%STAGENATIVE%\\datachannel.dll\" goto nostage",
                "if not exist \"%STAGENATIVE%\\msvcp140.dll\" goto nostage",
                "if not exist \"%STAGENATIVE%\\vcruntime140.dll\" goto nostage",
                "if not exist \"%STAGENATIVE%\\vcruntime140_1.dll\" goto nostage",
                "if not defined DST goto nodst",
                "set \"IFZ_UPDATE_GATE=%DST%\"",
                "set /a N=0",
                ":retry",
                "powershell -NoProfile -NonInteractive -Command \"$s=[IO.File]::Open($env:IFZ_UPDATE_GATE,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None);$s.Dispose()\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                "if not exist \"%ROLLBACK%\" mkdir \"%ROLLBACK%\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                "if not exist \"%BAKNATIVE%\" mkdir \"%BAKNATIVE%\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                "del /Q \"%BAKDLL%\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\vcruntime140.dll\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\vcruntime140_1.dll\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\msvcp140.dll\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\datachannel.dll\" >nul 2>nul",
                "copy /Y \"%DST%\" \"%BAKDLL%\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                "if not exist \"%NATIVEDST%\\vcruntime140.dll\" goto backup_v1_skip",
                "copy /Y \"%NATIVEDST%\\vcruntime140.dll\" \"%BAKNATIVE%\\vcruntime140.dll\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                ":backup_v1_skip",
                "if not exist \"%NATIVEDST%\\vcruntime140_1.dll\" goto backup_v2_skip",
                "copy /Y \"%NATIVEDST%\\vcruntime140_1.dll\" \"%BAKNATIVE%\\vcruntime140_1.dll\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                ":backup_v2_skip",
                "if not exist \"%NATIVEDST%\\msvcp140.dll\" goto backup_v3_skip",
                "copy /Y \"%NATIVEDST%\\msvcp140.dll\" \"%BAKNATIVE%\\msvcp140.dll\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                ":backup_v3_skip",
                "if not exist \"%NATIVEDST%\\datachannel.dll\" goto backup_v4_skip",
                "copy /Y \"%NATIVEDST%\\datachannel.dll\" \"%BAKNATIVE%\\datachannel.dll\" >nul 2>nul",
                "if errorlevel 1 goto retrywait",
                ":backup_v4_skip",
                "if not exist \"%NATIVEDST%\" mkdir \"%NATIVEDST%\" >nul 2>nul",
                "if errorlevel 1 goto rollback",
                "copy /Y \"%STAGENATIVE%\\vcruntime140.dll\" \"%NATIVEDST%\\vcruntime140.dll\" >nul 2>nul",
                "if errorlevel 1 goto rollback",
                "copy /Y \"%STAGENATIVE%\\vcruntime140_1.dll\" \"%NATIVEDST%\\vcruntime140_1.dll\" >nul 2>nul",
                "if errorlevel 1 goto rollback",
                "copy /Y \"%STAGENATIVE%\\msvcp140.dll\" \"%NATIVEDST%\\msvcp140.dll\" >nul 2>nul",
                "if errorlevel 1 goto rollback",
                "copy /Y \"%STAGENATIVE%\\datachannel.dll\" \"%NATIVEDST%\\datachannel.dll\" >nul 2>nul",
                "if errorlevel 1 goto rollback",
                "copy /Y \"%STAGE%\" \"%DST%\" >nul 2>nul",
                "if errorlevel 1 goto rollback",
                "goto done",
                ":rollback",
                "set /a R=0",
                "copy /Y \"%BAKDLL%\" \"%DST%\" >nul 2>nul",
                "if errorlevel 1 set /a R=1",
                "if exist \"%BAKNATIVE%\\vcruntime140.dll\" copy /Y \"%BAKNATIVE%\\vcruntime140.dll\" \"%NATIVEDST%\\vcruntime140.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\vcruntime140.dll\" if errorlevel 1 set /a R=1",
                "if not exist \"%BAKNATIVE%\\vcruntime140.dll\" del /Q \"%NATIVEDST%\\vcruntime140.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\vcruntime140_1.dll\" copy /Y \"%BAKNATIVE%\\vcruntime140_1.dll\" \"%NATIVEDST%\\vcruntime140_1.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\vcruntime140_1.dll\" if errorlevel 1 set /a R=1",
                "if not exist \"%BAKNATIVE%\\vcruntime140_1.dll\" del /Q \"%NATIVEDST%\\vcruntime140_1.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\msvcp140.dll\" copy /Y \"%BAKNATIVE%\\msvcp140.dll\" \"%NATIVEDST%\\msvcp140.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\msvcp140.dll\" if errorlevel 1 set /a R=1",
                "if not exist \"%BAKNATIVE%\\msvcp140.dll\" del /Q \"%NATIVEDST%\\msvcp140.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\datachannel.dll\" copy /Y \"%BAKNATIVE%\\datachannel.dll\" \"%NATIVEDST%\\datachannel.dll\" >nul 2>nul",
                "if exist \"%BAKNATIVE%\\datachannel.dll\" if errorlevel 1 set /a R=1",
                "if not exist \"%BAKNATIVE%\\datachannel.dll\" del /Q \"%NATIVEDST%\\datachannel.dll\" >nul 2>nul",
                "if %R% NEQ 0 echo rollback-incomplete %DATE% %TIME% > \"%RESULT%\"",
                "if %R% EQU 0 echo rollback-ok %DATE% %TIME% > \"%RESULT%\"",
                "exit /b 4",
                ":retrywait",
                "set /a N+=1",
                "if %N% GEQ " + ScriptRetries + " goto giveup",
                "rem ping is the only sleep that survives a window-less console.",
                "ping -n 4 127.0.0.1 >nul 2>nul",
                "goto retry",
                ":done",
                "echo ok %DATE% %TIME% > \"%RESULT%\"",
                "del /Q \"%BAKDLL%\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\vcruntime140.dll\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\vcruntime140_1.dll\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\msvcp140.dll\" >nul 2>nul",
                "del /Q \"%BAKNATIVE%\\datachannel.dll\" >nul 2>nul",
                "del /Q \"%STAGE%\" >nul 2>nul",
                "del /Q \"%STAGENATIVE%\\vcruntime140.dll\" >nul 2>nul",
                "del /Q \"%STAGENATIVE%\\vcruntime140_1.dll\" >nul 2>nul",
                "del /Q \"%STAGENATIVE%\\msvcp140.dll\" >nul 2>nul",
                "del /Q \"%STAGENATIVE%\\datachannel.dll\" >nul 2>nul",
                "exit /b 0",
                ":giveup",
                "echo giveup-after-%N% %DATE% %TIME% > \"%RESULT%\"",
                "exit /b 1",
                ":nodst",
                "echo nodst %DATE% %TIME% > \"%RESULT%\"",
                "exit /b 3",
                ":nostage",
                "echo nostage %DATE% %TIME% > \"%RESULT%\"",
                "exit /b 2",
                ""
            });
        }

        internal static string InstallTargetRelativePath(string gameRoot, string assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(assemblyPath))
                throw new InvalidDataException("The active mod assembly path is unavailable");
            string root = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string assembly = Path.GetFullPath(assemblyPath);
            if (!string.Equals(Path.GetFileName(assembly), DllName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The active assembly is not " + DllName);
            string prefix = root + Path.DirectorySeparatorChar;
            if (!assembly.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The active assembly is outside the game directory");
            return ValidateTargetRelativePath(assembly.Substring(prefix.Length));
        }

        private static string ValidateTargetRelativePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)
                || path.IndexOf('"') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0)
                throw new InvalidDataException("Invalid updater target path");
            string normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            string[] segments = normalized.Split(Path.DirectorySeparatorChar);
            for (int i = 0; i < segments.Length; i++)
                if (segments[i].Length == 0 || segments[i] == "." || segments[i] == ".."
                    || segments[i].IndexOf(':') >= 0)
                    throw new InvalidDataException("Invalid updater target path");
            if (!string.Equals(segments[segments.Length - 1], DllName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Updater target must name " + DllName);
            return string.Join("\\", segments);
        }

        private static void WriteApplyScript(string dir, string targetRelativePath)
        {
            string path = Path.Combine(dir, ScriptName);
            File.WriteAllText(Path.Combine(dir, TargetName),
                ValidateTargetRelativePath(targetRelativePath), new UTF8Encoding(false));
            // ASCII：批处理按本地代码页读文件，写中文注释只会读出乱码。
            File.WriteAllText(path, ApplyScript(targetRelativePath), new ASCIIEncoding());
        }

        private static Process LaunchInstaller(string dir)
        {
            string script = Path.Combine(dir, ScriptName);
            if (!File.Exists(script)) throw new FileNotFoundException("更新安装脚本不存在", script);
            // Keep the installation path out of cmd's expansion and CALL's second parse.
            ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/d /v:off /c " + ScriptName);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = dir;
            string targetFile = Path.Combine(dir, TargetName);
            if (!File.Exists(targetFile)) throw new FileNotFoundException("更新目标记录不存在", targetFile);
            psi.EnvironmentVariables["IFZ_UPDATE_TARGET"] =
                ValidateTargetRelativePath(File.ReadAllText(targetFile, Encoding.UTF8));
            Process installer = Process.Start(psi);
            if (installer == null) throw new IOException("更新安装进程未能启动");
            return installer;
        }

        public static string UpdateDir()
        {
            return Path.Combine(ModPackConfig.ConfigDirectory, "update");
        }

        // ----------------------------------------------------------------- http

        private static string HttpGetJson(string url, int timeoutMs, Work work)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "GET";
            req.UserAgent = "IFZ.ModPack/" + ModPackInfo.Version;
            req.Accept = "application/vnd.github+json";
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.AllowAutoRedirect = false;
            req.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
            TrackRequest(work, req);
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            finally { UntrackRequest(req); }
        }

        /// <summary>手动跟重定向：每一跳都要重新过域名白名单，不能被 302 带去别处。</summary>
        private static void Download(Work work, string dest, long maxBytes)
        {
            string url = work.AssetUrl;
            for (int hop = 0; hop < 4; hop++)
            {
                RequireCurrent(work);
                Uri uri = new Uri(url);
                if (uri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException("只允许 https");
                if (!IsTrustedHost(uri.Host))
                    throw new InvalidOperationException("不在白名单的下载域名: " + uri.Host);

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(uri);
                req.Method = "GET";
                req.UserAgent = "IFZ.ModPack/" + ModPackInfo.Version;
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
                req.AllowAutoRedirect = false;
                TrackRequest(work, req);
                try
                {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    RequireCurrent(work);
                    int code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400)
                    {
                        string location = resp.Headers["Location"];
                        if (string.IsNullOrEmpty(location)) throw new InvalidOperationException("重定向没有 Location");
                        url = location;
                        continue;
                    }
                    long len = resp.ContentLength;
                    if (len > maxBytes) throw new InvalidOperationException("附件过大: " + len);
                    using (Stream s = resp.GetResponseStream())
                    using (FileStream fs = File.Create(dest))
                    {
                        byte[] buf = new byte[64 * 1024];
                        long total = 0;
                        int n;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            RequireCurrent(work);
                            total += n;
                            if (total > maxBytes) throw new InvalidOperationException("下载超过上限");
                            fs.Write(buf, 0, n);
                            work.Bytes = total;
                        }
                    }
                    return;
                }
                }
                finally { UntrackRequest(req); }
            }
            throw new InvalidOperationException("重定向次数过多");
        }

        // ----------------------------------------------------------- pure parts

        /// <summary>"v1.4.0" -> "1.4.0"；去掉空白与前面的 v。</summary>
        internal static string NormalizeVersion(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return "";
            string v = tag.Trim();
            if (v.Length > 0 && (v[0] == 'v' || v[0] == 'V')) v = v.Substring(1);
            return v;
        }

        /// <summary>installed 比 remote 旧就是 true。预发布版低于同号正式版。</summary>
        internal static bool IsNewer(string installed, string remote)
        {
            return CompareVersions(installed, remote) < 0;
        }

        /// <summary>
        /// 返回 installed 相对 remote 的先后：-1 更旧，0 相同，1 更新。
        /// 只比数字段（1.3.0 / 1.3.0.1），预发布后缀 -beta 视为低于同号正式版。
        /// </summary>
        internal static int CompareVersions(string installed, string remote)
        {
            string[] a = SplitVersion(installed);
            string[] b = SplitVersion(remote);
            int n = Math.Max(a[0].Length, b[0].Length);
            int[] x = Numbers(a[0], n);
            int[] y = Numbers(b[0], n);
            for (int i = 0; i < n; i++)
            {
                if (x[i] != y[i]) return x[i] < y[i] ? -1 : 1;
            }
            bool preA = a[1].Length > 0, preB = b[1].Length > 0;
            if (preA == preB) return 0;
            return preA ? -1 : 1;
        }

        private static string[] SplitVersion(string v)
        {
            string s = NormalizeVersion(v);
            string core = s, pre = "";
            int dash = s.IndexOf('-');
            if (dash >= 0) { core = s.Substring(0, dash); pre = s.Substring(dash + 1); }
            int plus = core.IndexOf('+');
            if (plus >= 0) core = core.Substring(0, plus);
            return new[] { core, pre };
        }

        private static int[] Numbers(string core, int count)
        {
            int[] values = new int[count];
            string[] parts = core.Split('.');
            for (int i = 0; i < count; i++)
            {
                int n = 0;
                if (i < parts.Length) int.TryParse(parts[i], out n);
                values[i] = n;
            }
            return values;
        }

        internal static bool IsTrustedDownload(string url)
        {
            // 光看域名不够：https 是下载链的最低要求，http 会被中间人换包。
            try
            {
                Uri uri = new Uri(url);
                return uri.Scheme == Uri.UriSchemeHttps && IsTrustedHost(uri.Host);
            }
            catch (Exception) { return false; }
        }

        internal static bool IsTrustedHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            for (int i = 0; i < DownloadHosts.Length; i++)
                if (string.Equals(host, DownloadHosts[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>程序集名对不上就丢弃：别把一个随便什么 DLL 塞进 Managed 目录。</summary>
        internal static bool LooksLikeMod(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length < 16 * 1024 || fi.Length > MaxDllBytes) return false;
                AssemblyName an = AssemblyName.GetAssemblyName(path);
                return an != null && string.Equals(an.Name, "IFZ.ModPack", StringComparison.Ordinal);
            }
            catch (Exception) { return false; }
        }

        private static bool AssemblyVersionMatches(string path, string version)
        {
            if (string.IsNullOrEmpty(version)) return true;
            Version expected;
            if (!Version.TryParse(NormalizeVersion(version), out expected)) return false;
            Version normalized = new Version(expected.Major, Math.Max(expected.Minor, 0),
                                             Math.Max(expected.Build, 0), Math.Max(expected.Revision, 0));
            try
            {
                AssemblyName an = AssemblyName.GetAssemblyName(path);
                return an != null && an.Version != null && an.Version == normalized;
            }
            catch (Exception) { return false; }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        private static void TryDeleteStaged(string updateDir)
        {
            string staged = Path.Combine(updateDir, "staged");
            TryDelete(Path.Combine(staged, DllName));
            string native = Path.Combine(staged, "native", "win-x64");
            for (int i = 0; i < NativePayloads.Length; i++)
                TryDelete(Path.Combine(native, NativePayloads[i].Key));
            try
            {
                if (Directory.Exists(native)) Directory.Delete(native);
                string parent = Path.Combine(staged, "native");
                if (Directory.Exists(parent)) Directory.Delete(parent);
            }
            catch (Exception) { }
        }

        internal static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 hash = SHA256.Create())
            {
                byte[] digest = hash.ComputeHash(bytes ?? new byte[0]);
                var text = new StringBuilder(digest.Length * 2);
                for (int i = 0; i < digest.Length; i++) text.Append(digest[i].ToString("x2"));
                return text.ToString();
            }
        }

        /// <summary>
        /// 从 zip 里取一个条目。不引 System.IO.Compression.ZipFile：Unity 的 Mono 配置
        /// 不一定带那个程序集，而 DeflateStream 在 System.dll 里，一直都在。
        /// 只认「普通文件、无加密、名字完全一致」的条目，避免被 ..\\ 之类的路径带出去。
        /// </summary>
        internal static byte[] ReadZipEntry(byte[] zip, string entryName)
        {
            if (zip == null || zip.Length < 22) return null;
            int eocd = LastIndexOf(zip, new byte[] { 0x50, 0x4b, 0x05, 0x06 });
            if (eocd < 0 || eocd + 22 > zip.Length) return null;
            int count = BitConverter.ToUInt16(zip, eocd + 10);
            long cdOffset = BitConverter.ToUInt32(zip, eocd + 16);
            if (cdOffset <= 0 || cdOffset >= zip.Length) return null;
            int p = (int)cdOffset;
            for (int i = 0; i < count; i++)
            {
                if (p + 46 > zip.Length) return null;
                if (BitConverter.ToUInt32(zip, p) != 0x02014b50) return null;
                int method = BitConverter.ToUInt16(zip, p + 10);
                long compSize = BitConverter.ToUInt32(zip, p + 20);
                long uncompSize = BitConverter.ToUInt32(zip, p + 24);
                int nameLen = BitConverter.ToUInt16(zip, p + 28);
                int extraLen = BitConverter.ToUInt16(zip, p + 30);
                int commentLen = BitConverter.ToUInt16(zip, p + 32);
                long localOffset = BitConverter.ToUInt32(zip, p + 42);
                if (p + 46 + nameLen > zip.Length) return null;
                string name = Encoding.UTF8.GetString(zip, p + 46, nameLen);
                if (string.Equals(name, entryName, StringComparison.Ordinal))
                    return Extract(zip, (int)localOffset, method, compSize, uncompSize);
                p += 46 + nameLen + extraLen + commentLen;
            }
            return null;
        }

        private static byte[] Extract(byte[] zip, int localOffset, int method,
                                      long compSize, long uncompSize)
        {
            if (uncompSize <= 0 || uncompSize > MaxDllBytes) return null;
            if (localOffset < 0 || localOffset + 30 > zip.Length) return null;
            if (BitConverter.ToUInt32(zip, localOffset) != 0x04034b50) return null;
            int nameLen = BitConverter.ToUInt16(zip, localOffset + 26);
            int extraLen = BitConverter.ToUInt16(zip, localOffset + 28);
            int start = localOffset + 30 + nameLen + extraLen;
            if (start + compSize > zip.Length) return null;
            if (method == 0)
            {
                byte[] stored = new byte[compSize];
                Array.Copy(zip, start, stored, 0, (int)compSize);
                return stored;
            }
            if (method != 8) return null;
            using (MemoryStream input = new MemoryStream(zip, start, (int)compSize))
            using (DeflateStream inflate = new DeflateStream(input, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream((int)uncompSize))
            {
                byte[] buf = new byte[64 * 1024];
                int n;
                long total = 0;
                while ((n = inflate.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > MaxDllBytes) return null;
                    output.Write(buf, 0, n);
                }
                return output.ToArray();
            }
        }

        private static int LastIndexOf(byte[] data, byte[] needle)
        {
            for (int i = data.Length - needle.Length; i >= 0; i--)
            {
                bool hit = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (data[i + j] != needle[j]) { hit = false; break; }
                }
                if (hit) return i;
            }
            return -1;
        }
    }
}
