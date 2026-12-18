using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    internal sealed class CloudflareWebRtcConnection : IDisposable
    {
        private readonly CloudflareSignalingClient _signal;
        private readonly bool _host;
        private readonly string _peerId;
        private readonly bool _turnUnavailable;
        private readonly LibDataChannelPeer _peer;
        private readonly object _gate = new object();
        private volatile LibDataChannelDataChannel _channel;
        private volatile WebRtcDataChannelLink _link;
        private Thread _pump;
        private volatile bool _disposed;
        private int _failed;
        private bool _disconnected;
        private long _disconnectedAt;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        private const long DisconnectGraceMs = 5000;
        private const long NegotiationTimeoutMs = 25000;

        public event Action<CloudflareWebRtcConnection, WebRtcDataChannelLink> Ready;
        public event Action<CloudflareWebRtcConnection, string> Failed;
        public string PeerId { get { return _peerId; } }
        public bool IsReady { get { lock (_gate) return _link != null; } }
        public WebRtcDataChannelLink Link { get { lock (_gate) return _link; } }

        public CloudflareWebRtcConnection(CloudflareSignalingClient signal, bool host,
                                          string peerId, IEnumerable<string> iceServers,
                                          bool turnUnavailable)
        {
            _signal = signal;
            _host = host;
            _peerId = peerId ?? "";
            _turnUnavailable = turnUnavailable;
            _peer = new LibDataChannelPeer(iceServers);
            try
            {
                if (host)
                {
                    LibDataChannelDataChannel channel = _peer.CreateDataChannel("ifz-game");
                    AttachChannel(channel);
                    _peer.SetLocalDescription("offer");
                }
            }
            catch
            {
                LibDataChannelDataChannel channel = _channel;
                _channel = null;
                if (channel != null) channel.Dispose();
                _peer.Dispose();
                throw;
            }
            _pump = new Thread(Pump);
            _pump.IsBackground = true;
            _pump.Name = host ? "ifz-webrtc-host" : "ifz-webrtc-guest";
            _pump.Start();
        }

        public void AcceptOffer(string sdp)
        {
            if (_host) throw new InvalidOperationException("host does not accept an offer");
            _peer.SetRemoteDescription("offer", sdp);
            _peer.SetLocalDescription("answer");
        }

        public void AcceptAnswer(string sdp)
        {
            if (!_host) throw new InvalidOperationException("guest does not accept an answer");
            _peer.SetRemoteDescription("answer", sdp);
        }

        public void AcceptCandidate(string candidate, string mid)
        {
            if (!string.IsNullOrEmpty(candidate)) _peer.AddRemoteCandidate(candidate, mid);
        }

        private void AttachChannel(LibDataChannelDataChannel channel)
        {
            lock (_gate)
            {
                if (_channel != null || _disposed) { channel.Dispose(); return; }
                _channel = channel;
                channel.ClosedEvent += delegate(string reason)
                {
                    if (!IsReady) Fail(reason);
                };
            }
        }

        private void Pump()
        {
            try
            {
                while (!_disposed)
                {
                    LibDataChannelPeer.Event value;
                    while (_peer.TryDequeue(out value))
                        HandlePeerEvent(value);
                    LibDataChannelDataChannel channel = _channel;
                    if (channel != null && _link == null) channel.Tick();
                    TryReady();
                    if (!_disposed) _peer.WaitForEvents(100);
                }
            }
            catch (Exception e)
            {
                if (!_disposed) Fail("WebRTC 传输异常：" + e.Message);
            }
        }

        private void HandlePeerEvent(LibDataChannelPeer.Event value)
        {
            if (_disposed || value == null) return;
            if (value.Kind == LibDataChannelPeer.EventKind.LocalDescription)
            {
                if (string.IsNullOrEmpty(value.Text) || value.Text.Length > 60 * 1024
                    || !value.Text.StartsWith("v=0", StringComparison.Ordinal))
                {
                    Fail("WebRTC 生成了无效的会话描述");
                    return;
                }
                JObject message = new JObject();
                message["type"] = value.Type == "offer" ? "offer" : "answer";
                if (_host) message["peerId"] = _peerId;
                message["sdp"] = value.Text;
                if (!_signal.Enqueue(message) && !IsReady)
                    Fail("Cloudflare 信令发送失败");
            }
            else if (value.Kind == LibDataChannelPeer.EventKind.LocalCandidate)
            {
                if (_link != null) return;
                JObject message = new JObject();
                message["type"] = "ice";
                if (_host) message["peerId"] = _peerId;
                message["candidate"] = value.Text ?? "";
                if (!string.IsNullOrEmpty(value.Type)) message["sdpMid"] = value.Type;
                else message["sdpMid"] = JValue.CreateNull();
                message["sdpMLineIndex"] = 0;
                if (!_signal.Enqueue(message) && !IsReady)
                    Fail("Cloudflare 信令发送失败");
            }
            else if (value.Kind == LibDataChannelPeer.EventKind.IncomingChannel)
            {
                if (_channel != null || value.Channel == null)
                {
                    if (value.Channel != null) value.Channel.Dispose();
                    return;
                }
                if (!string.Equals(value.Channel.Label, "ifz-game", StringComparison.Ordinal))
                {
                    value.Channel.Dispose();
                    Fail("WebRTC 收到了未知的数据通道");
                    return;
                }
                AttachChannel(value.Channel);
            }
            else if (value.Kind == LibDataChannelPeer.EventKind.State)
            {
                if (value.State == LibDataChannelNative.RtcFailed
                    || value.State == LibDataChannelNative.RtcClosed) Fail(ConnectionFailure());
                else if (value.State == LibDataChannelNative.RtcDisconnected)
                    MarkDisconnected();
                else MarkConnected();
            }
            else if (value.Kind == LibDataChannelPeer.EventKind.IceState)
            {
                if (value.State == LibDataChannelNative.IceFailed
                    || value.State == LibDataChannelNative.IceClosed) Fail(ConnectionFailure());
                else if (value.State == LibDataChannelNative.IceDisconnected)
                    MarkDisconnected();
                else if (value.State == LibDataChannelNative.IceConnected
                    || value.State == LibDataChannelNative.IceCompleted)
                    MarkConnected();
            }
        }

        private void MarkDisconnected()
        {
            lock (_gate)
            {
                if (_disconnected) return;
                _disconnected = true;
                _disconnectedAt = Stopwatch.GetTimestamp();
            }
        }

        private void MarkConnected()
        {
            lock (_gate) _disconnected = false;
        }

        private string ConnectionFailure()
        {
            return _turnUnavailable
                ? "打洞失败，Cloudflare TURN 不可用"
                : "WebRTC P2P/中转连接失败";
        }

        private void TryReady()
        {
            LibDataChannelSelectedPair selected;
            LibDataChannelDataChannel channel = _channel;
            if (_disposed) return;
            if (_link == null && Stopwatch.GetTimestamp() - _startedAt
                > NegotiationTimeoutMs * Stopwatch.Frequency / 1000)
            {
                Fail(_turnUnavailable ? "打洞失败，Cloudflare TURN 不可用" : "WebRTC 连接超时");
                return;
            }
            if (channel == null || !channel.IsOpen || _link != null)
            {
                if (_disconnected && Stopwatch.GetTimestamp() - _disconnectedAt
                    > DisconnectGraceMs * Stopwatch.Frequency / 1000)
                    Fail("WebRTC 网络连接中断");
                return;
            }
            if (!_peer.TryGetSelectedPair(out selected) || selected == null) return;
            string candidate = selected.CandidateType;
            if (candidate != "host" && candidate != "srflx" && candidate != "prflx"
                && candidate != "relay")
            {
                Fail("WebRTC 未能确认所选网络路径");
                return;
            }
            var link = new WebRtcDataChannelLink(channel, candidate,
                WebRtcDataChannelLink.ProtocolEpoch);
            link.OnDropped += delegate(string reason)
            {
                if (!_disposed) Fail("WebRTC 数据通道中断：" + reason);
            };
            link.Released += delegate(WebRtcDataChannelLink source)
            {
                if (!_disposed) Fail("WebRTC 数据通道已结束");
            };
            lock (_gate)
            {
                if (_disposed) { link.Dispose(); return; }
                _link = link;
            }
            Action<CloudflareWebRtcConnection, WebRtcDataChannelLink> handler = Ready;
            if (handler != null)
                try { handler(this, link); }
                catch (Exception e) { Fail("接入 WebRTC 会话失败：" + e.Message); }
        }

        private void Fail(string reason)
        {
            if (Interlocked.Exchange(ref _failed, 1) != 0) return;
            WebRtcDataChannelLink link = _link;
            if (link != null) link.Abort(reason ?? "WebRTC 连接失败");
            Action<CloudflareWebRtcConnection, string> handler = Failed;
            if (handler != null)
                try { handler(this, reason ?? "WebRTC 连接失败"); }
                catch (Exception) { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _peer.Wake();
            Thread pump = _pump;
            if (pump != null && pump != Thread.CurrentThread) pump.Join(1000);
            WebRtcDataChannelLink link;
            lock (_gate) { link = _link; _link = null; _channel = null; }
            if (link != null) link.Dispose();
            _peer.Dispose();
        }
    }

    /// <summary>Owns the room's persistent host signalling socket and up to seven peers.</summary>
    public sealed class CloudflareWebRtcHost : IDisposable
    {
        private const int MaxPeers = 7;
        private string _signalUrl, _hostToken;
        private readonly object _gate = new object();
        private readonly Dictionary<string, CloudflareWebRtcConnection> _connections =
            new Dictionary<string, CloudflareWebRtcConnection>();
        private readonly List<string> _pending = new List<string>();
        private CloudflareSignalingClient _signal;
        private string[] _iceServers;
        private bool _turnUnavailable;
        private int _disposed;
        private int _reconnectArmed;
        private int _failureReported;
        private Timer _turnRefresh;

        public event Action<string, WebRtcDataChannelLink> PeerReady;
        public event Action<string, string> PeerDropped;
        public event Action<string> SignallingFailed;

        public CloudflareWebRtcHost(string signalUrl, string hostToken)
        {
            if (!CloudflareSignalingClient.IsValidSignalEndpoint(signalUrl))
                throw new ArgumentException("invalid Cloudflare signal URL", "signalUrl");
            _signalUrl = signalUrl;
            _hostToken = hostToken;
        }

        public bool Start()
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            CloudflareSignalingClient signal = CreateSignal();
            _signal = signal;
            return signal.Start();
        }

        private CloudflareSignalingClient CreateSignal()
        {
            string signalUrl, hostToken;
            lock (_gate) { signalUrl = _signalUrl; hostToken = _hostToken; }
            var signal = new CloudflareSignalingClient(signalUrl, hostToken);
            signal.Opened += delegate
            {
                Interlocked.Exchange(ref _failureReported, 0);
                JObject request = new JObject();
                request["type"] = "turn-request";
                if (!signal.Enqueue(request)) ReportSignallingFailure("Cloudflare 信令请求发送失败");
            };
            signal.Message += OnMessage;
            signal.ClosedEvent += delegate(string reason)
            {
                // Established peers stay alive without the control plane.
                if (ConnectionSnapshot().Length == 0
                    && Interlocked.Exchange(ref _failureReported, 1) == 0)
                    ReportSignallingFailure(string.IsNullOrEmpty(reason)
                        ? "Cloudflare 信令不可达" : reason);
                ScheduleSignalReconnect(signal);
            };
            return signal;
        }

        public bool Reconfigure(string signalUrl, string hostToken)
        {
            if (Volatile.Read(ref _disposed) != 0
                || !CloudflareSignalingClient.IsValidSignalEndpoint(signalUrl)
                || string.IsNullOrEmpty(hostToken)) return false;
            CloudflareSignalingClient previous;
            lock (_gate)
            {
                _signalUrl = signalUrl;
                _hostToken = hostToken;
                previous = _signal;
                _signal = null;
            }
            if (previous != null) previous.Dispose();
            CloudflareSignalingClient next = CreateSignal();
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) { next.Dispose(); return false; }
                _signal = next;
            }
            if (next.Start()) return true;
            ReportSignallingFailure("Cloudflare 信令重新登记失败");
            return false;
        }

        private void ScheduleSignalReconnect(CloudflareSignalingClient closed)
        {
            if (Volatile.Read(ref _disposed) != 0
                || Interlocked.Exchange(ref _reconnectArmed, 1) != 0) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool handedOff = false;
                try
                {
                    Thread.Sleep(3000);
                    if (Volatile.Read(ref _disposed) != 0) return;
                    lock (_gate)
                        if (!ReferenceEquals(_signal, closed)) return;
                    closed.Dispose();
                    CloudflareSignalingClient next = CreateSignal();
                    _signal = next;
                    Interlocked.Exchange(ref _reconnectArmed, 0);
                    handedOff = true;
                    if (!next.Start()) ScheduleSignalReconnect(next);
                }
                finally { if (!handedOff) Interlocked.Exchange(ref _reconnectArmed, 0); }
            });
        }

        private void OnMessage(CloudflareSignalMessage message)
        {
            if (message == null || Volatile.Read(ref _disposed) != 0) return;
            if (message.Type == "turn-credentials")
            {
                string error;
                string[] servers = message.BuildIceServerUris(out error).ToArray();
                if (servers.Length == 0) { ReportSignallingFailure("Cloudflare TURN 凭据无效"); return; }
                List<string> waiting;
                lock (_gate)
                {
                    _iceServers = servers;
                    _turnUnavailable = false;
                    waiting = new List<string>(_pending);
                    _pending.Clear();
                }
                for (int i = 0; i < waiting.Count; i++) StartPeer(waiting[i]);
                ScheduleTurnRefresh(TimeSpan.FromHours(5));
            }
            else if (message.Type == "turn-unavailable")
            {
                List<string> waiting;
                lock (_gate)
                {
                    _turnUnavailable = true;
                    _iceServers = new[] { "stun:stun.cloudflare.com:3478" };
                    waiting = new List<string>(_pending);
                    _pending.Clear();
                }
                for (int i = 0; i < waiting.Count; i++) StartPeer(waiting[i]);
                ScheduleTurnRefresh(TimeSpan.FromMinutes(10));
            }
            else if (message.Type == "peer-joined")
            {
                bool startNow = false;
                lock (_gate)
                {
                    if (_connections.ContainsKey(message.PeerId) || _pending.Contains(message.PeerId)) return;
                    if (_connections.Count + _pending.Count >= MaxPeers) return;
                    if (_iceServers == null) _pending.Add(message.PeerId);
                    else startNow = true;
                }
                if (startNow) StartPeer(message.PeerId);
            }
            else if (message.Type == "answer")
            {
                CloudflareWebRtcConnection connection = ConnectionFor(message.PeerId);
                if (connection == null) return;
                try { connection.AcceptAnswer(message.Sdp); }
                catch (Exception) { DropPeer(message.PeerId, "WebRTC 会话描述无效"); }
            }
            else if (message.Type == "ice")
            {
                CloudflareWebRtcConnection connection = ConnectionFor(message.PeerId);
                if (connection == null) return;
                try { connection.AcceptCandidate(message.Candidate, message.SdpMid); }
                catch (Exception) { DropPeer(message.PeerId, "WebRTC 候选地址无效"); }
            }
            else if (message.Type == "peer-left")
            {
                // The signalling socket can disappear while the negotiated DataChannel
                // remains healthy. Native peer/datachannel state owns teardown in that case.
            }
            else if (message.Type == "peer-unavailable")
            {
                DropPeer(message.PeerId, "对方已离开房间");
            }
        }

        private void StartPeer(string peerId)
        {
            string[] servers;
            bool turnUnavailable;
            CloudflareSignalingClient signal;
            lock (_gate)
            {
                if (_connections.ContainsKey(peerId) || _iceServers == null) return;
                servers = _iceServers;
                turnUnavailable = _turnUnavailable;
                signal = _signal;
            }
            if (signal == null || !signal.IsOpen) return;
            CloudflareWebRtcConnection connection = null;
            try
            {
                connection = new CloudflareWebRtcConnection(signal, true, peerId,
                    servers, turnUnavailable);
                lock (_gate)
                {
                    if (_connections.Count >= MaxPeers) { connection.Dispose(); return; }
                    _connections.Add(peerId, connection);
                }
                connection.Ready += delegate(CloudflareWebRtcConnection source, WebRtcDataChannelLink link)
                {
                    Action<string, WebRtcDataChannelLink> handler = PeerReady;
                    if (handler != null) handler(peerId, link);
                };
                connection.Failed += delegate(CloudflareWebRtcConnection source, string reason)
                {
                    Remove(source.PeerId);
                    Action<string, string> handler = PeerDropped;
                    if (handler != null) handler(peerId, reason);
                };
            }
            catch (Exception e)
            {
                if (connection != null) connection.Dispose();
                Action<string, string> handler = PeerDropped;
                if (handler != null) handler(peerId, "WebRTC 初始化失败：" + e.Message);
            }
        }

        private CloudflareWebRtcConnection ConnectionFor(string peerId)
        {
            lock (_gate)
            {
                CloudflareWebRtcConnection connection;
                _connections.TryGetValue(peerId ?? "", out connection);
                return connection;
            }
        }

        private CloudflareWebRtcConnection[] ConnectionSnapshot()
        {
            lock (_gate)
            {
                var values = new CloudflareWebRtcConnection[_connections.Count];
                _connections.Values.CopyTo(values, 0);
                return values;
            }
        }

        private void Remove(string peerId)
        {
            CloudflareWebRtcConnection connection = null;
            lock (_gate)
                if (_connections.TryGetValue(peerId ?? "", out connection)) _connections.Remove(peerId);
            if (connection != null) connection.Dispose();
        }

        private void DropPeer(string peerId, string reason)
        {
            Remove(peerId);
            Action<string, string> handler = PeerDropped;
            if (handler != null) handler(peerId, reason);
        }

        private void ReportSignallingFailure(string reason)
        {
            Action<string> handler = SignallingFailed;
            if (handler != null) handler(reason);
        }

        private void ScheduleTurnRefresh(TimeSpan delay)
        {
            Timer previous;
            lock (_gate)
            {
                previous = _turnRefresh;
                if (Volatile.Read(ref _disposed) != 0) return;
                _turnRefresh = new Timer(delegate
                {
                    if (Volatile.Read(ref _disposed) != 0) return;
                    CloudflareSignalingClient signal;
                    lock (_gate) signal = _signal;
                    if (signal == null || !signal.IsOpen) return;
                    JObject request = new JObject();
                    request["type"] = "turn-request";
                    signal.Enqueue(request);
                }, null, delay, Timeout.InfiniteTimeSpan);
            }
            if (previous != null) previous.Dispose();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Timer refresh;
            lock (_gate) { refresh = _turnRefresh; _turnRefresh = null; }
            if (refresh != null) refresh.Dispose();
            CloudflareWebRtcConnection[] connections = ConnectionSnapshot();
            lock (_gate)
            {
                _connections.Clear();
                _pending.Clear();
            }
            for (int i = 0; i < connections.Length; i++) connections[i].Dispose();
            CloudflareSignalingClient signal = _signal;
            _signal = null;
            if (signal != null) signal.Dispose();
        }
    }

    /// <summary>One guest seat: join ticket, signalling, native ICE and the game link.</summary>
    public sealed class CloudflareWebRtcGuest : IDisposable
    {
        private readonly NetLobby.JoinTicket _ticket;
        private readonly object _gate = new object();
        private CloudflareSignalingClient _signal;
        private CloudflareWebRtcConnection _connection;
        private string[] _iceServers;
        private string _pendingOffer;
        private bool _turnUnavailable;
        private int _disposed;
        private int _finished;

        public event Action<WebRtcDataChannelLink> Ready;
        public event Action<string> Failed;
        public bool IsReady { get { lock (_gate) return _connection != null && _connection.IsReady; } }

        public CloudflareWebRtcGuest(NetLobby.JoinTicket ticket)
        {
            if (ticket == null || !NetLobby.ValidCode(ticket.Code)
                || !CloudflareSignalingClient.IsValidSignalEndpoint(ticket.SignalUrl))
                throw new ArgumentException("invalid join ticket", "ticket");
            _ticket = ticket;
        }

        public bool Start()
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            var signal = new CloudflareSignalingClient(_ticket.SignalUrl, _ticket.JoinToken);
            _signal = signal;
            signal.Opened += delegate
            {
                JObject request = new JObject();
                request["type"] = "turn-request";
                if (!signal.Enqueue(request)) ReportFailure("Cloudflare 信令请求发送失败");
            };
            signal.Message += OnMessage;
            signal.ClosedEvent += delegate(string reason)
            {
                CloudflareWebRtcConnection active;
                lock (_gate) active = _connection;
                if (active == null || !active.IsReady)
                    ReportFailure(string.IsNullOrEmpty(reason)
                        ? "Cloudflare 信令不可达" : reason);
            };
            return signal.Start();
        }

        private void OnMessage(CloudflareSignalMessage message)
        {
            if (message == null || Volatile.Read(ref _disposed) != 0) return;
            if (message.Type == "turn-credentials")
            {
                string error;
                string[] servers = message.BuildIceServerUris(out error).ToArray();
                if (servers.Length == 0) { ReportFailure("Cloudflare TURN 凭据无效"); return; }
                Configure(servers, false);
            }
            else if (message.Type == "turn-unavailable")
            {
                Configure(new[] { "stun:stun.cloudflare.com:3478" }, true);
            }
            else if (message.Type == "offer")
            {
                StartOrAcceptOffer(message.Sdp);
            }
            else if (message.Type == "host-offline")
            {
                ReportFailure("房主当前离线，请稍后重试。");
            }
        }

        private void Configure(string[] servers, bool turnUnavailable)
        {
            string offer = null;
            lock (_gate)
            {
                if (_iceServers != null) return;
                _iceServers = servers;
                _turnUnavailable = turnUnavailable;
                offer = _pendingOffer;
                _pendingOffer = null;
            }
            if (offer != null) CreateConnection(offer);
        }

        private void StartOrAcceptOffer(string sdp)
        {
            CloudflareWebRtcConnection connection;
            lock (_gate)
            {
                connection = _connection;
                if (connection == null && _iceServers == null) { _pendingOffer = sdp; return; }
            }
            if (connection != null) return;
            CreateConnection(sdp);
        }

        private void CreateConnection(string offer)
        {
            string[] servers;
            bool turnUnavailable;
            lock (_gate)
            {
                if (_connection != null || _iceServers == null) return;
                servers = _iceServers;
                turnUnavailable = _turnUnavailable;
            }
            CloudflareWebRtcConnection connection = null;
            try
            {
                connection = new CloudflareWebRtcConnection(_signal, false, _ticket.PeerId,
                    servers, turnUnavailable);
                connection.AcceptOffer(offer);
                lock (_gate)
                {
                    if (_connection != null) { connection.Dispose(); return; }
                    _connection = connection;
                }
                connection.Ready += delegate(CloudflareWebRtcConnection source, WebRtcDataChannelLink link)
                {
                    if (Interlocked.Exchange(ref _finished, 1) != 0) return;
                    Action<WebRtcDataChannelLink> handler = Ready;
                    if (handler != null) handler(link);
                };
                connection.Failed += delegate(CloudflareWebRtcConnection source, string reason)
                {
                    ReportFailure(reason);
                };
            }
            catch (Exception e)
            {
                if (connection != null) connection.Dispose();
                ReportFailure("WebRTC 初始化失败：" + e.Message);
            }
        }

        private void ReportFailure(string reason)
        {
            CloudflareWebRtcConnection active;
            lock (_gate) active = _connection;
            if (active != null && active.IsReady) return;
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            Action<string> handler = Failed;
            if (handler != null) handler(reason ?? "WebRTC 连接失败");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CloudflareWebRtcConnection connection;
            lock (_gate) { connection = _connection; _connection = null; }
            if (connection != null) connection.Dispose();
            CloudflareSignalingClient signal = _signal;
            _signal = null;
            if (signal != null) signal.Dispose();
        }
    }
}
