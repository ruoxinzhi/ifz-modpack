using System;
using System.Text;
using System.Threading;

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
        // 6 adds native completion, depletion and exact repair resource presentation.
        public const int ProtoVersion = 6;
        public const float HandshakeTimeoutSec = 10f;
        public const float IdleTimeoutSec = 12f;
        public const float BaselineTimeoutSec = 120f;
        private const int MaxMessagesPerTick = 32;

        private INetLink _link;
        private volatile string _linkFailure;
        private readonly NetRole _role;
        private NetPhase _phase = NetPhase.Idle;
        private string _peerName = "";
        private string _reason = "";
        private float _phaseClock;                 // unscaled seconds in current phase
        private float _sinceLastRecv;
        private int _mapFingerprint;
        private string _modVersion = "";
        private ulong _steamRemoteId;
        // Host: our city tile, sent in Welcome so the guest can load the same map.
        private int _cityTx, _cityTy, _cityZoom;
        private int _cityPadding = 1, _cityExpeditionSize = 9;
        // Guest: city announced by the host when we joined without a map yet.
        private bool _cityOffered;
        private bool _loadingCity;
        private bool _worldReadySent;
        private float _baselineClock;
        public bool WorldSynchronized { get; private set; }
        public Action OnBaselineReady;
        private int _offeredTx, _offeredTy, _offeredZoom, _offeredFingerprint;
        private string _myOwner = "";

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
        /// Host: seat a joining peer. (display name, stable identity) -> owner, or null
        /// to refuse. The identity is the Steam id when present, otherwise a generated
        /// per-install id; a display name alone must never decide whose colony a seat is.
        /// </summary>
        public Func<string, string, string> SeatFor;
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
        public bool Active { get { return _phase == NetPhase.Active; } }
        public ulong SteamRemoteId
        {
            get { return _steamRemoteId; }
        }
        /// <summary>Set by the host before Host(): the city tile to offer to guests.</summary>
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
        public Action OnRoomInfo;
        public bool AwaitingRoomApproval { get; private set; }

        // ---- events, all raised on the Unity main thread ----
        public Action OnActivated;
        public Action OnWorldReady;
        public Action<string, int> OnChat;             // peer line and optional submission id
        public Action<int, bool, string> OnChatReceipt;
        public Action<NetMessage> OnSnapshot;          // full state after join/reconnect
        public Action<NetMessage> OnDelta;             // 10 Hz moving units
        public Action<NetMessage> OnSlowState;         // 1 Hz resources / holds / pact
        public Action<NetMessage> OnBuildings;         // structure lifecycle for the peer's world
        public Action<NetMessage> OnStructureState;    // production and repair, host to guest only
        public Action<NetMessage> OnUnits;             // per-person positions for the peer's world
        public Action<NetMessage> OnCombat;            // changed wounds/deaths for the peer's world
        public Action<NetMessage> OnGroups;            // squad destinations for the peer's world
        public Action<NetMessage> OnWave;              // a wave the host rolled
        public Action<NetMessage> OnRoster;            // who is seated (names, online state)
        public Action<NetMessage> OnEvent;             // named room event from the host
        public Action<NetMessage> OnEnding;            // the room's verdict
        public Action<NetMessage> OnReportState;       // running/final authoritative room report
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
            Begin(NetLink.Connect(host, port), mapFingerprint);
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
            _phaseClock = 0f;
            _reason = "";
            _peerName = "";
            _linkFailure = null;
            link.OnDropped += delegate(string r)
            {
                if (ReferenceEquals(_link, link)) _linkFailure = r;
            };
        }

        private void Fail(string reason, bool peerLeft = false, bool flush = false)
        {
            if (_phase == NetPhase.Dropped) return;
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
                    : (wasActive ? "connection lost" : "could not reach peer") + ": " + reason);
        }

        private void Reject(string reason, string localReason = null)
        {
            Send(Msg(NetMsg.Bye, new NetWriter().Text(reason).Build()));
            Fail(localReason ?? reason, false, true);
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
                Send(Msg(NetMsg.Hello, new NetWriter()
                    .I32(ProtoVersion)
                    .Text(_modVersion)
                    .Text(PlayerLabel())
                    .Text(_passwordHash ?? "")
                    .Text(SteamBridge.MySteamIdText)
                    .Text(ClientKey ?? "")
                    .Text(ExpectedWorldId ?? "").Text(ExpectedRoomId ?? "")
                    .Text(ExpectedRelayCode ?? "")
                    .Build()));
        }

        /// <summary>What the remote side will see. Overridable for tests.</summary>
        public Func<string> PlayerLabelSource = delegate { return "survivor"; };

        private string PlayerLabel()
        {
            try { return PlayerLabelSource(); }
            catch (Exception) { return "survivor"; }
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
            if (r.HasMore()) throw new InvalidOperationException("unexpected Hello tail");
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
            Func<string, string, bool> ban = BanCheck;
            if (ban != null && ban(steamId, name))
            {
                Reject("banned");
                return;
            }
            PeerSteamId = steamId ?? "";
            _peerName = string.IsNullOrEmpty(name) ? "peer" : name;
            string seat = "";
            Func<string, string, string> seatFor = SeatFor;
            if (seatFor != null)
            {
                // Prefer the Steam id; a build without Steam presents a generated id
                // instead, so a seat is still tied to one installation rather than to a
                // display name two people can share.
                string identity = string.IsNullOrEmpty(steamId) ? clientId : steamId;
                seat = seatFor(_peerName, identity) ?? "";
                if (seat.Length == 0)
                {
                    // No seat left. Say why and close, instead of letting the guest sit in
                    // a handshake that will never finish.
                    Reject("room full");
                    return;
                }
            }
            _myOwner = seat;
            Send(Msg(NetMsg.Welcome, new NetWriter()
                .I32(_mapFingerprint)
                .Text(PlayerLabel())
                .I32(_cityTx).I32(_cityTy).I32(_cityZoom)
                .Text(seat)
                .I32(_cityPadding).I32(_cityExpeditionSize)
                .Text(WorldId ?? "").Text(RoomId ?? "")
                .Text(RelayCode ?? "")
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
            if (r.HasMore()) throw new InvalidOperationException("unexpected Welcome tail");
            if ((!string.IsNullOrEmpty(ExpectedWorldId) && ExpectedWorldId != world)
                || (!string.IsNullOrEmpty(ExpectedRoomId) && ExpectedRoomId != room)
                || (!string.IsNullOrEmpty(ExpectedRelayCode) && ExpectedRelayCode != relay))
            { Reject("room changed"); return; }
            WorldId = world; RoomId = room; RelayCode = relay;
            _peerName = string.IsNullOrEmpty(name) ? "peer" : name;
            _cityOffered = tx != 0 || ty != 0;
            _offeredTx = tx; _offeredTy = ty; _offeredZoom = zoom;
            _offeredFingerprint = fingerprint;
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
            if (_mapFingerprint == 0 || fingerprint != _mapFingerprint || _cityOffered && OnCityInfo != null)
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
        }

        public void SendTo(NetMessage msg)
        {
            Send(msg);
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

        private void Send(NetMessage msg)
        {
            if (_role == NetRole.Client && msg != null && msg.Type == NetMsg.WorldReady)
            { _loadingCity = false; _worldReadySent = true; WorldSynchronized = false; _baselineClock = 0f; }
            if (_link != null) _link.Send(msg);
        }

        // ---------------------------------------------------------- pump

        /// <summary>Main-thread pump: handshake progress, heartbeats, message dispatch.</summary>
        public void Tick(float unscaledDt)
        {
            if (_link == null || _phase == NetPhase.Idle || _phase == NetPhase.Dropped) return;

            _phaseClock += unscaledDt;
            _sinceLastRecv += unscaledDt;
            if (_role == NetRole.Client && _worldReadySent && !WorldSynchronized) _baselineClock += unscaledDt;

            if (_phase == NetPhase.Linking && _link.Connected) OnLinkUp();

            INetLink link = _link;
            NetMessage msg;
            int processed = 0;
            // A bounded queue protects memory, but draining all 1024 queued messages
            // in one Unity frame can still turn a burst into a multi-frame hitch.
            // Remaining frames stay queued and are serviced on following ticks.
            while (processed < MaxMessagesPerTick && link.TryReceive(out msg))
            {
                processed++;
                _sinceLastRecv = 0f;
                try
                {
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
                        case NetMsg.Ping:
                            Send(NetMessage.Pong(new NetReader(msg.Payload).U16()));
                            break;
                        case NetMsg.Pong:
                            _link.OnPong(new NetReader(msg.Payload).U16());
                            break;
                        case NetMsg.Bye:
                            Fail(new NetReader(msg.Payload).Text(), true);
                            return;
                        default:
                            if (_phase == NetPhase.Active) Dispatch(msg);
                            break;
                    }
                }
                catch (Exception e)
                {
                    ModPackLog.Warn("net: rejected malformed frame type=" + msg.Type
                                    + " error=" + e.GetType().Name);
                    Fail("invalid message");
                    return;
                }
                // 握手拒绝或同步回调离房后，不再处理旧连接队列里的后续消息。
                if (!ReferenceEquals(_link, link) || _phase == NetPhase.Idle
                    || _phase == NetPhase.Dropped) return;
            }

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
            if (_phase == NetPhase.Handshaking && !AwaitingRoomApproval && _phaseClock > HandshakeTimeoutSec)
            {
                Fail("handshake stalled");
                return;
            }
            if (_phase == NetPhase.Active && _sinceLastRecv > IdleTimeoutSec)
            {
                Fail("peer went silent for " + (int)IdleTimeoutSec + "s");
                return;
            }
            if (_phase == NetPhase.Active && _role == NetRole.Client && _worldReadySent
                && !WorldSynchronized && _baselineClock > BaselineTimeoutSec)
            { Fail("world synchronization stalled"); return; }
            if (_phase == NetPhase.Active || AwaitingRoomApproval) _link.Tick(unscaledDt);
        }

        private void Dispatch(NetMessage msg)
        {
            if (_role == NetRole.Client && _loadingCity && msg.Type != NetMsg.Roster
                && msg.Type != NetMsg.Chat && msg.Type != NetMsg.Event) return;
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
                        WorldSynchronized = true;
                        Action ready = OnBaselineReady;
                        if (ready != null) ready();
                    }
                    break;
                case NetMsg.WorldReady:
                    if (_role == NetRole.Host && OnWorldReady != null) OnWorldReady();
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
                case NetMsg.SaveNotice:
                    {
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
            INetLink link = _link;
            if (link != null)
            {
                if (link.Connected)
                    Send(Msg(NetMsg.Bye, new NetWriter().Text(reason ?? "closing").Build()));
                _link = null;
                DisposeLink(link, true);
            }
            _loadingCity = _cityOffered = false;
            _worldReadySent = WorldSynchronized = false;
            _baselineClock = 0f;
            AwaitingRoomApproval = false;
            _offeredTx = _offeredTy = _offeredZoom = _offeredFingerprint = 0;
            OfferedPadding = 1; OfferedExpeditionSize = 9;
            _myOwner = "";
            _steamRemoteId = 0;
            if (_phase != NetPhase.Dropped) _phase = NetPhase.Idle;
        }

        private static void DisposeLink(INetLink link, bool flush = false)
        {
            if (link == null) return;
            try
            {
                SteamLink steam = link as SteamLink;
                if (steam != null) SteamP2P.Forget(steam.Remote);
                else
                {
                    NetLink tcp = link as NetLink;
                    if (flush && tcp != null) tcp.CloseAfterFlush();
                    else link.Dispose();
                }
            }
            catch (Exception) { try { link.Dispose(); } catch (Exception) { } }
        }
    }
}
