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
        void Tick(float unscaledDt);
        void OnPong(ushort id);
        float RttMs { get; }
        bool Connected { get; }
        event Action<string> OnDropped;
    }

    /// <summary>
    /// One TCP connection = one multiplayer link. Frames are
    /// [int32 big-endian length][byte type][payload] where length counts the
    /// type byte plus payload. A dedicated reader thread fills a concurrent
    /// queue; the Unity main thread pumps it in Tick(). Writes are serialized
    /// under one lock. Both roles (host/client) use the same class - the only
    /// difference is who called Listen() and who called Connect().
    /// </summary>
    public sealed class NetLink : INetLink
    {
        public const int HeaderBytes = 5;               // int32 length + byte type
        public const int MaxFrameBytes = 8 * 1024 * 1024; // full snapshot headroom
        private const int MaxQueuedMessages = 1024;

        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _reader;
        private readonly object _writeLock = new object();
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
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
            if (_closed)
            {
                try { client.Close(); } catch (Exception) { }
                return;
            }
            _client = client;
            _stream = client.GetStream();
            _connected = true;
            _reader = new Thread(ReadLoop);
            _reader.IsBackground = true;
            _reader.Start();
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

        private void Fail(string reason)
        {
            if (_closed) return;
            _lastError = reason;
            _closed = true;
            Action<string> h = OnDropped;
            if (h != null) h(reason);
        }

        // -------------------------------------------------------------- send

        /// <summary>Send one message; safe to call from the main thread only.</summary>
        public void Send(NetMessage msg)
        {
            if (_closed || _stream == null) return;
            try
            {
                byte[] payload = msg.Payload ?? new byte[0];
                int total = 1 + payload.Length;
                byte[] frame = new byte[HeaderBytes + payload.Length];
                frame[0] = (byte)(total >> 24);
                frame[1] = (byte)(total >> 16);
                frame[2] = (byte)(total >> 8);
                frame[3] = (byte)total;
                frame[4] = (byte)msg.Type;
                Buffer.BlockCopy(payload, 0, frame, HeaderBytes, payload.Length);
                lock (_writeLock)
                {
                    _stream.Write(frame, 0, frame.Length);
                    _stream.Flush();
                }
            }
            catch (Exception e)
            {
                Fail("send: " + e.Message);
            }
        }

        // -------------------------------------------------------------- read

        private void ReadLoop()
        {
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
                    byte[] payload = new byte[total - 1];
                    if (payload.Length > 0) ReadExact(payload, payload.Length);
                    if (Interlocked.Increment(ref _queuedMessages) > MaxQueuedMessages)
                    {
                        Interlocked.Decrement(ref _queuedMessages);
                        throw new IOException("receive queue limit exceeded");
                    }
                    _inbox.Enqueue(new NetMessage(type, payload));
                }
            }
            catch (Exception e)
            {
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
            if (!_inbox.TryDequeue(out msg)) return false;
            Interlocked.Decrement(ref _queuedMessages);
            return true;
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
            _closed = true;
            try
            {
                if (_stream != null) _stream.Close();
                if (_client != null) _client.Close();
            }
            catch (Exception) { /* closing a dead link is not an error */ }
        }
    }
}
