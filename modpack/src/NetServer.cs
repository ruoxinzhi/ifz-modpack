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
        private static TcpListener _listener;
        private static Thread _thread;
        private static volatile bool _running;
        private static int _generation;
        private static int _acceptLoopCount;
        private static readonly ConcurrentQueue<TcpClient> Pending =
            new ConcurrentQueue<TcpClient>();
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
            _thread = new Thread(new ThreadStart(delegate { AcceptLoop(listener, generation); }));
            _thread.IsBackground = true;
            _thread.Start();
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
                        if (NetPeerRegistry.Full)
                        {
                            Interlocked.Increment(ref _refused);
                            ModPackLog.Warn("net server: refused a connection, room full ("
                                            + NetPeerRegistry.ActiveCount + "/"
                                            + NetPeerRegistry.MaxPeers + ")");
                            client.Close();
                            continue;
                        }
                        Pending.Enqueue(client);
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
            TcpClient client;
            return Pending.TryDequeue(out client) ? client : null;
        }

        public static void Stop()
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
                if (thread != null && thread != Thread.CurrentThread)
                    thread.Join(1000);
            }
            catch (Exception) { }
            TcpClient leftover;
            while (Pending.TryDequeue(out leftover))
                try { leftover.Close(); } catch (Exception) { }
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
