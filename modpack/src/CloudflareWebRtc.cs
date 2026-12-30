using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace IFZ.ModPack
{
    internal sealed class CloudflareIceQueue
    {
        internal const int MaxCandidates = 96;
        private readonly List<KeyValuePair<string, string>> _entries =
            new List<KeyValuePair<string, string>>();

        internal int Count { get { return _entries.Count; } }

        internal bool TryAdd(string candidate, string mid)
        {
            if (string.IsNullOrEmpty(candidate) || candidate.Length > 4096
                || !candidate.StartsWith("candidate:", StringComparison.Ordinal)
                || (mid ?? "").Length > 128 || _entries.Count >= MaxCandidates) return false;
            _entries.Add(new KeyValuePair<string, string>(candidate, mid ?? ""));
            return true;
        }

        internal List<KeyValuePair<string, string>> TakeAll()
        {
            var copy = new List<KeyValuePair<string, string>>(_entries);
            _entries.Clear();
            return copy;
        }

        internal void Clear() { _entries.Clear(); }
    }

    internal sealed class CloudflareWebRtcConnection : IDisposable
    {
        private readonly CloudflareSignalingClient _signal;
        private readonly bool _host;
        private readonly string _peerId;
        private readonly bool _turnUnavailable;
        private readonly LibDataChannelPeer _peer;
        private readonly object _gate = new object();
        private readonly object _eventGate = new object();
        [ThreadStatic] private static int s_callbackDepth;
        private volatile LibDataChannelDataChannel _channel;
        private volatile LibDataChannelDataChannel _fastChannel;
        private volatile WebRtcDataChannelLink _link;
        private Thread _pump;
        private int _disposed;
        private int _eventCallbacks;
        private volatile bool _readyDelivered;
        private int _failed;
        private int _started;
        private bool _disconnected;
        private long _disconnectedAt;
        private long _nextPathRefreshAt;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        private const long DisconnectGraceMs = 5000;
        private const long NegotiationTimeoutMs = 25000;
        private const long PathRefreshMs = 1000;
        private const int ShutdownWaitMs = 500;

        public event Action<CloudflareWebRtcConnection, WebRtcDataChannelLink> Ready;
        public event Action<CloudflareWebRtcConnection, string> Failed;
        public string PeerId { get { return _peerId; } }
        public bool IsReady { get { lock (_gate) return _link != null; } }
        public bool ReadyDelivered { get { return _readyDelivered; } }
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
                    LibDataChannelDataChannel fast = _peer.CreateFastDataChannel("ifz-fast");
                    AttachFastChannel(fast);
                    _peer.SetLocalDescription("offer");
                }
            }
            catch
            {
                LibDataChannelDataChannel channel = _channel;
                _channel = null;
                if (channel != null) channel.Dispose();
                LibDataChannelDataChannel fast = _fastChannel;
                _fastChannel = null;
                if (fast != null) fast.Dispose();
                _peer.Dispose();
                throw;
            }
            _pump = new Thread(Pump);
            _pump.IsBackground = true;
            _pump.Name = host ? "ifz-webrtc-host" : "ifz-webrtc-guest";
        }

        public void StartPump()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _started != 0) return;
                _started = 1;
                try { _pump.Start(); }
                catch
                {
                    _started = 0;
                    throw;
                }
            }
        }

        public void AcceptOffer(string sdp)
        {
            if (_host) throw new InvalidOperationException("host does not accept an offer");
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException("CloudflareWebRtcConnection");
                _peer.SetRemoteDescription("offer", sdp);
                _peer.SetLocalDescription("answer");
            }
        }

        public void AcceptAnswer(string sdp)
        {
            if (!_host) throw new InvalidOperationException("guest does not accept an answer");
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException("CloudflareWebRtcConnection");
                _peer.SetRemoteDescription("answer", sdp);
            }
        }

        public void AcceptCandidate(string candidate, string mid)
        {
            if (string.IsNullOrEmpty(candidate)) return;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException("CloudflareWebRtcConnection");
                _peer.AddRemoteCandidate(candidate, mid);
            }
        }

        private void AttachChannel(LibDataChannelDataChannel channel)
        {
            lock (_gate)
            {
                if (_channel != null || Volatile.Read(ref _disposed) != 0) { channel.Dispose(); return; }
                _channel = channel;
                channel.ClosedEvent += delegate(string reason)
                {
                    if (!IsReady) Fail(reason);
                };
            }
        }

        private void AttachFastChannel(LibDataChannelDataChannel channel)
        {
            lock (_gate)
            {
                if (channel == null || ReferenceEquals(channel, _channel)
                    || _fastChannel != null || Volatile.Read(ref _disposed) != 0)
                {
                    if (channel != null) channel.Dispose();
                    return;
                }
                _fastChannel = channel;
                WebRtcDataChannelLink link = _link;
                if (link != null) link.AttachFast(channel);
            }
        }

        private void Pump()
        {
            try
            {
                while (Volatile.Read(ref _disposed) == 0)
                {
                    LibDataChannelPeer.Event value;
                    while (_peer.TryDequeue(out value))
                        HandlePeerEvent(value);
                    LibDataChannelDataChannel channel = _channel;
                    if (channel != null && _link == null) channel.Tick();
                    LibDataChannelDataChannel fast = _fastChannel;
                    if (fast != null && _link == null) fast.Tick();
                    TryReady();
                    if (Volatile.Read(ref _disposed) == 0) _peer.WaitForEvents(100);
                }
            }
            catch (Exception e)
            {
                if (Volatile.Read(ref _disposed) == 0) Fail("WebRTC 传输异常：" + e.Message);
            }
            finally
            {
                WebRtcDataChannelLink link;
                LibDataChannelDataChannel channel;
                LibDataChannelDataChannel fast;
                lock (_gate)
                {
                    link = _link;
                    channel = _channel;
                    fast = _fastChannel;
                    _link = null;
                    _channel = null;
                    _fastChannel = null;
                }
                if (link != null) link.Dispose();
                else
                {
                    if (channel != null) channel.Dispose();
                    if (fast != null) fast.Dispose();
                }
                _peer.Dispose();
                lock (_gate)
                {
                    _started = 2;
                    Monitor.PulseAll(_gate);
                }
            }
        }

        private void HandlePeerEvent(LibDataChannelPeer.Event value)
        {
            if (Volatile.Read(ref _disposed) != 0 || value == null) return;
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
                LibDataChannelDataChannel incoming = value.Channel;
                if (incoming == null) return;
                if (string.Equals(incoming.Label, "ifz-game", StringComparison.Ordinal))
                {
                    if (_channel != null) { incoming.Dispose(); return; }
                    AttachChannel(incoming);
                    return;
                }
                if (string.Equals(incoming.Label, "ifz-fast", StringComparison.Ordinal))
                {
                    if (_fastChannel != null) { incoming.Dispose(); return; }
                    AttachFastChannel(incoming);
                    return;
                }
                incoming.Dispose();
                Fail("WebRTC 收到了未知的数据通道");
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
                {
                    _nextPathRefreshAt = 0;
                    MarkConnected();
                }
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
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_link != null)
            {
                long pathNow = Stopwatch.GetTimestamp();
                if (pathNow >= _nextPathRefreshAt)
                {
                    _nextPathRefreshAt = pathNow + PathRefreshMs * Stopwatch.Frequency / 1000;
                    if (_peer.TryGetSelectedPair(out selected) && selected != null
                        && (selected.CandidateType == "host" || selected.CandidateType == "srflx"
                            || selected.CandidateType == "prflx" || selected.CandidateType == "relay"))
                        _link.UpdateCandidateType(selected.CandidateType);
                }
                if (_disconnected && Stopwatch.GetTimestamp() - _disconnectedAt
                    > DisconnectGraceMs * Stopwatch.Frequency / 1000)
                    Fail("WebRTC 网络连接中断");
                return;
            }
            if (_link == null && Stopwatch.GetTimestamp() - _startedAt
                > NegotiationTimeoutMs * Stopwatch.Frequency / 1000)
            {
                Fail(_turnUnavailable ? "打洞失败，Cloudflare TURN 不可用" : "WebRTC 连接超时");
                return;
            }
            if (channel == null || !channel.IsOpen)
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
            var link = new WebRtcDataChannelLink(channel, _fastChannel, candidate,
                WebRtcDataChannelLink.ProtocolEpoch);
            link.OnDropped += delegate(string reason)
            {
                // Fail removes the host's peer and disposes the link. Let NetSession
                // consume pre-close frames first; Released below completes teardown.
                if (Volatile.Read(ref _disposed) == 0 && !link.HasPendingMessages)
                    Fail("WebRTC 数据通道中断：" + reason);
            };
            link.Released += delegate(WebRtcDataChannelLink source)
            {
                if (Volatile.Read(ref _disposed) == 0) Fail("WebRTC 数据通道已结束");
            };
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) { link.Dispose(); return; }
                _link = link;
                _nextPathRefreshAt = Stopwatch.GetTimestamp() + PathRefreshMs * Stopwatch.Frequency / 1000;
            }
            if (Volatile.Read(ref _disposed) != 0) { link.Dispose(); return; }
            if (!BeginCallback()) { link.Dispose(); return; }
            Exception callbackFailure = null;
            try
            {
                Action<CloudflareWebRtcConnection, WebRtcDataChannelLink> handler = Ready;
                if (handler != null)
                    handler(this, link);
                _readyDelivered = true;
            }
            catch (Exception e) { callbackFailure = e; }
            finally { EndCallback(); }
            if (callbackFailure != null)
                Fail("接入 WebRTC 会话失败：" + callbackFailure.Message);
        }

        private void Fail(string reason)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (Interlocked.Exchange(ref _failed, 1) != 0) return;
            WebRtcDataChannelLink link = _link;
            if (link != null) link.Abort(reason ?? "WebRTC 连接失败");
            if (!BeginCallback()) return;
            try
            {
                Action<CloudflareWebRtcConnection, string> handler = Failed;
                if (handler != null)
                    try { handler(this, reason ?? "WebRTC 连接失败"); }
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
                s_callbackDepth++;
                return true;
            }
        }

        private void EndCallback()
        {
            lock (_eventGate)
            {
                if (_eventCallbacks > 0) _eventCallbacks--;
                if (s_callbackDepth > 0) s_callbackDepth--;
                if (_eventCallbacks == 0) Monitor.PulseAll(_eventGate);
            }
        }

        private void WaitForCallbacks(int timeoutMs)
        {
            if (timeoutMs <= 0 || s_callbackDepth > 0) return;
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

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            int waitStarted = Environment.TickCount;
            Interlocked.Exchange(ref _failed, 1);
            _peer.Wake();
            WebRtcDataChannelLink link;
            LibDataChannelDataChannel channel;
            LibDataChannelDataChannel fast;
            bool disposeNative;
            lock (_gate)
            {
                disposeNative = _started == 0;
                link = disposeNative ? _link : null;
                channel = disposeNative ? _channel : null;
                fast = disposeNative ? _fastChannel : null;
                if (disposeNative)
                {
                    _link = null;
                    _channel = null;
                    _fastChannel = null;
                    _started = 2;
                }
            }
            if (disposeNative)
            {
                if (link != null) link.Dispose();
                else
                {
                    if (channel != null) channel.Dispose();
                    if (fast != null) fast.Dispose();
                }
                _peer.Dispose();
            }
            Thread pump = _pump;
            if (!disposeNative && pump != null && pump != Thread.CurrentThread)
            {
                int remaining = RemainingWaitMs(waitStarted, ShutdownWaitMs);
                if (remaining > 0)
                    try { pump.Join(remaining); } catch (Exception) { }
            }
            WaitForCallbacks(RemainingWaitMs(waitStarted, ShutdownWaitMs));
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
        private CloudflareSignalingClient _reconnectFor;
        private Thread _reconnectThread;
        private int _failureReported;
        private Timer _turnRefresh;
        private long _nextTurnRequestAt;

        public event Action<string, WebRtcDataChannelLink> PeerReady;
        public event Action<string, string> PeerDropped;
        public event Action<string> SignallingFailed;
        public event Action SignallingOpened;
        public event Action SignallingClosed;

        public bool SignallingReady
        {
            get
            {
                lock (_gate) return _signal != null && _signal.IsOpen;
            }
        }

        public CloudflareWebRtcHost(string signalUrl, string hostToken)
        {
            if (!CloudflareSignalingClient.IsValidSignalEndpoint(signalUrl))
                throw new ArgumentException("invalid Cloudflare signal URL", "signalUrl");
            _signalUrl = signalUrl;
            _hostToken = hostToken;
        }

        public bool Start()
        {
            CloudflareSignalingClient signal;
            bool started;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _signal != null) return false;
                signal = CreateSignal();
                _signal = signal;
                started = signal.Start();
                if (!started && ReferenceEquals(_signal, signal)) _signal = null;
            }
            if (!started) signal.Dispose();
            return started;
        }

        private CloudflareSignalingClient CreateSignal()
        {
            string signalUrl, hostToken;
            lock (_gate) { signalUrl = _signalUrl; hostToken = _hostToken; }
            var signal = new CloudflareSignalingClient(signalUrl, hostToken);
            signal.Opened += delegate
            {
                Interlocked.Exchange(ref _failureReported, 0);
                RequestTurnIfDue(signal);
                ResumeTurnRefresh(signal);
                Action handler = SignallingOpened;
                if (handler != null)
                    try { handler(); }
                    catch (Exception e) { ModPackLog.Warn("Cloudflare signalling callback failed: " + e.Message); }
            };
            signal.Message += delegate(CloudflareSignalMessage message)
            {
                if (IsCurrentSignal(signal)) OnMessage(signal, message);
            };
            signal.ClosedEvent += delegate(string reason)
            {
                if (!IsCurrentSignal(signal)) return;
                lock (_gate)
                {
                    if (reason != null && reason.IndexOf("过于频繁", StringComparison.Ordinal) >= 0)
                        _nextTurnRequestAt = DeadlineAfter(TimeSpan.FromMinutes(10));
                    else if (_iceServers == null) _nextTurnRequestAt = 0L;
                }
                // Established peers stay alive without the control plane.
                if (ConnectionSnapshot().Length == 0
                    && Interlocked.Exchange(ref _failureReported, 1) == 0)
                    ReportSignallingFailure(string.IsNullOrEmpty(reason)
                        ? "Cloudflare 信令不可达" : reason);
                Action handler = SignallingClosed;
                if (handler != null)
                    try { handler(); }
                    catch (Exception e) { ModPackLog.Warn("Cloudflare close callback failed: " + e.Message); }
                ScheduleSignalReconnect(signal);
            };
            return signal;
        }

        public bool Reconfigure(string signalUrl, string hostToken)
        {
            if (Volatile.Read(ref _disposed) != 0
                || !CloudflareSignalingClient.IsValidSignalEndpoint(signalUrl)
                || string.IsNullOrEmpty(hostToken) || hostToken.Length < 40
                || hostToken.Length > 128) return false;
            CloudflareSignalingClient previous = null, next = null;
            CloudflareWebRtcConnection[] detached = null;
            Timer refresh = null;
            bool started = false;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                if (_signal != null && string.Equals(_signalUrl, signalUrl, StringComparison.Ordinal)
                    && string.Equals(_hostToken, hostToken, StringComparison.Ordinal)) return true;
                _signalUrl = signalUrl;
                _hostToken = hostToken;
                previous = _signal;
                _signal = null;
                detached = DetachUnreadyConnectionsLocked();
                _iceServers = null;
                _turnUnavailable = false;
                _nextTurnRequestAt = 0;
                refresh = _turnRefresh;
                _turnRefresh = null;
                next = CreateSignal();
                _signal = next;
                _reconnectFor = null;
                started = next.Start();
                if (!started && ReferenceEquals(_signal, next)) _signal = null;
            }
            if (previous != null) previous.Dispose();
            if (refresh != null) refresh.Dispose();
            DisposeConnections(detached);
            if (started) return true;
            if (next != null) next.Dispose();
            ReportSignallingFailure("Cloudflare 信令重新登记失败");
            return false;
        }

        private void ScheduleSignalReconnect(CloudflareSignalingClient closed)
        {
            Thread worker = null;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || !ReferenceEquals(_signal, closed)
                    || _reconnectFor != null || _reconnectThread != null) return;
                _reconnectFor = closed;
                worker = new Thread(delegate()
                {
                    bool retry = true;
                    CloudflareSignalingClient retrySignal = closed;
                    try
                    {
                        for (int wait = 0; wait < 60 && Volatile.Read(ref _disposed) == 0; wait++)
                            Thread.Sleep(50);
                        if (Volatile.Read(ref _disposed) != 0) return;
                        CloudflareWebRtcConnection[] detached = null;
                        CloudflareSignalingClient next = null;
                        lock (_gate)
                        {
                            if (Volatile.Read(ref _disposed) != 0
                                || !ReferenceEquals(_signal, closed)) return;
                            detached = DetachUnreadyConnectionsLocked();
                            next = CreateSignal();
                            _signal = next;
                            retrySignal = next;
                            if (next.Start())
                            {
                                retry = false;
                                retrySignal = null;
                                if (ReferenceEquals(_reconnectFor, closed))
                                    _reconnectFor = null;
                            }
                        }
                        closed.Dispose();
                        DisposeConnections(detached);
                    }
                    catch (Exception e)
                    {
                        if (Interlocked.Exchange(ref _failureReported, 1) == 0)
                            ModPackLog.Warn("Cloudflare signal reconnect failed: " + e.Message);
                    }
                    finally
                    {
                        lock (_gate)
                        {
                            if (ReferenceEquals(_reconnectFor, closed))
                                _reconnectFor = null;
                            if (ReferenceEquals(_reconnectThread, Thread.CurrentThread))
                                _reconnectThread = null;
                        }
                    }
                    if (retry && retrySignal != null && Volatile.Read(ref _disposed) == 0)
                        ScheduleSignalReconnect(retrySignal);
                });
                worker.IsBackground = true;
                worker.Name = "ifz-cloudflare-reconnect";
                _reconnectThread = worker;
                try { worker.Start(); }
                catch (Exception e)
                {
                    if (ReferenceEquals(_reconnectThread, worker)) _reconnectThread = null;
                    if (ReferenceEquals(_reconnectFor, closed)) _reconnectFor = null;
                    ModPackLog.Warn("Cloudflare signal reconnect could not start: " + e.Message);
                }
            }
        }

        private bool IsCurrentSignal(CloudflareSignalingClient signal)
        {
            lock (_gate) return ReferenceMatchesLocked(signal);
        }

        private bool ReferenceMatchesLocked(CloudflareSignalingClient signal)
        {
            return signal != null && ReferenceEquals(_signal, signal)
                && Volatile.Read(ref _disposed) == 0;
        }

        private CloudflareWebRtcConnection[] DetachUnreadyConnectionsLocked()
        {
            List<string> remove = null;
            List<CloudflareWebRtcConnection> detached = null;
            foreach (KeyValuePair<string, CloudflareWebRtcConnection> entry in _connections)
            {
                if (entry.Value != null && entry.Value.ReadyDelivered) continue;
                if (remove == null) remove = new List<string>();
                if (detached == null) detached = new List<CloudflareWebRtcConnection>();
                remove.Add(entry.Key);
                detached.Add(entry.Value);
            }
            if (remove != null)
                for (int i = 0; i < remove.Count; i++) _connections.Remove(remove[i]);
            _pending.Clear();
            return detached == null ? new CloudflareWebRtcConnection[0] : detached.ToArray();
        }

        private static void DisposeConnections(IEnumerable<CloudflareWebRtcConnection> connections)
        {
            if (connections == null) return;
            var pending = new List<CloudflareWebRtcConnection>();
            foreach (CloudflareWebRtcConnection connection in connections)
                if (connection != null) pending.Add(connection);
            if (pending.Count == 0) return;
            if (pending.Count == 1)
            {
                try { pending[0].Dispose(); } catch (Exception) { }
                return;
            }
            System.Threading.Tasks.Parallel.ForEach(pending, delegate(CloudflareWebRtcConnection connection)
            {
                try { connection.Dispose(); } catch (Exception) { }
            });
        }

        private void RequestTurnIfDue(CloudflareSignalingClient signal)
        {
            bool request = false;
            lock (_gate)
            {
                if (!ReferenceMatchesLocked(signal) || !signal.IsOpen) return;
                long now = Stopwatch.GetTimestamp();
                if (_nextTurnRequestAt == 0L || now >= _nextTurnRequestAt)
                {
                    // Suppress reconnect bursts while the credential request is in flight.
                    _nextTurnRequestAt = now + 60L * Stopwatch.Frequency;
                    request = true;
                }
            }
            if (!request) return;
            JObject message = new JObject();
            message["type"] = "turn-request";
            if (!signal.Enqueue(message)) ReportSignallingFailure("Cloudflare 信令请求发送失败");
        }

        private void ResumeTurnRefresh(CloudflareSignalingClient signal)
        {
            long deadline;
            lock (_gate)
            {
                if (!ReferenceMatchesLocked(signal) || _iceServers == null) return;
                deadline = _nextTurnRequestAt;
            }
            long now = Stopwatch.GetTimestamp();
            if (deadline <= now) return;
            double remainingMs = (deadline - now) * 1000d / Stopwatch.Frequency;
            ScheduleTurnRefresh(signal, TimeSpan.FromMilliseconds(Math.Max(1d, remainingMs)));
        }

        private void OnMessage(CloudflareSignalingClient signal, CloudflareSignalMessage message)
        {
            if (message == null || !IsCurrentSignal(signal)) return;
            if (message.Type == "turn-credentials")
            {
                string error;
                string[] servers = message.BuildIceServerUris(out error).ToArray();
                if (servers.Length == 0) { ReportSignallingFailure("Cloudflare TURN 凭据无效"); return; }
                List<string> waiting;
                lock (_gate)
                {
                    if (!ReferenceMatchesLocked(signal)) return;
                    _iceServers = servers;
                    _turnUnavailable = false;
                    _nextTurnRequestAt = DeadlineAfter(TimeSpan.FromHours(5));
                    waiting = new List<string>(_pending);
                    _pending.Clear();
                }
                for (int i = 0; i < waiting.Count; i++) StartPeer(waiting[i], signal);
                ScheduleTurnRefresh(signal, TimeSpan.FromHours(5));
            }
            else if (message.Type == "turn-unavailable")
            {
                List<string> waiting;
                lock (_gate)
                {
                    if (!ReferenceMatchesLocked(signal)) return;
                    _turnUnavailable = true;
                    _iceServers = new[] { "stun:stun.cloudflare.com:3478" };
                    _nextTurnRequestAt = DeadlineAfter(TimeSpan.FromMinutes(10));
                    waiting = new List<string>(_pending);
                    _pending.Clear();
                }
                for (int i = 0; i < waiting.Count; i++) StartPeer(waiting[i], signal);
                ScheduleTurnRefresh(signal, TimeSpan.FromMinutes(10));
            }
            else if (message.Type == "peer-joined")
            {
                bool startNow = false;
                lock (_gate)
                {
                    if (!ReferenceMatchesLocked(signal)) return;
                    if (_connections.ContainsKey(message.PeerId) || _pending.Contains(message.PeerId)) return;
                    if (_connections.Count + _pending.Count >= MaxPeers) return;
                    if (_iceServers == null) _pending.Add(message.PeerId);
                    else startNow = true;
                }
                if (startNow) StartPeer(message.PeerId, signal);
            }
            else if (message.Type == "answer")
            {
                CloudflareWebRtcConnection connection;
                if (!TryConnectionFor(signal, message.PeerId, out connection)) return;
                try { connection.AcceptAnswer(message.Sdp); }
                catch (Exception) { DropPeer(message.PeerId, "WebRTC 会话描述无效", signal); }
            }
            else if (message.Type == "ice")
            {
                CloudflareWebRtcConnection connection;
                if (!TryConnectionFor(signal, message.PeerId, out connection)) return;
                try { connection.AcceptCandidate(message.Candidate, message.SdpMid); }
                catch (Exception) { DropPeer(message.PeerId, "WebRTC 候选地址无效", signal); }
            }
            else if (message.Type == "peer-left")
            {
                CloudflareWebRtcConnection connection;
                lock (_gate)
                {
                    if (!ReferenceEquals(_signal, signal)) return;
                    _pending.Remove(message.PeerId);
                    _connections.TryGetValue(message.PeerId ?? "", out connection);
                }
                if (connection != null && !connection.ReadyDelivered)
                    DropPeer(message.PeerId, "对方已取消加入", signal);
            }
            else if (message.Type == "peer-unavailable")
            {
                CloudflareWebRtcConnection connection;
                lock (_gate)
                {
                    if (!ReferenceEquals(_signal, signal)) return;
                    _pending.Remove(message.PeerId);
                    _connections.TryGetValue(message.PeerId ?? "", out connection);
                }
                // This is a signalling-route miss, not proof that an established
                // DataChannel died. Late ICE can race a guest's signaling close.
                if (connection != null && !connection.ReadyDelivered)
                    DropPeer(message.PeerId, "对方已离开房间", signal);
            }
        }

        private static long DeadlineAfter(TimeSpan delay)
        {
            long milliseconds = Math.Max(0L, (long)delay.TotalMilliseconds);
            return Stopwatch.GetTimestamp() + milliseconds * Stopwatch.Frequency / 1000;
        }

        private void StartPeer(string peerId, CloudflareSignalingClient signal)
        {
            string[] servers;
            bool turnUnavailable;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || !ReferenceEquals(_signal, signal)
                    || _connections.ContainsKey(peerId) || _iceServers == null) return;
                servers = _iceServers;
                turnUnavailable = _turnUnavailable;
            }
            if (signal == null || !signal.IsOpen) return;
            CloudflareWebRtcConnection connection = null;
            try
            {
                connection = new CloudflareWebRtcConnection(signal, true, peerId,
                    servers, turnUnavailable);
                bool rejected;
                lock (_gate)
                {
                    rejected = Volatile.Read(ref _disposed) != 0 || _connections.Count >= MaxPeers
                        || !ReferenceEquals(_signal, signal)
                        || _connections.ContainsKey(peerId);
                    if (!rejected) _connections.Add(peerId, connection);
                }
                if (rejected) { connection.Dispose(); return; }
                connection.Ready += delegate(CloudflareWebRtcConnection source, WebRtcDataChannelLink link)
                {
                    Action<string, WebRtcDataChannelLink> handler = PeerReady;
                    if (handler != null) handler(peerId, link);
                };
                connection.Failed += delegate(CloudflareWebRtcConnection source, string reason)
                {
                    bool wasReady = source.ReadyDelivered;
                    Remove(source.PeerId);
                    if (wasReady) return;
                    Action<string, string> handler = PeerDropped;
                    if (handler != null) handler(peerId, reason);
                };
                connection.StartPump();
            }
            catch (Exception e)
            {
                if (connection != null) connection.Dispose();
                if (!IsCurrentSignal(signal)) return;
                Action<string, string> handler = PeerDropped;
                if (handler != null) handler(peerId, "WebRTC 初始化失败：" + e.Message);
            }
        }

        private bool TryConnectionFor(CloudflareSignalingClient signal, string peerId,
                                      out CloudflareWebRtcConnection connection)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_signal, signal))
                {
                    connection = null;
                    return false;
                }
                return _connections.TryGetValue(peerId ?? "", out connection);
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

        private void DropPeer(string peerId, string reason,
                              CloudflareSignalingClient signal = null)
        {
            CloudflareWebRtcConnection connection = null;
            lock (_gate)
            {
                if (signal != null && !ReferenceEquals(_signal, signal)) return;
                _pending.Remove(peerId ?? "");
                if (_connections.TryGetValue(peerId ?? "", out connection))
                    _connections.Remove(peerId ?? "");
            }
            if (connection != null) connection.Dispose();
            Action<string, string> handler = PeerDropped;
            if (handler != null) handler(peerId, reason);
        }

        private void ReportSignallingFailure(string reason)
        {
            Action<string> handler = SignallingFailed;
            if (handler != null) handler(reason);
        }

        private void ScheduleTurnRefresh(CloudflareSignalingClient signal, TimeSpan delay)
        {
            Timer previous = null;
            Exception timerFailure = null;
            lock (_gate)
            {
                if (!ReferenceMatchesLocked(signal)) return;
                previous = _turnRefresh;
                try
                {
                    _turnRefresh = new Timer(delegate
                    {
                        lock (_gate)
                        {
                            if (!ReferenceMatchesLocked(signal)) return;
                            _nextTurnRequestAt = 0L;
                        }
                        RequestTurnIfDue(signal);
                    }, null, delay, Timeout.InfiniteTimeSpan);
                }
                catch (Exception e)
                {
                    _turnRefresh = null;
                    timerFailure = e;
                }
            }
            if (previous != null) previous.Dispose();
            if (timerFailure != null)
                ModPackLog.Warn("Cloudflare TURN refresh could not be scheduled: "
                                + timerFailure.Message);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var elapsed = Stopwatch.StartNew();
            Timer refresh;
            CloudflareSignalingClient signal;
            CloudflareWebRtcConnection[] connections;
            Thread reconnect;
            lock (_gate)
            {
                refresh = _turnRefresh;
                _turnRefresh = null;
                signal = _signal;
                _signal = null;
                _reconnectFor = null;
                reconnect = _reconnectThread;
                _reconnectThread = null;
                connections = new CloudflareWebRtcConnection[_connections.Count];
                _connections.Values.CopyTo(connections, 0);
                _connections.Clear();
                _pending.Clear();
            }
            if (refresh != null) refresh.Dispose();
            var cleanup = new List<Action>();
            for (int i = 0; i < connections.Length; i++)
            {
                CloudflareWebRtcConnection connection = connections[i];
                if (connection == null) continue;
                cleanup.Add(delegate
                {
                    try { connection.Dispose(); } catch (Exception) { }
                });
            }
            if (signal != null)
                cleanup.Add(delegate
                {
                    try { signal.Dispose(); } catch (Exception) { }
                });
            if (cleanup.Count == 1) cleanup[0]();
            else if (cleanup.Count > 1)
                System.Threading.Tasks.Parallel.Invoke(cleanup.ToArray());
            if (reconnect != null && reconnect != Thread.CurrentThread)
            {
                int remaining = 500 - (int)elapsed.ElapsedMilliseconds;
                if (remaining > 0)
                    try { reconnect.Join(remaining); } catch (Exception) { }
            }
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
        private readonly CloudflareIceQueue _pendingIce = new CloudflareIceQueue();
        private bool _turnUnavailable;
        private int _disposed;
        private int _finished;
        private Timer _deadline;
        internal const int NegotiationTimeoutMs = 30000;

        public event Action<WebRtcDataChannelLink> Ready;
        public event Action<string> Failed;
        public bool IsReady
        {
            get { lock (_gate) return _connection != null && _connection.ReadyDelivered; }
        }

        public CloudflareWebRtcGuest(NetLobby.JoinTicket ticket)
        {
            if (ticket == null || !NetLobby.ValidCode(ticket.Code)
                || !CloudflareSignalingClient.IsValidSignalEndpoint(ticket.SignalUrl))
                throw new ArgumentException("invalid join ticket", "ticket");
            _ticket = ticket;
        }

        public bool Start()
        {
            CloudflareSignalingClient signal = null;
            Timer deadline = null;
            bool started = false;
            Exception startFailure = null;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _signal != null) return false;
                try
                {
                    signal = new CloudflareSignalingClient(_ticket.SignalUrl, _ticket.JoinToken);
                _signal = signal;
                signal.Opened += delegate
                {
                    JObject request = new JObject();
                    request["type"] = "turn-request";
                    if (!signal.Enqueue(request)) ReportFailure("Cloudflare 信令请求发送失败");
                };
                signal.Message += delegate(CloudflareSignalMessage message)
                {
                    lock (_gate)
                        if (!ReferenceEquals(_signal, signal)
                            || Volatile.Read(ref _disposed) != 0) return;
                    OnMessage(message);
                };
                signal.ClosedEvent += delegate(string reason)
                {
                    CloudflareWebRtcConnection active;
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_signal, signal)
                            || Volatile.Read(ref _disposed) != 0) return;
                        active = _connection;
                    }
                    if (active == null || !active.IsReady)
                        ReportFailure(string.IsNullOrEmpty(reason)
                            ? "Cloudflare 信令不可达" : reason);
                };
                // Arm before starting the socket so a very fast Ready path cannot
                // install a deadline after the negotiation has already completed.
                deadline = new Timer(delegate
                {
                    if (Volatile.Read(ref _disposed) != 0
                        || Volatile.Read(ref _finished) != 0) return;
                    CloudflareWebRtcConnection active;
                    lock (_gate) active = _connection;
                    if (active != null && active.IsReady) return;
                    ReportFailure("等待房主建立 WebRTC 连接超时");
                }, null, NegotiationTimeoutMs, Timeout.Infinite);
                _deadline = deadline;
                started = signal.Start();
                if (!started)
                {
                    if (ReferenceEquals(_signal, signal)) _signal = null;
                    if (ReferenceEquals(_deadline, deadline)) _deadline = null;
                }
                }
                catch (Exception e)
                {
                    startFailure = e;
                    started = false;
                    if (ReferenceEquals(_signal, signal)) _signal = null;
                    if (ReferenceEquals(_deadline, deadline)) _deadline = null;
                }
            }
            if (!started)
            {
                if (deadline != null) deadline.Dispose();
                if (signal != null) signal.Dispose();
            }
            if (startFailure != null)
                ModPackLog.Warn("Cloudflare WebRTC guest could not start: "
                                + startFailure.Message);
            return started;
        }

        private void OnMessage(CloudflareSignalMessage message)
        {
            if (message == null || Volatile.Read(ref _disposed) != 0
                || Volatile.Read(ref _finished) != 0) return;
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
            else if (message.Type == "ice")
            {
                if (message.Candidate.Length == 0) return;
                CloudflareWebRtcConnection connection;
                bool queued = false, overflow = false;
                lock (_gate)
                {
                    if (_disposed != 0) return;
                    connection = _connection;
                    if (connection == null)
                    {
                        queued = _pendingIce.TryAdd(message.Candidate, message.SdpMid);
                        overflow = !queued;
                    }
                }
                if (overflow) { ReportFailure("WebRTC ICE 候选队列已满"); return; }
                if (connection != null)
                {
                    try { connection.AcceptCandidate(message.Candidate, message.SdpMid); }
                    catch (Exception) { ReportFailure("WebRTC 候选地址无效"); }
                }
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
                if (connection == null && _iceServers == null)
                {
                    // A later offer starts a new negotiation. Candidates queued for
                    // the abandoned offer must not leak into the replacement.
                    if (_pendingOffer != null) _pendingIce.Clear();
                    _pendingOffer = sdp;
                    return;
                }
                if (connection != null && connection.ReadyDelivered) return;
                if (connection != null)
                {
                    // A host signalling reconnect creates a fresh peer and ICE session.
                    // Candidates queued for the abandoned offer must not leak into it.
                    _connection = null;
                    _pendingIce.Clear();
                }
            }
            if (connection != null) connection.Dispose();
            CreateConnection(sdp);
        }

        private void CreateConnection(string offer)
        {
            string[] servers;
            bool turnUnavailable;
            CloudflareSignalingClient signal;
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0
                    || Volatile.Read(ref _finished) != 0
                    || _connection != null || _iceServers == null || _signal == null) return;
                servers = _iceServers;
                turnUnavailable = _turnUnavailable;
                signal = _signal;
            }
            CloudflareWebRtcConnection connection = null;
            try
            {
                connection = new CloudflareWebRtcConnection(signal, false, _ticket.PeerId,
                    servers, turnUnavailable);
                connection.AcceptOffer(offer);
                List<KeyValuePair<string, string>> pendingIce;
                lock (_gate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _connection != null)
                    { connection.Dispose(); return; }
                    _connection = connection;
                    pendingIce = _pendingIce.TakeAll();
                }
                for (int i = 0; i < pendingIce.Count; i++)
                    connection.AcceptCandidate(pendingIce[i].Key, pendingIce[i].Value);
                connection.Ready += delegate(CloudflareWebRtcConnection source, WebRtcDataChannelLink link)
                {
                    if (Interlocked.Exchange(ref _finished, 1) != 0) return;
                    Timer deadline = Interlocked.Exchange(ref _deadline, null);
                    if (deadline != null) deadline.Dispose();
                    Action<WebRtcDataChannelLink> handler = Ready;
                    if (handler != null) handler(link);
                };
                connection.Failed += delegate(CloudflareWebRtcConnection source, string reason)
                {
                    ReportFailure(reason);
                };
                connection.StartPump();
            }
            catch (Exception e)
            {
                if (connection != null) connection.Dispose();
                lock (_gate)
                {
                    if (ReferenceEquals(_connection, connection)) _connection = null;
                    _pendingIce.Clear();
                }
                ReportFailure("WebRTC 初始化失败：" + e.Message);
            }
        }

        private void ReportFailure(string reason)
        {
            CloudflareWebRtcConnection active;
            lock (_gate) active = _connection;
            if (active != null && active.ReadyDelivered) return;
            if (Interlocked.Exchange(ref _finished, 1) != 0) return;
            Action<string> handler = Failed;
            if (handler != null) handler(reason ?? "WebRTC 连接失败");
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Timer deadline = Interlocked.Exchange(ref _deadline, null);
            if (deadline != null) deadline.Dispose();
            CloudflareWebRtcConnection connection;
            CloudflareSignalingClient signal;
            bool releaseReservation;
            lock (_gate)
            {
                connection = _connection;
                releaseReservation = connection == null || !connection.ReadyDelivered;
                _connection = null;
                signal = _signal;
                _signal = null;
                _pendingIce.Clear();
            }
            if (connection != null && signal != null)
                System.Threading.Tasks.Parallel.Invoke(
                    delegate { try { connection.Dispose(); } catch (Exception) { } },
                    delegate { try { signal.Dispose(); } catch (Exception) { } });
            else
            {
                if (connection != null)
                    try { connection.Dispose(); } catch (Exception) { }
                if (signal != null)
                    try { signal.Dispose(); } catch (Exception) { }
            }
            if (releaseReservation) NetLobby.ReleaseReservation(_ticket);
        }
    }
}
