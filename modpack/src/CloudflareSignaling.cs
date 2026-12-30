using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    public sealed class CloudflareIceServer
    {
        public readonly List<string> Urls = new List<string>();
        public string Username = "", Password = "";
    }

    public sealed class CloudflareSignalMessage
    {
        public const int MaxBytes = 64 * 1024;
        public string Type = "", PeerId = "", Sdp = "";
        public string Candidate = "", SdpMid = "", UsernameFragment = "";
        public int? SdpMLineIndex;
        public int CloseCode;
        public readonly List<CloudflareIceServer> IceServers = new List<CloudflareIceServer>();

        public static bool TryParse(string json, out CloudflareSignalMessage message, out string error)
        {
            message = null;
            error = "";
            if (string.IsNullOrEmpty(json) || Encoding.UTF8.GetByteCount(json) > MaxBytes)
            {
                error = "signalling message size is invalid";
                return false;
            }
            JObject value;
            try { value = JObject.Parse(json); }
            catch (Exception)
            {
                error = "signalling message is not valid JSON";
                return false;
            }
            string type = value.Value<string>("type") ?? "";
            message = new CloudflareSignalMessage { Type = type };
            switch (type)
            {
                case "host-ready":
                case "turn-unavailable":
                case "host-offline":
                    if (!OnlyKeys(value, "type")) return Fail(out message, out error, "unexpected fields");
                    return true;
                case "peer-joined":
                case "peer-unavailable":
                    if (!OnlyKeys(value, "type", "peerId")
                        || !ValidPeer(value["peerId"] as JValue)) return Fail(out message, out error, "invalid peer");
                    message.PeerId = (string)value["peerId"];
                    return true;
                case "peer-left":
                    int closeCode = 0;
                    if (!OnlyKeys(value, "type", "peerId", "code")
                        || !ValidPeer(value["peerId"] as JValue))
                        return Fail(out message, out error, "invalid peer-left");
                    if (value.Property("code") != null
                        && (value["code"].Type != JTokenType.Integer
                            || !int.TryParse(value["code"].ToString(), out closeCode)
                            || closeCode < 1000 || closeCode > 4999))
                        return Fail(out message, out error, "invalid peer-left code");
                    message.PeerId = (string)value["peerId"];
                    message.CloseCode = closeCode;
                    return true;
                case "turn-credentials":
                    if (!OnlyKeys(value, "type", "iceServers")
                        || !ParseIceServers(value["iceServers"], message.IceServers))
                        return Fail(out message, out error, "invalid ICE servers");
                    return true;
                case "offer":
                    if (!OnlyKeys(value, "type", "peerId", "sdp")
                        || !ValidSdp(value["sdp"] as JValue))
                        return Fail(out message, out error, "invalid offer");
                    if (value.Property("peerId") != null)
                    {
                        if (!ValidPeer(value["peerId"] as JValue))
                            return Fail(out message, out error, "invalid offer peer");
                        message.PeerId = (string)value["peerId"];
                    }
                    message.Sdp = (string)value["sdp"];
                    return true;
                case "answer":
                    if (!OnlyKeys(value, "type", "peerId", "sdp")
                        || !ValidSdp(value["sdp"] as JValue))
                        return Fail(out message, out error, "invalid answer");
                    if (value.Property("peerId") != null)
                    {
                        if (!ValidPeer(value["peerId"] as JValue))
                            return Fail(out message, out error, "invalid answer peer");
                        message.PeerId = (string)value["peerId"];
                    }
                    message.Sdp = (string)value["sdp"];
                    return true;
                case "ice":
                    if (ParseIce(value, message, out error)) return true;
                    message = null;
                    return false;
                default:
                    return Fail(out message, out error, "unsupported signalling message");
            }
        }

        private static bool Fail(out CloudflareSignalMessage message, out string error, string detail)
        {
            message = null;
            error = detail;
            return false;
        }

        private static bool OnlyKeys(JObject value, params string[] allowed)
        {
            foreach (JProperty property in value.Properties())
                if (Array.IndexOf(allowed, property.Name) < 0) return false;
            return true;
        }

        private static bool ValidPeer(JValue value)
        {
            if (value == null || value.Type != JTokenType.String) return false;
            string peer = (string)value;
            return peer != null && peer.Length >= 4 && peer.Length <= 32;
        }

        private static bool ValidSdp(JValue value)
        {
            if (value == null || value.Type != JTokenType.String) return false;
            string sdp = (string)value;
            return sdp != null && sdp.Length <= 60 * 1024 && sdp.StartsWith("v=0", StringComparison.Ordinal);
        }

        private static bool ParseIceServers(JToken token, List<CloudflareIceServer> output)
        {
            JArray array = token as JArray;
            if (array == null || array.Count == 0 || array.Count > 8) return false;
            int urlCount = 0;
            for (int i = 0; i < array.Count; i++)
            {
                JObject raw = array[i] as JObject;
                if (raw == null || !OnlyKeys(raw, "urls", "username", "password", "credential")) return false;
                JArray urls = raw["urls"] as JArray;
                if (urls == null || urls.Count == 0 || urls.Count > 8) return false;
                JToken usernameToken = raw["username"];
                JToken credentialToken = raw["credential"];
                JToken passwordToken = raw["password"];
                if (usernameToken != null && usernameToken.Type != JTokenType.String) return false;
                if (credentialToken != null && credentialToken.Type != JTokenType.String) return false;
                if (passwordToken != null && passwordToken.Type != JTokenType.String) return false;
                string username = usernameToken == null ? "" : (string)usernameToken;
                string credential = credentialToken == null ? "" : (string)credentialToken;
                string legacyPassword = passwordToken == null ? "" : (string)passwordToken;
                if (credential.Length > 0 && legacyPassword.Length > 0
                    && !string.Equals(credential, legacyPassword, StringComparison.Ordinal)) return false;
                string password = credential.Length > 0 ? credential : legacyPassword;
                if (username.Length > 256 || password.Length > 512) return false;
                var server = new CloudflareIceServer { Username = username, Password = password };
                for (int u = 0; u < urls.Count; u++)
                {
                    string url = urls[u].Type == JTokenType.String ? (string)urls[u] : "";
                    string ignoredUri, ignoredError;
                    if (!LibDataChannelIceServerUri.TryBuild(url, "", "", out ignoredUri, out ignoredError))
                        return false;
                    server.Urls.Add(url);
                    if (++urlCount > 8) return false;
                }
                output.Add(server);
            }
            return output.Count > 0;
        }

        private static bool ParseIce(JObject value, CloudflareSignalMessage message, out string error)
        {
            error = "";
            if (!OnlyKeys(value, "type", "peerId", "candidate", "sdpMid", "sdpMLineIndex", "usernameFragment"))
                return FailMessage(message, out error, "invalid ICE fields");
            if (value.Property("peerId") != null)
            {
                if (!ValidPeer(value["peerId"] as JValue))
                    return FailMessage(message, out error, "invalid ICE peer");
                message.PeerId = (string)value["peerId"];
            }
            JToken candidate = value["candidate"];
            if (candidate == null || candidate.Type != JTokenType.String
                || ((string)candidate).Length > 4096) return FailMessage(message, out error, "invalid candidate");
            message.Candidate = (string)candidate;
            if (message.Candidate != "" && !message.Candidate.StartsWith("candidate:", StringComparison.Ordinal))
                return FailMessage(message, out error, "invalid candidate");
            JToken mid = value["sdpMid"];
            if (mid != null && mid.Type != JTokenType.Null)
            {
                if (mid.Type != JTokenType.String || ((string)mid).Length > 128)
                    return FailMessage(message, out error, "invalid media id");
                message.SdpMid = (string)mid;
            }
            JToken line = value["sdpMLineIndex"];
            if (line != null && line.Type != JTokenType.Null)
            {
                int index;
                if (line.Type != JTokenType.Integer || !int.TryParse(line.ToString(), out index)
                    || index < 0 || index > 255)
                    return FailMessage(message, out error, "invalid media line");
                message.SdpMLineIndex = index;
            }
            JToken fragment = value["usernameFragment"];
            if (fragment != null && fragment.Type != JTokenType.Null)
            {
                if (fragment.Type != JTokenType.String || ((string)fragment).Length > 256)
                    return FailMessage(message, out error, "invalid ICE fragment");
                message.UsernameFragment = (string)fragment;
            }
            if (message.SdpMid.Length == 0 && !message.SdpMLineIndex.HasValue && message.Candidate != "")
                return FailMessage(message, out error, "missing media routing");
            return true;
        }

        private static bool FailMessage(CloudflareSignalMessage message, out string error, string detail)
        {
            error = detail;
            return false;
        }

        public List<string> BuildIceServerUris(out string error)
        {
            error = "";
            var result = new List<string>();
            for (int i = 0; i < IceServers.Count; i++)
            {
                CloudflareIceServer server = IceServers[i];
                for (int u = 0; u < server.Urls.Count; u++)
                {
                    string url = server.Urls[u];
                    bool turn = url.StartsWith("turn:", StringComparison.OrdinalIgnoreCase)
                        || url.StartsWith("turns:", StringComparison.OrdinalIgnoreCase);
                    if (turn && (server.Username.Length == 0 || server.Password.Length == 0))
                    {
                        error = "TURN credentials are incomplete";
                        result.Clear();
                        return result;
                    }
                    string uri, reason;
                    if (!LibDataChannelIceServerUri.TryBuild(url,
                        turn ? server.Username : "",
                        turn ? server.Password : "", out uri, out reason))
                    {
                        error = reason;
                        result.Clear();
                        return result;
                    }
                    result.Add(uri);
                    if (result.Count > 8)
                    {
                        error = "too many ICE server URLs";
                        result.Clear();
                        return result;
                    }
                }
            }
            if (result.Count == 0) error = error.Length > 0 ? error : "no ICE servers";
            return result;
        }
    }

    /// <summary>
    /// Cloudflare signalling WebSocket with a Bearer header set during the upgrade.
    /// The token never enters the URL. Receive and send share one worker thread while
    /// ClientWebSocket permits one receive and one send operation in parallel.
    /// </summary>
    public sealed class CloudflareSignalingClient : IDisposable
    {
        // Seven guests can negotiate at once; each contributes one SDP and multiple
        // ICE messages before any DataChannel becomes ready.
        private const int MaxOutgoingMessages = 512;
        private const int MaxOutgoingBytes = 8 * 1024 * 1024;
        private const int ShutdownWaitMs = 500;
        private readonly Uri _uri;
        private readonly string _bearer;
        private readonly object _gate = new object();
        private readonly object _eventGate = new object();
        private readonly object _socketGate = new object();
        private readonly Queue<string> _outgoing = new Queue<string>();
        private int _outgoingBytes;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private Thread _thread;
        private ClientWebSocket _socket;
        private int _disposed;
        private int _eventCallbacks;
        private volatile bool _open;
        private bool _wakeDisposed;

        public event Action<CloudflareSignalMessage> Message;
        public event Action Opened;
        public event Action<string> ClosedEvent;
        public bool IsOpen { get { return _open && Volatile.Read(ref _disposed) == 0; } }

        public CloudflareSignalingClient(string uri, string bearer)
        {
            if (!IsValidSignalEndpoint(uri))
                throw new ArgumentException("invalid Cloudflare signalling endpoint", "uri");
            if (string.IsNullOrEmpty(bearer) || bearer.Length < 40 || bearer.Length > 128)
                throw new ArgumentException("invalid signalling credential", "bearer");
            _uri = new Uri(uri, UriKind.Absolute);
            _bearer = bearer;
        }

        public static bool IsValidSignalEndpoint(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != "wss") return false;
            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
            const string prefix = "/v1/rooms/";
            const string suffix = "/signal";
            if (uri.AbsolutePath.Length <= prefix.Length + suffix.Length
                || !uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)
                || !uri.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)) return false;
            string code = uri.AbsolutePath.Substring(prefix.Length,
                uri.AbsolutePath.Length - prefix.Length - suffix.Length);
            return NetLobby.ValidCode(code);
        }

        public bool Start()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _thread != null || _wakeDisposed) return false;
                var thread = new Thread(Run);
                thread.IsBackground = true;
                thread.Name = "ifz-cloudflare-signal";
                _thread = thread;
                try { thread.Start(); }
                catch
                {
                    if (ReferenceEquals(_thread, thread)) _thread = null;
                    return false;
                }
                return true;
            }
        }

        internal static void ReleaseReservation(string uri, string bearer)
        {
            if (!IsValidSignalEndpoint(uri) || string.IsNullOrEmpty(bearer)) return;
            NetLobby.QueueBackgroundRelease(delegate(CancellationToken cancellation)
            {
                try
                {
                    NetLobby.EnableTls12();
                    using (var socket = new ClientWebSocket())
                    {
                        socket.Options.SetRequestHeader("Authorization", "Bearer " + bearer);
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                        {
                            timeout.CancelAfter(5000);
                            socket.ConnectAsync(new Uri(uri, UriKind.Absolute), timeout.Token)
                                .GetAwaiter().GetResult();
                            socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure,
                                "join cancelled", timeout.Token).GetAwaiter().GetResult();
                        }
                    }
                }
                catch (Exception) { }
            });
        }

        public bool Enqueue(JObject message)
        {
            if (message == null || !IsOpen) return false;
            string text = message.ToString(Newtonsoft.Json.Formatting.None);
            int bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes > CloudflareSignalMessage.MaxBytes) return false;
            lock (_gate)
            {
                if (!_open || Volatile.Read(ref _disposed) != 0
                    || _outgoing.Count >= MaxOutgoingMessages
                    || bytes > MaxOutgoingBytes - _outgoingBytes) return false;
                _outgoing.Enqueue(text);
                _outgoingBytes += bytes;
                SignalWakeLocked();
            }
            return true;
        }

        private void Run()
        {
            string closeReason = "";
            ClientWebSocket socket = null;
            try
            {
                NetLobby.EnableTls12();
                socket = new ClientWebSocket();
                lock (_socketGate)
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    _socket = socket;
                }
                socket.Options.SetRequestHeader("Authorization", "Bearer " + _bearer);
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    timeout.CancelAfter(10000);
                    socket.ConnectAsync(_uri, timeout.Token).GetAwaiter().GetResult();
                }
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _lifetime.IsCancellationRequested) return;
                    _open = true;
                }
                DispatchOpened();
                byte[] receiveBuffer = new byte[8192];
                var receive = socket.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), _lifetime.Token);
                WatchReceive(receive);
                using (var incoming = new MemoryStream())
                while (Volatile.Read(ref _disposed) == 0)
                {
                    if (receive.IsCompleted)
                    {
                        WebSocketReceiveResult result = receive.GetAwaiter().GetResult();
                        closeReason = ConsumeReceive(result, receiveBuffer, incoming);
                        if (closeReason.Length > 0) break;
                        receive = socket.ReceiveAsync(new ArraySegment<byte>(receiveBuffer), _lifetime.Token);
                        WatchReceive(receive);
                        continue;
                    }
                    bool woken;
                    try { woken = _wake.WaitOne(250); }
                    catch (ObjectDisposedException) { break; }
                    if (woken && Volatile.Read(ref _disposed) == 0) SendQueued(socket);
                }
            }
            catch (Exception e)
            {
                closeReason = FriendlyFailure(e);
            }
            finally
            {
                _open = false;
                if (socket != null)
                {
                    lock (_socketGate)
                    {
                        if (ReferenceEquals(_socket, socket)) _socket = null;
                        try { socket.Abort(); } catch (Exception) { }
                        try { socket.Dispose(); } catch (Exception) { }
                    }
                }
                DispatchClosed(PlayerCloseReason(closeReason));
                lock (_gate)
                {
                    _outgoing.Clear();
                    _outgoingBytes = 0;
                    if (ReferenceEquals(_thread, Thread.CurrentThread)) _thread = null;
                    DisposeResourcesLocked();
                }
            }
        }

        private void DispatchOpened()
        {
            if (!BeginCallback()) return;
            try
            {
                Action handler = Opened;
                if (handler != null)
                    try { handler(); }
                    catch (Exception) { }
            }
            finally { EndCallback(); }
        }

        private bool DispatchMessage(CloudflareSignalMessage message)
        {
            if (!BeginCallback()) return true;
            try
            {
                Action<CloudflareSignalMessage> handler = Message;
                if (handler != null)
                    try { handler(message); }
                    catch (Exception) { return false; }
                return true;
            }
            finally { EndCallback(); }
        }

        private void DispatchClosed(string reason)
        {
            if (!BeginCallback()) return;
            try
            {
                Action<string> handler = ClosedEvent;
                if (handler != null)
                    try { handler(reason); }
                    catch (Exception) { }
            }
            finally { EndCallback(); }
        }

        private bool BeginCallback()
        {
            lock (_eventGate)
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                _eventCallbacks++;
                return true;
            }
        }

        private void EndCallback()
        {
            lock (_eventGate)
            {
                if (_eventCallbacks > 0) _eventCallbacks--;
                if (_eventCallbacks == 0) Monitor.PulseAll(_eventGate);
            }
        }

        private void WaitForCallbacks(int timeoutMs)
        {
            if (timeoutMs <= 0) return;
            int started = Environment.TickCount;
            lock (_eventGate)
            {
                while (_eventCallbacks > 0)
                {
                    int remaining = timeoutMs - unchecked(Environment.TickCount - started);
                    if (remaining <= 0) return;
                    Monitor.Wait(_eventGate, remaining);
                }
            }
        }

        private static int RemainingWaitMs(int started, int timeoutMs)
        {
            int remaining = timeoutMs - unchecked(Environment.TickCount - started);
            return remaining > 0 ? remaining : 0;
        }

        private string ConsumeReceive(WebSocketReceiveResult result, byte[] buffer, MemoryStream body)
        {
            if (result == null) return "Cloudflare 信令连接已关闭";
            if (result.MessageType == WebSocketMessageType.Close)
                return string.IsNullOrEmpty(result.CloseStatusDescription)
                    ? "Cloudflare 信令连接已关闭" : result.CloseStatusDescription;
            if (result.MessageType != WebSocketMessageType.Text) return "Cloudflare 信令消息类型无效";
            if (result.Count > 0) body.Write(buffer, 0, result.Count);
            if (body.Length > CloudflareSignalMessage.MaxBytes) return "Cloudflare 信令消息超过安全上限";
            if (!result.EndOfMessage) return "";
            string failure = Deliver(body.ToArray());
            body.SetLength(0);
            return failure;
        }

        private void WatchReceive(Task receive)
        {
            receive.ContinueWith(delegate
            {
                lock (_gate) SignalWakeLocked();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private string Deliver(byte[] bytes)
        {
            CloudflareSignalMessage message;
            string error;
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (Exception) { return "Cloudflare 信令消息编码无效"; }
            if (!CloudflareSignalMessage.TryParse(text, out message, out error)) return error;
            if (Volatile.Read(ref _disposed) != 0) return "";
            if (!DispatchMessage(message)) return "处理 Cloudflare 信令消息失败";
            return "";
        }

        private void SendQueued(ClientWebSocket socket)
        {
            while (true)
            {
                string text = null;
                lock (_gate)
                {
                    if (_outgoing.Count > 0) text = _outgoing.Dequeue();
                    if (text != null) _outgoingBytes -= Encoding.UTF8.GetByteCount(text);
                }
                if (text == null) return;
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token))
                {
                    timeout.CancelAfter(5000);
                    socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true,
                        timeout.Token).GetAwaiter().GetResult();
                }
            }
        }

        private void SignalWakeLocked()
        {
            if (_wakeDisposed) return;
            try { _wake.Set(); }
            catch (ObjectDisposedException) { }
        }

        private void DisposeResourcesLocked()
        {
            if (_wakeDisposed) return;
            _wakeDisposed = true;
            try { _wake.Dispose(); } catch (Exception) { }
            try { _lifetime.Dispose(); } catch (Exception) { }
        }

        private static string FriendlyFailure(Exception exception)
        {
            Exception root = exception.GetBaseException();
            if (exception is OperationCanceledException || root is OperationCanceledException
                || exception is TimeoutException) return "Cloudflare 信令连接超时";
            WebSocketException websocket = exception as WebSocketException;
            if (websocket != null && websocket.WebSocketErrorCode == WebSocketError.NotAWebSocket)
                return "Cloudflare 拒绝了信令凭据";
            return "Cloudflare 信令不可达";
        }

        internal static string PlayerCloseReason(string reason)
        {
            string original = (reason ?? "").Trim();
            string value = original.ToLowerInvariant();
            if (value.Length == 0) return "Cloudflare 信令连接已断开";
            if (value == "room closed") return "房间已关闭";
            if (value == "host signaling replaced") return "信令连接已由新连接接管";
            if (value == "invalid or excessive turn request")
                return "Cloudflare 中继凭据请求无效或过于频繁";
            if (value == "signaling limit exceeded")
                return "信令消息过于频繁，请稍后重试";
            if (value == "unsupported signaling message")
                return "信令消息类型不受支持";
            if (value == "text signaling messages required" || value == "invalid signaling message")
                return "信令消息格式无效";
            if (value.IndexOf("too large", StringComparison.Ordinal) >= 0)
                return "信令消息过大";
            if (value.IndexOf("backpressure", StringComparison.Ordinal) >= 0)
                return "Cloudflare 信令连接过于繁忙，请稍后重试";
            if (value.StartsWith("invalid offer", StringComparison.Ordinal)
                || value.StartsWith("invalid answer", StringComparison.Ordinal)
                || value.StartsWith("invalid ice", StringComparison.Ordinal)
                || value.StartsWith("missing media routing", StringComparison.Ordinal))
                return "WebRTC 协商数据无效";
            if (value.IndexOf("send failed", StringComparison.Ordinal) >= 0
                || value == "signal error")
                return "Cloudflare 信令连接发生错误";
            for (int i = 0; i < original.Length; i++)
                if (original[i] >= '\u4e00' && original[i] <= '\u9fff') return original;
            return "Cloudflare 信令连接已断开";
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            int waitStarted = Environment.TickCount;
            _open = false;
            Thread thread;
            lock (_gate)
            {
                SignalWakeLocked();
                thread = _thread;
            }
            try { _lifetime.Cancel(); }
            catch (ObjectDisposedException) { }
            lock (_socketGate)
            {
                if (_socket != null)
                    try { _socket.Abort(); } catch (Exception) { }
            }
            if (thread != null && thread != Thread.CurrentThread)
            {
                int remaining = RemainingWaitMs(waitStarted, ShutdownWaitMs);
                if (remaining > 0)
                    try { thread.Join(remaining); } catch (Exception) { }
            }
            if (thread != Thread.CurrentThread)
                WaitForCallbacks(RemainingWaitMs(waitStarted, ShutdownWaitMs));
            lock (_gate)
            {
                _outgoing.Clear();
                _outgoingBytes = 0;
                if (_thread == null) DisposeResourcesLocked();
            }
        }
    }
}
