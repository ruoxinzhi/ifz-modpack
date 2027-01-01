using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace IFZ.ModPack
{
    /// <summary>
    /// Steam P2P, reached through reflection.
    ///
    /// Why not a direct reference: the net8 host that runs our 246 assertions must compile
    /// without the game's assemblies. Why Steam at all: the shipped game carries
    /// com.rlabrecque.steamworks.net.dll, so a SteamID is already a stable identity and
    /// Valves relays carry the packets. That removes port forwarding and public IPs from
    /// the setup instructions, which is the single biggest reason a player never gets to
    /// see the rest of the mod.
    ///
    /// The old ISteamNetworking API is what this DLL exposes: unreliable by default, 1 MB
    /// per packet ceiling, no framing. We therefore chunk every frame and send the chunks
    /// reliably; the receiving side reassembles by frame id. That is enough for a
    /// host-authoritative room, and it keeps TCP as a fallback for LAN and for builds where
    /// Steam is not running.
    /// </summary>
    public static class SteamBridge
    {
        private const int Channel = 0;
        /// <summary>Comfortably under the 1 MB packet ceiling; big enough to be cheap.</summary>
        public const int ChunkBytes = 48 * 1024;

        private static bool _bound;
        private static bool _tried;

        private static Type _netType;
        private static Type _userType;
        private static Type _apiType;
        private static Type _steamIdType;
        private static Type _sendEnumType;

        private static MethodInfo _isAvailable;
        private static MethodInfo _read;
        private static MethodInfo _send;
        private static MethodInfo _accept;
        private static MethodInfo _close;
        private static MethodInfo _allowRelay;
        private static MethodInfo _getSteamId;
        private static MethodInfo _isRunning;
        private static FieldInfo _steamIdValue;
        private static ConstructorInfo _steamIdCtor;
        private static IDisposable _requestCallback;
        private static object _reliableMode;
        private static readonly Dictionary<ulong, object> IdCache = new Dictionary<ulong, object>();
        private static readonly object[] SendArgs = new object[5];
        private static readonly object[] ProbeArgs = new object[2];
        private static readonly object[] ReadArgs = new object[5];
        private static bool _sending, _probing, _reading;

        public static bool Available { get { Ensure(); return _bound; } }
        public static string Unavailable { get; private set; }

        public static ulong MySteamId
        {
            get
            {
                if (!Available) return 0;
                try
                {
                    object id = _getSteamId.Invoke(null, null);
                    return IdValue(id);
                }
                catch (Exception) { return 0; }
            }
        }

        public static string MySteamIdText
        {
            get
            {
                ulong id = MySteamId;
                return id == 0 ? "" : id.ToString();
            }
        }

        /// <summary>
        /// Legacy identity hint for migrating old saves. Protocol 7 proves a per-world
        /// signing key before seating; this public Steam/install id grants no authority.
        /// </summary>
        public static string Identity(string directory)
        {
            string steam = MySteamIdText;
            if (!string.IsNullOrEmpty(steam)) return steam;
            return LocalId(directory);
        }

        private static string _localId;

        private static string LocalId(string directory)
        {
            if (!string.IsNullOrEmpty(_localId)) return _localId;
            string path = string.IsNullOrEmpty(directory)
                ? "" : Path.Combine(directory, "client-id.txt");
            try
            {
                if (path.Length > 0 && File.Exists(path))
                {
                    string read = File.ReadAllText(path).Trim();
                    if (read.Length > 0) { _localId = read; return _localId; }
                }
            }
            catch (Exception) { }
            string id = "c" + Guid.NewGuid().ToString("N");
            try
            {
                if (path.Length > 0)
                {
                    Directory.CreateDirectory(directory);
                    File.WriteAllText(path, id);
                }
            }
            catch (Exception) { }
            _localId = id;
            return _localId;
        }

        private static ulong IdValue(object csteamId)
        {
            if (csteamId == null) return 0;
            try { return Convert.ToUInt64(_steamIdValue.GetValue(csteamId)); }
            catch (Exception) { return 0; }
        }

        private static object MakeId(ulong value)
        {
            try { return _steamIdCtor.Invoke(new object[] { value }); }
            catch (Exception) { return null; }
        }

        private static object CachedId(ulong value)
        {
            if (value == 0) return null;
            lock (IdCache)
            {
                object cached;
                if (IdCache.TryGetValue(value, out cached)) return cached;
                object created = MakeId(value);
                if (created != null)
                {
                    if (IdCache.Count >= 256) IdCache.Clear();
                    IdCache[value] = created;
                }
                return created;
            }
        }

        private static void Ensure()
        {
            if (_tried) return;
            _tried = true;
            try
            {
                _netType = ReflectionUtil.FindType("Steamworks.SteamNetworking");
                _userType = ReflectionUtil.FindType("Steamworks.SteamUser");
                _apiType = ReflectionUtil.FindType("Steamworks.SteamAPI");
                _steamIdType = ReflectionUtil.FindType("Steamworks.CSteamID");
                if (_netType == null || _userType == null || _apiType == null || _steamIdType == null)
                {
                    Unavailable = "Steamworks types not found";
                    return;
                }
                _sendEnumType = ReflectionUtil.FindType("Steamworks.EP2PSend");
                _reliableMode = _sendEnumType == null ? null : Enum.ToObject(_sendEnumType, 2);
                _steamIdValue = _steamIdType.GetField("m_SteamID",
                    BindingFlags.Public | BindingFlags.Instance);
                _steamIdCtor = _steamIdType.GetConstructor(new[] { typeof(ulong) });

                MethodInfo[] all = _netType.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int i = 0; i < all.Length; i++)
                {
                    MethodInfo m = all[i];
                    ParameterInfo[] p = m.GetParameters();
                    if (m.Name == "IsP2PPacketAvailable") _isAvailable = m;
                    else if (m.Name == "ReadP2PPacket" && p.Length == 5) _read = m;
                    else if (m.Name == "SendP2PPacket" && p.Length == 5) _send = m;
                    else if (m.Name == "AcceptP2PSessionWithUser") _accept = m;
                    else if (m.Name == "CloseP2PSessionWithUser") _close = m;
                    else if (m.Name == "AllowP2PPacketRelay") _allowRelay = m;
                }
                _getSteamId = _userType.GetMethod("GetSteamID",
                    BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                _isRunning = _apiType.GetMethod("IsSteamRunning",
                    BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);

                _bound = _isAvailable != null && _read != null && _send != null
                         && _accept != null && _getSteamId != null && _steamIdValue != null
                         && _steamIdCtor != null;
                if (!_bound) Unavailable = "Steam networking API incomplete";
                else if (_isRunning != null)
                {
                    object running = _isRunning.Invoke(null, null);
                    if (running is bool && !(bool)running)
                    {
                        _bound = false;
                        Unavailable = "Steam is not running";
                    }
                }
                if (_bound && _allowRelay != null)
                {
                    try { _allowRelay.Invoke(null, new object[] { true }); }
                    catch (Exception) { }   // relay is optional; direct still works
                }
                if (_bound)
                {
                    Type request = ReflectionUtil.FindType("Steamworks.P2PSessionRequest_t");
                    Type callback = ReflectionUtil.FindType("Steamworks.Callback`1");
                    if (request == null || callback == null)
                        throw new InvalidOperationException("Steam session request callback unavailable");
                    MethodInfo create = callback.MakeGenericType(request).GetMethod("Create");
                    MethodInfo handler = typeof(SteamBridge).GetMethod("OnSessionRequest",
                        BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(request);
                    Delegate action = Delegate.CreateDelegate(create.GetParameters()[0].ParameterType, handler);
                    _requestCallback = (IDisposable)create.Invoke(null, new object[] { action });
                }
            }
            catch (Exception e)
            {
                Unavailable = e.Message;
                _bound = false;
            }
        }

        // Retry only on an explicit lobby/connection attempt, never in the per-frame packet pump.
        internal static void RetryUnavailable()
        {
            if (!_tried || _bound) return;
            Rebond();
            Ensure();
        }

        /// <summary>Force a fresh resolve (after a Steam restart, or in tests).</summary>
        public static void Rebond()
        {
            if (_requestCallback != null) _requestCallback.Dispose();
            _requestCallback = null;
            _reliableMode = null;
            lock (IdCache) IdCache.Clear();
            _tried = false;
            _bound = false;
            Unavailable = null;
        }

        private static void OnSessionRequest<T>(T request)
        {
            FieldInfo remoteField = typeof(T).GetField("m_steamIDRemote");
            ulong remote = remoteField == null ? 0 : IdValue(remoteField.GetValue(request));
            if (remote != 0 && SteamP2P.AcceptRequest(remote))
                ModPackLog.Info("steam: incoming session request accepted");
        }

        public static bool Accept(ulong remote)
        {
            Ensure();
            if (!_bound) return false;
            try
            {
                object id = CachedId(remote);
                return id != null && (bool)_accept.Invoke(null, new object[] { id });
            }
            catch (Exception) { return false; }
        }

        public static void Close(ulong remote)
        {
            Ensure();
            if (!_bound || _close == null) return;
            try { object id = CachedId(remote); if (id != null) _close.Invoke(null, new object[] { id }); }
            catch (Exception) { }
        }

        /// <summary>Reliable send of one already-chunked blob. Returns false on failure.</summary>
        public static bool Send(ulong remote, byte[] data, int length)
        {
            Ensure();
            if (!_bound || data == null) return false;
            bool reused = !_sending;
            object[] args = reused ? SendArgs : new object[5];
            if (reused) _sending = true;
            try
            {
                object id = CachedId(remote);
                if (id == null) return false;
                args[0] = id;
                args[1] = data;
                args[2] = (uint)length;
                args[3] = _reliableMode;
                args[4] = Channel;
                return (bool)_send.Invoke(null, args);
            }
            catch (Exception) { return false; }
            finally
            {
                if (reused)
                {
                    args[0] = null;
                    args[1] = null;
                    _sending = false;
                }
            }
        }

        /// <summary>Read one packet into <paramref name="buffer"/>; returns bytes and sender.</summary>
        public static bool Read(byte[] buffer, out int size, out ulong remote)
        {
            size = 0;
            remote = 0;
            Ensure();
            if (!_bound) return false;
            bool reusedProbe = !_probing;
            object[] probe = reusedProbe ? ProbeArgs : new object[2];
            if (reusedProbe) _probing = true;
            bool reusedRead = !_reading;
            object[] args = reusedRead ? ReadArgs : new object[5];
            if (reusedRead) _reading = true;
            try
            {
                probe[0] = 0u;
                probe[1] = Channel;
                if (!(bool)_isAvailable.Invoke(null, probe)) return false;
                args[0] = buffer;
                args[1] = (uint)buffer.Length;
                args[2] = 0u;
                args[3] = null;
                args[4] = Channel;
                if (!(bool)_read.Invoke(null, args)) return false;
                size = (int)(uint)args[2];
                ulong id = IdValue(args[3]);
                if (id == 0) return false;
                remote = id;
                return size > 0;
            }
            catch (Exception) { return false; }
            finally
            {
                if (reusedProbe) _probing = false;
                if (reusedRead)
                {
                    args[0] = null;
                    args[3] = null;
                    _reading = false;
                }
            }
        }
    }

    /// <summary>
    /// Demultiplexes Steam packets into per-peer links. One reader (main thread, called by
    /// the mod tick) feeds every <see cref="SteamLink"/>; a packet from an unknown SteamID
    /// becomes a pending link, exactly like NetServer's accept queue.
    /// </summary>
    public static class SteamP2P
    {
        private static readonly Dictionary<ulong, SteamLink> Links = new Dictionary<ulong, SteamLink>();
        private static readonly Dictionary<ulong, SteamLink> Candidates = new Dictionary<ulong, SteamLink>();
        private static readonly List<SteamLink> Pending = new List<SteamLink>();
        private static byte[] _buffer;
        private const int MaxPacketsPerTick = 256, InputPackets = 8;
        private enum PollWindow { Inactive, Early, Regular, Late }
        private static PollWindow _window;
        private static int _packetsLeft;
        public static Func<bool> AcceptIncoming;

        public static bool Available { get { return SteamBridge.Available; } }
        public static int LinkCount { get { return Links.Count + Candidates.Count; } }
        public static int PendingCount { get { return Pending.Count; } }

        public static string MyId { get { return SteamBridge.MySteamIdText; } }

        /// <summary>Host side: take one freshly seen peer, or null.</summary>
        public static SteamLink TakePending()
        {
            while (Pending.Count > 0)
            {
                SteamLink link = Pending[0];
                Pending.RemoveAt(0);
                if (!link.Closed) return link;
                Forget(link);
            }
            return null;
        }

        public static SteamLink LinkFor(ulong remote)
        {
            SteamLink link;
            return Links.TryGetValue(remote, out link) ? link : null;
        }

        public static bool AcceptRequest(ulong remote)
        {
            if (remote == 0) return false;
            if (Links.ContainsKey(remote) || Candidates.ContainsKey(remote)) return SteamBridge.Accept(remote);
            bool allowed = false;
            try { allowed = AcceptIncoming != null && AcceptIncoming(); }
            catch (Exception) { }
            if (!allowed || Pending.Count >= NetServer.MaxPendingConnections || !SteamBridge.Accept(remote)) return false;
            // Session-request callbacks can arrive without a first packet. Reserve the
            // native accepted session immediately so silent peers share the same budget
            // and receive the ordinary bounded handshake timeout.
            SteamLink link = new SteamLink(remote, true);
            Links.Add(remote, link); Pending.Add(link);
            return true;
        }

        /// <summary>Guest side: open a link to a known SteamID and start talking.</summary>
        public static SteamLink Connect(ulong remote)
        {
            if (!SteamBridge.Available || remote == 0) return null;
            SteamLink link;
            if (Links.TryGetValue(remote, out link))
            {
                if (!link.Closed) return link;
                Forget(link);
            }
            link = new SteamLink(remote, false);
            Links[remote] = link;
            SteamBridge.Accept(remote);
            return link;
        }

        /// <summary>Drop a link and tell Steam to forget the session.</summary>
        public static void Forget(ulong remote)
        {
            SteamLink link, candidate;
            bool hadLink = Links.TryGetValue(remote, out link);
            bool hadCandidate = Candidates.TryGetValue(remote, out candidate);
            if (hadLink) Forget(link);
            if (hadCandidate) Forget(candidate);
            if (!hadLink && !hadCandidate) SteamBridge.Close(remote);
        }

        /// <summary>Only the link that still owns a mapping may release it.</summary>
        public static void Forget(SteamLink link)
        {
            if (link == null) return;
            SteamLink current;
            if (Links.TryGetValue(link.Remote, out current) && ReferenceEquals(current, link))
                Links.Remove(link.Remote);
            if (Candidates.TryGetValue(link.Remote, out current) && ReferenceEquals(current, link))
                Candidates.Remove(link.Remote);
            Pending.Remove(link);
            if (Links.ContainsKey(link.Remote) || Candidates.ContainsKey(link.Remote)) link.RelinquishNativeSession();
            link.MarkClosed("link forgotten");
            link.Dispose();
        }

        /// <summary>Transfer the shared native session only after identity proof and admission.</summary>
        public static void Promote(SteamLink link)
        {
            SteamLink candidate;
            if (link == null || !Candidates.TryGetValue(link.Remote, out candidate)
                || !ReferenceEquals(candidate, link)) return;
            SteamLink previous;
            Candidates.Remove(link.Remote);
            Links.TryGetValue(link.Remote, out previous);
            Links[link.Remote] = link;
            Pending.Remove(link);
            if (previous != null && !ReferenceEquals(previous, link))
            {
                previous.RelinquishNativeSession();
                previous.MarkClosed("authenticated connection replaced");
                previous.Dispose();
            }
        }

        public static void Reset()
        {
            _window = PollWindow.Inactive;
            _packetsLeft = 0;
            var closing = new List<SteamLink>(Links.Values);
            closing.AddRange(Candidates.Values);
            Links.Clear();
            Candidates.Clear();
            Pending.Clear();
            var closedRemotes = new HashSet<ulong>();
            foreach (SteamLink link in closing)
            {
                if (!closedRemotes.Add(link.Remote)) link.RelinquishNativeSession();
                link.MarkClosed("reset");
                link.Dispose();
            }
        }

        // One main-thread poll per window for the entire room, never per player.
        // Additional polls do not probe Steam when no links are live.
        internal static int PumpInput(bool early)
        {
            if (Links.Count == 0) return 0;
            if (early)
            {
                if (_window == PollWindow.Early) return 0;
                _window = PollWindow.Early;
                _packetsLeft = MaxPacketsPerTick;
            }
            else
            {
                if (_window != PollWindow.Regular) return 0;
                _window = PollWindow.Late;
            }
            return ReadPackets(InputPackets);
        }

        /// <summary>Main thread: drain Steam's packet queue into the right link.</summary>
        public static int Pump()
        {
            if (_window != PollWindow.Early) _packetsLeft = MaxPacketsPerTick;
            _window = PollWindow.Regular;
            return ReadPackets(_packetsLeft);
        }

        private static int ReadPackets(int limit)
        {
            if (_packetsLeft <= 0 || !SteamBridge.Available) return 0;
            if (_buffer == null) _buffer = new byte[SteamBridge.ChunkBytes + 64];
            int read = 0;
            // Steam has one destructive read queue for all peers. Leave the next
            // packet there until each live inbox can accept a full-sized chunk.
            foreach (var peer in Links.Values) if (peer.NeedsDrain) return 0;
            foreach (var peer in Candidates.Values) if (peer.NeedsDrain) return 0;
            // A frame split into many chunks arrives as many packets; the cap keeps one
            // busy tick from freezing the game when a snapshot lands.
            while (_packetsLeft > 0 && read < limit)
            {
                int size;
                ulong remote;
                if (!SteamBridge.Read(_buffer, out size, out remote)) break;
                _packetsLeft--;
                read++;
                SteamLink link;
                if (!Links.TryGetValue(remote, out link) && !Candidates.TryGetValue(remote, out link))
                {
                    if (!SteamLink.IsOpeningPacket(_buffer, size)) continue;
                    if (!AcceptRequest(remote) || !Links.TryGetValue(remote, out link))
                    { SteamBridge.Close(remote); continue; }
                }
                ulong epoch = SteamLink.PacketEpoch(_buffer, size);
                if (epoch == 0) continue;
                if (link.ConnectionEpoch != 0 && link.ConnectionEpoch != epoch)
                {
                    // Steam routes by account, so an abrupt reconnect shares a native
                    // session with the old connection. It gets a bounded, separate proof
                    // attempt; its packets cannot refresh or dispatch into the old one.
                    if (!link.HostSide) continue;
                    SteamLink candidate;
                    if (Candidates.TryGetValue(remote, out candidate))
                    {
                        if (candidate.ConnectionEpoch != epoch) continue;
                        link = candidate;
                    }
                    else
                    {
                        bool allowed = false;
                        try { allowed = AcceptIncoming != null && AcceptIncoming(); }
                        catch (Exception) { }
                        if (!allowed || Candidates.Count >= NetServer.MaxPendingConnections
                            || Pending.Count >= NetServer.MaxPendingConnections
                            || !SteamLink.IsOpeningPacket(_buffer, size)) continue;
                        link = new SteamLink(remote, true, epoch);
                        Candidates.Add(remote, link); Pending.Add(link);
                    }
                }
                link.Consume(_buffer, size);
                if (link.NeedsDrain) break;
            }
            return read;
        }
    }

    /// <summary>
    /// One Steam connection instance. Chunk header: uint frameId, ushort index, ushort
    /// count, ulong connection epoch, then [byte type][payload] split across chunks.
    /// </summary>
    public sealed class SteamLink : INetLink, INetBackpressureLink, INetReceiveProgress, INetTransportInfo, INetOrderedInbox, INetLatency
    {
        internal const int ChunkHeader = 16;
        private const int MaxFrame = 8 * 1024 * 1024;
        private const int MaxChunks = (MaxFrame + SteamBridge.ChunkBytes - 1) / SteamBridge.ChunkBytes;
        private const int MaxQueuedMessages = 1024;
        internal const int MaxBufferedBytes = 16 * 1024 * 1024;
        private const int MaxAssemblies = 64;
        private const float ReassemblyTimeout = 15f;
        private const int MaxQueuedSendBytes = 4 * 1024 * 1024, MaxQueuedSendFrames = 256;
        private const int MaxChunksPerTick = 16, MaxBulkChunksPerTick = 2;
        private int _sendChunksLeft, _bulkChunksLeft;
        private sealed class Outgoing
        { public NetMessage Message; public uint Id; public int Index, Chunks, Bytes; }
        private readonly Queue<Outgoing> _outgoing = new Queue<Outgoing>();
        private readonly byte[] _sendPacket = new byte[ChunkHeader + SteamBridge.ChunkBytes];
        private int _queuedSendBytes;

        private sealed class Assembly
        {
            public ushort Count;
            public ushort Have;
            public int Total;
            public byte[][] Chunks;
            public float Clock;
            public bool Progressed;
        }

        private readonly ulong _remote;
        private readonly bool _hostSide;
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly Dictionary<uint, Assembly> _assemblies = new Dictionary<uint, Assembly>();
        private int _assemblyBytes;
        private int _receiveRevision;
        int INetReceiveProgress.ReceiveRevision { get { return _receiveRevision; } }
        private int _bufferedBytes;
        private int _queuedMessageBytes;
        private int _queuedMessages;
        private volatile bool _closed;
        private ulong _connectionEpoch;
        private bool _ownsNativeSession = true;
        private uint _nextFrame = 1;

        private float _pingElapsed = 1f; // Probe immediately on the first active tick.
        private ushort _pingId;
        private readonly NetLatencySamples _roundTrips = new NetLatencySamples();
        NetLatencySamples INetLatency.RoundTrips { get { return _roundTrips; } }
        private readonly ConcurrentDictionary<ushort, long> _pings =
            new ConcurrentDictionary<ushort, long>();

        public SteamLink(ulong remote, bool hostSide)
            : this(remote, hostSide, hostSide ? 0UL : NewEpoch())
        {
        }

        internal SteamLink(ulong remote, bool hostSide, ulong epoch)
        {
            _remote = remote;
            _hostSide = hostSide;
            _connectionEpoch = epoch;
        }

        private static ulong NewEpoch()
        {
            byte[] bytes = new byte[8];
            using (var random = System.Security.Cryptography.RandomNumberGenerator.Create())
            {
                do { random.GetBytes(bytes); } while (BitConverter.ToUInt64(bytes, 0) == 0);
            }
            return BitConverter.ToUInt64(bytes, 0);
        }

        internal static ulong PacketEpoch(byte[] buffer, int size)
        {
            if (buffer == null || size <= ChunkHeader || size > buffer.Length) return 0;
            ulong value = 0;
            for (int i = 8; i < ChunkHeader; i++) value = (value << 8) | buffer[i];
            return value;
        }

        internal static bool IsOpeningPacket(byte[] buffer, int size)
        {
            return PacketEpoch(buffer, size) != 0 && size <= ChunkHeader + 4096
                && buffer[4] == 0 && buffer[5] == 0 && buffer[6] == 0 && buffer[7] == 1
                && buffer[ChunkHeader] == NetMsg.Hello;
        }

        internal void RelinquishNativeSession() { _ownsNativeSession = false; }
        public ulong ConnectionEpoch { get { return _connectionEpoch; } }

        public ulong Remote { get { return _remote; } }
        public string RemoteText { get { return _remote == 0 ? "" : _remote.ToString(); } }
        public bool HostSide { get { return _hostSide; } }
        public float RttMs { get { return _roundTrips.SmoothedMs; } }
        public string TransportKind { get { return "tcp"; } }
        public string CandidateType { get { return "steam"; } }
        public bool HasPendingMessages { get { return !_inbox.IsEmpty; } }
        // Only complete messages can free space on the next session tick. A heap
        // of incomplete assemblies must still hit the hard limit in Consume.
        internal bool NeedsDrain { get { return !_closed && _queuedMessages > 0 &&
            (_queuedMessages >= MaxQueuedMessages || MaxBufferedBytes - _bufferedBytes < SteamBridge.ChunkBytes); } }
        internal int QueuedMessageBytes { get { return _queuedMessageBytes; } }
        internal int BufferedBytes { get { return _bufferedBytes; } }
        /// <summary>
        /// A Steam session has no connect handshake of its own: the first reliable packet
        /// we send is the handshake. Treat the link as connected immediately.
        /// </summary>
        public bool Connected { get { return !_closed && _remote != 0; } }
        public bool Closed { get { return _closed; } }

        public event Action<string> OnDropped;

        public bool TrySend(NetMessage msg)
        {
            if (_closed || _remote == 0 || _connectionEpoch == 0 || msg == null) return false;
            int bytes = checked(msg.Payload.Length + 1);
            if (bytes > MaxFrame) { MarkClosed("steam: frame too big " + bytes, true); return false; }
            if (_outgoing.Count >= MaxQueuedSendFrames || (_queuedSendBytes > 0 && bytes > MaxQueuedSendBytes - _queuedSendBytes))
                return false;
            _outgoing.Enqueue(new Outgoing { Message = msg, Id = _nextFrame++, Bytes = bytes,
                Chunks = (bytes + SteamBridge.ChunkBytes - 1) / SteamBridge.ChunkBytes });
            _queuedSendBytes += bytes; return true;
        }
        internal void FlushOutgoing(int limit)
        {
            while (_sendChunksLeft > 0 && limit-- > 0 && _outgoing.Count > 0 && !_closed)
            {
                Outgoing frame = _outgoing.Peek();
                if (frame.Chunks > 1 && _bulkChunksLeft <= 0) break;
                int offset = frame.Index * SteamBridge.ChunkBytes;
                int take = Math.Min(SteamBridge.ChunkBytes, frame.Bytes - offset);
                int packetLength = ChunkHeader + take;
                byte[] packet = _sendPacket; uint id = frame.Id;
                packet[0] = (byte)(id >> 24); packet[1] = (byte)(id >> 16); packet[2] = (byte)(id >> 8); packet[3] = (byte)id;
                packet[4] = (byte)(frame.Index >> 8); packet[5] = (byte)frame.Index;
                packet[6] = (byte)(frame.Chunks >> 8); packet[7] = (byte)frame.Chunks;
                for (int j = 0; j < 8; j++) packet[8 + j] = (byte)(_connectionEpoch >> ((7 - j) * 8));
                if (offset == 0)
                { packet[ChunkHeader] = frame.Message.Type; if (take > 1) Buffer.BlockCopy(frame.Message.Payload, 0, packet, ChunkHeader + 1, take - 1); }
                else Buffer.BlockCopy(frame.Message.Payload, offset - 1, packet, ChunkHeader, take);
                if (!SteamBridge.Send(_remote, packet, packetLength))
                { MarkClosed("steam reliable send rejected (queued chunk)", true); return; }
                if (frame.Chunks > 1) _bulkChunksLeft--;
                _sendChunksLeft--;
                if (++frame.Index == frame.Chunks) { _outgoing.Dequeue(); _queuedSendBytes -= frame.Bytes; }
            }
        }

        public void Send(NetMessage msg)
        {
            if (_closed || _remote == 0 || _connectionEpoch == 0) return;
            byte[] payload = msg.Payload ?? Array.Empty<byte>();
            int total = payload.Length + 1;
            if (total > MaxFrame) { ModPackLog.Warn("steam: frame too big " + total); return; }

            uint frameId = _nextFrame++;
            int chunks = (total + SteamBridge.ChunkBytes - 1) / SteamBridge.ChunkBytes;
            if (chunks > ushort.MaxValue) { ModPackLog.Warn("steam: too many chunks"); return; }
            for (int i = 0; i < chunks; i++)
            {
                int offset = i * SteamBridge.ChunkBytes;
                int take = Math.Min(SteamBridge.ChunkBytes, total - offset);
                int packetLength = ChunkHeader + take;
                byte[] packet = _sendPacket;
                packet[0] = (byte)(frameId >> 24);
                packet[1] = (byte)(frameId >> 16);
                packet[2] = (byte)(frameId >> 8);
                packet[3] = (byte)frameId;
                packet[4] = (byte)(i >> 8);
                packet[5] = (byte)i;
                packet[6] = (byte)(chunks >> 8);
                packet[7] = (byte)chunks;
                for (int j = 0; j < 8; j++) packet[8 + j] = (byte)(_connectionEpoch >> ((7 - j) * 8));
                if (offset == 0)
                {
                    packet[ChunkHeader] = msg.Type;
                    if (take > 1) Buffer.BlockCopy(payload, 0, packet, ChunkHeader + 1, take - 1);
                }
                else
                {
                    Buffer.BlockCopy(payload, offset - 1, packet, ChunkHeader, take);
                }
                if (!SteamBridge.Send(_remote, packet, packetLength))
                {
                    // Reliable delivery starts only after Steam accepts the packet.
                    // Continuing would leave the peer waiting on an incomplete frame.
                    MarkClosed("steam reliable send rejected (chunk " + (i + 1) + "/" + chunks + ")", true);
                    return;
                }
            }
        }

        /// <summary>Called by the pump with one raw packet.</summary>
        public void Consume(byte[] buffer, int size)
        {
            if (_closed || buffer == null || size <= ChunkHeader || size > buffer.Length
                || size > SteamBridge.ChunkBytes + ChunkHeader) return;
            ulong epoch = PacketEpoch(buffer, size);
            if (epoch == 0 || (_connectionEpoch != 0 && _connectionEpoch != epoch)) return;
            uint frameId = (uint)((buffer[0] << 24) | (buffer[1] << 16)
                                  | (buffer[2] << 8) | buffer[3]);
            int index = (buffer[4] << 8) | buffer[5];
            int count = (buffer[6] << 8) | buffer[7];
            if (count <= 0 || count > MaxChunks || index < 0 || index >= count) return;
            if (_connectionEpoch == 0) _connectionEpoch = epoch;

            Assembly asm;
            if (!_assemblies.TryGetValue(frameId, out asm))
            {
                // The pump reuses its read buffer. A complete frame needs one
                // owned payload, no fragment slots or intermediate slice.
                if (count == 1)
                {
                    int bytes = size - ChunkHeader;
                    if (_queuedMessages >= MaxQueuedMessages || bytes > MaxBufferedBytes - _bufferedBytes)
                    { MarkClosed("steam receive queue limit exceeded", true); return; }
                    var payload = bytes == 1 ? Array.Empty<byte>() : new byte[bytes - 1];
                    if (payload.Length > 0) Buffer.BlockCopy(buffer, ChunkHeader + 1, payload, 0, payload.Length);
                    unchecked { _receiveRevision++; }
                    _bufferedBytes += bytes;
                    EnqueueReceived(buffer[ChunkHeader], payload);
                    return;
                }
                // Any chunk may arrive first: a relay is allowed to reorder. The frame's
                // type byte lives in chunk 0, so completion waits for it.
                if (_assemblies.Count >= MaxAssemblies) return;
                asm = new Assembly
                {
                    Count = (ushort)count,
                    Chunks = new byte[count][],
                    Total = 0,
                    Clock = 0f
                };
                _assemblies[frameId] = asm;
            }
            else if (asm.Count != count)
            {
                RemoveAssembly(frameId, asm);
                return;
            }
            if (asm.Chunks[index] != null) return;     // duplicate chunk

            int take = size - ChunkHeader;
            bool overBudget = take > MaxBufferedBytes - _bufferedBytes;
            if (take > SteamBridge.ChunkBytes || (index < count - 1 && take != SteamBridge.ChunkBytes)
                || take > MaxFrame - asm.Total || take > MaxBufferedBytes - _assemblyBytes
                || overBudget)
            {
                if (overBudget)
                {
                    MarkClosed("steam receive queue limit exceeded", true);
                    return;
                }
                RemoveAssembly(frameId, asm);
                return;
            }
            byte[] slice = new byte[take];
            Buffer.BlockCopy(buffer, ChunkHeader, slice, 0, take);
            asm.Chunks[index] = slice;
            asm.Clock = 0f;
            asm.Progressed = true;
            unchecked { _receiveRevision++; }
            asm.Total += take;
            _assemblyBytes += take;
            _bufferedBytes += take;
            asm.Have++;
            if (asm.Have < asm.Count) return;

            if (asm.Total < 1 || asm.Total > MaxFrame)
            {
                RemoveAssembly(frameId, asm);
                return;
            }
            if (asm.Chunks[0] == null) return;
            if (_queuedMessages >= MaxQueuedMessages)
            {
                MarkClosed("steam receive queue limit exceeded", true);
                return;
            }
            RemoveAssembly(frameId, asm, true);
            byte type = asm.Chunks[0][0];
            byte[] body = new byte[asm.Total - 1];
            int at = 0;
            for (int i = 0; i < asm.Chunks.Length; i++)
            {
                byte[] part = asm.Chunks[i];
                if (part == null)
                {
                    _bufferedBytes -= asm.Total;
                    return;
                }
                int skip = i == 0 ? 1 : 0;
                int length = part.Length - skip;
                if (length > 0) Buffer.BlockCopy(part, skip, body, at, length);
                at += length;
            }
            if (at != body.Length)
            {
                _bufferedBytes -= asm.Total;
                return;
            }
            EnqueueReceived(type, body);
        }

        private void EnqueueReceived(byte type, byte[] body)
        {
            var message = new NetMessage(type, body);
            if (type == NetMsg.Command || type == NetMsg.CmdResult || type == NetMsg.Clock || type == NetMsg.Pong)
                message.ReceivedAt = Stopwatch.GetTimestamp();
            _inbox.Enqueue(message);
            _queuedMessages++;
            _queuedMessageBytes += body.Length + 1;
        }

        private void RemoveAssembly(uint frameId, Assembly assembly, bool transferToInbox = false)
        {
            if (!_assemblies.Remove(frameId)) return;
            _assemblyBytes -= assembly.Total;
            if (!transferToInbox) _bufferedBytes -= assembly.Total;
        }

        bool INetOrderedInbox.TryPeek(out NetMessage msg) { return _inbox.TryPeek(out msg); }

        public bool TryReceive(out NetMessage msg)
        {
            if (!_inbox.TryDequeue(out msg)) return false;
            _queuedMessages--;
            int bytes = (msg.Payload == null ? 0 : msg.Payload.Length) + 1;
            _queuedMessageBytes -= bytes;
            _bufferedBytes -= bytes;
            if (msg.Type == NetMsg.Pong) _roundTrips.ReceivePong(_pings, msg);
            return true;
        }

        public void Tick(float unscaledDt)
        {
            if (_closed) return;
            _sendChunksLeft = MaxChunksPerTick;
            _bulkChunksLeft = MaxBulkChunksPerTick;
            FlushOutgoing(MaxChunksPerTick);
            if (_closed) return;
            // NetSession checks silence after draining packets and knows the city-load deadline.
            if (NetCadence.Due(ref _pingElapsed, unscaledDt, 1f))
            {
                ushort id = ++_pingId;
                _pings[id] = Stopwatch.GetTimestamp();
                Send(NetMessage.Ping(id));
            }
            // Drop half-assembled frames: a lost packet must not pin memory forever.
            if (_assemblies.Count > 0)
            {
                List<uint> dead = null;
                foreach (KeyValuePair<uint, Assembly> kv in _assemblies)
                {
                    // Pump runs before Tick. This frame's elapsed time predates its new fragments.
                    if (kv.Value.Progressed) { kv.Value.Progressed = false; continue; }
                    kv.Value.Clock += unscaledDt;
                    if (kv.Value.Clock < ReassemblyTimeout) continue;
                    if (dead == null) dead = new List<uint>();
                    dead.Add(kv.Key);
                }
                if (dead != null)
                    for (int i = 0; i < dead.Count; i++)
                    {
                        Assembly assembly;
                        if (_assemblies.TryGetValue(dead[i], out assembly))
                            RemoveAssembly(dead[i], assembly);
                    }
            }
        }

        public void OnPong(ushort id)
        {
            _roundTrips.RecordPong(_pings, id, Stopwatch.GetTimestamp());
        }

        public void MarkClosed(string reason)
        {
            MarkClosed(reason, false);
        }

        private void MarkClosed(string reason, bool discardPending)
        {
            if (_closed) return;
            _closed = true;
            _outgoing.Clear(); _queuedSendBytes = 0;
            _assemblies.Clear();
            _assemblyBytes = 0;
            if (discardPending)
            {
                NetMessage pending;
                while (_inbox.TryDequeue(out pending)) { }
                _queuedMessages = 0;
                _queuedMessageBytes = 0;
                _bufferedBytes = 0;
            }
            else
            {
                _bufferedBytes = _queuedMessageBytes;
            }
            Action<string> h = OnDropped;
            if (h != null) h(reason);
        }

        public void Dispose()
        {
            _closed = true;
            _outgoing.Clear(); _queuedSendBytes = 0;
            _assemblies.Clear();
            _assemblyBytes = 0;
            NetMessage pending;
            while (_inbox.TryDequeue(out pending)) { }
            _queuedMessages = 0;
            _queuedMessageBytes = 0;
            _bufferedBytes = 0;
            if (_ownsNativeSession)
            {
                _ownsNativeSession = false;
                SteamBridge.Close(_remote);
            }
        }
    }
}
