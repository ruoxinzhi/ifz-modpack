using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace IFZ.ModPack
{
    /// <summary>
    /// LAN room discovery: the host broadcasts a small beacon once a second, guests listen
    /// for it and get a filled-in list of rooms. This removes the "type my IP" step entirely
    /// on a home network.
    ///
    /// The beacon is a plain UDP datagram on a fixed port, encoded with the same NetWriter
    /// the rest of the protocol uses. Pure parts (encode/decode, dedupe, expiry) are asserted
    /// offline; the socket threads are a thin shell.
    ///
    /// Firewalls that drop broadcast are a real-world limit - the manual IP field stays as
    /// the fallback, so a blocked beacon never blocks play.
    /// </summary>
    public static class NetDiscovery
    {
        /// <summary>Fixed discovery port. Game traffic uses Multiplayer.Port (default 7777).</summary>
        public const int DiscoveryPort = 47777;
        /// <summary>A room disappears from the list after this many seconds without a beacon.</summary>
        public const float PeerTtlSeconds = 4.5f;

        public sealed class Peer
        {
            public string Ip = "";
            public string Room = "";
            public int Port;
            public string City = "";
            public string WorldId = "", RoomId = "";
            public int Players;
        }

        // ---------------------------------------------------------- pure logic

        /// <summary>Beacon payload: magic + room + port + city + player count.</summary>
        public static byte[] EncodeBeacon(string room, int port, string city, int players,
                                          string worldId = "", string roomId = "")
        {
            return new NetWriter()
                .I32(0x49465A31)                 // "IFZ1" magic: ignore stray datagrams
                .Text(room ?? "")
                .I32(port)
                .Text(city ?? "")
                .I32(players)
                .Text(worldId ?? "").Text(roomId ?? "")
                .Build();
        }

        /// <summary>Read a beacon. False for anything malformed or foreign.</summary>
        public static bool DecodeBeacon(byte[] data, out Peer peer)
        {
            peer = null;
            if (data == null || data.Length < 12) return false;
            try
            {
                NetReader r = new NetReader(data);
                if (r.I32() != 0x49465A31) return false;
                Peer p = new Peer();
                p.Room = r.Text();
                p.Port = r.I32();
                p.City = r.Text();
                p.Players = r.I32();
                p.WorldId = r.HasMore() ? r.Text() : "";
                p.RoomId = r.HasMore() ? r.Text() : "";
                if (r.HasMore()) return false;
                if (p.Port < 1 || p.Port > 65535) return false;
                peer = p;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Live room list. Add replaces by endpoint; Prune drops rooms that
        /// stopped broadcasting - a host that quit must not linger in the list.
        /// </summary>
        public sealed class PeerBook
        {
            // The scan thread adds, the UI thread prunes and enumerates. Without a lock a
            // beacon arriving mid-enumeration threw "Collection was modified" and the whole
            // frame's co-op work was skipped, which looked like the room list freezing.
            private readonly object Gate = new object();
            private readonly Dictionary<string, Peer> _peers = new Dictionary<string, Peer>();
            private readonly Dictionary<string, float> _seen = new Dictionary<string, float>();

            public int Count { get { lock (Gate) { return _peers.Count; } } }

            public void Add(Peer peer, float now)
            {
                if (peer == null || string.IsNullOrEmpty(peer.Ip)) return;
                string endpoint = peer.Ip + ":" + peer.Port;
                lock (Gate)
                {
                    _peers[endpoint] = peer;
                    _seen[endpoint] = now;
                }
            }

            public int Prune(float now)
            {
                lock (Gate)
                {
                    var dead = new List<string>();
                    foreach (KeyValuePair<string, float> kv in _seen)
                        if (now - kv.Value > PeerTtlSeconds) dead.Add(kv.Key);
                    for (int i = 0; i < dead.Count; i++) { _peers.Remove(dead[i]); _seen.Remove(dead[i]); }
                    return dead.Count;
                }
            }

            public List<Peer> List()
            {
                lock (Gate)
                {
                    var list = new List<Peer>(_peers.Values);
                    list.Sort(delegate(Peer a, Peer b)
                    { return string.Compare(a.Room, b.Room, StringComparison.Ordinal); });
                    return list;
                }
            }

            public void Clear() { lock (Gate) { _peers.Clear(); _seen.Clear(); } }
        }

        // ---------------------------------------------------------- socket shell

        private static readonly PeerBook Book = new PeerBook();
        private static readonly object WorkerGate = new object();
        private static Thread _beaconThread, _scanThread;
        private static DiscoveryWorker _beaconWorker, _scanWorker;
        private static string _roomName = "IFZ 房间";
        private static int _gamePort = 7777;
        private static Func<string> _cityName;
        private static Func<int> _players;
        private static string _worldId = "", _roomId = "";
        private static int _beaconOwnerThread;
        private static float _nextBeaconSnapshot;

        private sealed class DiscoveryWorker
        {
            private readonly object Gate = new object();
            private UdpClient _socket;
            public readonly ManualResetEvent Wake = new ManualResetEvent(false);
            public volatile bool Stopped;
            public volatile byte[] Payload;
            public Thread Thread;

            public bool Attach(UdpClient socket)
            {
                lock (Gate)
                {
                    if (Stopped) { socket.Close(); return false; }
                    _socket = socket;
                    return true;
                }
            }

            public void CloseSocket()
            {
                lock (Gate)
                {
                    try { if (_socket != null) _socket.Close(); }
                    catch (Exception) { }
                    _socket = null;
                }
            }

            public void Stop()
            {
                Stopped = true;
                try { Wake.Set(); } catch (ObjectDisposedException) { }
                CloseSocket();
                if (Thread != null && Thread != System.Threading.Thread.CurrentThread)
                    Thread.Join(500);
            }

            public void Finished()
            {
                Stopped = true;
                CloseSocket();
                Wake.Close();
            }
        }

        public static int PeerCount { get { return Book.Count; } }

        /// <summary>Snapshot for the UI, pruning stale rooms first.</summary>
        public static List<Peer> Peers()
        {
            Book.Prune(UnityLikeTime());
            return Book.List();
        }

        /// <summary>Process-monotonic time shared by the scan worker and the UI.</summary>
        private static float UnityLikeTime()
        {
            return ManagedClock.Seconds;
        }

        /// <summary>Host: announce this room once a second until stopped.</summary>
        public static void StartBeacon(string room, int gamePort, Func<string> city, Func<int> players,
                                       string worldId = "", string roomId = "")
        {
            StopBeacon();
            _roomName = string.IsNullOrEmpty(room) ? "IFZ 房间" : room;
            _gamePort = gamePort;
            _cityName = city;
            _players = players;
            _worldId = worldId; _roomId = roomId;
            _beaconOwnerThread = Thread.CurrentThread.ManagedThreadId;
            DiscoveryWorker worker = new DiscoveryWorker();
            RefreshBeacon(worker);
            worker.Thread = new Thread(delegate() { BeaconLoop(worker); });
            worker.Thread.IsBackground = true;
            lock (WorkerGate)
            {
                _beaconWorker = worker;
                _beaconThread = worker.Thread;
                worker.Thread.Start();
            }
            ModPackLog.Info("discovery beacon started | port=" + DiscoveryPort + " room=" + _roomName);
        }

        public static void Tick()
        {
            if (Thread.CurrentThread.ManagedThreadId != _beaconOwnerThread) return;
            DiscoveryWorker worker;
            lock (WorkerGate) worker = _beaconWorker;
            if (worker == null || worker.Stopped || UnityLikeTime() < _nextBeaconSnapshot) return;
            RefreshBeacon(worker);
        }

        private static void RefreshBeacon(DiscoveryWorker worker)
        {
            _nextBeaconSnapshot = UnityLikeTime() + 1f;
            try
            {
                string city = _cityName == null ? "" : (_cityName() ?? "");
                int players = _players == null ? 1 : _players();
                worker.Payload = EncodeBeacon(_roomName, _gamePort, city, players, _worldId, _roomId);
            }
            catch (Exception)
            {
                if (worker.Payload == null)
                    worker.Payload = EncodeBeacon(_roomName, _gamePort, "", 1, _worldId, _roomId);
            }
        }

        public static void StopBeacon()
        {
            DiscoveryWorker worker;
            lock (WorkerGate)
            {
                worker = _beaconWorker;
                _beaconWorker = null;
                _beaconThread = null;
            }
            if (worker != null) worker.Stop();
        }

        private static void BeaconLoop(DiscoveryWorker worker)
        {
            UdpClient udp = null;
            try
            {
                udp = new UdpClient();
                if (!worker.Attach(udp)) return;
                udp.EnableBroadcast = true;
                IPEndPoint target = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
                while (!worker.Stopped)
                {
                    try
                    {
                        byte[] payload = worker.Payload;
                        if (payload != null) udp.Send(payload, payload.Length, target);
                    }
                    catch (Exception) { }
                    if (worker.Wake.WaitOne(1000)) break;
                }
            }
            catch (Exception e)
            {
                if (!worker.Stopped) ModPackLog.Warn("beacon failed: " + e.Message);
            }
            finally { worker.Finished(); }
        }

        /// <summary>Guest: listen for beacons and keep the room book fresh.</summary>
        public static void StartScan()
        {
            lock (WorkerGate)
            {
                if (_scanWorker != null && !_scanWorker.Stopped) return;
                DiscoveryWorker worker = new DiscoveryWorker();
                worker.Thread = new Thread(delegate() { ScanLoop(worker); });
                worker.Thread.IsBackground = true;
                _scanWorker = worker;
                _scanThread = worker.Thread;
                worker.Thread.Start();
            }
            ModPackLog.Info("discovery scan started | port=" + DiscoveryPort);
        }

        public static void StopScan()
        {
            DiscoveryWorker worker;
            lock (WorkerGate)
            {
                worker = _scanWorker;
                _scanWorker = null;
                _scanThread = null;
            }
            if (worker != null) worker.Stop();
        }

        public static void Reset()
        {
            StopBeacon();
            StopScan();
            Book.Clear();
        }

        private static void ScanLoop(DiscoveryWorker worker)
        {
            try
            {
                UdpClient scanner = new UdpClient();
                if (!worker.Attach(scanner)) return;
                scanner.Client.SetSocketOption(SocketOptionLevel.Socket,
                    SocketOptionName.ReuseAddress, true);
                scanner.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                while (!worker.Stopped)
                {
                    try
                    {
                        byte[] data = scanner.Receive(ref from);
                        Peer peer;
                        if (worker.Stopped || !DecodeBeacon(data, out peer)) continue;
                        peer.Ip = from.Address.ToString();
                        Book.Add(peer, UnityLikeTime());
                    }
                    catch (SocketException) { if (worker.Stopped) break; }
                    catch (Exception) { if (worker.Stopped) break; }
                }
            }
            catch (Exception e)
            {
                if (!worker.Stopped) ModPackLog.Warn("discovery scan failed: " + e.Message);
            }
            finally { worker.Finished(); }
        }

        // ---------------------------------------------------------- install / remove

        /// <summary>Host side: start announcing. Cheap no-op when not hosting.</summary>
        public static void ApplyHost(bool hosting, int port)
        {
            if (!hosting) { StopBeacon(); return; }
            StartBeacon(_roomName, port, null, null);
        }

        /// <summary>Guest side: scan only while the menu is open or a join is pending.</summary>
        public static void ApplyGuest(bool scanning)
        {
            if (scanning) StartScan();
            else StopScan();
        }
    }
}
