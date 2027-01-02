using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IFZ.ModPack
{
    public enum NetRole { Host = 0, Client = 1 }

    public enum NetPhase { Idle, Linking, Handshaking, Active, Dropped }

    /// <summary>
    /// Session state machine on top of one NetLink. Handshake: the client sends
    /// Hello (protocol + mod version), the host answers Welcome (map
    /// fingerprint). Mismatch closes the link before any gameplay traffic -
    /// two different mod builds would fork the same world. Heartbeat timeout
    /// kills half-open connections the TCP stack alone would keep alive.
    /// </summary>
    public sealed class NetSession : IDisposable
    {
        // 9 adds transport capability negotiation without changing game-frame semantics.
        public const int ProtoVersion = 9;
        public const string TransportCapabilities = "tcp,webrtc-p2p,webrtc-relay";
        public const float HandshakeTimeoutSec = 20f;
        private const float SteamFirstReplySec = 8f;
        private const float IdentityProofTimeoutSec = 60f;
        public const float IdleTimeoutSec = 12f;
        private const float HostSaveTimeoutSec = 90f;
        public const float BaselineTimeoutSec = 120f;
        public const float WorldLoadTimeoutSec = 600f;
        private const int MaxMessagesPerTick = 32;
        // Active-phase frames a handler may reject before the session is given up on.
        private const int MaxRejectedFrames = 32;
        private int _rejectedFrames;
        private const int InputPrefixLimit = 8;
        private enum InputWindow { Inactive, SimulationEarly, Early, Regular, SimulationLate, Late }
        private InputWindow _inputWindow;
        private bool _pumping;
        private int _messagesLeft, _prefixLeft;
        private const int OutboundBytesPerTick = 192 * 1024, MaxDeferredBytes = 16 * 1024 * 1024;
        private const int MaxDeferredMessages = 4096;
        private IEnumerator<NetMessage> _baselineSource;
        private readonly Queue<NetMessage> _deferred = new Queue<NetMessage>();
        private readonly Stopwatch _pumpClock = new Stopwatch();
        private NetMessage _outgoing, _baselineMarker;
        private bool _capturingBaseline, _sendingBaseline, _outgoingIsMarker;
        private int _deferredBytes;
        // A fast host can fill a slower guest's inbox even while the native send queue
        // is empty. Keep four ordered batches in flight, independently for each seat.
        private const int BatchMessages = 128, BatchBytes = 512 * 1024, WindowBatches = 4;
        private bool _progressSupported;
        private int _checkpoint, _confirmed, _batchMessages, _batchBytes;
        private float _legacyAllowance;
        private bool NeedsProgress { get { return _link is WebRtcDataChannelLink || _link is SteamLink || _link is NetLink; } }
        public bool SendingBaseline { get { return _sendingBaseline || _capturingBaseline; } }

        private INetLink _link;
        private volatile string _linkFailure;
        private readonly NetRole _role;
        private NetPhase _phase = NetPhase.Idle;
        private string _peerName = "";
        private string _reason = "";
        private float _phaseClock;                 // unscaled seconds in current phase
        private float _sinceLastRecv;
        private int _receiveRevision;
        private bool _hostSaving;
        private int _mapFingerprint;
        private string _modVersion = "";
        public string PeerTransportCapabilities { get; private set; } = "";
        public string SelectedTransport { get; private set; } = "tcp";
        public string SelectedCandidateType { get; private set; } = "direct";
        public string ConnectionTarget { get; private set; } = "";
        public string SelectedAddress { get; private set; } = "";
        private ulong _steamRemoteId;
        // Host: Map.Coordinate grid origin (not the center), preserved on the wire.
        private int _cityTx, _cityTy, _cityZoom;
        private int _cityPadding = 1, _cityExpeditionSize = 9;
        // Guest: city announced by the host when we joined without a map yet.
        private bool _cityOffered;
        private bool _loadingCity;
        private bool _worldReadySent;
        private bool _baselineReceived;
        private bool _peerWorldReady;
        internal bool AwaitingGuestCity
        { get { return _role == NetRole.Host && Active && !_peerWorldReady && OnWorldReady != null && !SendingBaseline && !WorldSynchronized; } }
        private float _worldLoadClock;
        private float _baselineClock, _baselineTransferClock;
        private int _receivedCheckpoint;
        public bool WorldSynchronized { get; private set; }
        internal Func<float, bool> ApplyPendingWorld;
        public Action OnBaselineReady;
        private int _offeredTx, _offeredTy, _offeredZoom, _offeredFingerprint;
        private string _myOwner = "";
        private bool _challengeIssued, _proofSent;
        private bool _receivedReply;
        private string _identityNonce = "", _pendingIdentity = "";
        private string _challengeWorld = "", _challengeRoom = "";
        private sealed class IdentityWork
        {
            public INetLink Link;
            public string World, Room, Nonce, Claim, Relay;
            public CancellationTokenSource Cancellation;
            public Task<NetIdentityProof> Task;
        }
        private IdentityWork _identityWork;
        public string IdentityCode { get; private set; } = "";

        public NetPhase Phase { get { return _phase; } }
        public NetRole Role { get { return _role; } }
        public string PeerName { get { return _peerName; } }
        /// <summary>
        /// This connection's stable colony id. Host: filled when the guest is seated
        /// during Hello. Guest: told by the host inside Welcome. Everything that has to be
        /// attributed - a base, a squad, a truce - keys off this, not off "am I the host".
        /// </summary>
        public string MyOwner { get { return _myOwner; } }
        /// <summary>
        /// Legacy integration callback: receives the proved public key, never the
        /// unverified public Steam/install identifier. Production uses AuthenticatedSeatFor.
        /// </summary>
        public Func<string, string, string> SeatFor;
        /// <summary>Host: (name, legacy hint, proved public key, actual Steam remote) -> owner.</summary>
        public Func<string, string, string, string, string> AuthenticatedSeatFor;
        public string IdentityDirectory = NetIdentity.DefaultDirectory;
        public string LegacyIdentityDirectory = "";
        /// <summary>Host: validate admission before the seat table can be changed.</summary>
        public Func<string, string, string> AdmissionCheck;
        /// <summary>
        /// Guest: the identity this machine presents in Hello. Filled from
        /// SteamBridge.Identity before the link comes up.
        /// </summary>
        public string ClientKey = "";
        // A map coordinate identifies terrain, not a save or an opening of that save.
        public string WorldId = "", RoomId = "";
        public string ExpectedWorldId = "", ExpectedRoomId = "";
        public string RelayCode = "", ExpectedRelayCode = "";
        /// <summary>Suppresses production telemetry for an isolated loopback self-test.</summary>
        public bool Diagnostic;
        /// <summary>Host: SHA-256 of the room password, empty = open room.</summary>
        public string RequiredPasswordHash = "";
        /// <summary>Host: refuse a peer before it is seated. (steamId, name) -> banned?</summary>
        public Func<string, string, bool> BanCheck;
        /// <summary>Guest: SHA-256 of the password we will present in Hello.</summary>
        private string _passwordHash = "";
        /// <summary>The Steam id this peer presented, when it had one.</summary>
        public string PeerSteamId = "";

        /// <summary>Set what this side will ask for (host) or answer (guest).</summary>
        public void SetPassword(string password)
        {
            _passwordHash = Hash(password);
            RequiredPasswordHash = _passwordHash;
        }

        public static string Hash(string password)
        {
            if (string.IsNullOrEmpty(password)) return "";
            try
            {
                using (System.Security.Cryptography.SHA256 sha =
                       System.Security.Cryptography.SHA256.Create())
                {
                    byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(password));
                    var sb = new StringBuilder(bytes.Length * 2);
                    for (int i = 0; i < bytes.Length; i++) sb.Append(bytes[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch (Exception) { return ""; }
        }
        public string Reason { get { return _reason; } }
        public float RttMs { get { return _link == null ? -1f : _link.RttMs; } }
        internal NetLatencySamples RoundTrips { get { return (_link as INetLatency)?.RoundTrips; } }
        internal NetLatencySamples OrderTimes { get; private set; }
        internal NetLatencySamples OrderQueueTimes { get; private set; }
        internal int ExpiredOrders;
        internal float LastOrderMs { get { return OrderTimes == null ? -1f : OrderTimes.LastMs; } }
        public bool Active { get { return _phase == NetPhase.Active; } }
        public ulong SteamRemoteId
        {
            get { return _steamRemoteId; }
        }
        /// <summary>Set before Host(): the loaded grid origin and native map options.</summary>
        public void SetCity(int tx, int ty, int zoom, int padding = 1, int expeditionSize = 9)
        {
            _cityTx = tx; _cityTy = ty; _cityZoom = zoom;
            _cityPadding = padding; _cityExpeditionSize = expeditionSize;
        }
        /// <summary>True when the host offered a city we must load to match the world.</summary>
        public bool CityOffered { get { return _cityOffered; } }
        public int OfferedTx { get { return _offeredTx; } }
        public int OfferedTy { get { return _offeredTy; } }
        public int OfferedZoom { get { return _offeredZoom; } }
        public int OfferedFingerprint { get { return _offeredFingerprint; } }
        public int OfferedPadding { get; private set; } = 1;
        public int OfferedExpeditionSize { get; private set; } = 9;
        /// <summary>Guest: once our city is loaded, call this to accept the offered map.</summary>
        public Action OnCityInfo;
        /// <summary>Only a retained guest scene from this exact world/opening may be reused.</summary>
        internal Func<bool> CanReuseWorld;
        public Action OnRoomInfo;
        public bool AwaitingRoomApproval { get; private set; }

        // ---- events, all raised on the Unity main thread ----
        public Action OnActivated;
        public Action OnWorldReady;
        public Action<string, int> OnChat;             // peer line and optional submission id
        public Action<int, bool, string> OnChatReceipt;
        public Action<NetMessage> OnSnapshot;          // full state after join/reconnect
        public Action<NetMessage> OnDelta;             // 10 Hz moving units
        internal Action<NetMessage> OnClock;
        public Action<NetMessage> OnSlowState;         // 1 Hz resources / holds / pact
        public Action<NetMessage> OnBuildings;         // structure lifecycle for the peer's world
        public Action<NetMessage> OnStructureState;    // production and repair, host to guest only
        public Action<NetMessage> OnNativeTaskState;   // area work, vehicles and construction, host to guest only
        public Action<NetMessage> OnUnits;             // per-person positions for the peer's world
        internal Action<byte> BeginMovement;
        internal Action<byte, bool> EndMovement;
        public Action<NetMessage> OnCombat;            // changed wounds/deaths for the peer's world
        public Action<NetMessage> OnGameplayState;     // private colony gameplay state
        public Action<NetMessage> OnPersonState;
        public Action<NetMessage> OnTradeState;        // private trade proposals and feedback
        public Action<NetMessage> OnGroups;            // squad destinations for the peer's world
        public Action<NetMessage> OnWave;              // a wave the host rolled
        public Action<NetMessage> OnRoster;            // who is seated (names, online state)
        public Action<NetMessage> OnEvent;             // named room event from the host
        public Action<NetMessage> OnEnding;            // the room's verdict
        public Action<NetMessage> OnReportState;       // running/final authoritative room report
        public Action<NetMessage> OnSightState;
        public Action<NetMessage> OnAssetSight;
        public Action<NetMessage> OnCommand;           // client intent (host side)
        public Action<NetMessage> OnCmdResult;         // host ack (client side)
        public Action<string> OnPeerLeft;              // graceful or dropped

        public NetSession(NetRole role, string modVersion)
        {
            _role = role;
            _modVersion = modVersion ?? "";
        }

        // ------------------------------------------------------------ dial

        /// <summary>Host: listen for the first client. Fingerprint identifies the map.</summary>
        public void Host(int port, int mapFingerprint)
        {
            Begin(NetLink.Listen(port), mapFingerprint);
        }

        /// <summary>Client: dial the host by ip/port.</summary>
        public void Join(string host, int port, int mapFingerprint)
        {
            ConnectionTarget = (host ?? "") + ":" + port;
            Begin(NetLink.Connect(host, port), mapFingerprint);
        }

        /// <summary>Client: try the advertised VPN and LAN addresses with bounded timeouts.</summary>
        public void JoinAny(IEnumerable<string> hosts, int port, int mapFingerprint)
        {
            string first = "";
            if (hosts != null)
                foreach (string host in hosts)
                    if (!string.IsNullOrWhiteSpace(host)) { first = host.Trim(); break; }
            ConnectionTarget = first.Length == 0 ? "" : first + ":" + port;
            Begin(NetLink.ConnectAny(hosts, port), mapFingerprint);
        }

        /// <summary>
        /// Host: adopt a socket that NetServer already accepted. This is the multi-player
        /// entry - the single Host(port) path can only ever own one connection because its
        /// listener stops after the first accept.
        /// </summary>
        /// <summary>Guest on any transport: the caller dialled, this only starts talking.</summary>
        public void JoinOn(INetLink link, int mapFingerprint)
        {
            Begin(link, mapFingerprint);
        }

        public void HostOn(INetLink link, int mapFingerprint)
        {
            if (link == null) return;
            Begin(link, mapFingerprint);
        }

        private void Begin(INetLink link, int mapFingerprint)
        {
            Dispose();
            _link = link;
            SteamLink steam = link as SteamLink;
            _steamRemoteId = steam == null ? 0UL : steam.Remote;
            _mapFingerprint = mapFingerprint;
            _phase = NetPhase.Linking;
            OrderTimes = new NetLatencySamples();
            OrderQueueTimes = new NetLatencySamples();
            ExpiredOrders = 0;
            _phaseClock = 0f;
            _reason = "";
            _peerName = "";
            _receiveRevision = 0;
            _linkFailure = null;
            INetTransportInfo transport = link as INetTransportInfo;
            SelectedTransport = transport == null || string.IsNullOrEmpty(transport.TransportKind)
                ? "tcp" : transport.TransportKind;
            SelectedCandidateType = transport == null || string.IsNullOrEmpty(transport.CandidateType)
                ? "direct" : transport.CandidateType;
            link.OnDropped += delegate(string r)
            {
                if (ReferenceEquals(_link, link)) _linkFailure = r;
            };
        }

        private void Fail(string reason, bool peerLeft = false, bool flush = false, bool refused = false)
        {
            if (_phase == NetPhase.Dropped) return;
            CancelIdentityWork();
            CancelOutbound();
            bool wasActive = _phase == NetPhase.Active;
            string phaseName = _phase.ToString();
            _phase = NetPhase.Dropped;
            AwaitingRoomApproval = false;
            _reason = reason;
            if (!Diagnostic)
                Telemetry.Event("net", "drop", delegate(Newtonsoft.Json.Linq.JObject f)
                {
                    f["role"] = _role == NetRole.Host ? "host" : "guest";
                    f["phase"] = phaseName;
                    f["reason"] = Telemetry.Scrub(Telemetry.Short(reason, 200));
                    f["active"] = wasActive;
                });
            // 失败路径原来不释放链路：句柄留到 GC 才收，重连风暴时很容易把 fd 用光。
            // 这里不发 Bye（对面已经不在了），只关 socket。
            INetLink dead = _link;
            _link = null;
            if (dead != null) DisposeLink(dead, flush);
            Action<string> left = OnPeerLeft;
            if (left != null)
                left(peerLeft ? "peer left: " + reason
                    : (refused ? "join refused" : wasActive ? "connection lost" : "could not reach peer") + ": " + reason);
        }

        private void Reject(string reason, string localReason = null)
        {
            Send(Msg(NetMsg.Bye, new NetWriter().Text(reason).Build()));
            Fail(localReason ?? reason, false, true, true);
        }

        // ------------------------------------------------------- handshake

        private void OnLinkUp()
        {
            _phase = NetPhase.Handshaking;
            _phaseClock = 0f;
            if (!Diagnostic)
                Telemetry.Event("net", "link.up", delegate(Newtonsoft.Json.Linq.JObject f)
                {
                    f["role"] = _role == NetRole.Host ? "host" : "guest";
                });
            if (_role == NetRole.Client)
            {
                string steam = SteamBridge.MySteamIdText;
                _pendingIdentity = string.IsNullOrEmpty(steam) ? ClientKey ?? "" : steam;
                Send(Msg(NetMsg.Hello, new NetWriter()
                    .I32(ProtoVersion)
                    .Text(_modVersion)
                    .Text(PlayerLabel())
                    .Text(_passwordHash ?? "")
                    .Text(steam)
                    .Text(ClientKey ?? "")
                    .Text(ExpectedWorldId ?? "").Text(ExpectedRoomId ?? "")
                    .Text(ExpectedRelayCode ?? "")
                    .Text(TransportCapabilities)
                    .Build()));
            }
        }

        /// <summary>What the remote side will see. Overridable for tests.</summary>
        public Func<string> PlayerLabelSource = delegate { return "survivor"; };

        private string PlayerLabel()
        {
            try { return NetPeerRegistry.NormalizeName(PlayerLabelSource()); }
            catch (Exception) { return "survivor"; }
        }

        private static bool SupportedTransport(string value)
        {
            return value == "tcp" || value == "webrtc-p2p" || value == "webrtc-relay";
        }

        private static bool ValidTransportCapabilities(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
            string[] parts = value.Split(',');
            if (parts.Length == 0) return false;
            bool hasTcp = false;
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (!SupportedTransport(part)) return false;
                if (part == "tcp") hasTcp = true;
            }
            return hasTcp;
        }

        private void HandleHello(NetReader r)
        {
            int proto = r.I32();
            string modVer = r.Text();
            string name = r.Text();
            if (proto != ProtoVersion)
            {
                Reject("version mismatch: protocol " + proto + " vs " + ProtoVersion
                    + "; mod " + modVer + " vs " + _modVersion);
                return;
            }
            if (modVer != _modVersion)
            {
                Reject("version mismatch: " + modVer + " vs " + _modVersion, "version mismatch");
                return;
            }
            string passwordHash = r.Text();
            string steamId = r.Text();
            string clientId = r.Text();
            string expectedWorld = r.HasMore() ? r.Text() : "";
            string expectedRoom = r.HasMore() ? r.Text() : "";
            string expectedRelay = r.HasMore() ? r.Text() : "";
            string transports = r.HasMore() ? r.Text() : "tcp";
            if (r.HasMore()) throw new InvalidOperationException("unexpected Hello tail");
            if (!ValidTransportCapabilities(transports))
            { Reject("invalid transport capabilities"); return; }
            PeerTransportCapabilities = transports;
            if ((!string.IsNullOrEmpty(expectedWorld) && expectedWorld != WorldId)
                || (!string.IsNullOrEmpty(expectedRoom) && expectedRoom != RoomId)
                || (!string.IsNullOrEmpty(expectedRelay) && expectedRelay != RelayCode))
            { Reject("room changed"); return; }
            // Refuse before seating: a wrong password must not consume a seat, and a
            // banned peer must not even learn the room's state.
            if (!string.IsNullOrEmpty(RequiredPasswordHash)
                && !string.Equals(passwordHash, RequiredPasswordHash, StringComparison.Ordinal))
            {
                Reject("wrong password");
                return;
            }
            if (_steamRemoteId != 0)
            {
                string authenticated = _steamRemoteId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!string.Equals(steamId, authenticated, StringComparison.Ordinal))
                { Reject("invalid player identity"); return; }
                steamId = authenticated;
            }
            if (_challengeIssued) { Reject("duplicate identity request"); return; }
            string identity = string.IsNullOrEmpty(steamId) ? clientId : steamId;
            if (identity.Length > 512) { Reject("invalid player identity"); return; }
            Func<string, string, bool> ban = BanCheck;
            if (ban != null && ban(steamId, name))
            {
                Reject("banned");
                return;
            }
            PeerSteamId = _steamRemoteId == 0 ? "" : steamId;
            _peerName = NetPeerRegistry.NormalizeName(name);
            _pendingIdentity = identity ?? "";
            _challengeWorld = WorldId; _challengeRoom = RoomId;
            _identityNonce = NetIdentity.Nonce(); _challengeIssued = true;
            _phaseClock = 0f;
            Send(Msg(NetMsg.IdentityChallenge, new NetWriter().Text(WorldId ?? "").Text(RoomId ?? "")
                .Text(_identityNonce).Text(RelayCode ?? "").Text(_pendingIdentity).Build()));
        }

        private void HandleIdentityChallenge(NetReader r)
        {
            if (_proofSent || _identityWork != null) { Reject("duplicate identity challenge"); return; }
            string world = r.Text(), room = r.Text(), nonce = r.Text(), relay = r.Text();
            string claim = r.Text();
            if (r.HasMore() || string.IsNullOrEmpty(world) || world.Length > 256 || room.Length > 256
                || claim.Length > 512 || !NetIdentity.IsNonce(nonce))
            { Reject("invalid identity challenge"); return; }
            if (claim != _pendingIdentity
                || (!string.IsNullOrEmpty(ExpectedWorldId) && ExpectedWorldId != world)
                || (!string.IsNullOrEmpty(ExpectedRoomId) && ExpectedRoomId != room)
                || (!string.IsNullOrEmpty(ExpectedRelayCode) && ExpectedRelayCode != relay))
            { Reject("room changed"); return; }
            var work = new IdentityWork
            {
                Link = _link,
                World = world,
                Room = room,
                Nonce = nonce,
                Claim = claim,
                Relay = relay,
                Cancellation = new CancellationTokenSource()
            };
            CancellationToken token = work.Cancellation.Token;
            string identityDirectory = IdentityDirectory;
            string legacyDirectory = LegacyIdentityDirectory;
            work.Task = Task.Run(delegate
            {
                token.ThrowIfCancellationRequested();
                NetIdentityProof result = NetIdentity.CreateProof(identityDirectory, legacyDirectory,
                    world, room, nonce, claim);
                token.ThrowIfCancellationRequested();
                return result;
            }, token);
            work.Task.ContinueWith(delegate(Task<NetIdentityProof> completed)
            {
                if (completed.IsFaulted)
                {
                    Exception observed = completed.Exception;
                }
                work.Cancellation.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _identityWork = work;
            _phaseClock = 0f;
        }

        private void ServiceIdentityWork()
        {
            IdentityWork work = _identityWork;
            if (work == null || !work.Task.IsCompleted) return;
            _identityWork = null;
            if (!ReferenceEquals(_link, work.Link) || _phase != NetPhase.Handshaking) return;
            try
            {
                NetIdentityProof result = work.Task.GetAwaiter().GetResult();
                if (result == null || string.IsNullOrEmpty(result.PublicKey) || string.IsNullOrEmpty(result.Signature))
                    throw new InvalidDataException("identity proof unavailable");
                if (work.Claim != _pendingIdentity
                    || (!string.IsNullOrEmpty(ExpectedWorldId) && ExpectedWorldId != work.World)
                    || (!string.IsNullOrEmpty(ExpectedRoomId) && ExpectedRoomId != work.Room)
                    || (!string.IsNullOrEmpty(ExpectedRelayCode) && ExpectedRelayCode != work.Relay))
                { Reject("room changed"); return; }
                IdentityCode = Hash(result.PublicKey).Substring(0, 8).ToUpperInvariant();
                _challengeWorld = work.World; _challengeRoom = work.Room; _proofSent = true;
                _phaseClock = 0f;
                Send(Msg(NetMsg.IdentityProof, new NetWriter().Text(result.PublicKey).Text(result.Signature).Build()));
            }
            catch (OperationCanceledException)
            {
                Reject("identity proof cancelled");
            }
            catch (Exception e)
            {
                ModPackLog.Warn("net identity credential unavailable: " + e.GetType().Name
                    + " | hresult=" + e.HResult.ToString("X8"));
                Reject("could not save player identity");
            }
        }

        private void CancelIdentityWork()
        {
            IdentityWork work = _identityWork;
            _identityWork = null;
            if (work == null) return;
            try { work.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void HandleIdentityProof(NetReader r)
        {
            string nonce = _identityNonce; _identityNonce = "";
            string key = r.Text(), proof = r.Text();
            if (!_challengeIssued || string.IsNullOrEmpty(nonce) || r.HasMore()
                || WorldId != _challengeWorld || RoomId != _challengeRoom
                || !NetIdentity.VerifyClaim(key, _challengeWorld, _challengeRoom, nonce, _pendingIdentity, proof))
            { Reject("invalid player identity proof"); return; }
            IdentityCode = Hash(key).Substring(0, 8).ToUpperInvariant();
            Func<string, string, string> admission = AdmissionCheck;
            string refusal = admission == null ? null : admission(_peerName, key);
            if (refusal != null) { Reject(refusal); return; }
            string seat = "";
            Func<string, string, string, string, string> authenticated = AuthenticatedSeatFor;
            Func<string, string, string> seatFor = SeatFor;
            if (authenticated != null || seatFor != null)
            {
                string remote = _steamRemoteId == 0 ? ""
                    : _steamRemoteId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                seat = (authenticated != null ? authenticated(_peerName, _pendingIdentity, key, remote)
                    : seatFor(_peerName, key)) ?? "";
                if (seat.Length == 0)
                {
                    // No seat left. Say why and close, instead of letting the guest sit in
                    // a handshake that will never finish.
                    Reject("room full");
                    return;
                }
            }
            if (seat == "p0") { Reject("host identity cannot join"); return; }
            _myOwner = seat;
            SteamLink provedSteam = _link as SteamLink;
            if (provedSteam != null) SteamP2P.Promote(provedSteam);
            Send(Msg(NetMsg.Welcome, new NetWriter()
                .I32(_mapFingerprint)
                .Text(PlayerLabel())
                .I32(_cityTx).I32(_cityTy).I32(_cityZoom)
                .Text(seat)
                .I32(_cityPadding).I32(_cityExpeditionSize)
                .Text(WorldId ?? "").Text(RoomId ?? "")
                .Text(RelayCode ?? "")
                .Text(SelectedTransport)
                .Build()));
            Activate();
        }

        private void HandleWelcome(NetReader r)
        {
            int fingerprint = r.I32();
            string name = r.Text();
            int tx = 0, ty = 0, zoom = 0;
            try { tx = r.I32(); ty = r.I32(); zoom = r.I32(); }
            catch (Exception) { }   // host from an older build: no city tail
            try { if (r.HasMore()) _myOwner = r.Text(); }
            catch (Exception) { }   // ditto for the seat tail
            if (r.HasMore())
            {
                OfferedPadding = r.I32();
                OfferedExpeditionSize = r.I32();
                if (OfferedPadding < 0 || OfferedPadding > 32
                    || OfferedExpeditionSize < 1 || OfferedExpeditionSize > 65)
                { Fail("invalid map options"); return; }
            }
            string world = r.HasMore() ? r.Text() : "";
            string room = r.HasMore() ? r.Text() : "";
            string relay = r.HasMore() ? r.Text() : "";
            string selectedTransport = r.HasMore() ? r.Text() : "tcp";
            if (r.HasMore()) throw new InvalidOperationException("unexpected Welcome tail");
            if (!SupportedTransport(selectedTransport))
            { Reject("invalid selected transport"); return; }
            SelectedTransport = selectedTransport;
            if (!_proofSent || _challengeWorld != world || _challengeRoom != room
                || (!string.IsNullOrEmpty(ExpectedWorldId) && ExpectedWorldId != world)
                || (!string.IsNullOrEmpty(ExpectedRoomId) && ExpectedRoomId != room)
                || (!string.IsNullOrEmpty(ExpectedRelayCode) && ExpectedRelayCode != relay))
            { Reject("room changed"); return; }
            WorldId = world; RoomId = room; RelayCode = relay;
            _peerName = NetPeerRegistry.NormalizeName(name);
            _cityOffered = tx != 0 || ty != 0;
            _offeredTx = tx; _offeredTy = ty; _offeredZoom = zoom;
            _offeredFingerprint = fingerprint;
            if (OnCityInfo != null && (!_cityOffered || zoom <= 0 || fingerprint == 0))
            { Reject("host city unavailable"); return; }
            if (OnRoomInfo != null)
            {
                AwaitingRoomApproval = true; _phaseClock = 0f;
                OnRoomInfo();
                return;
            }
            CompleteWelcome();
        }

        public void AcceptRoomOffer()
        {
            if (!AwaitingRoomApproval || _role != NetRole.Client || _phase != NetPhase.Handshaking || _link == null) return;
            AwaitingRoomApproval = false; _phaseClock = 0f;
            CompleteWelcome();
        }

        private void CompleteWelcome()
        {
            int fingerprint = _offeredFingerprint, tx = _offeredTx, ty = _offeredTy, zoom = _offeredZoom;
            bool retainedWorld = _mapFingerprint != 0 && fingerprint == _mapFingerprint
                && CanReuseWorld != null && CanReuseWorld();
            if (_mapFingerprint == 0 || fingerprint != _mapFingerprint
                || _cityOffered && OnCityInfo != null && !retainedWorld)
            {
                ModPackLog.Info("host city offered: " + tx + "," + ty + "@" + zoom);
                INetLink link = _link;
                if (_cityOffered && OnCityInfo != null)
                { _loadingCity = true; OnCityInfo(); }
                else if (_mapFingerprint != 0)
                {
                    Reject("different map", "peer is playing a different map");
                    return;
                }
                if (!ReferenceEquals(_link, link) || _phase != NetPhase.Handshaking) return;
            }
            Activate();
        }

        private void Activate()
        {
            _phase = NetPhase.Active;
            _sinceLastRecv = 0f;
            _worldLoadClock = 0f;
            if (!Diagnostic)
                Telemetry.Event("net", "active", delegate(Newtonsoft.Json.Linq.JObject f)
                {
                    f["role"] = _role == NetRole.Host ? "host" : "guest";
                });
            ModPackLog.Info("net active | role=" + _role + " seat=" + _myOwner);
            Action h = OnActivated;
            if (h != null) h();
        }

        private static NetMessage Msg(byte type, byte[] payload)
        {
            return new NetMessage(type, payload);
        }

        // ------------------------------------------------------ outbound

        public void SendChat(string line, int submission = 0)
        {
            // Earlier protocol-6 hosts read the leading text and ignore its optional tail.
            var writer = new NetWriter().Text(line ?? "");
            if (submission > 0) writer.I32(submission);
            Send(Msg(NetMsg.Chat, writer.Build()));
        }

        public void SendChatReceipt(int submission, bool accepted, string reason)
        {
            if (_role != NetRole.Host || submission <= 0) return;
            var writer = new NetWriter().I32(submission).Bool(accepted);
            if (!accepted) writer.Text(reason);
            Send(Msg(NetMsg.ChatReceipt, writer.Build()));
        }

        public void SendCommand(NetMessage cmd)
        {
            Send(cmd);
            if (_role == NetRole.Client && Active && cmd != null && cmd.Type == NetMsg.Command
                && _link is WebRtcDataChannelLink rtc) rtc.FlushPlayerInput();
        }

        public void SendTo(NetMessage msg)
        {
            Send(msg);
        }

        internal void SendUnits(NetVision.UnitBroadcast units)
        {
            Send(units.Source, units: units);
        }

        public bool BeginBaseline(IEnumerable<NetMessage> source)
        {
            if (_role != NetRole.Host || !Active || _link == null || source == null || _baselineSource != null
                || _sendingBaseline && !_capturingBaseline) return false;
            _baselineSource = source.GetEnumerator(); _sendingBaseline = true; WorldSynchronized = false;
            _confirmed = _checkpoint;
            _batchBytes = _batchMessages = 0;
            _legacyAllowance = BatchMessages * WindowBatches;
            NetVision.BeginBaseline(NetRoom.OwnerOf(this));
            PumpOutbound(); return true;
        }

        internal void SendDiagnostic(NetMessage msg)
        {
            if (!Diagnostic || _role != NetRole.Host || _phase != NetPhase.Active || msg == null) return;
            Send(msg, false);
        }

        /// <summary>Host admission limits reject a new connection before world traffic.</summary>
        public void RefuseAdmission(string reason)
        {
            if (_role == NetRole.Host) Reject(reason);
        }

        /// <summary>Encode-only form, so the host can broadcast it to every seat.</summary>
        public static NetMessage EncSaveNotice(bool begin)
        {
            return new NetMessage(NetMsg.SaveNotice, new NetWriter().Bool(begin).Build());
        }

        public void SendSaveNotice(bool begin)
        {
            if (!Active) return;
            Send(Msg(NetMsg.SaveNotice, new NetWriter().Bool(begin).Build()));
        }

        private NetMessage PrepareOutbound(NetMessage msg, NetVision.UnitBroadcast units = null)
        {
            if (_role != NetRole.Host || !Active) return msg;
            NetMessage filtered = NetVision.FilterFor(NetRoom.OwnerOf(this), msg, true, units);
            if (filtered != null && msg.Type != NetMsg.Units && msg.Type != NetMsg.Groups)
                filtered.PreferFast = msg.PreferFast;
            return filtered;
        }

        private void Send(NetMessage msg, bool scope = true, NetVision.UnitBroadcast units = null)
        {
            // A loading guest discards live world data. The ordered baseline supplies it after WorldReady.
            if (msg == null || AwaitingGuestCity && !AllowedDuringLoad(msg.Type)) return;
            if (scope) msg = PrepareOutbound(msg, units);
            if (msg == null) return;
            if (_role == NetRole.Client && msg != null && msg.Type == NetMsg.WorldReady)
            { _loadingCity = false; _worldReadySent = true; _baselineReceived = WorldSynchronized = false; _baselineClock = _baselineTransferClock = 0f; }
            bool control = msg.Type == NetMsg.Bye || msg.Type == NetMsg.Ping || msg.Type == NetMsg.Pong
                || msg.Type == NetMsg.Chat || msg.Type == NetMsg.ChatReceipt || msg.Type == NetMsg.CmdResult || msg.Type == NetMsg.SaveNotice;
            INetBackpressureLink buffered = _link as INetBackpressureLink;
            if (_role == NetRole.Host && Active && !control
                && (SendingBaseline || _outgoing != null || _deferred.Count > 0 || msg.Payload.Length > OutboundBytesPerTick
                    || buffered != null && !buffered.TrySend(msg)))
            {
                if (msg.Type == NetMsg.BaselineReady && SendingBaseline)
                { _baselineMarker = msg; return; }
                int bytes = msg.Payload.Length + 1;
                if (_deferred.Count >= MaxDeferredMessages || bytes > MaxDeferredBytes - _deferredBytes)
                { Reject("world synchronization backlog exceeded"); return; }
                _deferred.Enqueue(msg); _deferredBytes += bytes; return;
            }
            if (_role == NetRole.Host && Active && !control && buffered != null) return;
            if (_link != null)
            {
                _link.Send(msg);
                // Keep WorldReady empty and unchanged. Protocol 9 peers without flow
                // control ignore this separate frame and never need to acknowledge it.
                if (_role == NetRole.Client && msg.Type == NetMsg.WorldReady && NeedsProgress)
                    _link.Send(Progress(0));
            }
        }

        private static NetMessage Progress(int sequence)
        { return new NetMessage(NetMsg.BaselineProgress, new NetWriter().I32(sequence).Build()); }

        private void ReceiveProgress(NetMessage message)
        {
            if (!NeedsProgress || !Active) return;
            var reader = new NetReader(message.Payload);
            int sequence = reader.I32();
            if (sequence < 0 || reader.HasMore()) throw new InvalidOperationException("invalid baseline progress");
            if (_role == NetRole.Host)
            {
                if (sequence == 0) _progressSupported = true;
                else if (_sendingBaseline && sequence > _confirmed && sequence <= _checkpoint) _confirmed = sequence;
            }
            else if (_worldReadySent && !_baselineReceived && sequence > _receivedCheckpoint)
            {
                // Only a new checkpoint dispatched after its ordered batch proves that
                // the world is advancing. Heartbeats and repeated checkpoints do not.
                _receivedCheckpoint = sequence;
                _baselineClock = 0f;
                _link.Send(Progress(sequence));
            }
        }

        private void CancelOutbound()
        {
            IEnumerator<NetMessage> source = _baselineSource; _baselineSource = null;
            _deferred.Clear(); _deferredBytes = 0; _outgoing = _baselineMarker = null;
            _capturingBaseline = _sendingBaseline = _outgoingIsMarker = false;
            _progressSupported = false;
            _checkpoint = _confirmed = _batchMessages = _batchBytes = _receivedCheckpoint = 0;
            if (source != null) try { source.Dispose(); } catch (Exception e) { ModPackLog.Warn("baseline disposal: " + e.Message); }
        }
        private void PumpOutbound()
        {
            if (_capturingBaseline || _link == null || !Active) return;
            Stopwatch clock = _pumpClock;
            clock.Reset();
            bool clockStarted = false;
            int sent = 0, bytes = 0, steps = 0;
            try
            {
                while (sent < 24 && steps++ < 48 && _link != null && Active)
                {
                    if (!clockStarted && (_outgoing != null || _baselineSource != null
                        || _deferred.Count > 0 || _sendingBaseline))
                    {
                        clock.Start();
                        clockStarted = true;
                    }
                    bool pace = _sendingBaseline && NeedsProgress;
                    if (pace && _progressSupported)
                    {
                        if (_checkpoint - _confirmed >= WindowBatches) return;
                        if (_batchMessages >= BatchMessages || _batchBytes >= BatchBytes)
                        {
                            // Same reliable queue as the world stream, never the urgent lane.
                            if (!((INetBackpressureLink)_link).TrySend(Progress(_checkpoint + 1))) return;
                            _checkpoint++; _batchMessages = _batchBytes = 0;
                            sent++; bytes += 5;
                            continue;
                        }
                    }
                    else if (pace && _legacyAllowance < 1f) return;
                    if (_outgoing == null)
                    {
                        if (_baselineSource != null)
                        {
                            if (!_baselineSource.MoveNext())
                            { _baselineSource.Dispose(); _baselineSource = null; continue; }
                            NetMessage next = _baselineSource.Current;
                            if (next == null) return;
                            if (next.Type == NetMsg.BaselineReady) { _baselineMarker = next; continue; }
                            _outgoing = PrepareOutbound(next);
                            if (_outgoing == null) continue;
                        }
                        else if (_deferred.Count > 0)
                        { _outgoing = _deferred.Dequeue(); _deferredBytes -= _outgoing.Payload.Length + 1; }
                        else if (_sendingBaseline)
                        { _outgoing = _baselineMarker ?? new NetMessage(NetMsg.BaselineReady, new byte[0]); _outgoingIsMarker = true; }
                        else return;
                    }
                    if (_outgoingIsMarker && _deferred.Count > 0)
                    { _baselineMarker = _outgoing; _outgoing = null; _outgoingIsMarker = false; continue; }
                    int cost = _outgoing.Payload.Length + 1;
                    if (sent > 0 && cost > OutboundBytesPerTick - bytes) return;
                    if (pace && _progressSupported && cost > BatchBytes && _confirmed != _checkpoint) return;
                    INetBackpressureLink buffered = _link as INetBackpressureLink;
                    if (buffered != null) { if (!buffered.TrySend(_outgoing)) return; }
                    else _link.Send(_outgoing);
                    if (pace)
                    {
                        if (_progressSupported) { _batchMessages++; _batchBytes += cost; }
                        else _legacyAllowance--;
                    }
                    bytes += cost; sent++; _outgoing = null;
                    if (_outgoingIsMarker)
                    { _outgoingIsMarker = _sendingBaseline = false; _baselineMarker = null; WorldSynchronized = true; }
                    if (bytes >= OutboundBytesPerTick || clock.ElapsedMilliseconds >= 4) return;
                }
            }
            catch (Exception e)
            { ModPackLog.Warn("baseline generation: " + e.Message); Reject("world synchronization could not be generated"); }
        }

        // ---------------------------------------------------------- pump

        /// <summary>Main-thread pump: handshake progress, heartbeats, message dispatch.</summary>
        public void Tick(float unscaledDt)
        {
            INetLink link = _link;
            if (_pumping || link == null || _phase == NetPhase.Idle || _phase == NetPhase.Dropped) return;
            _pumping = true;
            try
            {
                bool early = _inputWindow == InputWindow.Early || _inputWindow == InputWindow.SimulationEarly;
                if (!early) _messagesLeft = MaxMessagesPerTick;
                _inputWindow = InputWindow.Inactive;
                TickSession(link, unscaledDt, early);
                if (link is INetOrderedInbox && CanPumpInput(link)) _inputWindow = InputWindow.Regular;
            }
            finally { _pumping = false; }
        }

        private void TickSession(INetLink link, float unscaledDt, bool early)
        {
            _phaseClock += unscaledDt;
            // A spent slot means this frame's early drain already reset the idle
            // clock. The preceding frame's elapsed time predates that receipt.
            if (_messagesLeft == MaxMessagesPerTick) _sinceLastRecv += unscaledDt;
            INetTransportInfo currentTransport = _link as INetTransportInfo;
            if (currentTransport != null)
            {
                if (!string.IsNullOrEmpty(currentTransport.TransportKind))
                    SelectedTransport = currentTransport.TransportKind;
                if (!string.IsNullOrEmpty(currentTransport.CandidateType))
                    SelectedCandidateType = currentTransport.CandidateType;
            }
            NetLink tcp = _link as NetLink;
            if (tcp != null && !string.IsNullOrEmpty(tcp.RemoteAddress)) SelectedAddress = tcp.RemoteAddress;
            if (_role == NetRole.Client && _worldReadySent && !WorldSynchronized)
            {
                _baselineClock += unscaledDt;
                if (!_baselineReceived) _baselineTransferClock += unscaledDt;
            }
            if (_role == NetRole.Host && Active && !_peerWorldReady) _worldLoadClock += unscaledDt;

            if (_phase == NetPhase.Linking && _link.Connected) OnLinkUp();

            if (!ReferenceEquals(_link, link)) return;
            WebRtcDataChannelLink rtc = link as WebRtcDataChannelLink;
            if (rtc != null) rtc.PumpIncoming(0, beginFrame: !early);
            // Only in an active room, and only for the silence clock the room uses. During
            // the handshake the same clock feeds liveProof, so letting a peer that keeps
            // sending anything reset it would mean a guest that never proves its identity
            // is never timed out - which is exactly why this used to be client-only.
            // An active host had no reset at all, so a main-thread stall longer than
            // IdleTimeoutSec dropped a guest whose packets were already in the inbox.
            if ((_role == NetRole.Client || _phase == NetPhase.Active)
                && link is INetReceiveProgress transport)
            {
                int revision = transport.ReceiveRevision;
                if (revision != _receiveRevision) _sinceLastRecv = 0f;
                _receiveRevision = revision;
            }
            DrainInbox(link, MaxMessagesPerTick, null);
            if (!ReferenceEquals(_link, link) || _phase == NetPhase.Idle || _phase == NetPhase.Dropped) return;
            FinishSessionTick(link, rtc, unscaledDt);
        }

        private bool CanPumpInput(INetLink link)
        {
            return ReferenceEquals(_link, link) && Active && WorldSynchronized && !_hostSaving && !_loadingCity
                && _linkFailure == null && link.Connected;
        }

        internal bool CanApplySimulationClock
        { get { return !_pumping && _inputWindow != InputWindow.Inactive && CanPumpInput(_link); } }

        internal void PumpSimulationInput(bool early)
        {
            // TCP's reader can add orders during a long controller update. Split
            // this frame's early or late allowance with the runner. Steam/RTC
            // keep one native poll per window and their normal LateUpdate flush.
            if (_link is NetLink tcp)
            {
                if (tcp.HasPendingMessages) PumpInput(early, true);
            }
            else if (early) PumpEarlyInput();
        }

        internal void PumpEarlyInput() { PumpInput(true); }
        internal void PumpLateInput() { PumpInput(false); }

        // A regular Tick arms one late poll and the next frame's early poll.
        // Steam has a shared room queue polled by NetPatches before this loop;
        // TCP uses its reader thread. Only WebRTC needs a per-link poll here.
        private void PumpInput(bool early, bool simulation = false)
        {
            var link = _link;
            var split = early ? InputWindow.SimulationEarly : InputWindow.SimulationLate;
            bool resume = !simulation && _inputWindow == split;
            bool nextFrame = early && (_inputWindow == InputWindow.Late || _inputWindow == InputWindow.SimulationLate);
            if (_pumping || (!resume && !nextFrame && _inputWindow != InputWindow.Regular)
                || !(link is INetOrderedInbox inbox) || !CanPumpInput(link)) return;
            _pumping = true;
            _inputWindow = simulation ? split : early ? InputWindow.Early : InputWindow.Late;
            if (!resume)
            {
                if (early) _messagesLeft = MaxMessagesPerTick;
                _prefixLeft = InputPrefixLimit;
            }
            try
            {
                var rtc = link as WebRtcDataChannelLink;
                if (_messagesLeft > 0 && _prefixLeft > 0)
                {
                    if (rtc != null) rtc.PumpIncoming(InputPrefixLimit, beginFrame: early);
                    if (CanPumpInput(link)) DrainInbox(link, _prefixLeft, inbox);
                }
                // A full dispatch budget must not block unused send slots.
                if (!CanPumpInput(link)) return;
                if (!early && _role == NetRole.Host)
                {
                    if (rtc != null) rtc.FlushLateInput(InputPrefixLimit);
                    else if (link is SteamLink steam) steam.FlushOutgoing(InputPrefixLimit);
                }
                else if (rtc != null) rtc.FlushPlayerInput(InputPrefixLimit);
            }
            finally { _pumping = false; }
        }

        private void DrainInbox(INetLink link, int limit, INetOrderedInbox interactive)
        {
            byte movement = 0;
            try { ReadMessages(link, limit, interactive, ref movement); }
            finally
            {
                if (movement != 0)
                    EndMovement(movement, ReferenceEquals(_link, link) && Active && WorldSynchronized);
            }
        }

        private void ReadMessages(INetLink link, int limit, INetOrderedInbox interactive, ref byte movement)
        {
            NetMessage msg;
            while (_messagesLeft > 0 && limit-- > 0)
            {
                // A clock only replaces the guest's sample. Consume it in order so it
                // cannot strand a receipt until Update. World mutations still wait.
                if (interactive != null && (!interactive.TryPeek(out msg)
                    || msg.Type != NetMsg.Ping && msg.Type != NetMsg.Pong
                    && (_role == NetRole.Host ? msg.Type != NetMsg.Command
                        : msg.Type != NetMsg.CmdResult && msg.Type != NetMsg.Clock))) break;
                if (!link.TryReceive(out msg)) break;
                _messagesLeft--;
                if (interactive != null) _prefixLeft--;
                _receivedReply = true;
                _sinceLastRecv = 0f;
                try
                {
                    // Only consecutive fast frames of the same family may share a native
                    // movement commit. Even an ack or a reliable correction is a barrier.
                    byte next = msg.FastSequence != 0 && (msg.Type == NetMsg.Units || msg.Type == NetMsg.Groups)
                        && _role == NetRole.Client && WorldSynchronized && BeginMovement != null
                        ? msg.Type : (byte)0;
                    if (movement != next)
                    {
                        byte previous = movement;
                        movement = 0;
                        if (previous != 0) EndMovement(previous, true);
                        if (!ReferenceEquals(_link, link) || !Active) return;
                        movement = next;
                        if (movement != 0) BeginMovement(movement);
                    }
                    switch (msg.Type)
                    {
                        case NetMsg.Hello:
                            if (_role == NetRole.Host && _phase == NetPhase.Handshaking)
                                HandleHello(new NetReader(msg.Payload));
                            break;
                        case NetMsg.Welcome:
                            if (_role == NetRole.Client && _phase == NetPhase.Handshaking)
                                HandleWelcome(new NetReader(msg.Payload));
                            break;
                        case NetMsg.IdentityChallenge:
                            if (_role == NetRole.Client && _phase == NetPhase.Handshaking)
                                HandleIdentityChallenge(new NetReader(msg.Payload));
                            break;
                        case NetMsg.IdentityProof:
                            if (_role == NetRole.Host && _phase == NetPhase.Handshaking)
                                HandleIdentityProof(new NetReader(msg.Payload));
                            break;
                        case NetMsg.Ping:
                            if (!msg.HeartbeatHandled) Send(NetMessage.Pong(new NetReader(msg.Payload).U16()));
                            break;
                        case NetMsg.Pong:
                            if (!msg.HeartbeatHandled) _link.OnPong(new NetReader(msg.Payload).U16());
                            break;
                        case NetMsg.Bye:
                            Fail(new NetReader(msg.Payload).Text(), true);
                            return;
                        default:
                            if (_phase == NetPhase.Active || AwaitingRoomApproval && msg.Type == NetMsg.SaveNotice)
                                Dispatch(msg);
                            break;
                    }
                }
                catch (Exception e)
                {
                    // A handshake frame is a protocol violation: it still closes its own
                    // session, which is what the malformed-Hello regression requires.
                    if (_phase != NetPhase.Active || ++_rejectedFrames > MaxRejectedFrames)
                    {
                        ModPackLog.Warn("net: rejected malformed frame type=" + msg.Type
                                        + " error=" + e.GetType().Name);
                        Fail("invalid message");
                        return;
                    }
                    // An active frame is length-prefixed and already dequeued, so a bad payload
                    // or a throwing handler leaves the transport stream in sync. Tearing the
                    // whole session down turned one unexpected handler exception into a
                    // disconnect; skip the frame and only give up on a peer that keeps
                    // producing them.
                    ModPackLog.Warn("net: skipped frame type=" + msg.Type
                                    + " error=" + e.GetType().Name + " ("
                                    + _rejectedFrames + "/" + MaxRejectedFrames + ")");
                }
                // 握手拒绝或同步回调离房后，不再处理旧连接队列里的后续消息。
                if (!ReferenceEquals(_link, link) || _phase == NetPhase.Idle
                    || _phase == NetPhase.Dropped) return;
                if (interactive != null && !CanPumpInput(link)) return;
            }
        }

        private void FinishSessionTick(INetLink link, WebRtcDataChannelLink rtc, float unscaledDt)
        {
            ServiceIdentityWork();
            if (!ReferenceEquals(_link, link) || _phase == NetPhase.Idle || _phase == NetPhase.Dropped) return;

            // Reader EOF can arrive while older frames remain queued. Drain the bounded
            // backlog over later ticks so a graceful Bye is not misclassified as a drop.
            string failure = _linkFailure;
            if (failure != null)
            {
                if (link.HasPendingMessages) return;
                Fail(failure);
                return;
            }
            // Drain data that arrived during a frame hitch before deciding that the peer
            // was silent. Otherwise one queued heartbeat can be discarded by this guard.
            if (_phase == NetPhase.Linking && _phaseClock > HandshakeTimeoutSec)
            {
                Fail("no connection within " + (int)HandshakeTimeoutSec + "s");
                return;
            }
            if (AwaitingRoomApproval && _phaseClock > 120f)
            {
                Reject("room confirmation timed out");
                return;
            }
            if (_phase == NetPhase.Handshaking && !AwaitingRoomApproval)
            {
                bool localIdentityTimeout = _role == NetRole.Client && _identityWork != null;
                // A guest may still be preparing its first credential. Keep the normal
                // silence deadline and cap the total wait even with regular heartbeats.
                bool liveProof = _role == NetRole.Host && _challengeIssued && _sinceLastRecv <= HandshakeTimeoutSec;
                bool tryRelay = !_receivedReply && _role == NetRole.Client && _steamRemoteId != 0
                    && NetMenuConfig.IsRelayCode(ExpectedRelayCode);
                float timeout = localIdentityTimeout ? IdentityProofTimeoutSec
                    : liveProof ? IdentityProofTimeoutSec + HandshakeTimeoutSec
                    : tryRelay ? SteamFirstReplySec : HandshakeTimeoutSec;
                if (_phaseClock > timeout)
                {
                    Fail(localIdentityTimeout ? "identity proof timed out" : "handshake stalled",
                        refused: localIdentityTimeout);
                    return;
                }
            }
            if (_phase == NetPhase.Active && _role == NetRole.Host && !_peerWorldReady
                && _worldLoadClock > WorldLoadTimeoutSec)
            { Fail("world loading stalled"); return; }
            // Native map generation can block the guest's Unity update (and heartbeat)
            // for more than twelve seconds. Its one-time loading budget ends at WorldReady.
            float idleLimit = _role == NetRole.Host && !_peerWorldReady ? WorldLoadTimeoutSec
                : _hostSaving ? HostSaveTimeoutSec : IdleTimeoutSec;
            if (_phase == NetPhase.Active && _sinceLastRecv > idleLimit)
            {
                Fail("peer went silent for " + (int)idleLimit + "s");
                return;
            }
            if (Active && _role == NetRole.Client && _worldReadySent)
            {
                // A marker confirms delivery. Unity may still be binding objects from
                // that stream. Keep receiving corrections while the city is paused.
                try
                {
                    bool applied = ApplyPendingWorld == null || ApplyPendingWorld(unscaledDt);
                    if (!ReferenceEquals(_link, link) || !Active) return;
                    if (_baselineReceived && !WorldSynchronized && applied)
                    {
                        WorldSynchronized = true;
                        OnBaselineReady?.Invoke();
                    }
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("guest world application failed: " + e.GetBaseException().Message);
                    if (ReferenceEquals(_link, link) && Active) Reject("world application failed");
                    return;
                }
                if (!ReferenceEquals(_link, link) || !Active) return;
                if (!WorldSynchronized && (_baselineClock > BaselineTimeoutSec
                    || !_baselineReceived && _baselineTransferClock > WorldLoadTimeoutSec))
                {
                    Fail(_baselineReceived ? "world synchronization stalled: application incomplete"
                        : "world synchronization stalled: marker not received");
                    return;
                }
            }
            // A legacy guest cannot report consumption. After the initial burst,
            // stay below a 30 Hz guest's 32-message budget, even on a 120 Hz host.
            if (_sendingBaseline && NeedsProgress && !_progressSupported)
                _legacyAllowance = Math.Min(BatchMessages * WindowBatches, _legacyAllowance + 720f * unscaledDt);
            if (_phase == NetPhase.Active) PumpOutbound();
            if (_link == null || !ReferenceEquals(_link, link)) return;
            if (rtc != null) rtc.FinishTick(unscaledDt,
                reserveLate: _role == NetRole.Host && _messagesLeft > 0 && CanPumpInput(link));
            else if (_phase == NetPhase.Active
                || AwaitingRoomApproval
                || _identityWork != null && _phaseClock >= 1f) link.Tick(unscaledDt);
        }

        private static bool AllowedDuringLoad(byte type)
        {
            return type == NetMsg.Ping || type == NetMsg.Pong || type == NetMsg.Bye
                || type == NetMsg.Chat || type == NetMsg.ChatReceipt || type == NetMsg.Roster
                || type == NetMsg.Event || type == NetMsg.SaveNotice || type == NetMsg.CmdResult;
        }

        private void Dispatch(NetMessage msg)
        {
            if (msg.Type == NetMsg.BaselineProgress) { ReceiveProgress(msg); return; }
            if (_role == NetRole.Client && _loadingCity && !AllowedDuringLoad(msg.Type)) return;
            // World state is one-way. A guest may submit intent, never replace the
            // host's roster, treasury, units or clock with its own copy.
            if (_role == NetRole.Host && msg.Type != NetMsg.Command
                && msg.Type != NetMsg.Chat && msg.Type != NetMsg.WorldReady) return;
            if (_role == NetRole.Client && (msg.Type == NetMsg.Command
                || msg.Type == NetMsg.WorldReady)) return;
            switch (msg.Type)
            {
                case NetMsg.BaselineReady:
                    if (_role == NetRole.Client && _worldReadySent && !WorldSynchronized)
                    {
                        if (msg.Payload.Length != 0) throw new InvalidOperationException("invalid baseline marker");
                        // Binding the world has its own budget, starting only on the first marker.
                        if (!_baselineReceived) _baselineClock = 0f;
                        _baselineReceived = true;
                    }
                    break;
                case NetMsg.WorldReady:
                    if (_role == NetRole.Host)
                    {
                        if (msg.Payload.Length != 0) throw new InvalidOperationException("invalid world-ready marker");
                        _peerWorldReady = true;
                        if (OnWorldReady != null && !SendingBaseline)
                        {
                            _capturingBaseline = true; _sendingBaseline = true; WorldSynchronized = false;
                            try { OnWorldReady(); }
                            finally { _capturingBaseline = false; }
                        }
                    }
                    break;
                case NetMsg.Chat:
                    {
                        var reader = new NetReader(msg.Payload);
                        string line = reader.Text();
                        int submission = 0;
                        if (_role == NetRole.Host && reader.HasMore())
                        {
                            submission = reader.I32();
                            if (submission <= 0 || reader.HasMore())
                                throw new InvalidOperationException("invalid chat submission");
                        }
                        OnChat?.Invoke(line, submission);
                        break;
                    }
                case NetMsg.ChatReceipt:
                    {
                        var reader = new NetReader(msg.Payload);
                        int submission = reader.I32();
                        byte status = reader.U8();
                        string reason = status == 0 ? reader.Text() : null;
                        if (submission <= 0 || status > 1 || reader.HasMore())
                            throw new InvalidOperationException("invalid chat receipt");
                        OnChatReceipt?.Invoke(submission, status == 1, reason);
                        break;
                    }
                case NetMsg.Snapshot:
                    {
                        Action<NetMessage> h = OnSnapshot;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Delta:
                    {
                        Action<NetMessage> h = OnDelta;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Clock:
                    if (_worldReadySent) OnClock?.Invoke(msg);
                    break;
                case NetMsg.SlowState:
                    {
                        Action<NetMessage> h = OnSlowState;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Command:
                    {
                        Action<NetMessage> h = OnCommand;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Buildings:
                    {
                        Action<NetMessage> h = OnBuildings;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.StructureState:
                    {
                        Action<NetMessage> h = OnStructureState;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.AreaWorkState:
                case NetMsg.VehicleState:
                case NetMsg.ConstructionState:
                case NetMsg.LootState:
                case NetMsg.PowerState:
                    {
                        Action<NetMessage> h = OnNativeTaskState;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Wave:
                    {
                        Action<NetMessage> h = OnWave;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Groups:
                    {
                        Action<NetMessage> h = OnGroups;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Units:
                    {
                        Action<NetMessage> h = OnUnits;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Combat:
                    {
                        Action<NetMessage> h = OnCombat;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.GameplayState:
                    {
                        Action<NetMessage> h = OnGameplayState;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.PersonState:
                    if (_role == NetRole.Client) OnPersonState?.Invoke(msg);
                    break;
                case NetMsg.TradeState:
                    {
                        Action<NetMessage> h = OnTradeState;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.CmdResult:
                    {
                        Action<NetMessage> h = OnCmdResult;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Roster:
                    {
                        Action<NetMessage> h = OnRoster;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Event:
                    {
                        Action<NetMessage> h = OnEvent;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.Ending:
                    {
                        Action<NetMessage> h = OnEnding;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.ReportState:
                    {
                        Action<NetMessage> h = OnReportState;
                        if (h != null) h(msg);
                        break;
                    }
                case NetMsg.SightState:
                    if (_role == NetRole.Client && OnSightState != null) OnSightState(msg);
                    break;
                case NetMsg.AssetSight:
                    if (_role == NetRole.Client && OnAssetSight != null) OnAssetSight(msg);
                    break;
                case NetMsg.SaveNotice:
                    {
                        _hostSaving = new NetReader(msg.Payload).Bool();
                        Action<NetMessage> h = OnSnapshot;   // view treats it as a pause banner
                        if (h != null) h(msg);
                        break;
                    }
            }
        }

        // ---------------------------------------------------------- close

        public void Dispose()
        {
            Disconnect("closing");
        }

        public void Disconnect(string reason)
        {
            Disconnect(reason, true);
        }

        internal void DisposeNow(string reason)
        {
            Disconnect(reason, false);
        }

        internal void Disconnect(string reason, bool flush)
        {
            CancelIdentityWork();
            CancelOutbound();
            INetLink link = _link;
            if (link != null)
            {
                if (link.Connected)
                    Send(Msg(NetMsg.Bye, new NetWriter().Text(reason ?? "closing").Build()));
                _link = null;
                DisposeLink(link, flush);
            }
            _loadingCity = _cityOffered = false;
            _inputWindow = InputWindow.Inactive;
            _messagesLeft = _prefixLeft = 0;
            _rejectedFrames = 0;
            _hostSaving = false;
            _worldReadySent = _baselineReceived = WorldSynchronized = false;
            _peerWorldReady = false; _worldLoadClock = 0f;
            _baselineClock = _baselineTransferClock = 0f;
            AwaitingRoomApproval = false;
            _offeredTx = _offeredTy = _offeredZoom = _offeredFingerprint = 0;
            OfferedPadding = 1; OfferedExpeditionSize = 9;
            _myOwner = "";
            _challengeIssued = _proofSent = false;
            _receivedReply = false;
            _identityNonce = _pendingIdentity = _challengeWorld = _challengeRoom = "";
            IdentityCode = "";
            _steamRemoteId = 0;
            if (_phase != NetPhase.Dropped) _phase = NetPhase.Idle;
        }

        private static void DisposeLink(INetLink link, bool flush = false)
        {
            if (link == null) return;
            try
            {
                SteamLink steam = link as SteamLink;
                if (steam != null) SteamP2P.Forget(steam);
                else
                {
                    NetLink tcp = link as NetLink;
                    if (tcp != null)
                    {
                        if (flush) tcp.CloseAfterFlush();
                        else tcp.DisposeImmediate();
                    }
                    else
                    {
                        WebRtcDataChannelLink webrtc = link as WebRtcDataChannelLink;
                        if (flush && webrtc != null) webrtc.CloseAfterFlush();
                        else link.Dispose();
                    }
                }
            }
            catch (Exception) { try { link.Dispose(); } catch (Exception) { } }
        }
    }
}
