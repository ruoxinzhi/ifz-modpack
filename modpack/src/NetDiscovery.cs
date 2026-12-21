using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
        private const int RouteRefreshSeconds = 5;

        public sealed class Peer
        {
            public string Ip = "";
            public List<string> Routes = new List<string>();
            public string Room = "";
            public int Port;
            public string City = "";
            public string WorldId = "", RoomId = "";
            public string GameBuild = "";
            public int Players;
        }

        // ---------------------------------------------------------- pure logic

        /// <summary>Beacon payload: magic + room + port + city + player count.</summary>
        public static byte[] EncodeBeacon(string room, int port, string city, int players,
                                          string worldId = "", string roomId = "", string gameBuild = "")
        {
            NetWriter writer = new NetWriter()
                .I32(0x49465A31)                 // "IFZ1" magic: ignore stray datagrams
                .Text(room ?? "")
                .I32(port)
                .Text(city ?? "")
                .I32(players)
                .Text(worldId ?? "").Text(roomId ?? "");
            if (!string.IsNullOrEmpty(gameBuild)) writer.Text(gameBuild);
            return writer.Build();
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
                p.GameBuild = r.HasMore() ? r.Text() : "";
                if (r.HasMore()) return false;
                if (p.Port < 1 || p.Port > 65535 || p.GameBuild.Length > 96
                    || p.GameBuild.IndexOf('\0') >= 0) return false;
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

            public int Count { get { lock (Gate) return VisibleRooms().Count; } }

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

            // Track expiry per route but keep the same row when both a virtual and
            // physical adapter keep receiving beacons from one opening.
            private List<Peer> VisibleRooms()
            {
                var list = new List<Peer>();
                var rooms = new Dictionary<string, Peer>(StringComparer.Ordinal);
                foreach (Peer peer in _peers.Values)
                {
                    if (string.IsNullOrEmpty(peer.RoomId))
                    {
                        list.Add(Copy(peer));
                        continue;
                    }
                    string key = peer.RoomId + "\0" + peer.WorldId + "\0" + peer.Port;
                    Peer combined;
                    if (!rooms.TryGetValue(key, out combined))
                    {
                        combined = Copy(peer);
                        rooms.Add(key, combined);
                        list.Add(combined);
                    }
                    AddRoute(combined, peer.Ip);
                }
                foreach (Peer peer in list)
                {
                    SortRoutes(peer.Routes);
                    if (peer.Routes.Count > 0) peer.Ip = peer.Routes[0];
                }
                return list;
            }

            private static Peer Copy(Peer source)
            {
                var copy = new Peer
                {
                    Ip = source.Ip, Room = source.Room, Port = source.Port, City = source.City,
                    WorldId = source.WorldId, RoomId = source.RoomId, Players = source.Players,
                    GameBuild = source.GameBuild
                };
                AddRoute(copy, source.Ip);
                for (int i = 0; i < source.Routes.Count; i++) AddRoute(copy, source.Routes[i]);
                return copy;
            }

            private static void AddRoute(Peer peer, string ip)
            {
                if (!string.IsNullOrEmpty(ip) && !peer.Routes.Contains(ip)) peer.Routes.Add(ip);
            }

            public List<Peer> List()
            {
                List<Peer> list;
                lock (Gate) list = VisibleRooms();
                list.Sort(delegate(Peer a, Peer b)
                {
                    int order = string.CompareOrdinal(a.Room, b.Room);
                    if (order == 0) order = string.CompareOrdinal(a.Ip, b.Ip);
                    return order != 0 ? order : a.Port.CompareTo(b.Port);
                });
                return list;
            }

            public void Clear() { lock (Gate) { _peers.Clear(); _seen.Clear(); } }
        }

        // ---------------------------------------------------------- socket shell

        private static readonly PeerBook Book = new PeerBook();
        private static readonly object WorkerGate = new object();
        private static Thread _beaconThread, _scanThread;
        private static DiscoveryWorker _beaconWorker, _scanWorker;
        private static readonly List<DiscoveryWorker> _retiredBeaconWorkers =
            new List<DiscoveryWorker>();
        private static readonly List<DiscoveryWorker> _retiredScanWorkers =
            new List<DiscoveryWorker>();
        private static int _scanGeneration;
        private static string _roomName = "IFZ 房间";
        private static int _gamePort = 7777;
        private static Func<string> _cityName;
        private static Func<int> _players;
        private static string _worldId = "", _roomId = "";
        private static int _beaconOwnerThread;
        private static float _nextBeaconSnapshot;

        internal sealed class LanRoute
        {
            internal readonly string Name, Ip;
            internal readonly IPAddress Address, Broadcast;

            internal LanRoute(string name, IPAddress address, IPAddress mask)
            {
                Name = name ?? "";
                Address = address;
                Ip = address.ToString();
                Broadcast = IPAddress.Broadcast;
                if (mask == null || mask.AddressFamily != AddressFamily.InterNetwork) return;
                byte[] bytes = address.GetAddressBytes(), bits = mask.GetAddressBytes();
                uint hosts = ~((uint)bits[0] << 24 | (uint)bits[1] << 16 | (uint)bits[2] << 8 | bits[3]);
                // Point-to-point links and adapters without a subnet have no directed broadcast.
                if (hosts < 3 || hosts == uint.MaxValue || (hosts & (hosts + 1)) != 0) return;
                for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(bytes[i] | ~bits[i]);
                Broadcast = new IPAddress(bytes);
            }
        }

        internal static LanRoute[] HostRoutes
        {
            get { lock (WorkerGate) return _beaconWorker?.Routes; }
        }

        private static bool UsableAddress(IPAddress ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) return false;
            byte[] bytes = ip.GetAddressBytes();
            return bytes[0] > 0 && bytes[0] < 224 && !(bytes[0] == 169 && bytes[1] == 254);
        }

        internal static int RoutePriority(string value)
        {
            IPAddress ip;
            if (!IPAddress.TryParse(value, out ip) || ip.AddressFamily != AddressFamily.InterNetwork) return 99;
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 26) return 0;
            if (b[0] == 25) return 1;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return 2;
            if (b[0] == 10) return 3;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return 4;
            if (b[0] == 192 && b[1] == 168) return 5;
            return 6;
        }

        internal static void SortRoutes(List<string> routes)
        {
            routes.Sort(delegate(string a, string b)
            {
                int order = RoutePriority(a).CompareTo(RoutePriority(b));
                return order != 0 ? order : string.CompareOrdinal(a, b);
            });
        }

        internal static bool GameBuildCompatible(Peer peer)
        {
            if (peer == null) return false;
            string running = VersionGuard.RunningBuild;
            return string.IsNullOrEmpty(peer.GameBuild) || string.IsNullOrEmpty(running)
                || string.Equals(peer.GameBuild, running, StringComparison.Ordinal);
        }

        // Called only by network workers. Some Mono/virtual adapters expose an address
        // but throw when queried for a mask. It is still a valid TCP invitation.
        internal static LanRoute[] ReadRoutes()
        {
            var routes = new List<LanRoute>();
            var seen = new HashSet<IPAddress>();
            try
            {
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    try
                    {
                        if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                            || (nic.OperationalStatus != OperationalStatus.Up && nic.OperationalStatus != OperationalStatus.Unknown)) continue;
                        string name = nic.Name;
                        foreach (UnicastIPAddressInformation entry in nic.GetIPProperties().UnicastAddresses)
                        {
                            IPAddress address = entry.Address;
                            if (!UsableAddress(address) || !seen.Add(address)) continue;
                            IPAddress mask = null;
                            try { mask = entry.IPv4Mask; } catch (Exception) { }
                            routes.Add(new LanRoute(name, address, mask));
                        }
                    }
                    catch (Exception) { } // An adapter can disappear mid-enumeration.
                }
            }
            catch (Exception) { }
            if (routes.Count == 0)
            {
                try
                {
                    foreach (IPAddress address in Dns.GetHostAddresses(Dns.GetHostName()))
                        if (UsableAddress(address) && seen.Add(address)) routes.Add(new LanRoute("", address, null));
                }
                catch (Exception) { }
            }
            routes.Sort(delegate(LanRoute a, LanRoute b)
            {
                int order = RoutePriority(a.Ip).CompareTo(RoutePriority(b.Ip));
                return order != 0 ? order : string.CompareOrdinal(a.Ip, b.Ip);
            });
            return routes.ToArray();
        }

        private sealed class DiscoveryWorker
        {
            private readonly object Gate = new object();
            private UdpClient _socket;
            public readonly ManualResetEvent Wake = new ManualResetEvent(false);
            public volatile bool Stopped;
            public volatile byte[] Payload;
            public volatile LanRoute[] Routes;
            public Thread Thread;
            public bool Beacon;
            public int Generation;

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

            public void RequestStop()
            {
                Stopped = true;
                try { Wake.Set(); } catch (ObjectDisposedException) { }
                CloseSocket();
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
            worker.Beacon = true;
            RefreshBeacon(worker);
            worker.Thread = new Thread(delegate() { BeaconLoop(worker); });
            worker.Thread.IsBackground = true;
            Exception startFailure = null;
            lock (WorkerGate)
            {
                _beaconWorker = worker;
                _beaconThread = worker.Thread;
                try { worker.Thread.Start(); }
                catch (Exception e)
                {
                    if (ReferenceEquals(_beaconWorker, worker)) _beaconWorker = null;
                    if (ReferenceEquals(_beaconThread, worker.Thread)) _beaconThread = null;
                    startFailure = e;
                }
            }
            if (startFailure != null)
            {
                worker.Finished();
                ModPackLog.Warn("discovery beacon could not start: " + startFailure.Message);
                return;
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
                worker.Payload = EncodeBeacon(_roomName, _gamePort, city, players, _worldId, _roomId,
                    VersionGuard.RunningBuild);
            }
            catch (Exception)
            {
                if (worker.Payload == null)
                    worker.Payload = EncodeBeacon(_roomName, _gamePort, "", 1, _worldId, _roomId,
                        VersionGuard.RunningBuild);
            }
        }

        public static void StopBeacon()
        {
            var workers = new List<DiscoveryWorker>();
            lock (WorkerGate)
            {
                if (_beaconWorker != null) workers.Add(_beaconWorker);
                _beaconWorker = null;
                _beaconThread = null;
                workers.AddRange(_retiredBeaconWorkers);
                _retiredBeaconWorkers.Clear();
            }
            StopWorkers(workers, 500);
        }

        private sealed class BeaconSender : IDisposable
        {
            private readonly UdpClient _udp;
            private readonly IPEndPoint _subnet;
            private static readonly IPEndPoint Limited = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
            internal readonly LanRoute Route;
            internal bool Failed;

            internal BeaconSender(LanRoute route)
            {
                Route = route;
                _udp = new UdpClient(new IPEndPoint(route.Address, 0));
                try
                {
                    _udp.EnableBroadcast = true;
                    _udp.Client.SendTimeout = 100;
                    _udp.Ttl = 1;
                    if (!route.Broadcast.Equals(IPAddress.Broadcast))
                        _subnet = new IPEndPoint(route.Broadcast, DiscoveryPort);
                }
                catch { _udp.Close(); throw; }
            }

            internal void Send(byte[] payload)
            {
                bool sent = TrySend(payload, Limited);
                if (_subnet != null) sent |= TrySend(payload, _subnet);
                Failed = !sent;
            }

            private bool TrySend(byte[] payload, IPEndPoint target)
            {
                try { return _udp.Send(payload, payload.Length, target) == payload.Length; }
                catch (SocketException) { return false; }
            }

            public void Dispose() { _udp.Close(); }
        }

        private static void RefreshSenders(List<BeaconSender> senders, LanRoute[] routes)
        {
            if (routes.Length == 0) routes = new[] { new LanRoute("", IPAddress.Any, null) };
            for (int i = senders.Count - 1; i >= 0; i--)
            {
                BeaconSender sender = senders[i];
                if (!sender.Failed && Array.Exists(routes, r => r.Ip == sender.Route.Ip
                    && r.Broadcast.Equals(sender.Route.Broadcast))) continue;
                sender.Dispose();
                senders.RemoveAt(i);
            }
            foreach (LanRoute route in routes)
            {
                if (senders.Exists(sender => sender.Route.Ip == route.Ip)) continue;
                try { senders.Add(new BeaconSender(route)); }
                catch (SocketException) { } // Retry this adapter at the next refresh.
            }
        }

        private static void BeaconLoop(DiscoveryWorker worker)
        {
            var senders = new List<BeaconSender>();
            try
            {
                int refresh = 0;
                while (!worker.Stopped)
                {
                    if (refresh-- <= 0)
                    {
                        LanRoute[] routes = ReadRoutes();
                        if (worker.Stopped) break;
                        worker.Routes = routes;
                        RefreshSenders(senders, routes);
                        refresh = RouteRefreshSeconds - 1;
                    }
                    byte[] payload = worker.Payload;
                    if (payload != null)
                    {
                        foreach (BeaconSender sender in senders)
                        {
                            if (worker.Stopped) break;
                            sender.Send(payload);
                        }
                    }
                    if (worker.Wake.WaitOne(1000)) break;
                }
            }
            catch (Exception e)
            {
                if (!worker.Stopped) ModPackLog.Warn("beacon failed: " + e.Message);
            }
            finally
            {
                foreach (BeaconSender sender in senders) sender.Dispose();
                worker.Finished();
            }
        }

        /// <summary>Guest: listen for beacons and keep the room book fresh.</summary>
        public static void StartScan()
        {
            lock (WorkerGate)
            {
                if (_scanWorker != null && !_scanWorker.Stopped) return;
                DiscoveryWorker worker = new DiscoveryWorker();
                worker.Generation = ++_scanGeneration;
                worker.Thread = new Thread(delegate() { ScanLoop(worker); });
                worker.Thread.IsBackground = true;
                _scanWorker = worker;
                _scanThread = worker.Thread;
                try { worker.Thread.Start(); }
                catch (Exception e)
                {
                    if (ReferenceEquals(_scanWorker, worker)) _scanWorker = null;
                    if (ReferenceEquals(_scanThread, worker.Thread)) _scanThread = null;
                    worker.Finished();
                    ModPackLog.Warn("discovery scan could not start: " + e.Message);
                    return;
                }
            }
            ModPackLog.Info("discovery scan started | port=" + DiscoveryPort);
        }

        public static void StopScan()
        {
            var workers = new List<DiscoveryWorker>();
            lock (WorkerGate)
            {
                _scanGeneration++;
                if (_scanWorker != null) workers.Add(_scanWorker);
                _scanWorker = null;
                _scanThread = null;
                workers.AddRange(_retiredScanWorkers);
                _retiredScanWorkers.Clear();
            }
            StopWorkers(workers, 500);
        }

        public static void Reset()
        {
            var workers = new List<DiscoveryWorker>();
            lock (WorkerGate)
            {
                _scanGeneration++;
                if (_beaconWorker != null) workers.Add(_beaconWorker);
                if (_scanWorker != null) workers.Add(_scanWorker);
                _beaconWorker = null;
                _beaconThread = null;
                _scanWorker = null;
                _scanThread = null;
                workers.AddRange(_retiredBeaconWorkers);
                workers.AddRange(_retiredScanWorkers);
                _retiredBeaconWorkers.Clear();
                _retiredScanWorkers.Clear();
            }
            StopWorkers(workers, 500);
            Book.Clear();
        }

        private static void StopWorkers(List<DiscoveryWorker> workers, int timeoutMs)
        {
            var unique = new List<DiscoveryWorker>();
            for (int i = 0; i < workers.Count; i++)
            {
                DiscoveryWorker worker = workers[i];
                if (worker == null || unique.Contains(worker)) continue;
                unique.Add(worker);
                worker.RequestStop();
            }
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < unique.Count; i++)
            {
                Thread thread = unique[i].Thread;
                if (thread == null || ReferenceEquals(thread, Thread.CurrentThread)) continue;
                int remaining = timeoutMs - (int)elapsed.ElapsedMilliseconds;
                if (remaining <= 0) break;
                try { thread.Join(remaining); }
                catch (Exception) { }
            }
            lock (WorkerGate)
            {
                for (int i = 0; i < unique.Count; i++)
                {
                    DiscoveryWorker worker = unique[i];
                    if (worker.Thread == null || !worker.Thread.IsAlive) continue;
                    List<DiscoveryWorker> retired = worker.Beacon
                        ? _retiredBeaconWorkers : _retiredScanWorkers;
                    if (!retired.Contains(worker)) retired.Add(worker);
                }
            }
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
                        if (worker.Stopped || !UsableAddress(from.Address) || !DecodeBeacon(data, out peer)) continue;
                        peer.Ip = from.Address.ToString();
                        AddScannedPeer(peer, UnityLikeTime(), worker.Generation);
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

        private static void AddScannedPeer(Peer peer, float now, int generation)
        {
            lock (WorkerGate)
            {
                if (generation != _scanGeneration) return;
                Book.Add(peer, now);
            }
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
