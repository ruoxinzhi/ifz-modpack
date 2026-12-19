using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace IFZ.ModPack
{
    /// <summary>
    /// Accept loop for a multiplayer room. This is the piece NetLink could not do:
    /// <c>NetLink.Listen</c> accepts exactly one client and then stops the listener, which
    /// is why the shipped multiplayer is strictly 1v1.
    ///
    /// The server does not own sessions. It accepts sockets, enforces the seat cap from
    /// NetPeerRegistry, and queues the survivors for the host tick to wrap in NetLink +
    /// NetSession on the main thread. That split keeps every Unity-touching action on the
    /// main thread while the OS-level accept stays off it.
    /// </summary>
    public static class NetServer
    {
        public const int MaxPendingConnections = NetPeerRegistry.MaxPeers;
        private static TcpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;
        private static int _generation;
        private static int _acceptLoopCount;
        private static readonly ConcurrentQueue<TcpClient> Pending =
            new ConcurrentQueue<TcpClient>();
        private static readonly object PendingGate = new object();
        private static int _refused;
        private static string _lastError = "";
        private static int _port;

        public static bool Running { get { return _running; } }
        /// <summary>Port actually bound (useful when Start was given 0).</summary>
        public static int Port { get { return _port; } }
        public static int PendingCount { get { return Pending.Count; } }
        internal static int AcceptLoopCount { get { return Volatile.Read(ref _acceptLoopCount); } }
        /// <summary>Connections turned away because every seat was taken.</summary>
        public static int Refused { get { return _refused; } }
        public static string LastError { get { return _lastError; } }

        /// <summary>Start listening. Returns false when the port is taken or the thread fails.</summary>
        public static bool Start(int port)
        {
            Stop();
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, port);
                listener.Server.SetSocketOption(SocketOptionLevel.Socket,
                    SocketOptionName.ReuseAddress, true);
                listener.Start(16);
            }
            catch (Exception e)
            {
                _lastError = "listen: " + e.Message;
                ModPackLog.Warn("net server: " + _lastError);
                if (listener != null) try { listener.Stop(); } catch (Exception) { }
                _listener = null;
                return false;
            }
            try { _port = ((IPEndPoint)listener.LocalEndpoint).Port; }
            catch (Exception) { _port = port; }
            _lastError = "";
            _listener = listener;
            int generation = Interlocked.Increment(ref _generation);
            _running = true;
            Thread thread = null;
            try
            {
                thread = new Thread(new ThreadStart(delegate { AcceptLoop(listener, generation); }));
                thread.IsBackground = true;
                _thread = thread;
                thread.Start();
            }
            catch (Exception e)
            {
                _running = false;
                Interlocked.Increment(ref _generation);
                if (ReferenceEquals(_listener, listener)) _listener = null;
                if (ReferenceEquals(_thread, thread)) _thread = null;
                _port = 0;
                _lastError = "listen worker: " + e.Message;
                try { listener.Stop(); } catch (Exception) { }
                lock (PendingGate)
                {
                    TcpClient leftover;
                    while (Pending.TryDequeue(out leftover))
                        try { leftover.Close(); } catch (Exception) { }
                }
                ModPackLog.Warn("net server: " + _lastError);
                return false;
            }
            ModPackLog.Info("net server listening on " + port
                            + " | seats=" + NetPeerRegistry.MaxPeers);
            return true;
        }

        private static bool IsCurrent(int generation)
        {
            return _running && Volatile.Read(ref _generation) == generation;
        }

        private static void AcceptLoop(TcpListener listener, int generation)
        {
            Interlocked.Increment(ref _acceptLoopCount);
            try
            {
                while (IsCurrent(generation))
                {
                    TcpClient client = null;
                    try { client = listener.AcceptTcpClient(); }
                    catch (Exception e)
                    {
                        if (!IsCurrent(generation)) return;
                        _lastError = "accept: " + e.Message;
                        // A transient accept error must not spin at 100% CPU.
                        Thread.Sleep(50);
                        continue;
                    }
                    if (client == null) continue;
                    try
                    {
                        client.NoDelay = true;
                        // Stop/restart invalidates this accept before it can leak into a
                        // later room's pending queue.
                        if (!IsCurrent(generation)) { client.Close(); return; }
                        // A proved reconnect may replace its own half-open connection
                        // even when eight seats are active. Decide occupancy after proof.
                        bool queued = false;
                        lock (PendingGate)
                        {
                            if (IsCurrent(generation) && Pending.Count < MaxPendingConnections)
                            { Pending.Enqueue(client); queued = true; }
                        }
                        if (!queued) Refuse(client, "room connection limit");
                    }
                    catch (Exception e)
                    {
                        _lastError = "queue: " + e.Message;
                        try { client.Close(); } catch (Exception) { }
                    }
                }
            }
            finally { Interlocked.Decrement(ref _acceptLoopCount); }
        }

        /// <summary>
        /// Main thread: take one accepted socket. The caller wraps it with
        /// <see cref="NetLink.Accepted"/> and a host-side NetSession.
        /// </summary>
        public static TcpClient Take()
        {
            lock (PendingGate)
            {
                TcpClient client;
                return Pending.TryDequeue(out client) ? client : null;
            }
        }

        private static void Refuse(TcpClient client, string reason)
        {
            Interlocked.Increment(ref _refused);
            try
            {
                byte[] payload = new NetWriter().Text(reason).Build();
                int length = payload.Length + 1;
                byte[] frame = new byte[payload.Length + NetLink.HeaderBytes];
                frame[0] = (byte)(length >> 24); frame[1] = (byte)(length >> 16);
                frame[2] = (byte)(length >> 8); frame[3] = (byte)length; frame[4] = NetMsg.Bye;
                Buffer.BlockCopy(payload, 0, frame, NetLink.HeaderBytes, payload.Length);
                // Rejection must not create reader/writer threads for an excess socket.
                client.SendTimeout = 100;
                client.GetStream().Write(frame, 0, frame.Length);
                client.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception) { }
            finally { try { client.Close(); } catch (Exception) { } }
        }

        public static void Stop(int timeoutMs = 1000)
        {
            _running = false;
            Interlocked.Increment(ref _generation);
            TcpListener listener = _listener;
            Thread thread = _thread;
            _listener = null;
            _thread = null;
            try { if (listener != null) listener.Stop(); }
            catch (Exception) { }
            try
            {
                if (timeoutMs > 0 && thread != null && thread != Thread.CurrentThread)
                    thread.Join(timeoutMs);
            }
            catch (Exception) { }
            lock (PendingGate)
            {
                TcpClient leftover;
                while (Pending.TryDequeue(out leftover))
                    try { leftover.Close(); } catch (Exception) { }
            }
        }

        public static void Reset()
        {
            Stop();
            _refused = 0;
            _lastError = "";
            _port = 0;
        }
    }
}
