using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
        /// Stable identity for reclaiming a seat. A display name is only a label: two
        /// players can both be "survivor", and a newcomer must never inherit a
        /// disconnected player's colony just because the names match. The key is the
        /// identity - the Steam id when the game runs under Steam, otherwise a generated
        /// id persisted next to the mod data so a reconnect still lands on the same seat.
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

        /// <summary>Force a fresh resolve (after a Steam restart, or in tests).</summary>
        public static void Rebond()
        {
            if (_requestCallback != null) _requestCallback.Dispose();
            _requestCallback = null;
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
                object id = MakeId(remote);
                return id != null && (bool)_accept.Invoke(null, new object[] { id });
            }
            catch (Exception) { return false; }
        }

        public static void Close(ulong remote)
        {
            Ensure();
            if (!_bound || _close == null) return;
            try { _close.Invoke(null, new object[] { MakeId(remote) }); }
            catch (Exception) { }
        }

        /// <summary>Reliable send of one already-chunked blob. Returns false on failure.</summary>
        public static bool Send(ulong remote, byte[] data, int length)
        {
            Ensure();
            if (!_bound || data == null) return false;
            try
            {
                object id = MakeId(remote);
                if (id == null) return false;
                object ep2p = _sendEnumType == null
                    ? null : Enum.ToObject(_sendEnumType, 2);   // k_EP2PSendReliable
                object[] args = new object[] { id, data, (uint)length, ep2p, Channel };
                return (bool)_send.Invoke(null, args);
            }
            catch (Exception) { return false; }
        }

        /// <summary>Read one packet into <paramref name="buffer"/>; returns bytes and sender.</summary>
        public static bool Read(byte[] buffer, out int size, out ulong remote)
        {
            size = 0;
            remote = 0;
            Ensure();
            if (!_bound) return false;
            try
            {
                object[] probe = new object[] { 0u, Channel };
                if (!(bool)_isAvailable.Invoke(null, probe)) return false;
                object[] args = new object[] { buffer, (uint)buffer.Length, 0u, null, Channel };
                if (!(bool)_read.Invoke(null, args)) return false;
                size = (int)(uint)args[2];
                ulong id = IdValue(args[3]);
                if (id == 0) return false;
                remote = id;
                return size > 0;
            }
            catch (Exception) { return false; }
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
        private static readonly List<SteamLink> Pending = new List<SteamLink>();
        private static readonly List<ulong> PendingIds = new List<ulong>();
        private static byte[] _buffer;
        private static int _packetsThisTick;
        public static Func<bool> AcceptIncoming;

        public static bool Available { get { return SteamBridge.Available; } }
        public static int LinkCount { get { return Links.Count; } }
        public static int PendingCount { get { return Pending.Count; } }

        public static string MyId { get { return SteamBridge.MySteamIdText; } }

        /// <summary>Host side: take one freshly seen peer, or null.</summary>
        public static SteamLink TakePending()
        {
            if (Pending.Count == 0) return null;
            SteamLink link = Pending[0];
            Pending.RemoveAt(0);
            if (PendingIds.Count > 0) PendingIds.RemoveAt(0);
            return link;
        }

        public static SteamLink LinkFor(ulong remote)
        {
            SteamLink link;
            return Links.TryGetValue(remote, out link) ? link : null;
        }

        public static bool AcceptRequest(ulong remote)
        {
            if (remote == 0) return false;
            if (Links.ContainsKey(remote)) return SteamBridge.Accept(remote);
            bool allowed = false;
            try { allowed = AcceptIncoming != null && AcceptIncoming(); }
            catch (Exception) { }
            return allowed && SteamBridge.Accept(remote);
        }

        /// <summary>Guest side: open a link to a known SteamID and start talking.</summary>
        public static SteamLink Connect(ulong remote)
        {
            if (!SteamBridge.Available || remote == 0) return null;
            SteamLink link;
            if (Links.TryGetValue(remote, out link)) return link;
            link = new SteamLink(remote, false);
            Links[remote] = link;
            SteamBridge.Accept(remote);
            return link;
        }

        /// <summary>Drop a link and tell Steam to forget the session.</summary>
        public static void Forget(ulong remote)
        {
            SteamLink link;
            if (Links.TryGetValue(remote, out link))
            {
                Links.Remove(remote);
                link.MarkClosed("link forgotten");
                link.Dispose();
            }
            else SteamBridge.Close(remote);
        }

        public static void Reset()
        {
            foreach (KeyValuePair<ulong, SteamLink> kv in Links)
            {
                kv.Value.MarkClosed("reset");
                kv.Value.Dispose();
            }
            Links.Clear();
            Pending.Clear();
            PendingIds.Clear();
        }

        /// <summary>Main thread: drain Steam's packet queue into the right link.</summary>
        public static int Pump()
        {
            if (!SteamBridge.Available) return 0;
            if (_buffer == null) _buffer = new byte[SteamBridge.ChunkBytes + 64];
            _packetsThisTick = 0;
            // A frame split into many chunks arrives as many packets; the cap keeps one
            // busy tick from freezing the game when a snapshot lands.
            while (_packetsThisTick < 256)
            {
                int size;
                ulong remote;
                if (!SteamBridge.Read(_buffer, out size, out remote)) break;
                _packetsThisTick++;
                SteamLink link;
                if (!Links.TryGetValue(remote, out link))
                {
                    bool allowed = false;
                    try { allowed = AcceptIncoming != null && AcceptIncoming(); }
                    catch (Exception) { }
                    if (!allowed) continue;
                    // Unknown sender: accept the session so Steam stops dropping it, then
                    // queue a link for the host to wrap in a NetSession.
                    SteamBridge.Accept(remote);
                    link = new SteamLink(remote, true);
                    Links[remote] = link;
                    Pending.Add(link);
                }
                link.Consume(_buffer, size);
            }
            return _packetsThisTick;
        }
    }

    /// <summary>
    /// One Steam peer as a session transport. Chunk header: uint frameId, ushort index,
    /// ushort count, then the frame slice. A frame is [byte type][payload], same as TCP.
    /// </summary>
    public sealed class SteamLink : INetLink
    {
        private const int ChunkHeader = 8;
        private const int MaxFrame = 8 * 1024 * 1024;
        private const int MaxChunks = (MaxFrame + SteamBridge.ChunkBytes - 1) / SteamBridge.ChunkBytes;
        private const int MaxQueuedMessages = 1024;
        internal const int MaxBufferedBytes = 16 * 1024 * 1024;
        private const int MaxAssemblies = 64;
        private const float ReassemblyTimeout = 15f;

        private sealed class Assembly
        {
            public ushort Count;
            public ushort Have;
            public int Total;
            public byte[][] Chunks;
            public float Clock;
        }

        private readonly ulong _remote;
        private readonly bool _hostSide;
        private readonly ConcurrentQueue<NetMessage> _inbox = new ConcurrentQueue<NetMessage>();
        private readonly Dictionary<uint, Assembly> _assemblies = new Dictionary<uint, Assembly>();
        private int _assemblyBytes;
        private int _bufferedBytes;
        private int _queuedMessageBytes;
        private int _queuedMessages;
        private volatile bool _closed;
        private uint _nextFrame = 1;

        private float _pingCountdown;
        private ushort _pingId;
        private float _rttMs = -1f;
        private readonly ConcurrentDictionary<ushort, long> _pings =
            new ConcurrentDictionary<ushort, long>();
        private float _idle;

        public SteamLink(ulong remote, bool hostSide)
        {
            _remote = remote;
            _hostSide = hostSide;
        }

        public ulong Remote { get { return _remote; } }
        public string RemoteText { get { return _remote == 0 ? "" : _remote.ToString(); } }
        public bool HostSide { get { return _hostSide; } }
        public float RttMs { get { return _rttMs; } }
        public bool HasPendingMessages { get { return !_inbox.IsEmpty; } }
        internal int QueuedMessageBytes { get { return _queuedMessageBytes; } }
        internal int BufferedBytes { get { return _bufferedBytes; } }
        /// <summary>
        /// A Steam session has no connect handshake of its own: the first reliable packet
        /// we send is the handshake. Treat the link as connected immediately.
        /// </summary>
        public bool Connected { get { return !_closed && _remote != 0; } }
        public bool Closed { get { return _closed; } }

        public event Action<string> OnDropped;

        public void Send(NetMessage msg)
        {
            if (_closed || _remote == 0) return;
            byte[] payload = msg.Payload ?? new byte[0];
            int total = payload.Length + 1;
            if (total > MaxFrame) { ModPackLog.Warn("steam: frame too big " + total); return; }
            byte[] frame = new byte[total];
            frame[0] = msg.Type;
            Buffer.BlockCopy(payload, 0, frame, 1, payload.Length);

            uint frameId = _nextFrame++;
            int chunks = (total + SteamBridge.ChunkBytes - 1) / SteamBridge.ChunkBytes;
            if (chunks > ushort.MaxValue) { ModPackLog.Warn("steam: too many chunks"); return; }
            for (int i = 0; i < chunks; i++)
            {
                int offset = i * SteamBridge.ChunkBytes;
                int take = Math.Min(SteamBridge.ChunkBytes, total - offset);
                byte[] packet = new byte[ChunkHeader + take];
                packet[0] = (byte)(frameId >> 24);
                packet[1] = (byte)(frameId >> 16);
                packet[2] = (byte)(frameId >> 8);
                packet[3] = (byte)frameId;
                packet[4] = (byte)(i >> 8);
                packet[5] = (byte)i;
                packet[6] = (byte)(chunks >> 8);
                packet[7] = (byte)chunks;
                Buffer.BlockCopy(frame, offset, packet, ChunkHeader, take);
                if (!SteamBridge.Send(_remote, packet, packet.Length))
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
            _idle = 0f;
            uint frameId = (uint)((buffer[0] << 24) | (buffer[1] << 16)
                                  | (buffer[2] << 8) | buffer[3]);
            int index = (buffer[4] << 8) | buffer[5];
            int count = (buffer[6] << 8) | buffer[7];
            if (count <= 0 || count > MaxChunks || index < 0 || index >= count) return;

            Assembly asm;
            if (!_assemblies.TryGetValue(frameId, out asm))
            {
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
            _inbox.Enqueue(new NetMessage(type, body));
            _queuedMessages++;
            _queuedMessageBytes += asm.Total;
        }

        private void RemoveAssembly(uint frameId, Assembly assembly, bool transferToInbox = false)
        {
            if (!_assemblies.Remove(frameId)) return;
            _assemblyBytes -= assembly.Total;
            if (!transferToInbox) _bufferedBytes -= assembly.Total;
        }

        public bool TryReceive(out NetMessage msg)
        {
            if (!_inbox.TryDequeue(out msg)) return false;
            _queuedMessages--;
            int bytes = (msg.Payload == null ? 0 : msg.Payload.Length) + 1;
            _queuedMessageBytes -= bytes;
            _bufferedBytes -= bytes;
            return true;
        }

        public void Tick(float unscaledDt)
        {
            if (_closed) return;
            _idle += unscaledDt;
            _pingCountdown -= unscaledDt;
            if (_pingCountdown <= 0f)
            {
                _pingCountdown = 1f;
                ushort id = ++_pingId;
                _pings[id] = DateTime.UtcNow.Ticks;
                Send(NetMessage.Ping(id));
            }
            if (_idle > 30f) MarkClosed("steam peer silent");
            // Drop half-assembled frames: a lost packet must not pin memory forever.
            if (_assemblies.Count > 0)
            {
                List<uint> dead = null;
                foreach (KeyValuePair<uint, Assembly> kv in _assemblies)
                {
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
            long sent;
            if (!_pings.TryRemove(id, out sent)) return;
            float ms = (float)(DateTime.UtcNow.Ticks - sent) / TimeSpan.TicksPerMillisecond;
            if (_rttMs < 0f) _rttMs = ms;
            else _rttMs = _rttMs * 0.8f + ms * 0.2f;
        }

        public void MarkClosed(string reason)
        {
            MarkClosed(reason, false);
        }

        private void MarkClosed(string reason, bool discardPending)
        {
            if (_closed) return;
            _closed = true;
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
            _assemblies.Clear();
            _assemblyBytes = 0;
            NetMessage pending;
            while (_inbox.TryDequeue(out pending)) { }
            _queuedMessages = 0;
            _queuedMessageBytes = 0;
            _bufferedBytes = 0;
            SteamBridge.Close(_remote);
        }
    }
}
