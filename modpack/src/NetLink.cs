using System;
using System.Collections.Concurrent;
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

    /// <summary>
    /// One TCP connection = one multiplayer link. Frames are
    /// [int32 big-endian length][byte type][payload] where length counts the
    /// type byte plus payload. Dedicated reader and writer threads keep socket
    /// I/O off the Unity main thread; both directions use bounded queues. Both
    /// roles (host/client) use the same class - the only
    /// difference is who called Listen() and who called Connect().
    /// </summary>
    public sealed class NetLink : INetLink
    {
        public const int HeaderBytes = 5;               // int32 length + byte type
        public const int MaxFrameBytes = 8 * 1024 * 1024; // full snapshot headroom
        private const int MaxQueuedMessages = 1024;
        private const int MaxQueuedOutboundFrames = 256;
        internal const int MaxQueuedMessageBytes = 16 * 1024 * 1024;
        internal const int MaxQueuedOutboundBytes = 4 * 1024 * 1024;

        private sealed class ReceiveQueueLimitException : IOException
        {
            public ReceiveQueueLimitException() : base("receive queue limit exceeded") { }
        }

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _reader, _writer;
        private bool _writerStarted, _writeSignalDisposed;
        private readonly object _outboxGate = new object();
        private readonly ConcurrentQueue<byte[]> _outbox = new ConcurrentQueue<byte[]>();
        private readonly AutoResetEvent _outboxReady = new AutoResetEvent(false);
        private int _queuedOutboundFrames, _queuedOutboundBytes;
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly object _inboxGate = new object();
        private int _queuedMessageBytes;
        private int _reservedInboxBytes;
        private volatile bool _closed;
        private volatile bool _connected;
        private string _lastError = "";
        private int _queuedMessages;

        // ---- heartbeat / latency ----
        private float _pingInterval = 1f;
        private float _pingCountdown;
        private ushort _pingId;
        private readonly ConcurrentDictionary<ushort, long> _pings =
            new ConcurrentDictionary<ushort, long>();
        private float _rttMs = -1f;                       // smoothed, -1 = unknown

        /// <summary>Rough end-to-end latency of the link, -1 until first pong.</summary>
        public float RttMs { get { return _rttMs; } }
        public bool Connected { get { return _connected && !_closed; } }
        public string LastError { get { return _lastError; } }
        internal int QueuedMessageCount { get { return Volatile.Read(ref _queuedMessages); } }
        internal int QueuedMessageBytes { get { return Volatile.Read(ref _queuedMessageBytes); } }
        internal int QueuedOutboundBytes { get { return Volatile.Read(ref _queuedOutboundBytes); } }
        /// <summary>A reserved relay is not a guest until its first frame arrives.</summary>
        public bool HasPendingMessages { get { return !_inbox.IsEmpty; } }

        public event Action<string> OnDropped;            // reason, raised once

        // ------------------------------------------------------------ listen

        /// <summary>Host role: accept the first client, then behave like any link.</summary>
        public static NetLink Listen(int port)
        {
            NetLink link = new NetLink();
            Thread t = new Thread(delegate()
            {
                try
                {
                    TcpListener listener = new TcpListener(IPAddress.Any, port);
                    listener.Server.SetSocketOption(SocketOptionLevel.Socket,
                        SocketOptionName.ReuseAddress, true);
                    listener.Start(1);
                    TcpClient client = listener.AcceptTcpClient();
                    client.NoDelay = true;
                    listener.Stop();
                    link.Attach(client);
                }
                catch (Exception e)
                {
                    link.Fail("listen: " + e.Message);
                }
            });
            t.IsBackground = true;
            t.Start();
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
            Thread t = new Thread(delegate()
            {
                try
                {
                    TcpClient client = new TcpClient();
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
            return link;
        }

        /// <summary>
        /// Same relay handshake, but on the calling thread. Join runs from the game tick,
        /// and a bounded block here is simpler than teaching NetSession to wait for a link.
        /// </summary>
        public static NetLink TunnelSync(string host, int port, string requestLine,
                                         int timeoutMs, out string error)
        {
            error = null;
            NetLink link = new NetLink();
            TcpClient client = null;
            try
            {
                client = new TcpClient();
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    error = "timeout";
                    client.Close();
                    return null;
                }
                client.EndConnect(ar);
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                stream.ReadTimeout = timeoutMs;
                byte[] req = Encoding.ASCII.GetBytes(
                    requestLine + "\r\nHost: " + host + ":" + port
                    + "\r\nProxy-Connection: keep-alive\r\n\r\n");
                stream.Write(req, 0, req.Length);
                stream.Flush();
                StringBuilder head = new StringBuilder();
                byte[] one = new byte[1];
                while (head.Length < 2048)
                {
                    int n = stream.Read(one, 0, 1);
                    if (n <= 0) break;
                    head.Append((char)one[0]);
                    if (head.Length >= 4
                        && head[head.Length - 1] == '\n'
                        && head[head.Length - 2] == '\r'
                        && head[head.Length - 3] == '\n'
                        && head[head.Length - 4] == '\r')
                        break;
                }
                string text = head.ToString();
                if (text.IndexOf(" 200", StringComparison.Ordinal) < 0)
                {
                    int nl = text.IndexOf('\r');
                    error = text.Length == 0 ? "relay closed the connection"
                        : (nl > 0 ? text.Substring(0, nl) : text.Trim());
                    client.Close();
                    return null;
                }
                stream.ReadTimeout = -1;
                link.Attach(client);
                return link;
            }
            catch (Exception e)
            {
                error = e.Message;
                if (client != null) { try { client.Close(); } catch (Exception) { } }
                return null;
            }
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
                _writer.Start();
                _writerStarted = true;

                _reader = new Thread(ReadLoop);
                _reader.IsBackground = true;
                _reader.Start();
            }
        }

        /// <summary>
        /// Client role: dial a relay and ask it to tunnel this connection into a room.
        /// The handshake is one HTTP CONNECT line; after the 200 the socket carries the
        /// exact same frames as a direct link, so nothing above transport changes. Used by
        /// the 4-player fallback when neither Steam nor a router port is available.
        /// </summary>
        public static NetLink Tunnel(string host, int port, string requestLine)
        {
            NetLink link = new NetLink();
            Thread t = new Thread(delegate()
            {
                try
                {
                    TcpClient client = new TcpClient();
                    client.Connect(host, port);
                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();
                    byte[] req = Encoding.ASCII.GetBytes(
                        requestLine + "\r\nHost: " + host + ":" + port
                        + "\r\nProxy-Connection: keep-alive\r\n\r\n");
                    stream.Write(req, 0, req.Length);
                    stream.Flush();
                    // Read the response head byte by byte: a fixed-size read would swallow
                    // the first frames if the relay starts forwarding immediately.
                    StringBuilder head = new StringBuilder();
                    byte[] one = new byte[1];
                    while (head.Length < 2048)
                    {
                        int n = stream.Read(one, 0, 1);
                        if (n <= 0) break;
                        head.Append((char)one[0]);
                        if (head.Length >= 4
                            && head[head.Length - 1] == '\n'
                            && head[head.Length - 2] == '\r'
                            && head[head.Length - 3] == '\n'
                            && head[head.Length - 4] == '\r')
                            break;
                    }
                    string text = head.ToString();
                    if (text.IndexOf(" 200", StringComparison.Ordinal) < 0)
                    {
                        int nl = text.IndexOf('\r');
                        link.Fail("relay refused: "
                                  + (nl > 0 ? text.Substring(0, nl) : text.Trim()));
                        client.Close();
                        return;
                    }
                    link.Attach(client);
                }
                catch (Exception e)
                {
                    link.Fail("relay connect: " + e.Message);
                }
            });
            t.IsBackground = true;
            t.Start();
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
                h = OnDropped;
            }
            CloseTransport();
            if (discardInbox) ClearInbox();
            if (h != null) h(reason);
        }

        private void ReserveInbox(int bytes)
        {
            lock (_inboxGate)
            {
                if (_closed) throw new IOException("link closed");
                int currentBytes = _queuedMessageBytes;
                if (_queuedMessages >= MaxQueuedMessages
                    || bytes > MaxQueuedMessageBytes - currentBytes)
                    throw new ReceiveQueueLimitException();
                _queuedMessages++;
                _queuedMessageBytes = currentBytes + bytes;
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
            }
        }

        // -------------------------------------------------------------- send

        /// <summary>Queue one frame without waiting for a remote socket to accept it.</summary>
        public void Send(NetMessage msg)
        {
            if (msg == null || _closed || _stream == null) return;
            int frameBytes = 0;
            bool reserved = false;
            try
            {
                byte[] payload = msg.Payload;
                int payloadLength = payload == null ? 0 : payload.Length;
                long totalLong = 1L + payloadLength;
                if (totalLong > MaxFrameBytes)
                {
                    Fail("send: frame size " + totalLong + " out of range");
                    return;
                }
                int total = (int)totalLong;
                frameBytes = HeaderBytes + payloadLength;
                bool overflow;
                if (!TryReserveOutbound(frameBytes, out overflow))
                {
                    if (overflow) Fail("send queue limit exceeded");
                    return;
                }
                reserved = true;

                byte[] frame = new byte[frameBytes];
                frame[0] = (byte)(total >> 24);
                frame[1] = (byte)(total >> 16);
                frame[2] = (byte)(total >> 8);
                frame[3] = (byte)total;
                frame[4] = (byte)msg.Type;
                if (payloadLength > 0) Buffer.BlockCopy(payload, 0, frame, HeaderBytes, payloadLength);
                lock (_outboxGate)
                {
                    if (_closed || _stream == null)
                    {
                        ReleaseOutbound(frameBytes);
                        reserved = false;
                        return;
                    }
                    _outbox.Enqueue(frame);
                    SignalWriterLocked();
                    reserved = false;
                }
            }
            catch (Exception e)
            {
                if (reserved) ReleaseOutbound(frameBytes);
                Fail("send: " + e.Message);
            }
        }

        private bool TryReserveOutbound(int bytes, out bool overflow)
        {
            overflow = false;
            lock (_outboxGate)
            {
                if (_closed || _stream == null) return false;
                int currentBytes = Volatile.Read(ref _queuedOutboundBytes);
                int frames = Interlocked.Increment(ref _queuedOutboundFrames);
                int queuedBytes = Interlocked.Add(ref _queuedOutboundBytes, bytes);
                // One legal full snapshot may exceed the queue budget on its own.
                // Allow that single frame, but never let it accumulate behind more data.
                if (frames > MaxQueuedOutboundFrames
                    || (currentBytes > 0 && queuedBytes > MaxQueuedOutboundBytes))
                {
                    ReleaseOutbound(bytes);
                    overflow = true;
                    return false;
                }
                return true;
            }
        }

        private void ReleaseOutbound(int bytes)
        {
            Interlocked.Decrement(ref _queuedOutboundFrames);
            Interlocked.Add(ref _queuedOutboundBytes, -bytes);
        }

        private void WriteLoop()
        {
            try
            {
                while (!_closed)
                {
                    byte[] frame;
                    if (!_outbox.TryDequeue(out frame))
                    {
                        _outboxReady.WaitOne();
                        continue;
                    }
                    try
                    {
                        NetworkStream stream = _stream;
                        if (!_closed && stream != null) stream.Write(frame, 0, frame.Length);
                    }
                    catch (Exception e)
                    {
                        Fail("send: " + e.Message);
                        return;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _queuedOutboundFrames);
                        Interlocked.Add(ref _queuedOutboundBytes, -frame.Length);
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception e) { Fail("writer: " + e.Message); }
            finally
            {
                byte[] pending;
                while (_outbox.TryDequeue(out pending))
                {
                    Interlocked.Decrement(ref _queuedOutboundFrames);
                    Interlocked.Add(ref _queuedOutboundBytes, -pending.Length);
                }
                lock (_outboxGate) DisposeWriterSignalLocked();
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
            try
            {
                if (_stream != null) _stream.Close();
                if (_client != null) _client.Close();
            }
            catch (Exception) { }
        }

        // -------------------------------------------------------------- read

        private void ReadLoop()
        {
            int reservedBytes = 0;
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
                    byte[] payload = new byte[total - 1];
                    if (payload.Length > 0) ReadExact(payload, payload.Length);
                    if (!EnqueueReserved(new NetMessage(type, payload), reservedBytes))
                    { reservedBytes = 0; return; }
                    reservedBytes = 0;
                }
            }
            catch (ReceiveQueueLimitException e)
            {
                if (reservedBytes > 0) { ReleaseReserved(reservedBytes); reservedBytes = 0; }
                Fail("read: " + e.Message, true);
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
                int n = _stream.Read(buffer, offset, count - offset);
                if (n <= 0) throw new IOException("peer closed the stream");
                offset += n;
            }
        }

        // -------------------------------------------------------------- pump

        /// <summary>Drain received messages; returns false when the queue was empty.</summary>
        public bool TryReceive(out NetMessage msg)
        {
            lock (_inboxGate)
            {
                if (!_inbox.TryDequeue(out msg)) return false;
                _queuedMessages--;
                _queuedMessageBytes -= (msg.Payload == null ? 0 : msg.Payload.Length) + 1;
                return true;
            }
        }

        /// <summary>Main-thread heartbeat: call every frame with unscaled seconds.</summary>
        public void Tick(float unscaledDt)
        {
            if (!_connected || _closed) return;
            _pingCountdown -= unscaledDt;
            if (_pingCountdown <= 0f)
            {
                _pingCountdown = _pingInterval;
                ushort id = ++_pingId;
                _pings[id] = DateTime.UtcNow.Ticks;
                Send(NetMessage.Ping(id));
            }
        }

        /// <summary>A pong came back: fold it into the smoothed RTT.</summary>
        public void OnPong(ushort id)
        {
            long sent;
            if (!_pings.TryRemove(id, out sent)) return;
            float ms = (float)(DateTime.UtcNow.Ticks - sent) / TimeSpan.TicksPerMillisecond;
            if (_rttMs < 0f) _rttMs = ms;
            else _rttMs = _rttMs * 0.8f + ms * 0.2f;
        }

        // ------------------------------------------------------------ close

        public void Dispose()
        {
            lock (_outboxGate)
            {
                _closed = true;
                _connected = false;
                SignalWriterLocked();
                if (!_writerStarted) DisposeWriterSignalLocked();
            }
            CloseTransport();
            ClearInbox();
        }
    }
}
