using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace IFZ.ModPack
{
    /// <summary>
    /// What a session needs from a transport. TCP and Steam P2P both satisfy it, so the
    /// handshake, the delta stream and every command stay identical no matter how the
    /// bytes get there. The interface exists because "can two strangers connect" is a
    /// transport problem, not a game one.
    /// </summary>
    public interface INetLink : IDisposable
    {
        void Send(NetMessage msg);
        bool TryReceive(out NetMessage msg);
        bool HasPendingMessages { get; }
        void Tick(float unscaledDt);
        void OnPong(ushort id);
        float RttMs { get; }
        bool Connected { get; }
        event Action<string> OnDropped;
    }

    /// <summary>A full sender queue postpones a bulk frame without closing a healthy link.</summary>
    public interface INetBackpressureLink
    {
        bool TrySend(NetMessage message);
    }

    // The game thread is the only reader. Never pull a receipt past a state
    // change, save notice or disconnect to service it earlier in the frame.
    internal interface INetOrderedInbox
    {
        bool TryPeek(out NetMessage message);
    }

    internal interface INetLatency
    {
        NetLatencySamples RoundTrips { get; }
    }

    // TCP records on the reader thread. The HUD reads the smoothed value;
    // the diagnostics page takes a consistent snapshot of the raw counts.
    internal sealed class NetLatencySamples
    {
        private readonly object _gate = new object();
        private int _count, _slow;
        private double _peak;
        internal volatile float SmoothedMs = -1f, LastMs = -1f;

        // Steam and RTC have one main-thread consumer. Preserve the inbox order
        // but stop the RTT clock when the reply reached this machine, before a
        // hitch or an earlier state message delayed dispatch.
        internal void ReceivePong(ConcurrentDictionary<ushort, long> pings, NetMessage message)
        {
            if (message.Payload.Length != 2 || message.ReceivedAt == 0) return;
            message.HeartbeatHandled = true;
            ushort id = (ushort)(message.Payload[0] | message.Payload[1] << 8);
            RecordPong(pings, id, message.ReceivedAt);
        }

        internal void RecordPong(ConcurrentDictionary<ushort, long> pings, ushort id, long receivedAt)
        {
            long sent;
            // A delayed reply must not consume a newer ping after ID wrap.
            if (pings.TryGetValue(id, out sent) && receivedAt >= sent && pings.TryRemove(id, out sent))
                Record((receivedAt - sent) * 1000d / Stopwatch.Frequency);
        }

        internal void Record(double ms)
        {
            lock (_gate)
            {
                _count++;
                if (ms >= 100d) _slow++;
                _peak = Math.Max(_peak, ms);
                LastMs = (float)ms;
                SmoothedMs = _count == 1 ? LastMs : SmoothedMs * .8f + LastMs * .2f;
            }
        }

        internal string Summary(string label)
        {
            lock (_gate)
                return _count == 0 ? "" : label + "：峰值 " + _peak.ToString("0.##")
                    + " ms，≥100 ms " + _slow + "/" + _count + " 次";
        }
    }

    /// <summary>
    /// Optional transport metadata. The session keeps the byte-link contract independent
    /// from WebRTC/Steam/TCP implementations, while the native room UI can still show the
    /// path actually selected by the transport.
    /// </summary>
    public interface INetTransportInfo
    {
        string TransportKind { get; }
        string CandidateType { get; }
    }

    // A large world frame can be making progress before TryReceive has a complete message.
    internal interface INetReceiveProgress
    {
        int ReceiveRevision { get; }
    }

    /// <summary>
    /// One TCP connection = one multiplayer link. Frames are
    /// [int32 big-endian length][byte type][payload] where length counts the
    /// type byte plus payload. Dedicated reader and writer threads keep socket
    /// I/O off the Unity main thread; both directions use bounded queues. Both
    /// roles (host/client) use the same class - the only
    /// difference is who called Listen() and who called Connect().
    /// </summary>
    public sealed class NetLink : INetLink, INetBackpressureLink, INetReceiveProgress, INetTransportInfo, INetOrderedInbox, INetLatency
    {
        public const int HeaderBytes = 5;               // int32 length + byte type
        public const int MaxFrameBytes = 8 * 1024 * 1024; // full snapshot headroom
        private const int MaxQueuedMessages = 1024;
        private const int MaxQueuedOutboundFrames = 256;
        internal const int MaxQueuedMessageBytes = 16 * 1024 * 1024;
        internal const int MaxQueuedOutboundBytes = 4 * 1024 * 1024;
        private const int OutboundControlReserveBytes = 64 * 1024;

        private TcpClient _client;
        private TcpListener _pendingListener;
        private NetworkStream _stream;
        // Owned by the CONNECT worker until Attach, then only by the reader.
        private readonly byte[] _readBuffer = new byte[8192];
        private int _readOffset, _readEnd;
        private Thread _reader, _writer;
        private bool _writerStarted, _writeSignalDisposed;
        private readonly object _outboxGate = new object();
        private readonly List<TcpClient> _dialClients = new List<TcpClient>();
        private readonly Queue<NetMessage> _outbox = new Queue<NetMessage>();
        private readonly Queue<NetMessage> _interactive = new Queue<NetMessage>();
        private const int MaxInteractiveBurst = 8;
        private readonly AutoResetEvent _outboxReady = new AutoResetEvent(false);
        private int _queuedOutboundFrames, _queuedOutboundBytes;
        private int _largeOutboundBytes;
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly object _inboxGate = new object();
        private int _queuedMessageBytes;
        private int _reservedInboxBytes;
        private volatile bool _closed;
        private volatile bool _connected;
        private volatile bool _closing;
        private Timer _closeTimer;
        private volatile string _lastError = "";
        private volatile int _receiveRevision;
        int INetReceiveProgress.ReceiveRevision { get { return _receiveRevision; } }
        private int _queuedMessages;
        private string _candidateType = "direct";
        private volatile string _remoteAddress = "";

        // ---- heartbeat / latency ----
        // The session grants a short window; the writer alone schedules probes.
        private long _pingLeaseUntil;
        private long _nextPingAt;
        private ushort _pingId;
        private readonly ConcurrentDictionary<ushort, long> _pings =
            new ConcurrentDictionary<ushort, long>();
        private readonly NetLatencySamples _roundTrips = new NetLatencySamples();
        NetLatencySamples INetLatency.RoundTrips { get { return _roundTrips; } }
        private long _firstProbeStart, _secondProbeStart;
        private float _firstProbeMs = -1f, _secondProbeMs = -1f;
        private const int ProbeBudgetMs = 300;
        private const int ProbeSpacingMs = 20;

        /// <summary>Rough end-to-end latency of the link, -1 until first pong.</summary>
        public float RttMs { get { return _roundTrips.SmoothedMs; } }
        public bool Connected { get { return _connected && !_closed; } }
        public string TransportKind { get { return "tcp"; } }
        public string CandidateType { get { return _candidateType; } }
        public string LastError { get { return _lastError; } }
        public string RemoteAddress { get { return _remoteAddress; } }
        internal int QueuedMessageCount { get { return Volatile.Read(ref _queuedMessages); } }
        internal int QueuedMessageBytes { get { return Volatile.Read(ref _queuedMessageBytes); } }
        internal int QueuedOutboundBytes { get { return Volatile.Read(ref _queuedOutboundBytes); } }
        /// <summary>A reserved relay is not a guest until its first frame arrives.</summary>
        public bool HasPendingMessages { get { return !_inbox.IsEmpty; } }

        private Action<string> _onDropped;
        public event Action<string> OnDropped
        {
            add
            {
                // A dial or relay reader can fail before the Unity thread adopts the link.
                string failure;
                lock (_outboxGate)
                {
                    failure = _lastError;
                    if (string.IsNullOrEmpty(failure)) { _onDropped += value; return; }
                }
                if (value != null) value(failure);
            }
            remove { lock (_outboxGate) _onDropped -= value; }
        }

        // ------------------------------------------------------------ listen

        /// <summary>Host role: accept the first client, then behave like any link.</summary>
        public static NetLink Listen(int port)
        {
            NetLink link = new NetLink();
            try
            {
                Thread t = new Thread(delegate()
                {
                    TcpListener listener = null;
                    try
                    {
                        listener = new TcpListener(IPAddress.Any, port);
                        listener.Server.SetSocketOption(SocketOptionLevel.Socket,
                            SocketOptionName.ReuseAddress, true);
                        lock (link._outboxGate)
                        {
                            if (link._closed) return;
                            listener.Start(1);
                            link._pendingListener = listener;
                        }
                        TcpClient client = listener.AcceptTcpClient();
                        client.NoDelay = true;
                        lock (link._outboxGate)
                        {
                            if (ReferenceEquals(link._pendingListener, listener))
                                link._pendingListener = null;
                            if (link._closed)
                            {
                                try { client.Close(); } catch (Exception) { }
                                return;
                            }
                        }
                        listener.Stop();
                        link.Attach(client);
                    }
                    catch (Exception e)
                    {
                        if (listener != null)
                        {
                            lock (link._outboxGate)
                                if (ReferenceEquals(link._pendingListener, listener))
                                    link._pendingListener = null;
                            try { listener.Stop(); } catch (Exception) { }
                        }
                        if (!link._closed) link.Fail("listen: " + e.Message);
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception e) { link.Fail("listen worker: " + e.Message); }
            return link;
        }

        /// <summary>
        /// Wrap a socket that somebody else already accepted. NetServer owns the accept
        /// loop in a multiplayer room; this hands each socket to a link without a second
        /// listener. No Unity or game types involved.
        /// </summary>
        public static NetLink Accepted(TcpClient client)
        {
            NetLink link = new NetLink();
            link._candidateType = "direct";
            if (client == null) { link.Fail("accepted: null client"); return link; }
            try
            {
                client.NoDelay = true;
                link.Attach(client);
            }
            catch (Exception e) { link.Fail("accepted: " + e.Message); }
            return link;
        }

        /// <summary>Client role: dial the host directly.</summary>
        public static NetLink Connect(string host, int port)
        {
            NetLink link = new NetLink();
            link._candidateType = "direct";
            try
            {
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        TcpClient client = link.CreatePendingClient();
                        if (client == null) return;
                        client.Connect(host, port);
                        client.NoDelay = true;
                        link.Attach(client);
                    }
                    catch (Exception e)
                    {
                        link.Fail("connect: " + e.Message);
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception e) { link.Fail("connect worker: " + e.Message); }
            return link;
        }

        /// <summary>Try virtual and physical LAN routes in a bounded order.</summary>
        public static NetLink ConnectAny(IEnumerable<string> hosts, int port, int timeoutPerRouteMs = 1800)
        {
            NetLink link = new NetLink();
            link._candidateType = "lan-routes";
            var candidates = new List<string>();
            if (hosts != null)
                foreach (string host in hosts)
                    if (!string.IsNullOrWhiteSpace(host) && !candidates.Contains(host.Trim()))
                        candidates.Add(host.Trim());
            if (candidates.Count == 0 || port < 1 || port > 65535)
            {
                link.Fail("connect: no valid LAN route");
                return link;
            }
            Thread thread = new Thread(delegate()
            {
                int count = Math.Min(candidates.Count, 8);
                // A loaded main/Unity machine can preempt a loopback completion
                // beyond 100 ms. Every route gets its own full parallel window.
                int waitMs = Math.Max(300, timeoutPerRouteMs);
                TcpClient[] clients = new TcpClient[count];
                IAsyncResult[] results = new IAsyncResult[count];
                var handles = new List<WaitHandle>();
                var allHandles = new List<WaitHandle>();
                var handleIndexes = new List<int>();
                long[] deadlines = new long[count];
                string[] failures = new string[count];
                string lastError = "no route answered";
                int chosen = -1;
                long waitTicks = (long)waitMs * Stopwatch.Frequency / 1000L;
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        TcpClient client = new TcpClient();
                        lock (link._outboxGate)
                        {
                            if (link._closed) { client.Close(); return; }
                            link._dialClients.Add(client);
                        }
                        clients[i] = client;
                    }

                    // Happy-eyeballs with asynchronous socket completions: no
                    // worker-thread startup delay can consume a short LAN
                    // budget when the host is under load.
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            results[i] = clients[i].BeginConnect(candidates[i], port, null, null);
                            WaitHandle handle = results[i].AsyncWaitHandle;
                            deadlines[i] = Stopwatch.GetTimestamp() + waitTicks;
                            handles.Add(handle);
                            allHandles.Add(handle);
                            handleIndexes.Add(i);
                        }
                        catch (Exception e)
                        {
                            failures[i] = candidates[i] + ": " + e.Message;
                            lastError = failures[i];
                        }
                    }
                    while (handles.Count > 0)
                    {
                        long now = Stopwatch.GetTimestamp(), earliest = long.MaxValue;
                        for (int i = 0; i < handleIndexes.Count; i++)
                            if (deadlines[handleIndexes[i]] < earliest)
                                earliest = deadlines[handleIndexes[i]];
                        long remainingTicks = earliest - now;
                        if (remainingTicks <= 0L)
                        {
                            for (int i = handles.Count - 1; i >= 0; i--)
                            {
                                int expired = handleIndexes[i];
                                if (deadlines[expired] > now) continue;
                                failures[expired] = candidates[expired] + ": route timeout";
                                lastError = failures[expired];
                                handles.RemoveAt(i);
                                handleIndexes.RemoveAt(i);
                                try { clients[expired].Close(); } catch (Exception) { }
                            }
                            continue;
                        }
                        int remaining = (int)Math.Max(1L,
                            (remainingTicks * 1000L + Stopwatch.Frequency - 1L) / Stopwatch.Frequency);
                        int which = WaitHandle.WaitAny(handles.ToArray(), remaining);
                        if (which == WaitHandle.WaitTimeout) continue;
                        int index = handleIndexes[which];
                        handles.RemoveAt(which);
                        handleIndexes.RemoveAt(which);
                        try
                        {
                            clients[index].EndConnect(results[index]);
                            clients[index].NoDelay = true;
                            chosen = index;
                            break;
                        }
                        catch (Exception e)
                        {
                            failures[index] = candidates[index] + ": " + e.Message;
                            lastError = failures[index];
                        }
                    }
                }
                catch (Exception e)
                {
                    link.Fail("connect worker: " + e.Message);
                    return;
                }
                finally
                {
                    for (int i = 0; i < count; i++)
                    {
                        TcpClient client = clients[i];
                        if (client == null || i == chosen) continue;
                        lock (link._outboxGate) link._dialClients.Remove(client);
                        try { client.Close(); } catch (Exception) { }
                    }
                    for (int i = 0; i < allHandles.Count; i++)
                        try { allHandles[i].Dispose(); } catch (Exception) { }
                }
                if (chosen < 0)
                {
                    link.Fail("connect routes failed: " + lastError);
                    return;
                }
                TcpClient accepted = clients[chosen];
                string address = candidates[chosen] + ":" + port;
                lock (link._outboxGate) link._dialClients.Remove(accepted);
                link._remoteAddress = address;
                link.Attach(accepted);
                if (!link.Connected) try { accepted.Close(); } catch (Exception) { }
            });
            thread.IsBackground = true;
            try { thread.Start(); }
            catch (Exception e) { link.Fail("connect worker: " + e.Message); }
            return link;
        }

        /// <summary>
        /// Bounded relay handshake for the join worker. Cancellation closes the pending
        /// transport too, including a CONNECT response that has not arrived yet.
        /// </summary>
        public static NetLink TunnelSync(string host, int port, string requestLine,
                                         int timeoutMs, out string error, Func<bool> cancelled = null)
        {
            error = null;
            NetLink link = new NetLink();
            link._candidateType = "relay";
            TcpClient client = null;
            Timer cancellation = null;
            try
            {
                if (cancelled != null && cancelled()) { error = "cancelled"; link.Dispose(); return null; }
                client = link.CreatePendingClient();
                if (cancelled != null)
                    cancellation = new Timer(delegate { if (cancelled()) link.Dispose(); }, null, 0, 100);
                link.OpenTunnel(client, host, port, requestLine, timeoutMs);
                if (cancelled != null && cancelled()) { error = "cancelled"; link.Dispose(); return null; }
                link.Attach(client);
                return link;
            }
            catch (Exception e)
            {
                error = e.Message;
                link.Dispose();
                return null;
            }
            finally { if (cancellation != null) cancellation.Dispose(); }
        }

        private TcpClient CreatePendingClient()
        {
            lock (_outboxGate)
            {
                if (_closed) return null;
                return _client = new TcpClient();
            }
        }

        private void OpenTunnel(TcpClient client, string host, int port, string requestLine, int timeoutMs)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            IAsyncResult connect = client.BeginConnect(host, port, null, null);
            using (WaitHandle ready = connect.AsyncWaitHandle)
                if (!ready.WaitOne(timeoutMs)) throw new IOException("relay connect timeout");
            client.EndConnect(connect);
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            stream.WriteTimeout = timeoutMs;
            byte[] request = Encoding.ASCII.GetBytes(requestLine + "\r\nHost: " + host + ":" + port
                + "\r\nProxy-Connection: keep-alive\r\n\r\n");
            stream.Write(request, 0, request.Length);
            const int maxHeader = 2048;
            while (_readEnd < maxHeader)
            {
                int remaining = timeoutMs - (int)deadline.ElapsedMilliseconds;
                if (remaining <= 0) throw new IOException("relay response timeout");
                stream.ReadTimeout = remaining;
                int start = _readEnd;
                int read = stream.Read(_readBuffer, start, maxHeader - start);
                if (read == 0) throw new IOException("relay closed the connection");
                _readEnd += read;
                for (int i = Math.Max(start, 3); i < _readEnd; i++)
                {
                    if (_readBuffer[i - 3] != '\r' || _readBuffer[i - 2] != '\n'
                        || _readBuffer[i - 1] != '\r' || _readBuffer[i] != '\n') continue;
                    _readOffset = i + 1; // Keep any game frames already in the same TCP segment.
                    string status = Encoding.ASCII.GetString(_readBuffer, 0, Array.IndexOf(_readBuffer, (byte)'\r', 0, i));
                    if (!status.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal)
                        && !status.StartsWith("HTTP/1.0 200 ", StringComparison.Ordinal))
                        throw new IOException("relay refused: " + status);
                    stream.ReadTimeout = -1; stream.WriteTimeout = -1;
                    return;
                }
            }
            throw new IOException("relay response header too large");
        }

        private void Attach(TcpClient client)
        {
            // 连接是异步发起的：Linking 阶段 10 秒超时后会话已经判定失败，
            // 但 OS 层的 TCP 握手可能还要挂几十秒才成功。那种连接必须当场关掉，
            // 否则就是一个没人收的 socket 泄漏（反复重连会累积）。
            lock (_outboxGate)
            {
                if (_closed)
                {
                    try { client.Close(); } catch (Exception) { }
                    return;
                }
                _client = client;
                _stream = client.GetStream();
                _connected = true;

                _writer = new Thread(WriteLoop);
                _writer.IsBackground = true;
                _writerStarted = true;
                try { _writer.Start(); }
                catch
                {
                    _writerStarted = false;
                    _writer = null;
                    throw;
                }

                _reader = new Thread(ReadLoop);
                _reader.IsBackground = true;
                _reader.Start();
            }
        }

        /// <summary>
        /// Client role: dial a relay and ask it to tunnel this connection into a room.
        /// The handshake is one HTTP CONNECT line; after the 200 the socket carries the
        /// exact same frames as a direct link, so nothing above transport changes. Used by
        /// the eight-player fallback when neither Steam nor a router port is available.
        /// </summary>
        public static NetLink Tunnel(string host, int port, string requestLine)
        {
            NetLink link = new NetLink();
            link._candidateType = "relay";
            try
            {
                Thread t = new Thread(delegate()
                {
                    try
                    {
                        TcpClient client = link.CreatePendingClient();
                        if (client == null) return;
                        link.OpenTunnel(client, host, port, requestLine, 5000);
                        link.Attach(client);
                    }
                    catch (Exception e)
                    {
                        link.Fail("relay connect: " + e.Message);
                    }
                });
                t.IsBackground = true;
                t.Start();
            }
            catch (Exception e) { link.Fail("relay worker: " + e.Message); }
            return link;
        }

        private void Fail(string reason, bool discardInbox = false)
        {
            Action<string> h;
            lock (_outboxGate)
            {
                if (_closed) return;
                _lastError = reason;
                _closed = true;
                _connected = false;
                SignalWriterLocked();
                h = _onDropped;
                _onDropped = null;
                if (!_writerStarted) DisposeWriterSignalLocked();
            }
            CloseTransport();
            if (discardInbox) ClearInbox();
            lock (_inboxGate) Monitor.PulseAll(_inboxGate);
            if (h != null) h(reason);
        }

        private void ReserveInbox(int bytes)
        {
            lock (_inboxGate)
            {
                while (!_closed && (_queuedMessages >= MaxQueuedMessages
                    || bytes > MaxQueuedMessageBytes - _queuedMessageBytes))
                    Monitor.Wait(_inboxGate);
                if (_closed) throw new IOException("link closed");
                _queuedMessages++;
                _queuedMessageBytes += bytes;
                _reservedInboxBytes += bytes;
            }
        }

        private bool EnqueueReserved(NetMessage msg, int bytes)
        {
            lock (_inboxGate)
            {
                _reservedInboxBytes -= bytes;
                if (_closed)
                {
                    _queuedMessages--;
                    _queuedMessageBytes -= bytes;
                    Monitor.PulseAll(_inboxGate);
                    return false;
                }
                _inbox.Enqueue(msg);
                return true;
            }
        }

        private void ReleaseReserved(int bytes)
        {
            lock (_inboxGate)
            {
                _reservedInboxBytes -= bytes;
                _queuedMessages--;
                _queuedMessageBytes -= bytes;
                Monitor.PulseAll(_inboxGate);
            }
        }

        private void ClearInbox()
        {
            lock (_inboxGate)
            {
                NetMessage message;
                while (_inbox.TryDequeue(out message))
                {
                    _queuedMessages--;
                    _queuedMessageBytes -= (message.Payload == null ? 0 : message.Payload.Length) + 1;
                }
                Monitor.PulseAll(_inboxGate);
            }
        }

        // -------------------------------------------------------------- send

        /// <summary>Queue one frame without waiting for a remote socket to accept it.</summary>
        public void Send(NetMessage msg)
        { QueueFrame(msg, true); }

        public bool TrySend(NetMessage msg)
        { return QueueFrame(msg, false); }

        private bool QueueFrame(NetMessage msg, bool disconnectOnOverflow)
        {
            if (msg == null || _closed || _closing || _stream == null) return false;
            try
            {
                int payloadLength = msg.Payload.Length;
                long totalLong = 1L + payloadLength;
                if (totalLong > MaxFrameBytes)
                {
                    Fail("send: frame size " + totalLong + " out of range");
                    return false;
                }
                int frameBytes = HeaderBytes + payloadLength;
                bool interactive = Interactive(msg.Type);
                lock (_outboxGate)
                {
                    if (_closed || _closing || _stream == null) return false;
                    bool bulk = !disconnectOnOverflow && !interactive;
                    int limit = MaxQueuedOutboundBytes - (bulk ? OutboundControlReserveBytes : 0);
                    // Expand only for short controls while a large data frame is outstanding.
                    if ((interactive || msg.Type == NetMsg.Bye) && frameBytes <= 4096 && _largeOutboundBytes != 0)
                        limit = Math.Max(limit, _largeOutboundBytes + OutboundControlReserveBytes);
                    if (_queuedOutboundFrames < MaxQueuedOutboundFrames - (bulk ? 8 : 0)
                        && (_queuedOutboundBytes == 0 || _queuedOutboundBytes + frameBytes <= limit))
                    {
                        bool wake = _interactive.Count == 0 && _outbox.Count == 0;
                        if (interactive) _interactive.Enqueue(msg);
                        else _outbox.Enqueue(msg);
                        _queuedOutboundFrames++;
                        _queuedOutboundBytes += frameBytes;
                        if (!interactive && UsesLargeFrameBudget(frameBytes)) _largeOutboundBytes = frameBytes;
                        if (wake) SignalWriterLocked();
                        return true;
                    }
                }
                if (disconnectOnOverflow) Fail("send queue limit exceeded");
                return false;
            }
            catch (Exception e)
            {
                Fail("send: " + e.Message);
                return false;
            }
        }

        private static bool UsesLargeFrameBudget(int bytes)
        {
            return bytes > MaxQueuedOutboundBytes - OutboundControlReserveBytes;
        }

        private void ReleaseOutboundLocked(int bytes, int frames, NetMessage large)
        {
            _queuedOutboundFrames -= frames;
            _queuedOutboundBytes -= bytes;
            if (large != null && !Interactive(large.Type) && UsesLargeFrameBudget(bytes)) _largeOutboundBytes = 0;
        }

        // Keep handshake traffic and player input ordered with other interactive
        // messages. World frames and BaselineReady stay in the same FIFO as Bye.
        private static bool Interactive(byte type)
        {
            return type == NetMsg.Hello || type == NetMsg.Welcome || type == NetMsg.IdentityChallenge
                || type == NetMsg.IdentityProof || type == NetMsg.WorldReady || type == NetMsg.Command
                || type == NetMsg.Ping || type == NetMsg.Pong || type == NetMsg.Chat
                || type == NetMsg.ChatReceipt || type == NetMsg.CmdResult || type == NetMsg.SaveNotice;
        }

        private static void WriteHeader(byte[] destination, int offset, NetMessage frame)
        {
            int total = frame.Payload.Length + 1;
            destination[offset] = (byte)(total >> 24);
            destination[offset + 1] = (byte)(total >> 16);
            destination[offset + 2] = (byte)(total >> 8);
            destination[offset + 3] = (byte)total;
            destination[offset + 4] = frame.Type;
        }

        private NetMessage TakeFrameLocked(ref int burst, int remaining)
        {
            bool interactive = _interactive.Count != 0 && (_outbox.Count == 0
                || burst < MaxInteractiveBurst || _outbox.Peek().Type == NetMsg.Bye);
            Queue<NetMessage> queue = interactive ? _interactive : _outbox;
            if (queue.Count == 0 || HeaderBytes + queue.Peek().Payload.Length > remaining) return null;
            burst = interactive && _outbox.Count > 0 ? burst + 1 : 0;
            return queue.Dequeue();
        }

        private void WriteLoop()
        {
            int burst = 0;
            const int CoalesceBytes = 64 * 1024;
            const int MaxCoalescedFrames = 32;
            byte[] batch = new byte[CoalesceBytes];
            try
            {
                while (!_closed)
                {
                    NetMessage large = null;
                    bool closing;
                    int waitMs;
                    int batchBytes = 0;
                    int batchFrames = 0;
                    lock (_outboxGate)
                    {
                        closing = _closing;
                        waitMs = closing ? Timeout.Infinite : SchedulePingLocked();
                        while (batchFrames < MaxCoalescedFrames)
                        {
                            NetMessage frame = TakeFrameLocked(ref burst,
                                batchFrames == 0 ? int.MaxValue : batch.Length - batchBytes);
                            if (frame == null) break;
                            WriteHeader(batch, batchBytes, frame);
                            batchFrames++;
                            batchBytes += HeaderBytes;
                            if (frame.Payload.Length > batch.Length - batchBytes)
                            {
                                // Only the first frame may exceed the buffer. Write its payload in place.
                                large = frame;
                                batchBytes += frame.Payload.Length;
                                break;
                            }
                            Buffer.BlockCopy(frame.Payload, 0, batch, batchBytes, frame.Payload.Length);
                            batchBytes += frame.Payload.Length;
                        }
                    }
                    if (batchFrames == 0)
                    {
                        if (closing)
                        {
                            // FIN the sending side after Bye. Keep reading until the
                            // peer closes, so its in-flight heartbeat cannot cause an
                            // unread-data reset that erases our final frame.
                            try { _client.Client.Shutdown(SocketShutdown.Send); }
                            catch (Exception) { Dispose(); }
                            return;
                        }
                        _outboxReady.WaitOne(waitMs);
                        continue;
                    }
                    try
                    {
                        NetworkStream stream = _stream;
                        if (!_closed && stream != null)
                        {
                            if (large != null)
                            {
                                stream.Write(batch, 0, HeaderBytes);
                                stream.Write(large.Payload, 0, large.Payload.Length);
                            }
                            else stream.Write(batch, 0, batchBytes);
                        }
                    }
                    catch (Exception e)
                    {
                        Fail("send: " + e.Message);
                        return;
                    }
                    finally
                    {
                        lock (_outboxGate) ReleaseOutboundLocked(batchBytes, batchFrames, large);
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception e) { Fail("writer: " + e.Message); }
            finally
            {
                lock (_outboxGate)
                {
                    while (_outbox.Count > 0)
                    {
                        NetMessage frame = _outbox.Dequeue();
                        ReleaseOutboundLocked(HeaderBytes + frame.Payload.Length, 1, frame);
                    }
                    while (_interactive.Count > 0) ReleaseOutboundLocked(HeaderBytes + _interactive.Dequeue().Payload.Length, 1, null);
                    DisposeWriterSignalLocked();
                }
            }
        }

        private void SignalWriterLocked()
        {
            if (_writeSignalDisposed) return;
            try { _outboxReady.Set(); }
            catch (ObjectDisposedException) { }
        }

        private void DisposeWriterSignalLocked()
        {
            if (_writeSignalDisposed) return;
            _writeSignalDisposed = true;
            _outboxReady.Dispose();
        }

        private void CloseTransport()
        {
            NetworkStream stream;
            TcpClient client;
            TcpListener listener;
            TcpClient[] dialClients;
            lock (_outboxGate)
            {
                stream = _stream;
                client = _client;
                listener = _pendingListener;
                _pendingListener = null;
                dialClients = _dialClients.ToArray();
                _dialClients.Clear();
            }
            if (listener != null) try { listener.Stop(); } catch (Exception) { }
            if (stream != null) try { stream.Close(); } catch (Exception) { }
            if (client != null) try { client.Close(); } catch (Exception) { }
            for (int i = 0; i < dialClients.Length; i++)
                try { dialClients[i].Close(); } catch (Exception) { }
        }

        // -------------------------------------------------------------- read

        private void ReadLoop()
        {
            int reservedBytes = 0;
            int probesLeft = _candidateType == "relay" ? 2 : 0;
            try
            {
                byte[] header = new byte[HeaderBytes];
                while (!_closed)
                {
                    ReadExact(header, HeaderBytes);
                    int total = (header[0] << 24) | (header[1] << 16)
                              | (header[2] << 8) | header[3];
                    if (total < 1 || total > MaxFrameBytes)
                        throw new IOException("frame size " + total + " out of range");
                    byte type = header[4];
                    ReserveInbox(total);
                    reservedBytes = total;
                    byte[] payload = total == 1 ? Array.Empty<byte>() : new byte[total - 1];
                    if (payload.Length > 0) ReadExact(payload, payload.Length);
                    var message = new NetMessage(type, payload);
                    if (type == NetMsg.Command || type == NetMsg.CmdResult || type == NetMsg.Clock)
                        message.ReceivedAt = Stopwatch.GetTimestamp();
                    // Only fixed-size heartbeats are safe on this worker. Keep their
                    // inbox entries for session liveness and malformed-frame checks.
                    if (payload.Length == 2 && (type == NetMsg.Ping || type == NetMsg.Pong))
                    {
                        ushort id = (ushort)(payload[0] | (payload[1] << 8));
                        if (type == NetMsg.Ping) Send(NetMessage.Pong(id));
                        // Before Hello, probe frames must not promote a reserved
                        // tunnel to a player session. Regular traffic ends this window.
                        if (probesLeft > 0 && (id == 0 || id == ushort.MaxValue))
                        {
                            probesLeft--;
                            if (type == NetMsg.Pong) RecordRelayProbe(id, Stopwatch.GetTimestamp());
                            ReleaseReserved(reservedBytes);
                            reservedBytes = 0;
                            continue;
                        }
                        if (type == NetMsg.Pong) OnPong(id);
                        message.HeartbeatHandled = true;
                    }
                    probesLeft = 0;
                    if (!EnqueueReserved(message, reservedBytes))
                    { reservedBytes = 0; return; }
                    reservedBytes = 0;
                }
            }
            catch (Exception e)
            {
                if (reservedBytes > 0) { ReleaseReserved(reservedBytes); reservedBytes = 0; }
                Fail("read: " + e.Message);
            }
        }

        private void ReadExact(byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                if (_readOffset < _readEnd)
                {
                    int take = Math.Min(count - offset, _readEnd - _readOffset);
                    Buffer.BlockCopy(_readBuffer, _readOffset, buffer, offset, take);
                    _readOffset += take;
                    offset += take;
                    continue;
                }
                // Never wait to fill a batch. Large payloads go directly into their
                // reserved array; one small read may cover many complete frames.
                bool direct = count - offset >= _readBuffer.Length;
                int n = direct ? _stream.Read(buffer, offset, count - offset)
                               : _stream.Read(_readBuffer, 0, _readBuffer.Length);
                if (n <= 0) throw new IOException("peer closed the stream");
                unchecked { _receiveRevision++; }
                if (direct) offset += n;
                else { _readOffset = 0; _readEnd = n; }
            }
        }

        // -------------------------------------------------------------- pump

        private void RecordRelayProbe(ushort id, long received)
        {
            lock (_inboxGate)
            {
                long sent = id == 0 ? _firstProbeStart : _secondProbeStart;
                if (sent == 0 || received < sent
                    || received - _firstProbeStart > ProbeBudgetMs * Stopwatch.Frequency / 1000) return;
                float ms = (float)((received - sent) * 1000d / Stopwatch.Frequency);
                if (id == 0) _firstProbeMs = ms;
                else _secondProbeMs = ms;
                Monitor.PulseAll(_inboxGate);
            }
        }

        // Join worker only, before NetSession owns this tunnel. Measure two real
        // guest-relay-host round trips, without putting samples into live HUD RTT.
        internal float MeasureRelay(Func<bool> cancelled)
        {
            if (!Connected || cancelled()) return float.MaxValue;
            lock (_inboxGate) _firstProbeStart = Stopwatch.GetTimestamp();
            if (!TrySend(NetMessage.Ping(0))) return float.MaxValue;
            // Keep the samples separate on fast routes. A longer RTT must not
            // consume the second sample's entire share of the 300 ms deadline.
            while (Connected && !cancelled())
            {
                lock (_inboxGate)
                {
                    if (_firstProbeMs >= 0 && _secondProbeMs >= 0) return Math.Max(_firstProbeMs, _secondProbeMs);
                    long now = Stopwatch.GetTimestamp();
                    int elapsed = (int)((now - _firstProbeStart) * 1000 / Stopwatch.Frequency);
                    if (elapsed >= ProbeBudgetMs) break;
                    if (_secondProbeStart == 0 && (_firstProbeMs >= 0 || elapsed >= ProbeSpacingMs))
                        _secondProbeStart = now;
                    else
                    {
                        int until = _secondProbeStart == 0 ? ProbeSpacingMs : ProbeBudgetMs;
                        Monitor.Wait(_inboxGate, Math.Min(ProbeSpacingMs, until - elapsed));
                        continue;
                    }
                }
                if (!TrySend(NetMessage.Ping(ushort.MaxValue))) break;
            }
            return float.MaxValue;
        }

        bool INetOrderedInbox.TryPeek(out NetMessage message) { return _inbox.TryPeek(out message); }

        /// <summary>Drain received messages; returns false when the queue was empty.</summary>
        public bool TryReceive(out NetMessage msg)
        {
            lock (_inboxGate)
            {
                if (!_inbox.TryDequeue(out msg)) return false;
                _queuedMessages--;
                _queuedMessageBytes -= (msg.Payload == null ? 0 : msg.Payload.Length) + 1;
                Monitor.PulseAll(_inboxGate);
                return true;
            }
        }

        /// <summary>Renew only while the session permits heartbeats, never for an idle relay slot.</summary>
        public void Tick(float unscaledDt)
        {
            if (!_connected || _closed || _closing) return;
            long now = Stopwatch.GetTimestamp();
            long previous = Interlocked.Exchange(ref _pingLeaseUntil, now + 3L * Stopwatch.Frequency);
            if (previous == 0)
                lock (_outboxGate) SignalWriterLocked();
        }

        private int SchedulePingLocked()
        {
            long now = Stopwatch.GetTimestamp();
            long lease = Interlocked.Read(ref _pingLeaseUntil);
            // Publish sleep before waiting. A renewal racing the deadline either
            // prevents this transition or sees zero and wakes the writer.
            if (lease == 0 || (lease <= now &&
                Interlocked.CompareExchange(ref _pingLeaseUntil, 0, lease) == lease))
                return Timeout.Infinite;
            if (_nextPingAt <= now)
            {
                // Skip missed intervals and full queues. Never accumulate probes
                // during a long stall or disconnect a peer over an optional sample.
                _nextPingAt = now + Stopwatch.Frequency;
                ushort id = ++_pingId;
                if (TrySend(NetMessage.Ping(id))) _pings[id] = now;
            }
            return (int)(((_nextPingAt - now) * 1000L + Stopwatch.Frequency - 1) / Stopwatch.Frequency);
        }

        /// <summary>A pong came back: fold it into the smoothed RTT.</summary>
        public void OnPong(ushort id)
        {
            long sent;
            if (!_pings.TryRemove(id, out sent)) return;
            _roundTrips.Record((Stopwatch.GetTimestamp() - sent) * 1000d / Stopwatch.Frequency);
        }

        // ------------------------------------------------------------ close

        /// <summary>Finish queued frames off the game thread, bounded to one second.</summary>
        internal void CloseAfterFlush()
        {
            bool immediate = false;
            lock (_outboxGate)
            {
                if (_closed || _closing) return;
                if (!_writerStarted || _stream == null) immediate = true;
                else
                {
                    _closing = true;
                    _connected = false;
                    try
                    {
                        _closeTimer = new Timer(delegate { Dispose(); }, null,
                            1000, Timeout.Infinite);
                    }
                    catch (Exception) { immediate = true; }
                    SignalWriterLocked();
                }
            }
            if (immediate) Dispose();
        }

        public void Dispose()
        {
            Dispose(true);
        }

        internal void DisposeImmediate()
        {
            Dispose(false);
        }

        private void Dispose(bool waitForThreads)
        {
            Timer timer;
            Thread reader, writer;
            lock (_outboxGate)
            {
                _closed = true;
                _connected = false;
                timer = _closeTimer; _closeTimer = null;
                SignalWriterLocked();
                if (!_writerStarted) DisposeWriterSignalLocked();
                reader = _reader;
                writer = _writer;
            }
            if (timer != null) timer.Dispose();
            CloseTransport();
            ClearInbox();
            if (!waitForThreads) return;
            var wait = Stopwatch.StartNew();
            JoinThread(writer, 500 - (int)wait.ElapsedMilliseconds);
            JoinThread(reader, 500 - (int)wait.ElapsedMilliseconds);
        }

        private static void JoinThread(Thread thread, int timeoutMs)
        {
            if (thread == null || thread == Thread.CurrentThread || timeoutMs <= 0 || !thread.IsAlive) return;
            try { thread.Join(timeoutMs); }
            catch (ThreadStateException) { }
        }
    }
}
