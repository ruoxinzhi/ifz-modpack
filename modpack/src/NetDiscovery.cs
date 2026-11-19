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
            public int Players;
        }

        // ---------------------------------------------------------- pure logic

        /// <summary>Beacon payload: magic + room + port + city + player count.</summary>
        public static byte[] EncodeBeacon(string room, int port, string city, int players)
        {
            return new NetWriter()
                .I32(0x49465A31)                 // "IFZ1" magic: ignore stray datagrams
                .Text(room ?? "")
                .I32(port)
                .Text(city ?? "")
                .I32(players)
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
                if (p.Port < 1 || p.Port > 65535) return false;
                peer = p;
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// Live room list. Add replaces by IP (one room per machine), Prune drops rooms that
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
                lock (Gate)
                {
                    _peers[peer.Ip] = peer;
                    _seen[peer.Ip] = now;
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
        private static Thread _beaconThread, _scanThread;
        private static volatile bool _beaconRunning, _scanRunning;
        private static UdpClient _scanner;
        private static string _roomName = "IFZ 房间";
        private static int _gamePort = 7777;
        private static Func<string> _cityName;
        private static Func<int> _players;

        public static int PeerCount { get { return Book.Count; } }

        /// <summary>Snapshot for the UI, pruning stale rooms first.</summary>
        public static List<Peer> Peers()
        {
            Book.Prune(UnityLikeTime());
            return Book.List();
        }

        /// <summary>Unity's unscaled clock when available; a monotonic fallback offline.</summary>
        private static float UnityLikeTime()
        {
            try { return UnityEngine.Time.unscaledTime; }
            catch (Exception) { return Environment.TickCount / 1000f; }
        }

        /// <summary>Host: announce this room once a second until stopped.</summary>
        public static void StartBeacon(string room, int gamePort, Func<string> city, Func<int> players)
        {
            StopBeacon();
            _roomName = string.IsNullOrEmpty(room) ? "IFZ 房间" : room;
            _gamePort = gamePort;
            _cityName = city;
            _players = players;
            _beaconRunning = true;
            _beaconThread = new Thread(BeaconLoop);
            _beaconThread.IsBackground = true;
            _beaconThread.Start();
            ModPackLog.Info("discovery beacon started | port=" + DiscoveryPort + " room=" + _roomName);
        }

        public static void StopBeacon()
        {
            _beaconRunning = false;
            _beaconThread = null;
        }

        private static void BeaconLoop()
        {
            UdpClient udp = null;
            try
            {
                udp = new UdpClient();
                udp.EnableBroadcast = true;
                while (_beaconRunning)
                {
                    try
                    {
                        string city = _cityName == null ? "" : (_cityName() ?? "");
                        int players = _players == null ? 1 : _players();
                        byte[] payload = EncodeBeacon(_roomName, _gamePort, city, players);
                        IPEndPoint target = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
                        udp.Send(payload, payload.Length, target);
                    }
                    catch (Exception) { }
                    Thread.Sleep(1000);
                }
            }
            catch (Exception e) { ModPackLog.Warn("beacon failed: " + e.Message); }
            finally { try { if (udp != null) udp.Close(); } catch (Exception) { } }
        }

        /// <summary>Guest: listen for beacons and keep the room book fresh.</summary>
        public static void StartScan()
        {
            if (_scanRunning) return;
            _scanRunning = true;
            _scanThread = new Thread(ScanLoop);
            _scanThread.IsBackground = true;
            _scanThread.Start();
            ModPackLog.Info("discovery scan started | port=" + DiscoveryPort);
        }

        public static void StopScan()
        {
            _scanRunning = false;
            try { if (_scanner != null) _scanner.Close(); }
            catch (Exception) { }
            _scanner = null;
            _scanThread = null;
        }

        public static void Reset()
        {
            StopBeacon();
            StopScan();
            Book.Clear();
        }

        private static void ScanLoop()
        {
            try
            {
                _scanner = new UdpClient();
                _scanner.Client.SetSocketOption(SocketOptionLevel.Socket,
                    SocketOptionName.ReuseAddress, true);
                _scanner.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
                IPEndPoint from = new IPEndPoint(IPAddress.Any, 0);
                while (_scanRunning)
                {
                    try
                    {
                        byte[] data = _scanner.Receive(ref from);
                        Peer peer;
                        if (!DecodeBeacon(data, out peer)) continue;
                        peer.Ip = from.Address.ToString();
                        Book.Add(peer, UnityLikeTime());
                    }
                    catch (SocketException) { if (!_scanRunning) break; }
                    catch (Exception) { if (!_scanRunning) break; }
                }
            }
            catch (Exception e) { ModPackLog.Warn("discovery scan failed: " + e.Message); }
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
